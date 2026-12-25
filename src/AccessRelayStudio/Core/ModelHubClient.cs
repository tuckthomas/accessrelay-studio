using System.Buffers;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Core;

/// <param name="Created">The day the upload's page was created, which can be later than the model's release.</param>
internal sealed record HubModel(string Id, string Revision, long Downloads, long Likes, string License, string? Task, bool Gated, ModelSupport Support, DateOnly? Created = null, DateOnly? Updated = null);
internal sealed record HubFile(AudioModelFile File, string Family);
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
    private const int ApiLimit = 32 * 1024 * 1024, HeaderBytes = 64 * 1024, MaxChecked = 120, MaxRedirects = 5;
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(60);

    internal static readonly (string Id, string HuggingFace, string ModelScope)[] Categories =
    [
        ("voice", "filter=voice-conversion", "filter.custom_tag=voice-conversion"),
        ("speech", "pipeline_tag=text-to-speech", "filter.task=text-to-speech"),
        ("transcription", "pipeline_tag=automatic-speech-recognition", "filter.task=auto-speech-recognition"),
        ("cleanup", "pipeline_tag=audio-to-audio", "filter.task=acoustic-noise-suppression"),
        ("llm", "pipeline_tag=text-generation&library=gguf", "filter.task=text-generation")
    ];

    internal static readonly (string Id, string HuggingFace, string? ModelScope)[] Sorts =
        [("downloads", "downloads", "downloads"), ("newest", "createdAt", null), ("updated", "lastModified", "last_modified")];

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,95}/[A-Za-z0-9._-]{1,96}\z")] private static partial Regex RepositoryName();
    [GeneratedRegex(@"\A[0-9a-f]{40}\z")] private static partial Regex Commit();
    [GeneratedRegex(@"\A[0-9a-f]{64}\z")] private static partial Regex Digest();

    internal static bool ValidRepository(string id) => RepositoryName().IsMatch(id) && !id.Contains("..", StringComparison.Ordinal);

    internal async Task<HubModel[]> SearchAsync(ModelSite site, string category, string text, int limit, CancellationToken cancellation, string sort = "downloads")
    {
        var filters = Categories.FirstOrDefault(item => item.Id == category);
        if (filters.Id is null) throw new InvalidDataException("Choose a model category.");
        text = text.Trim();
        if (text.Length > 100) throw new InvalidDataException("Search with 100 characters or fewer.");
        // ModelScope can't sort by the day an upload was created.
        string order = Sorts.FirstOrDefault(item => item.Id == sort) is { Id: not null } known && (site == ModelSite.ModelScope ? known.ModelScope : known.HuggingFace) is { } name
            ? name : throw new InvalidDataException("Choose a listed order.");
        if (site == ModelSite.ModelScope) return await SearchModelScopeAsync(filters.ModelScope, text, limit, order, cancellation, llm: category == "llm").ConfigureAwait(false);
        string url = $"{site.Home}api/models?{filters.HuggingFace}&sort={order}&direction=-1&full=true&limit={Math.Clamp(limit, 1, 96)}"
            + (text.Length == 0 ? "" : "&search=" + Uri.EscapeDataString(text));
        using var json = await ReadJsonAsync(site, url, cancellation).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Hugging Face returned an unexpected answer.");
        var found = json.RootElement.EnumerateArray().Select(item => (Model: ReadModel(item), Names: FileNames(item).ToArray())).Where(item => item.Model is not null).ToArray();
        return await CheckAllAsync(found.Select(item => (Func<CancellationToken, Task<HubModel>>)(token =>
            CheckHuggingFaceAsync(item.Model!, item.Names, token, llm: category == "llm"))), cancellation).ConfigureAwait(false);
    }

    internal async Task<HubFiles> FilesAsync(ModelSite site, string repository, CancellationToken cancellation, string category = "")
    {
        bool llm = category == "llm";
        if (!ValidRepository(repository)) throw new InvalidDataException("Choose a listed model.");
        if (site == ModelSite.ModelScope) return await ModelScopeFilesAsync(repository, cancellation, llm).ConfigureAwait(false);
        using var info = await ReadJsonAsync(site, $"{site.Home}api/models/{repository}", cancellation).ConfigureAwait(false);
        var model = ReadModel(info.RootElement) ?? throw new InvalidDataException("Hugging Face returned an unexpected answer.");
        if (model.Gated) return new(model, [], false);
        string[] names = [.. FileNames(info.RootElement)];
        var listed = AudioModelCatalog.Listings.Where(listing => listing.File.Repository == repository).Select(listing => listing.File.Path).ToHashSet();
        var (paths, truncated) = await RunnableAsync(site, [.. names.Where(ModelSupport.IsGguf).Select(name => HuggingFaceProbe(model, name))], cancellation, llm).ConfigureAwait(false);
        paths.UnionWith(names.Where(listed.Contains));

        // Only the folders that hold a runnable file. Some repositories list thousands of others.
        var candidates = new List<AudioModelFile>();
        foreach (string folder in paths.OrderByDescending(Listed).Select(Folder).Distinct())
        {
            if (candidates.Count >= MaxChecked) { truncated = true; break; }
            string path = folder.Length == 0 ? "" : "/" + EscapePath(folder);
            using var tree = await ReadJsonAsync(site, $"{site.Home}api/models/{repository}/tree/{model.Revision}{path}", cancellation).ConfigureAwait(false);
            if (tree.RootElement.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in tree.RootElement.EnumerateArray())
            {
                string name = Text(item, "path");
                if (!paths.Contains(name) || !item.TryGetProperty("lfs", out var lfs) || lfs.ValueKind != JsonValueKind.Object) continue;
                string digest = Text(lfs, "oid");
                long bytes = Number(lfs, "size");
                if (Digest().IsMatch(digest) && bytes > 0) candidates.Add(new(repository, model.Revision, name, bytes, digest));
            }
        }
        return await CheckAsync(site, model, candidates, truncated, cancellation, llm).ConfigureAwait(false);
    }

    private static Probe HuggingFaceProbe(HubModel model, string name)
    {
        string Url() => FileUrl(new(model.Id, model.Revision, name, 0, ""));
        return new(name, $"{model.Id}/{model.Revision}/{name}", Url);
    }

    /// <summary>Reads the start of every file to offer, so that each one is known to hold a model Studio can run.</summary>
    private async Task<HubFiles> CheckAsync(ModelSite site, HubModel model, List<AudioModelFile> candidates, bool truncated, CancellationToken cancellation, bool llm = false)
    {
        if (candidates.Count > MaxChecked) { truncated = true; candidates.RemoveRange(MaxChecked, candidates.Count - MaxChecked); }
        var files = await Task.WhenAll(candidates.Select(async file =>
        {
            // Studio's own list already fixes what these contents are.
            if (AudioModelCatalog.Listings.FirstOrDefault(listing => listing.File.Sha256 == file.Sha256) is { } listed) return new HubFile(file, listed.Family);
            if (llm && ModelSupport.IsAuxiliaryOrSplitGguf(file.Path)) return new HubFile(file, "");
            var header = await HeaderAsync(site, new(file.Path, file.Sha256, () => FileUrl(file)), cancellation).ConfigureAwait(false);
            return new HubFile(file, header?.Family ?? "");
        })).ConfigureAwait(false);
        files = [.. files.Where(file => llm
            ? AudioModelCatalog.IsLanguageModel(file.Family) && !ModelSupport.IsAuxiliaryOrSplitGguf(file.File.Path)
            : AudioModelCatalog.RunsAudio(file.Family) || AudioModelCatalog.Listings.Any(listing => listing.File.Sha256 == file.File.Sha256 && !AudioModelCatalog.IsLanguageModel(listing.Family)))];
        return new(model with { Support = files.Length > 0 ? ModelSupport.Yes : model.Support }, files, truncated);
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

    internal Task DownloadLlmEngineAsync(string partial, Action<long> progress, CancellationToken cancellation) =>
        DownloadAsync(GitHub, LlmEnginePackage.Url, LlmEnginePackage.Bytes, LlmEnginePackage.Sha256, partial, progress, cancellation);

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
            task.Length is > 0 and <= 60 ? task : null, gated, ModelSupport.Unknown,
            Created(item), Day(item, "lastModified"));
    }

    /// <summary>Hugging Face gives every page made before March 2022 the same date, which says nothing.</summary>
    private static DateOnly? Created(JsonElement item) => Text(item, "createdAt").StartsWith("2022-03-02T23:29:04", StringComparison.Ordinal) ? null : Day(item, "createdAt");
    private static DateOnly? Day(JsonElement item, string name) => Text(item, name) is { Length: >= 10 } text
        && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) ? day : null;

    private static IEnumerable<string> FileNames(JsonElement item) => item.TryGetProperty("siblings", out var files) && files.ValueKind == JsonValueKind.Array
        ? files.EnumerateArray().Where(file => file.ValueKind == JsonValueKind.Object).Select(file => Text(file, "rfilename")).Where(name => name.Length > 0) : [];
    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    private static long Number(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : 0;
    private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
}
