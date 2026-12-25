using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Core;

/// <summary>Whether Studio can run an upload, decided from the contents of its files.</summary>
/// <param name="State">"yes", "no", or "unknown" when the files couldn't be read.</param>
/// <param name="Reason">A sentence for people, which is empty for "yes".</param>
internal sealed partial record ModelSupport(string State, string Reason)
{
    internal static readonly ModelSupport Yes = new("yes", "");
    internal static readonly ModelSupport Unknown = new("unknown", "Studio couldn’t check this model’s files.");
    internal static ModelSupport No(string reason) => new("no", reason);

    private static readonly (string Name, string[] Endings)[] Formats =
    [
        ("Core ML", [".mlmodel", ".mlmodelc"]), ("ONNX", [".onnx"]), ("Safetensors", [".safetensors"]), ("PyTorch", [".pth", ".pt", ".ckpt", ".bin"]), ("NeMo", [".nemo"])
    ];

    internal static bool IsGguf(string path) => path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);
    internal static bool IsAuxiliaryOrSplitGguf(string path)
    {
        string name = path[(path.LastIndexOf('/') + 1)..];
        return name.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
            || name.Contains("imatrix", StringComparison.OrdinalIgnoreCase)
            || SplitSuffix().IsMatch(name);
    }

    [GeneratedRegex(@"-\d{5}-of-\d{5}\.gguf\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SplitSuffix();

    /// <summary>The answer for an upload without GGUF files, which its file names are enough to give.</summary>
    internal static ModelSupport WithoutGguf(IReadOnlyCollection<string> files, bool llm = false)
    {
        string? format = Formats.FirstOrDefault(item => files.Any(file => item.Endings.Any(ending => file.EndsWith(ending, StringComparison.OrdinalIgnoreCase)))).Name;
        string engine = llm ? "llama.cpp" : "audio.cpp";
        return No(format is null ? "It has no model files that Studio recognizes." : $"Its files are in {format} format. Studio needs GGUF files made for {engine}.");
    }

    internal static ModelSupport FromHeaders(IReadOnlyCollection<GgufModel?> headers, bool complete, bool llm = false)
    {
        if (llm)
        {
            if (headers.Any(header => AudioModelCatalog.IsLanguageModel(header?.Family))) return Yes;
            if (!complete || headers.Count == 0) return Unknown;
            return No("Its GGUF files aren't a supported language model architecture for llama.cpp.");
        }
        if (headers.Any(header => AudioModelCatalog.RunsAudio(header?.Family))) return Yes;
        if (!complete || headers.Count == 0) return Unknown;
        // These names come from the file, so show only plain ones.
        var families = headers.Select(header => header?.Family).OfType<string>()
            .Where(name => !AudioModelCatalog.IsLanguageModel(name) && name.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_' or '.')).Distinct().ToArray();
        return No(families.Length switch
        {
            0 when headers.Any(header => header?.AudioCpp == true) => "Its GGUF files don’t name a model family, which usually means they are parts of a larger model.",
            0 => "Its GGUF files weren’t made for audio.cpp, the engine that Studio uses.",
            1 when AudioModelCatalog.NeedsExtras(families[0]) => $"{AudioModelCatalog.Family(families[0])!.Name} needs several files, so Studio can only install the version in its own list.",
            1 => $"Studio doesn’t support the {families[0]} model family yet.",
            _ => $"Studio doesn’t support its model families yet: {string.Join(", ", families.Take(3))}{(families.Length > 3 ? " and others" : "")}."
        });
    }
}

internal sealed partial class ModelHubClient
{
    private const int MaxSearchProbes = 24, MaxProbes = 120;
    private static readonly TimeSpan SearchCheckLimit = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _headerSlots = new(8);
    // An address with a commit, or a SHA-256, always means the same contents.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, GgufModel?> _headers = new();

    /// <summary>One file whose header to read. The key names its exact contents.</summary>
    private sealed record Probe(string Path, string Key, Func<string> Url);

    [GeneratedRegex(@"([-_.](i?q\d\w*|bf16|fp?16|fp?32|int8|int4|\d{5}-of-\d{5}))+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Precision();

    /// <summary>Files that differ only in precision hold the same model, so one of them can answer for the rest.</summary>
    private static string Variant(string path) => Precision().Replace(path[..^".gguf".Length], "").ToLowerInvariant();

    private static string Folder(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

    /// <summary>One file for each model, with likely names first. The order only saves time. The header decides.</summary>
    private static List<Probe> Representatives(IEnumerable<Probe> files) =>
        [.. files.GroupBy(file => Variant(file.Path)).Select(group => group.First())
            .OrderByDescending(file => Listed(file.Path) || AudioModelCatalog.Families.Any(family => file.Path.Replace('-', '_').Contains(family.Id, StringComparison.OrdinalIgnoreCase)))];

    /// <summary>Studio's own picks go first, so that a limit never leaves them out.</summary>
    private static bool Listed(string path) => AudioModelCatalog.Listings.Any(listing => listing.File.Path == path);

    private async Task<HubModel> CheckSupportAsync(ModelSite site, HubModel model, IReadOnlyCollection<string> names, IEnumerable<Probe> gguf, bool complete, CancellationToken cancellation, bool llm = false)
    {
        if (model.Gated) return model with { Support = ModelSupport.No($"Needs a {site.Name} account, which Studio doesn’t support yet.") };
        if (AudioModelCatalog.Listings.Any(listing => listing.File.Repository == model.Id && names.Contains(listing.File.Path) && AudioModelCatalog.IsLanguageModel(listing.Family) == llm))
            return model with { Support = ModelSupport.Yes };
        var probes = Representatives(llm ? gguf.Where(p => !ModelSupport.IsAuxiliaryOrSplitGguf(p.Path)) : gguf);
        if (probes.Count == 0) return model with { Support = complete ? ModelSupport.WithoutGguf(names, llm) : ModelSupport.Unknown };
        if (probes.Count > MaxSearchProbes) { complete = false; probes.RemoveRange(MaxSearchProbes, probes.Count - MaxSearchProbes); }
        var headers = new List<GgufModel?>();
        foreach (var batch in probes.Chunk(4))
        {
            var results = await Task.WhenAll(batch.Select(async probe =>
            {
                try { return (Read: true, Header: await HeaderAsync(site, probe, cancellation).ConfigureAwait(false)); }
                catch (Exception error) when (error is HttpRequestException or InvalidDataException or IOException or OperationCanceledException) { return (false, null); }
            })).ConfigureAwait(false);
            complete &= results.All(result => result.Read);
            headers.AddRange(results.Where(result => result.Read).Select(result => result.Header));
            if (cancellation.IsCancellationRequested || headers.Any(header => llm ? AudioModelCatalog.IsLanguageModel(header?.Family) : AudioModelCatalog.RunsAudio(header?.Family))) break;
        }
        return model with { Support = ModelSupport.FromHeaders(headers, complete && !cancellation.IsCancellationRequested, llm) };
    }

    /// <summary>The answer for one upload that a search had no time to check.</summary>
    internal async Task<ModelSupport> SupportAsync(ModelSite site, string repository, CancellationToken cancellation, string category = "")
    {
        bool llm = category == "llm";
        if (!ValidRepository(repository)) throw new InvalidDataException("Choose a listed model.");
        if (site == ModelSite.ModelScope)
            return (await CheckModelScopeAsync(new(repository, "", 0, 0, "", null, false, ModelSupport.Unknown), cancellation, llm).ConfigureAwait(false)).Support;
        using var info = await ReadJsonAsync(site, $"{site.Home}api/models/{repository}", cancellation).ConfigureAwait(false);
        var model = ReadModel(info.RootElement) ?? throw new InvalidDataException("Hugging Face returned an unexpected answer.");
        return (await CheckHuggingFaceAsync(model, [.. FileNames(info.RootElement)], cancellation, llm).ConfigureAwait(false)).Support;
    }

    private Task<HubModel> CheckHuggingFaceAsync(HubModel model, string[] names, CancellationToken cancellation, bool llm = false) =>
        CheckSupportAsync(ModelSite.HuggingFace, model, names, names.Where(ModelSupport.IsGguf).Select(name => HuggingFaceProbe(model, name)), true, cancellation, llm);

    /// <summary>Checks search results for a few seconds, so a slow website can't hold up the list. The rest stay unknown for now.</summary>
    private static async Task<HubModel[]> CheckAllAsync(IEnumerable<Func<CancellationToken, Task<HubModel>>> checks, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(SearchCheckLimit);
        var models = await Task.WhenAll(checks.Select(check => check(limit.Token))).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return models;
    }

    /// <summary>The files whose model Studio has code to run.</summary>
    private async Task<(HashSet<string> Paths, bool Truncated)> RunnableAsync(ModelSite site, IReadOnlyCollection<Probe> files, CancellationToken cancellation, bool llm = false)
    {
        var eligible = llm ? files.Where(f => !ModelSupport.IsAuxiliaryOrSplitGguf(f.Path)).ToArray() : files;
        var probes = Representatives(eligible);
        bool truncated = probes.Count > MaxProbes;
        var headers = await Task.WhenAll(probes.Take(MaxProbes).Select(async probe =>
        {
            string? family = (await HeaderAsync(site, probe, cancellation).ConfigureAwait(false))?.Family;
            bool runs = llm ? AudioModelCatalog.IsLanguageModel(family) : AudioModelCatalog.RunsAudio(family);
            return (Variant: Variant(probe.Path), Runs: runs);
        })).ConfigureAwait(false);
        var variants = headers.Where(item => item.Runs).Select(item => item.Variant).ToHashSet();
        return (eligible.Select(file => file.Path).Where(path => variants.Contains(Variant(path))).ToHashSet(), truncated);
    }

    private async Task<GgufModel?> HeaderAsync(ModelSite site, Probe probe, CancellationToken cancellation)
    {
        if (_headers.TryGetValue(probe.Key, out var known)) return known;
        await _headerSlots.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await SendAsync(site, probe.Url(), new RangeHeaderValue(0, HeaderBytes - 1), limit.Token).ConfigureAwait(false);
            await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            var data = new byte[HeaderBytes];
            int count = await body.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false, limit.Token).ConfigureAwait(false);
            return _headers[probe.Key] = GgufHeader.Read(data.AsSpan(0, count));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new HttpRequestException($"{site.Name} took too long to answer. Try again."); }
        finally { _headerSlots.Release(); }
    }
}
