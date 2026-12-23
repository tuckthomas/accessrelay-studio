using System.Text.Json;

namespace AccessRelayStudio.Core;

/// <summary>Search and file lists from ModelScope, whose answers differ from Hugging Face's.</summary>
internal sealed partial class ModelHubClient
{
    private const string ModelScopeRoot = "https://modelscope.cn/";
    // A file list stops at 3,000 entries without saying that it left some out.
    private const int ModelScopePage = 50, ModelScopeListing = 3000;

    private async Task<HubModel[]> SearchModelScopeAsync(string filter, string text, int limit, CancellationToken cancellation)
    {
        // Few voice models there are tagged as such, so a typed voice search looks through every kind of model.
        bool everything = text.Length > 0 && filter.StartsWith("filter.custom_tag", StringComparison.Ordinal);
        string url = $"{ModelScopeRoot}openapi/v1/models?{(everything ? "" : filter + "&")}sort=downloads&page_number=1&page_size={Math.Clamp(limit, 1, ModelScopePage)}"
            + (text.Length == 0 ? "" : "&search=" + Uri.EscapeDataString(text));
        using var json = await ReadJsonAsync(ModelSite.ModelScope, url, cancellation).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("models", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("ModelScope returned an unexpected answer.");
        var found = list.EnumerateArray().Select(item => (Model: ReadModelScope(item), HasGguf: NamesGguf(item))).Where(item => item.Model is not null).ToList();
        // The collection that Studio's own list uses carries no voice tag.
        if (text.Length == 0 && filter == Categories[0].ModelScope && found.All(item => item.Model!.Id != AudioModelCatalog.Conversions))
        {
            try
            {
                using var known = await ReadJsonAsync(ModelSite.ModelScope, $"{ModelScopeRoot}openapi/v1/models/{AudioModelCatalog.Conversions}", cancellation).ConfigureAwait(false);
                if (known.RootElement.TryGetProperty("data", out var item) && ReadModelScope(item) is { } model) found.Insert(0, (model, true));
            }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException) { }
        }

        // Search results don't include file names, so look inside the uploads that hold GGUF files.
        using var slots = new SemaphoreSlim(6);
        return await Task.WhenAll(found.Select(async item =>
        {
            var model = item.Model!;
            if (model.Gated || !item.HasGguf) return model;
            await slots.WaitAsync(cancellation).ConfigureAwait(false);
            try { return model with { MayRun = AudioModelCatalog.MayRun((await ModelScopeListAsync(model.Id, cancellation).ConfigureAwait(false)).Files.Select(file => file.Path)) }; }
            // Checking its files later gives the real answer.
            catch (Exception error) when (error is HttpRequestException or InvalidDataException) { return model with { MayRun = AudioModelCatalog.NamesRunnableFamily(model.Id + ".gguf") }; }
            finally { slots.Release(); }
        })).ConfigureAwait(false);
    }

    private async Task<HubFiles> ModelScopeFilesAsync(string repository, CancellationToken cancellation)
    {
        using var info = await ReadJsonAsync(ModelSite.ModelScope, $"{ModelScopeRoot}openapi/v1/models/{repository}", cancellation).ConfigureAwait(false);
        var model = info.RootElement.TryGetProperty("data", out var data) ? ReadModelScope(data) : null;
        if (model is null) throw new InvalidDataException("ModelScope returned an unexpected answer.");
        if (model.Gated) return new(model, [], false);
        var (files, truncated) = await ModelScopeListAsync(repository, cancellation).ConfigureAwait(false);
        var likely = files.Where(file => AudioModelCatalog.NamesRunnableFamily(file.Path)).ToList();
        var candidates = new List<AudioModelFile>();
        foreach (var folder in (likely.Count > 0 ? likely : files).GroupBy(file => file.Path.Contains('/') ? file.Path[..file.Path.LastIndexOf('/')] : ""))
        {
            if (candidates.Count >= MaxChecked) { truncated = true; break; }
            // A long file list leaves out commits. Listing one folder gives them.
            var pinned = folder.All(file => file.Revision.Length > 0) ? files : (await ModelScopeListAsync(repository, cancellation, folder.Key).ConfigureAwait(false)).Files;
            candidates.AddRange(folder.Select(file => pinned.FirstOrDefault(entry => entry.Path == file.Path && entry.Revision.Length > 0)).OfType<AudioModelFile>());
        }
        return await CheckAsync(model with { MayRun = likely.Count > 0 }, candidates, truncated, cancellation).ConfigureAwait(false);
    }

    /// <summary>The GGUF files in an upload, with the commit that added each one when the site gives it.</summary>
    /// <param name="folder">Null for the whole upload, or one folder without those inside it.</param>
    private async Task<(List<AudioModelFile> Files, bool Truncated)> ModelScopeListAsync(string repository, CancellationToken cancellation, string? folder = null)
    {
        using var json = await ReadJsonAsync(ModelSite.ModelScope, $"{ModelScopeRoot}api/v1/models/{repository}/repo/files?Revision=master"
            + (folder is null ? "&Recursive=true" : "&Recursive=false" + (folder.Length == 0 ? "" : "&Root=" + Uri.EscapeDataString(folder))), cancellation).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("Data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("Files", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("ModelScope returned an unexpected answer.");
        var files = new List<AudioModelFile>();
        foreach (var item in list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object))
        {
            string path = Text(item, "Path"), revision = Text(item, "Revision"), digest = Text(item, "Sha256");
            long bytes = Number(item, "Size");
            if (path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && bytes > 0 && (revision.Length == 0 || Commit().IsMatch(revision)) && Digest().IsMatch(digest))
                files.Add(new(repository, revision, path, bytes, digest, AudioModelFile.ModelScope));
        }
        return (files, list.GetArrayLength() >= ModelScopeListing);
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
            task is { Length: > 0 and <= 60 } ? task : null, Flag("gated") || Flag("private"), MayRun: false);
    }

    private static bool NamesGguf(JsonElement item) => item.ValueKind == JsonValueKind.Object && (Text(item, "id").Contains("gguf", StringComparison.OrdinalIgnoreCase)
        || item.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
            && tags.EnumerateArray().Any(tag => tag.ValueKind == JsonValueKind.String && tag.GetString()!.EndsWith(":gguf", StringComparison.OrdinalIgnoreCase)));
}
