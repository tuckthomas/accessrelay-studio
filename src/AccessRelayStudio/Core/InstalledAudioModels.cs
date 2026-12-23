using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Core;

internal sealed record InstalledAudioModel(int Format, string Id, string Name, string Family, string License, AudioModelFile File);

/// <summary>Voice models and their shared engine, kept in Studio's NeuralVoice folder. App updates leave this folder alone.</summary>
internal sealed partial class InstalledAudioModels(string root)
{
    private const string Metadata = "model.json", Weights = "model.gguf";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private string Models => Path.Combine(root, "Models");
    private string Downloads => Path.Combine(root, ".downloads");
    internal string EngineDirectory => Path.Combine(root, "Engine", AudioEnginePackage.Version);
    internal bool HasEngine => File.Exists(Path.Combine(EngineDirectory, AudioEnginePackage.Library));

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,79}\z")] private static partial Regex Identifier();

    internal string WeightsPath(InstalledAudioModel model) => Path.Combine(Models, model.Id, Weights);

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
                    && new FileInfo(WeightsPath(model)) is { Exists: true } weights && weights.Length == model.File.Bytes)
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

    internal void Add(InstalledAudioModel model, string verifiedDownload)
    {
        if (!Identifier().IsMatch(model.Id)) throw new InvalidDataException("The model has an invalid name.");
        string directory = Path.Combine(Models, model.Id);
        Directory.CreateDirectory(directory);
        File.Move(verifiedDownload, WeightsPath(model), overwrite: true);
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
        File.Delete(Path.Combine(directory, Metadata));
        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }

    /// <summary>Downloads the shared engine when it is missing, then the model. Cancelling keeps the partial file for next time.</summary>
    internal async Task InstallAsync(HuggingFaceClient client, InstalledAudioModel model, Action<string, long, long> progress, CancellationToken cancellation)
    {
        if (!HasEngine)
        {
            string archive = PartialPath(AudioEnginePackage.Sha256);
            await client.DownloadEngineAsync(archive, bytes => progress("engine", bytes, AudioEnginePackage.Bytes), cancellation).ConfigureAwait(false);
            AddEngine(archive);
        }
        await DownloadAsync(client, model.File, partial => Add(model, partial), progress, cancellation).ConfigureAwait(false);
    }

    /// <summary>Installs a model that is one plain file outside this folder and needs no voice engine.</summary>
    internal Task InstallFileAsync(HuggingFaceClient client, AudioModelFile file, string destination, Action<string, long, long> progress, CancellationToken cancellation) =>
        DownloadAsync(client, file, partial =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(partial, destination, overwrite: true);
        }, progress, cancellation);

    private async Task DownloadAsync(HuggingFaceClient client, AudioModelFile file, Action<string> finish, Action<string, long, long> progress, CancellationToken cancellation)
    {
        string partial = PartialPath(file.Sha256);
        await client.DownloadAsync(file, partial, bytes => progress("model", bytes, file.Bytes), cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        finish(partial);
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
}
