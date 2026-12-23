using System.Buffers;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Core;

internal sealed record HubModel(string Id, string Revision, long Downloads, long Likes, string License, string? Task, bool Gated, bool MayRun);
internal sealed record HubFile(AudioModelFile File, string? Family);
internal sealed record HubFiles(HubModel Model, HubFile[] Files, bool Truncated);

/// <summary>A public site that Studio can find and download models from.</summary>
/// <param name="Home">The address that a model's name follows on its own page.</param>
/// <param name="Hosts">Domains the site serves files from, including their subdomains.</param>
internal sealed record ModelSite(string Id, string Name, string Home, params string[] Hosts)
{
    internal static readonly ModelSite HuggingFace = new(AudioModelFile.HuggingFace, "Hugging Face", "https://huggingface.co/", "huggingface.co", "hf.co");
    internal static readonly ModelSite ModelScope = new(AudioModelFile.ModelScope, "ModelScope", "https://modelscope.cn/models/", "modelscope.cn");
    internal static readonly ModelSite[] All = [HuggingFace, ModelScope];

    internal static ModelSite Find(string id) => All.FirstOrDefault(site => site.Id == id) ?? throw new InvalidDataException("Choose a listed model site.");
    internal bool Serves(string host) => Hosts.Any(domain => host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Anonymous, read-only access to public models on Hugging Face and ModelScope. Sends no account or PC details.</summary>
internal sealed partial class ModelHubClient(HttpClient http)
{
    private static readonly ModelSite GitHub = new("github", "GitHub", "https://github.com/", "github.com", "githubusercontent.com");
    private const int ApiLimit = 32 * 1024 * 1024, HeaderBytes = 64 * 1024, MaxChecked = 40, MaxRedirects = 5;
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(60);

    internal static readonly (string Id, string HuggingFace, string ModelScope)[] Categories =
    [
        ("voice", "filter=voice-conversion", "filter.custom_tag=voice-conversion"),
        ("speech", "pipeline_tag=text-to-speech", "filter.task=text-to-speech"),
        ("cleanup", "pipeline_tag=audio-to-audio", "filter.task=acoustic-noise-suppression")
    ];

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,95}/[A-Za-z0-9._-]{1,96}\z")] private static partial Regex RepositoryName();
    [GeneratedRegex(@"\A[0-9a-f]{40}\z")] private static partial Regex Commit();
    [GeneratedRegex(@"\A[0-9a-f]{64}\z")] private static partial Regex Digest();

    internal static bool ValidRepository(string id) => RepositoryName().IsMatch(id) && !id.Contains("..", StringComparison.Ordinal);

    internal async Task<HubModel[]> SearchAsync(ModelSite site, string category, string text, int limit, CancellationToken cancellation)
    {
        var filters = Categories.FirstOrDefault(item => item.Id == category);
        if (filters.Id is null) throw new InvalidDataException("Choose a model category.");
        text = text.Trim();
        if (text.Length > 100) throw new InvalidDataException("Search with 100 characters or fewer.");
        if (site == ModelSite.ModelScope) return await SearchModelScopeAsync(filters.ModelScope, text, limit, cancellation).ConfigureAwait(false);
        string url = $"{site.Home}api/models?{filters.HuggingFace}&sort=downloads&direction=-1&full=true&limit={Math.Clamp(limit, 1, 96)}"
            + (text.Length == 0 ? "" : "&search=" + Uri.EscapeDataString(text));
        using var json = await ReadJsonAsync(site, url, cancellation).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Hugging Face returned an unexpected answer.");
        return [.. json.RootElement.EnumerateArray().Select(ReadModel).OfType<HubModel>()];
    }

    internal async Task<HubFiles> FilesAsync(ModelSite site, string repository, CancellationToken cancellation)
    {
        if (!ValidRepository(repository)) throw new InvalidDataException("Choose a listed model.");
        if (site == ModelSite.ModelScope) return await ModelScopeFilesAsync(repository, cancellation).ConfigureAwait(false);
        using var info = await ReadJsonAsync(site, $"{site.Home}api/models/{repository}", cancellation).ConfigureAwait(false);
        var model = ReadModel(info.RootElement) ?? throw new InvalidDataException("Hugging Face returned an unexpected answer.");
        var names = FileNames(info.RootElement).Where(name => name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (model.Gated || names.Length == 0) return new(model, [], false);

        // Ask only for the folders that can hold a runnable file. Some repositories list thousands of others.
        var likely = names.Where(AudioModelCatalog.NamesRunnableFamily).ToArray();
        if (likely.Length == 0) likely = names;
        var candidates = new List<AudioModelFile>();
        bool truncated = false;
        foreach (string folder in likely.Select(name => name.Contains('/') ? name[..name.LastIndexOf('/')] : "").Distinct())
        {
            if (candidates.Count >= MaxChecked) { truncated = true; break; }
            string path = folder.Length == 0 ? "" : "/" + EscapePath(folder);
            using var tree = await ReadJsonAsync(site, $"{site.Home}api/models/{repository}/tree/{model.Revision}{path}", cancellation).ConfigureAwait(false);
            if (tree.RootElement.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in tree.RootElement.EnumerateArray())
            {
                string name = Text(item, "path");
                if (!likely.Contains(name) || !item.TryGetProperty("lfs", out var lfs) || lfs.ValueKind != JsonValueKind.Object) continue;
                string digest = Text(lfs, "oid");
                long bytes = Number(lfs, "size");
                if (Digest().IsMatch(digest) && bytes > 0) candidates.Add(new(repository, model.Revision, name, bytes, digest));
            }
        }
        return await CheckAsync(model, candidates, truncated, cancellation).ConfigureAwait(false);
    }

    /// <summary>Reads the start of each file to learn which model family it holds.</summary>
    private async Task<HubFiles> CheckAsync(HubModel model, List<AudioModelFile> candidates, bool truncated, CancellationToken cancellation)
    {
        if (candidates.Count > MaxChecked) { truncated = true; candidates.RemoveRange(MaxChecked, candidates.Count - MaxChecked); }
        using var slots = new SemaphoreSlim(6);
        var files = await Task.WhenAll(candidates.Select(async file =>
        {
            await slots.WaitAsync(cancellation).ConfigureAwait(false);
            try { return new HubFile(file, await FamilyAsync(file, cancellation).ConfigureAwait(false)); }
            finally { slots.Release(); }
        })).ConfigureAwait(false);
        return new(model, files, truncated);
    }

    private async Task<string?> FamilyAsync(AudioModelFile file, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await SendAsync(ModelSite.Find(file.Site), FileUrl(file), new RangeHeaderValue(0, HeaderBytes - 1), limit.Token).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        var data = new byte[HeaderBytes];
        int count = await body.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false, limit.Token).ConfigureAwait(false);
        return GgufHeader.Family(data.AsSpan(0, count));
    }

    internal static string FileUrl(AudioModelFile file)
    {
        if (!ValidRepository(file.Repository) || !Commit().IsMatch(file.Revision) || file.Path.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("The model file has an invalid address.");
        return file.Site == AudioModelFile.ModelScope ? ModelScopeFileUrl(file)
            : $"{ModelSite.Find(file.Site).Home}{file.Repository}/resolve/{file.Revision}/{EscapePath(file.Path)}";
    }

    internal Task DownloadAsync(AudioModelFile file, string partial, Action<long> progress, CancellationToken cancellation) =>
        DownloadAsync(ModelSite.Find(file.Site), FileUrl(file), file.Bytes, file.Sha256, partial, progress, cancellation);

    internal Task DownloadEngineAsync(string partial, Action<long> progress, CancellationToken cancellation) =>
        DownloadAsync(GitHub, AudioEnginePackage.Url, AudioEnginePackage.Bytes, AudioEnginePackage.Sha256, partial, progress, cancellation);

    /// <summary>Downloads a file that Studio pins itself, from Hugging Face or GitHub.</summary>
    internal Task DownloadAsync(string url, long bytes, string sha256, string partial, Action<long> progress, CancellationToken cancellation) =>
        DownloadAsync(new Uri(url).Host.Equals("huggingface.co", StringComparison.OrdinalIgnoreCase) ? ModelSite.HuggingFace : GitHub,
            url, bytes, sha256, partial, progress, cancellation);

    /// <summary>Continues an interrupted file, and accepts it only when its size and SHA-256 match.</summary>
    private async Task DownloadAsync(ModelSite site, string url, long bytes, string sha256, string partial,
        Action<long> progress, CancellationToken cancellation)
    {
        await using var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 16, useAsync: true);
        if (output.Length > bytes) output.SetLength(0);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 17);
        try
        {
            int read;
            while ((read = await output.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0) hash.AppendData(buffer, 0, read);
            progress(output.Length);
            long furthest = output.Length;
            for (int failures = 0; output.Length < bytes;)
            {
                long before = output.Length;
                try
                {
                    using var response = await SendAsync(site, url, before == 0 ? null : new RangeHeaderValue(before, null), cancellation).ConfigureAwait(false);
                    // ModelScope answers some ranges with 200 instead of 206, so go by the range it says it sent.
                    if (before > 0 && response.Content.Headers.ContentRange?.From != before)
                    {
                        // The server ignored the range and sent the whole file again.
                        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null) throw new HttpRequestException("The download could not be continued.");
                        output.SetLength(0);
                        _ = hash.GetHashAndReset();
                        before = 0;
                    }
                    await using var input = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    while (true)
                    {
                        stall.CancelAfter(StallLimit);
                        if ((read = await input.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) == 0) break;
                        if (output.Length + read > bytes) throw new InvalidDataException("The download is larger than its listing.");
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, read);
                        progress(output.Length);
                    }
                    if (output.Length < bytes) throw new HttpRequestException("The connection closed before the download finished.");
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested && Transient(error))
                {
                    // Only new ground counts as progress, so a download that keeps restarting ends.
                    failures = output.Length > furthest ? 1 : failures + 1;
                    furthest = Math.Max(furthest, output.Length);
                    if (failures > 3) throw new HttpRequestException("The download stopped. Check your connection and try again. Studio will continue where it left off.", error);
                    await Task.Delay(TimeSpan.FromSeconds(failures * 2), cancellation).ConfigureAwait(false);
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) == sha256) return;
        output.SetLength(0);
        throw new InvalidDataException("The downloaded file doesn't match its listing, so Studio discarded it. Try again.");
    }

    // A full disk is an IOException too, but trying again can't fix it.
    private static bool Transient(Exception error) => error is OperationCanceledException or HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError }
        || error is IOException && error.HResult is not (unchecked((int)0x80070070) or unchecked((int)0x80070027));

    private async Task<JsonDocument> ReadJsonAsync(ModelSite site, string url, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await SendAsync(site, url, null, limit.Token).ConfigureAwait(false);
            await using var input = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            using var body = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await input.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0)
            {
                if (body.Length + read > ApiLimit) throw new InvalidDataException($"{site.Name} returned too much data.");
                body.Write(buffer, 0, read);
            }
            body.Position = 0;
            return JsonDocument.Parse(body);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new HttpRequestException($"{site.Name} took too long to answer. Try again."); }
        catch (JsonException error) { throw new InvalidDataException($"{site.Name} returned an unexpected answer.", error); }
        catch (HttpRequestException error) when (error.StatusCode is null && error.InnerException is not null)
        { throw new HttpRequestException($"Studio couldn't reach {site.Name}. Check your internet connection.", error); }
    }

    // Redirects are followed here so that every hop stays on HTTPS and on a known host.
    private async Task<HttpResponseMessage> SendAsync(ModelSite site, string url, RangeHeaderValue? range, CancellationToken cancellation)
    {
        var target = new Uri(url);
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            if (target.Scheme != Uri.UriSchemeHttps || !site.Serves(target.Host)) throw new InvalidDataException("The download was sent to an unexpected address.");
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.UserAgent.ParseAdd("AccessRelayStudio/1");
            request.Headers.Range = range;
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    target = location.IsAbsoluteUri ? location : new Uri(target, location);
                    continue;
                }
                throw new HttpRequestException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => $"This model needs a {site.Name} account, which Studio doesn't support yet.",
                    HttpStatusCode.NotFound => $"This model is no longer available on {site.Name}.",
                    HttpStatusCode.TooManyRequests => $"{site.Name} is limiting requests. Try again in a few minutes.",
                    _ => $"The server answered with an error ({(int)response.StatusCode}). Try again later."
                }, null, response.StatusCode);
            }
        }
        throw new HttpRequestException("The download was redirected too many times.");
    }

    private static HubModel? ReadModel(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        string id = Text(item, "id"), revision = Text(item, "sha");
        if (!ValidRepository(id) || !Commit().IsMatch(revision)) return null;
        var tags = item.TryGetProperty("tags", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(tag => tag.ValueKind == JsonValueKind.String).Select(tag => tag.GetString()!).ToArray() : [];
        string license = tags.FirstOrDefault(tag => tag.StartsWith("license:", StringComparison.Ordinal))?["license:".Length..] ?? "";
        // "gated" is false, or the kind of approval as text.
        bool gated = item.TryGetProperty("gated", out var gate) && gate.ValueKind is JsonValueKind.String or JsonValueKind.True;
        string task = Text(item, "pipeline_tag");
        return new(id, revision, Number(item, "downloads"), Number(item, "likes"), license.Length > 60 ? license[..60] : license,
            task.Length is > 0 and <= 60 ? task : null, gated, !gated && AudioModelCatalog.MayRun(FileNames(item)));
    }

    private static IEnumerable<string> FileNames(JsonElement item) => item.TryGetProperty("siblings", out var files) && files.ValueKind == JsonValueKind.Array
        ? files.EnumerateArray().Where(file => file.ValueKind == JsonValueKind.Object).Select(file => Text(file, "rfilename")).Where(name => name.Length > 0) : [];
    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    private static long Number(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : 0;
    private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
}
