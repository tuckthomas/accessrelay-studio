using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Core;

/// <param name="Clip">The voice clip that a community upload asked for when it was installed. Studio's own list keeps this with the model family.</param>
internal sealed record InstalledAudioModel(int Format, string Id, string Name, string Family, string License, AudioModelFile File, AudioModelFile[]? Extras = null, ClipLength? Clip = null)
{
    internal long TotalBytes => File.Bytes + (Extras?.Sum(extra => extra.Bytes) ?? 0);
}

/// <summary>Voice models and their shared engine, kept in Studio's NeuralVoice folder. App updates leave this folder alone.</summary>
internal sealed partial class InstalledAudioModels(string root)
{
    private const string Metadata = "model.json", Weights = "model.gguf";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private string Models => Path.Combine(root, "Models");
    private string Downloads => Path.Combine(root, ".downloads");
    internal string EngineDirectory => Path.Combine(root, "Engine", AudioEnginePackage.Version);
    internal bool HasEngine => File.Exists(Path.Combine(EngineDirectory, AudioEnginePackage.Library));
    internal string LlmEngineDirectory => Path.Combine(root, "LlmEngine", LlmEnginePackage.Version);
    internal string LlmServerPath => Path.Combine(LlmEngineDirectory, LlmEnginePackage.Executable);
    internal bool HasLlmEngine => File.Exists(LlmServerPath);

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,79}\z")] private static partial Regex Identifier();
    internal static bool IsValidId(string id) => Identifier().IsMatch(id);

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,79}\z")] private static partial Regex ExtraName();

    internal string WeightsPath(InstalledAudioModel model) => Path.Combine(Models, model.Id,
        model.Family == AudioModelCatalog.SpeakerFamilyId ? "embedding.onnx" : Weights);

    private string ExtraPath(InstalledAudioModel model, AudioModelFile extra) => Path.Combine(Models, model.Id, extra.Name);
    private static bool ValidExtra(AudioModelFile extra) => extra is { Path.Length: > 0, Bytes: > 0 } && extra.Name is not (Weights or Metadata or "embedding.onnx") && ExtraName().IsMatch(extra.Name);

    internal string PartialPath(string sha256)
    {
        Directory.CreateDirectory(Downloads);
        return Path.Combine(Downloads, sha256 + ".partial");
    }

    internal InstalledAudioModel[] Read()
    {
        if (!Directory.Exists(Models)) return [];
        var found = new List<InstalledAudioModel>();
        foreach (string directory in Directory.EnumerateDirectories(Models).Order(StringComparer.Ordinal).Take(200))
        {
            try
            {
                var file = new FileInfo(Path.Combine(directory, Metadata));
                if (!file.Exists || file.Length > 16 * 1024) continue;
                var model = JsonSerializer.Deserialize<InstalledAudioModel>(File.ReadAllBytes(file.FullName), Json);
                if (model is { Format: 1, File: not null, Name.Length: > 0 and <= 120 } && model.Id == Path.GetFileName(directory)
                    && Identifier().IsMatch(model.Id) && AudioModelCatalog.Family(model.Family) is not null
                    && new FileInfo(WeightsPath(model)) is { Exists: true } weights && weights.Length == model.File.Bytes
                    && (model.Extras ?? []).All(extra => ValidExtra(extra) && new FileInfo(ExtraPath(model, extra)) is { Exists: true } beside && beside.Length == extra.Bytes))
                    found.Add(model);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return [.. found];
    }

    /// <summary>A stable folder name. The hash keeps two uploads with the same file name apart.</summary>
    internal static string IdFor(AudioModelFile file)
    {
        string name = Regex.Replace(Path.GetFileNameWithoutExtension(file.Name).ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (name.Length > 60) name = name[..60].Trim('-');
        return (name.Length == 0 ? "model" : name) + "-" + file.Sha256[..12];
    }

    /// <param name="verifiedExtras">The downloads of the model's extra files, in their order.</param>
    internal void Add(InstalledAudioModel model, string verifiedDownload, params string[] verifiedExtras)
    {
        if (!Identifier().IsMatch(model.Id)) throw new InvalidDataException("The model has an invalid name.");
        var extras = model.Extras ?? [];
        if (extras.Length != verifiedExtras.Length || !extras.All(ValidExtra)) throw new InvalidDataException("The model has invalid extra files.");
        string directory = Path.Combine(Models, model.Id);
        Directory.CreateDirectory(directory);
        File.Move(verifiedDownload, WeightsPath(model), overwrite: true);
        foreach (var (extra, download) in extras.Zip(verifiedExtras)) File.Move(download, ExtraPath(model, extra), overwrite: true);
        // The listing is written last, so an interrupted install never looks complete.
        string temporary = Path.Combine(directory, Metadata + ".new");
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(model, Json));
        File.Move(temporary, Path.Combine(directory, Metadata), overwrite: true);
    }

    internal void Remove(string id)
    {
        var model = Read().FirstOrDefault(item => item.Id == id) ?? throw new InvalidDataException("That model is no longer installed.");
        string directory = Path.Combine(Models, model.Id);
        // The large file goes first. If Windows still has it open, the model stays listed and can be removed later.
        File.Delete(WeightsPath(model));
        foreach (var extra in model.Extras ?? []) File.Delete(ExtraPath(model, extra));
        File.Delete(Path.Combine(directory, Metadata));
        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }

    /// <summary>Downloads the shared engine when it is missing, then the model. Cancelling keeps the partial file for next time.</summary>
    internal async Task InstallAsync(ModelHubClient client, InstalledAudioModel model, Action<string, long, long> progress, CancellationToken cancellation)
    {
        if (model.Family == AudioModelCatalog.SpeakerFamilyId)
        {
            if (!AudioModelCatalog.SpeakerDownloads.Contains(model)) throw new InvalidDataException("Choose a listed speaker model.");
            string partial = PartialPath(model.File.Sha256);
            await client.DownloadAsync($"https://github.com/{model.File.Repository}/releases/download/{model.File.Revision}/{model.File.Path}",
                model.File.Bytes, model.File.Sha256, partial, bytes => progress("model", bytes, model.File.Bytes), cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            Add(model, partial);
            return;
        }
        if (AudioModelCatalog.IsLanguageModel(model.Family))
        {
            await EnsureLlmEngineAsync(client, (bytes, total) => progress("llmEngine", bytes, total), cancellation).ConfigureAwait(false);
        }
        else if (!HasEngine)
        {
            string archive = PartialPath(AudioEnginePackage.Sha256);
            await client.DownloadEngineAsync(archive, bytes => progress("engine", bytes, AudioEnginePackage.Bytes), cancellation).ConfigureAwait(false);
            AddEngine(archive);
        }
        long done = 0;
        var extras = new List<string>();
        foreach (var extra in model.Extras ?? [])
        {
            string partial = PartialPath(extra.Sha256);
            await client.DownloadAsync(extra, partial, bytes => progress("model", done + bytes, model.TotalBytes), cancellation).ConfigureAwait(false);
            done += extra.Bytes;
            extras.Add(partial);
        }
        string weights = PartialPath(model.File.Sha256);
        await client.DownloadAsync(model.File, weights, bytes => progress("model", done + bytes, model.TotalBytes), cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        Add(model, weights, [.. extras]);
    }

    internal async Task EnsureLlmEngineAsync(ModelHubClient client, Action<long, long>? progress, CancellationToken cancellation)
    {
        if (HasLlmEngine) return;
        string archive = PartialPath(LlmEnginePackage.Sha256);
        await client.DownloadLlmEngineAsync(archive, bytes => progress?.Invoke(bytes, LlmEnginePackage.Bytes), cancellation).ConfigureAwait(false);
        AddLlmEngine(archive);
    }

    /// <summary>Removes downloads that were left unfinished for a week.</summary>
    internal void RemoveOldDownloads(DateTime now)
    {
        if (!Directory.Exists(Downloads)) return;
        foreach (var item in new DirectoryInfo(Downloads).EnumerateFileSystemInfos())
        {
            if (now - item.LastWriteTimeUtc < TimeSpan.FromDays(7)) continue;
            try { if (item is DirectoryInfo folder) folder.Delete(recursive: true); else item.Delete(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal void AddEngine(string verifiedArchive)
    {
        string staging = Path.Combine(Downloads, "engine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using (var archive = ZipFile.OpenRead(verifiedArchive))
                foreach (var entry in archive.Entries)
                {
                    // Take only the flat list of libraries and the license. Never use a path from the archive.
                    bool library = Path.GetDirectoryName(entry.FullName)?.Replace('\\', '/') == "libs" && entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                    if (library || entry.FullName == "LICENSE")
                        entry.ExtractToFile(Path.Combine(staging, library ? entry.Name : "audio.cpp.LICENSE.txt"));
                }
            using (var library = File.OpenRead(Path.Combine(staging, AudioEnginePackage.Library)))
                if (Convert.ToHexStringLower(SHA256.HashData(library)) != AudioEnginePackage.LibrarySha256)
                    throw new InvalidDataException("The voice engine doesn't match its listing.");
            Directory.CreateDirectory(Path.GetDirectoryName(EngineDirectory)!);
            if (Directory.Exists(EngineDirectory)) Directory.Delete(EngineDirectory, recursive: true);
            Directory.Move(staging, EngineDirectory);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        File.Delete(verifiedArchive);
    }

    internal void AddLlmEngine(string verifiedArchive)
    {
        string staging = Path.Combine(Downloads, "llm-engine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using (var archive = ZipFile.OpenRead(verifiedArchive))
                foreach (var entry in archive.Entries)
                {
                    if (entry.Name.Length == 0) continue;
                    bool binary = entry.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        || entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                    bool license = entry.Name.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase);
                    if (binary || license)
                        entry.ExtractToFile(Path.Combine(staging, entry.Name), overwrite: true);
                }
            if (!File.Exists(Path.Combine(staging, LlmEnginePackage.Executable)))
                throw new InvalidDataException("The language model engine archive is missing " + LlmEnginePackage.Executable + ".");
            Directory.CreateDirectory(Path.GetDirectoryName(LlmEngineDirectory)!);
            if (Directory.Exists(LlmEngineDirectory)) Directory.Delete(LlmEngineDirectory, recursive: true);
            Directory.Move(staging, LlmEngineDirectory);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        File.Delete(verifiedArchive);
    }
}
