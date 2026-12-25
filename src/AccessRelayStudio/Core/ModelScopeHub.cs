using System.Text.Json;

namespace AccessRelayStudio.Core;

/// <summary>Search and file lists from ModelScope, whose answers differ from Hugging Face's.</summary>
internal sealed partial class ModelHubClient
{
    private const string ModelScopeRoot = "https://modelscope.cn/";
    // A file list stops at 3,000 entries without saying that it left some out.
    private const int ModelScopePage = 50, ModelScopeListing = 3000;
    private readonly SemaphoreSlim _listSlots = new(6);

    /// <param name="Names">Every file name.</param>
    /// <param name="Files">The GGUF files, with the commit that added each one when the site gives it.</param>
    private sealed record ModelScopeList(string[] Names, List<AudioModelFile> Files, bool Truncated);

    private async Task<HubModel[]> SearchModelScopeAsync(string filter, string text, int limit, string order, CancellationToken cancellation, bool llm = false)
    {
        // Few voice models there are tagged as such, so a typed voice search looks through every kind of model.
        bool everything = text.Length > 0 && filter.StartsWith("filter.custom_tag", StringComparison.Ordinal);
        string url = $"{ModelScopeRoot}openapi/v1/models?{(everything ? "" : filter + "&")}sort={order}&page_number=1&page_size={Math.Clamp(limit, 1, ModelScopePage)}"
            + (text.Length == 0 ? "" : "&search=" + Uri.EscapeDataString(text));
        using var json = await ReadJsonAsync(ModelSite.ModelScope, url, cancellation).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("models", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("ModelScope returned an unexpected answer.");
        var found = list.EnumerateArray().Select(ReadModelScope).OfType<HubModel>().ToList();
        // The collection that Studio's own list uses carries no voice tag.
        if (text.Length == 0 && order == "downloads" && filter == Categories[0].ModelScope && found.All(item => item.Id != AudioModelCatalog.Conversions))
        {
            try
            {
                using var known = await ReadJsonAsync(ModelSite.ModelScope, $"{ModelScopeRoot}openapi/v1/models/{AudioModelCatalog.Conversions}", cancellation).ConfigureAwait(false);
                if (known.RootElement.TryGetProperty("data", out var item) && ReadModelScope(item) is { } model) found.Insert(0, model);
            }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException) { }
        }

        // Search results don't include file names, so list the files of each upload.
        return await CheckAllAsync(found.Select(model => (Func<CancellationToken, Task<HubModel>>)(token => CheckModelScopeAsync(model, token, llm))), cancellation).ConfigureAwait(false);
    }

    private async Task<HubModel> CheckModelScopeAsync(HubModel model, CancellationToken cancellation, bool llm = false)
    {
        if (model.Gated) return await CheckSupportAsync(ModelSite.ModelScope, model, [], [], true, cancellation, llm).ConfigureAwait(false);
        try
        {
            await _listSlots.WaitAsync(cancellation).ConfigureAwait(false);
            ModelScopeList listing;
            try { listing = await ModelScopeListAsync(model.Id, cancellation).ConfigureAwait(false); }
            finally { _listSlots.Release(); }
            return await CheckSupportAsync(ModelSite.ModelScope, model, listing.Names, listing.Files.Select(ModelScopeProbe), !listing.Truncated, cancellation, llm).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or IOException or OperationCanceledException) { return model with { Support = ModelSupport.Unknown }; }
    }

    // Long lists leave out commits. The SHA-256 still says which contents were read.
    private static Probe ModelScopeProbe(AudioModelFile file) =>
        new(file.Path, file.Sha256, () => ModelScopeFileUrl(file.Revision.Length > 0 ? file : file with { Revision = "master" }));

    private async Task<HubFiles> ModelScopeFilesAsync(string repository, CancellationToken cancellation, bool llm = false)
    {
        using var info = await ReadJsonAsync(ModelSite.ModelScope, $"{ModelScopeRoot}openapi/v1/models/{repository}", cancellation).ConfigureAwait(false);
        var model = info.RootElement.TryGetProperty("data", out var data) ? ReadModelScope(data) : null;
        if (model is null) throw new InvalidDataException("ModelScope returned an unexpected answer.");
        if (model.Gated) return new(model, [], false);
        var (_, files, incomplete) = await ModelScopeListAsync(repository, cancellation).ConfigureAwait(false);
        var (paths, truncated) = await RunnableAsync(ModelSite.ModelScope, [.. files.Select(ModelScopeProbe)], cancellation, llm).ConfigureAwait(false);
        truncated |= incomplete;
        paths.UnionWith(files.Where(file => AudioModelCatalog.Listings.Any(listing => listing.File.Sha256 == file.Sha256 && AudioModelCatalog.IsLanguageModel(listing.Family) == llm)).Select(file => file.Path));
        var candidates = new List<AudioModelFile>();
        foreach (var folder in files.Where(file => paths.Contains(file.Path)).OrderByDescending(file => Listed(file.Path)).GroupBy(file => Folder(file.Path)))
        {
            if (candidates.Count >= MaxChecked) { truncated = true; break; }
            // A long file list leaves out commits. Listing one folder gives them.
            var pinned = folder.All(file => file.Revision.Length > 0) ? files : (await ModelScopeListAsync(repository, cancellation, folder.Key).ConfigureAwait(false)).Files;
            candidates.AddRange(folder.Select(file => pinned.FirstOrDefault(entry => entry.Path == file.Path && entry.Revision.Length > 0)).OfType<AudioModelFile>());
        }
        return await CheckAsync(ModelSite.ModelScope, model, candidates, truncated, cancellation, llm).ConfigureAwait(false);
    }

    /// <summary>The files in an upload.</summary>
    /// <param name="folder">Null for the whole upload, or one folder without those inside it.</param>
    private async Task<ModelScopeList> ModelScopeListAsync(string repository, CancellationToken cancellation, string? folder = null)
    {
        using var json = await ReadJsonAsync(ModelSite.ModelScope, $"{ModelScopeRoot}api/v1/models/{repository}/repo/files?Revision=master"
            + (folder is null ? "&Recursive=true" : "&Recursive=false" + (folder.Length == 0 ? "" : "&Root=" + Uri.EscapeDataString(folder))), cancellation).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("Data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("Files", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("ModelScope returned an unexpected answer.");
        var files = new List<AudioModelFile>();
        var names = new List<string>();
        foreach (var item in list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object))
        {
            string path = Text(item, "Path"), revision = Text(item, "Revision"), digest = Text(item, "Sha256");
            long bytes = Number(item, "Size");
            names.Add(path);
            if (ModelSupport.IsGguf(path) && bytes > 0 && (revision.Length == 0 || Commit().IsMatch(revision)) && Digest().IsMatch(digest))
                files.Add(new(repository, revision, path, bytes, digest, AudioModelFile.ModelScope));
        }
        return new([.. names], files, list.GetArrayLength() >= ModelScopeListing);
    }

    private static string ModelScopeFileUrl(AudioModelFile file) =>
        $"{ModelScopeRoot}api/v1/models/{file.Repository}/repo?Revision={file.Revision}&FilePath={Uri.EscapeDataString(file.Path)}";

    private static HubModel? ReadModelScope(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || Text(item, "id") is not { } id || !ValidRepository(id)) return null;
        bool Flag(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        string license = Text(item, "license");
        string? task = item.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array
            ? tasks.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.String).Select(entry => entry.GetString()).FirstOrDefault() : null;
        return new(id, "", Number(item, "downloads"), Number(item, "likes"), license.Length > 60 ? license[..60] : license,
            task is { Length: > 0 and <= 60 } ? task : null, Flag("gated") || Flag("private"), ModelSupport.Unknown, Day(item, "created_at"), Day(item, "last_modified"));
    }
}
