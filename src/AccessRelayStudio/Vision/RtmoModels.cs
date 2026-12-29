using System.IO.Compression;
using System.Text.Json;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

// Packages declare the common body7 contract via the tiny model. Alternative
// weights are owned by Studio and never alter a package's resource manifest.
internal sealed record RtmoModel(string Id, int Size, long Bytes, string Hash, string Archive)
{
    internal GamePackAsset Asset => new(SharedPoseStore.AssetPath, GamePackAssetKind.CaptureModel, Bytes, Hash) { Shared = true };
    internal static readonly RtmoModel Tiny = new("rtmo-t", VisionSharedModels.BodyPoseInputSize,
        VisionSharedModels.BodyPoseBytes, VisionSharedModels.BodyPoseSha256,
        "rtmo-t_8xb32-600e_body7-416x416-f48f75cb_20231219.zip");

    // Ordered by increasing model accuracy. Hashes cover the extracted ONNX file.
    internal static readonly RtmoModel[] All = [
        Tiny,
        new("rtmo-s", 640, 39617685, "d0703d40d19f3921da51ae725402d5fdae4d2478c7442072d3101bd396f370d8",
            "rtmo-s_8xb32-600e_body7-640x640-dac2bf74_20231211.zip"),
        new("rtmo-m", 640, 89269977, "750d872151ff4652f02c738efc3a547e112ce9b688fe920bc17f948e8c3afdac",
            "rtmo-m_16xb16-600e_body7-640x640-39e78cc4_20231211.zip"),
        new("rtmo-l", 640, 175901910, "090096ca90f29163cc4f67137dcc0cd4b2ee95ea0af11764fbfda88dd2ae1140",
            "rtmo-l_16xb16-600e_body7-640x640-b37118ce_20231211.zip")
    ];

    internal static RtmoModel Require(string id) => All.FirstOrDefault(m => m.Id == id)
        ?? throw new InvalidDataException("Unknown RTMO model.");
}

internal sealed record RtmoPreferences(string Default, Dictionary<string, string> Overrides)
{
    internal static RtmoPreferences Initial => new("auto", new());
    internal string Choice(string game) => Overrides.GetValueOrDefault(game, Default);
    internal string Choice(PoseGame addon) => Overrides.GetValueOrDefault(addon.PluginKey, Choice(addon.Key));
    internal RtmoPreferences With(string game, string value)
    {
        if (value != "auto" && !(game.Length > 0 && value == "inherit")) RtmoModel.Require(value);
        if (game.Length == 0) return this with { Default = value };
        var overrides = new Dictionary<string, string>(Overrides);
        if (value == "inherit") overrides.Remove(game);
        else overrides[game] = value;
        return new(Default, overrides);
    }
}

internal sealed class RtmoLibrary(string directory)
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(5) };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal string Root { get; } = Path.GetFullPath(directory);
    internal string PathFor(RtmoModel model) => SharedPoseStore.FilePath(Root, model.Asset);
    internal bool Present(RtmoModel model)
    {
        try
        {
            var file = new FileInfo(PathFor(model));
            return file.Exists && file.Length == model.Bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal void Import(RtmoModel model, Stream archive, CancellationToken token)
    {
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        var entry = zip.Entries.SingleOrDefault(e => e.FullName == "end2end.onnx");
        if (entry?.Length != model.Bytes) throw new InvalidDataException($"Unexpected {model.Id} archive contents.");
        using var source = entry.Open();
        SharedPoseStore.Install(Root, model.Asset, source, token);
    }

    internal async Task EnsureAsync(RtmoModel model, CancellationToken stop)
    {
        if (SharedPoseStore.Verified(Root, model.Asset)) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        using var response = await Client.GetAsync("https://download.openmmlab.com/mmpose/v1/projects/rtmo/onnx_sdk/" + model.Archive,
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var archive = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        var buffer = new byte[65536];
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) > 0)
        {
            if (archive.Position + count > model.Bytes + 1024 * 1024)
                throw new InvalidDataException("The RTMO download exceeds its expected size.");
            await archive.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        archive.Position = 0;
        Import(model, archive, ct);
    }

    private string Folder => Path.Combine(Root, ".shared", "vision");
    private T? Load<T>(string name) where T : class
    {
        string path = Path.Combine(Folder, name);
        try
        {
            if (!File.Exists(path)) return null;
            GamePackDefinition.RejectLinks(Root, path);
            using var file = File.OpenRead(path);
            return file.Length <= 65536 ? JsonSerializer.Deserialize<T>(file, Json) : null;
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        { return null; }
    }

    private void Save<T>(string name, T value)
    {
        Directory.CreateDirectory(Root);
        GamePackDefinition.RejectLinks(Root, Root);
        foreach (string folder in new[] { Path.Combine(Root, ".shared"), Folder })
            GamePackDefinition.RejectLinks(Root, Directory.CreateDirectory(folder).FullName);
        string path = Path.Combine(Folder, name), temp = Path.Combine(Folder, Path.GetRandomFileName());
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, value, Json);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal RtmoPreferences Preferences()
    {
        static bool Valid(string? id) => id == "auto" || RtmoModel.All.Any(m => m.Id == id);
        var value = Load<RtmoPreferences>("selection.json");
        return value is { Overrides: not null } && Valid(value.Default) && value.Overrides.Values.All(Valid)
            ? value : RtmoPreferences.Initial;
    }

    internal void SavePreferences(RtmoPreferences prefs) => Save("selection.json", prefs);
    private static string ResultsPath(VisionExecutionProvider provider) => $"benchmark-{provider}.json";
    internal void SaveResults(RtmoReport report) => Save(ResultsPath(report.Provider), report);
    internal RtmoReport? Results(VisionExecutionProvider provider)
    {
        var report = Load<RtmoReport>(ResultsPath(provider));
        return report is { Samples: not null } && report.Provider == provider && report.Device == RtmoReport.DeviceKey(provider)
            && report.Samples.All(s => s is not null && RtmoModel.All.Any(m => m.Id == s.Id && m.Hash == s.Hash)
                && s.Count >= 20 && s.MedianMs > 0 && s.P95Ms >= s.MedianMs && double.IsFinite(s.P95Ms))
            ? report : null;
    }
}
