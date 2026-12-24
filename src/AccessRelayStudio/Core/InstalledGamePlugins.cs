using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace AccessRelayStudio.Core;

/// <summary>Loads checked, installed extensions. Native/.NET plugins are trusted code, not a sandbox.</summary>
internal sealed class InstalledGamePlugins(string directory, Func<string, string?> dataDirectory, StudioNotifications? notifications = null)
{
    private sealed record Loaded(GamePackDefinition Pack, IVisionGamePlugin Vision);
    private readonly Dictionary<string, Loaded> _loaded = new(StringComparer.Ordinal);
    // Entry points that already passed Verify. Loading the same assembly again would keep a second copy.
    private readonly Dictionary<string, object> _factories = new(StringComparer.Ordinal);
    private sealed record LoadedSource(GamePackDefinition Pack, IAudioSourcePlugin Source);
    private readonly Dictionary<string, LoadedSource> _loadedSources = new(StringComparer.Ordinal);
    private LoadedSource[] _activeSources = [];
    /// <summary>Installed add-ons that supply audio. They belong to no game.</summary>
    internal IReadOnlyList<IAudioSourcePlugin> AudioSources => _activeSources.Select(item => item.Source).ToArray();
    private Loaded[] _active = [];
    internal IReadOnlyList<IVisionGamePlugin> Plugins => _active.Select(item => item.Vision).ToArray();
    internal IReadOnlyList<IGameControllerPlugin> ControllerAdapters => _active.Select(item => item.Vision).OfType<IGameControllerPlugin>().ToArray();
    internal string[] Errors { get; private set; } = [];
    internal IVisionGamePlugin? MatchXboxTitle(uint id)
    {
        IVisionGamePlugin? match = null;
        foreach (var item in _active)
        {
            if (!TitleIds(item.Pack).Contains(id)) continue;
            if (match is not null) return null;
            match = item.Vision;
        }
        return match;
    }

    private uint[] TitleIds(GamePackDefinition pack)
    {
        try
        {
            var asset = pack.Manifest.Assets.FirstOrDefault(a =>
                a.Kind == GamePackAssetKind.Data && a.Path == "data/xbox-title-ids.json");
            if (asset is not null)
                return asset.Bytes <= 4096 ? System.Text.Json.JsonSerializer.Deserialize<uint[]>(ReadChecked(pack, asset)) ?? [] : [];
            // Local compatibility metadata for existing installations. Never edit a signed package.
            var path = Path.Combine(directory, pack.Manifest.Id + ".xbox-title-ids.json");
            if (new FileInfo(path) is { Exists: true, Length: <= 4096 })
                return System.Text.Json.JsonSerializer.Deserialize<uint[]>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return [];
    }

    internal object Presentations => _active.Select(item => new {
        id = item.Vision.Id, packageId = item.Pack.Manifest.Id, version = item.Pack.Manifest.Version,
        uiModule = BaseUrl(item.Pack) + item.Pack.Manifest.Runtime!.UiEntry,
        replayPracticeAvailable = item.Pack.Manifest.ControllerTrainer is null ? (bool?)null : item.Vision.ReplayPractice is not null,
        coverUrl = FindCover(item.Pack) is { } cover ? BaseUrl(item.Pack) + cover.Path : null
    }).ToArray();
    internal static bool Supports(GamePackManifest manifest) => manifest is
        { SchemaVersion: 2, ApiVersion: 2, Runtime.ContractVersion: >= 1 and <= GamePackManifest.MaximumRuntimeContract };
    private static string BaseUrl(GamePackDefinition pack) => "https://plugins.accessrelay.test/plugins/" + pack.Manifest.Id + "/" + pack.ManifestSha256 + "/";
    private static GamePackAsset? FindCover(GamePackDefinition pack) => pack.Manifest.Assets.FirstOrDefault(a =>
        a.Kind == GamePackAssetKind.Data && a.Path is "data/cover.jpg" or "data/cover.jpeg" or "data/cover.png" or "data/cover.webp");
    internal (byte[] Bytes, string ContentType)? ReadCover(Uri uri)
    {
        if (uri.Scheme != "https" || uri.Host != "plugins.accessrelay.test" || !uri.IsDefaultPort || uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        var item = _active.FirstOrDefault(entry => uri.AbsoluteUri.StartsWith(BaseUrl(entry.Pack), StringComparison.Ordinal));
        if (item is null) return null;
        string path = uri.AbsoluteUri[BaseUrl(item.Pack).Length..];
        var asset = FindCover(item.Pack);
        if (asset is null || !string.Equals(asset.Path, path, StringComparison.Ordinal)) return null;
        return (ReadChecked(item.Pack, asset), ContentTypeForImage(asset.Path));
    }
    internal (byte[] Bytes, string ContentType)? ReadCoverByPackage(string id, string version)
    {
        var item = _active.FirstOrDefault(entry => entry.Pack.Manifest.Id == id && entry.Pack.Manifest.Version == version);
        if (item is null) return null;
        var asset = FindCover(item.Pack);
        return asset is null ? null : (ReadChecked(item.Pack, asset), ContentTypeForImage(asset.Path));
    }
    internal bool HasCover(string id, string version) =>
        _active.Any(entry => entry.Pack.Manifest.Id == id && entry.Pack.Manifest.Version == version && FindCover(entry.Pack) is not null);
    internal static string ContentTypeForImage(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };

    internal GamePackInventory Reload() => Activate(new GamePackLibrary(directory).Scan());

    internal bool HasInventory { get; private set; }
    internal GamePackInventory Activate(GamePackInventory inventory)
    {
        HasInventory = true;
        using var timing = BenchmarkTrace.Measure("plugins.activate");
        var errors = inventory.Errors.ToList(); var active = new List<Loaded>(); var sources = new List<LoadedSource>();
        foreach (var group in inventory.Packs.Where(pack => Supports(pack.Manifest)).GroupBy(pack => (pack.Manifest.GameId, pack.Manifest.GameId.Length == 0 ? pack.Manifest.Id : "")))
        {
            // New implementations supersede older enabling manifests without deleting user data.
            var pack = group.OrderByDescending(p => p.Manifest.Version, GamePackVersions.Order).First();
            try
            {
                if (pack.Manifest.GameId.Length == 0)
                {
                    if (!_loadedSources.TryGetValue(pack.ManifestSha256, out var source))
                    {
                        source = new(pack, CreateSource(pack)); _loadedSources.Add(pack.ManifestSha256, source);
                    }
                    sources.Add(source);
                    continue;
                }
                if (!_loaded.TryGetValue(pack.ManifestSha256, out var loaded))
                {
                    loaded = new(pack, Create(pack)); _loaded.Add(pack.ManifestSha256, loaded);
                }
                active.Add(loaded);
            }
            catch (Exception error) { errors.Add(pack.Manifest.Name + ": " + error.GetBaseException().Message); }
        }
        _active = active.ToArray(); _activeSources = sources.ToArray(); Errors = errors.ToArray();
        return inventory;
    }

    private IVisionGamePlugin Create(GamePackDefinition pack)
    {
        var runtime = pack.Manifest.Runtime!;
        var factory = Factory<IGamePluginFactory>(pack);
        var plugin = factory.Create(new(pack.DirectoryPath, dataDirectory(Path.Combine("Plugins", pack.Manifest.GameId, "Profiles")))
            { Notifications = Channel(pack.Manifest.GameId, pack, hasPage: true) });
        if (plugin.Id != pack.Manifest.GameId || plugin.OutputContract != pack.Manifest.VisionAdapter
            || plugin.TrainingWorkflowFile != Path.GetFileName(runtime.TrainingEntry))
            throw new InvalidDataException("The loaded implementation does not match its package declaration.");
        _factories[pack.ManifestSha256] = factory;
        return plugin;
    }

    private IAudioSourcePlugin CreateSource(GamePackDefinition pack)
    {
        string id = pack.Manifest.Id;
        var factory = Factory<IAudioSourceFactory>(pack);
        string data = dataDirectory(Path.Combine("Plugins", id)) ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Plugins", id);
        var source = factory.Create(new(pack.DirectoryPath, data) { Notifications = Channel(id, pack, hasPage: false) });
        if (source.Id != id) throw new InvalidDataException("The loaded implementation does not match its package declaration.");
        _factories[pack.ManifestSha256] = factory;
        return source;
    }

    private IPluginNotifications Channel(string id, GamePackDefinition pack, bool hasPage) =>
        notifications?.For(id, pack.Manifest.Name, hasPage) ?? NoPluginNotifications.Instance;

    private T Factory<T>(GamePackDefinition pack) where T : class
    {
        if (_factories.TryGetValue(pack.ManifestSha256, out var known)) return (T)known;
        var assembly = new PluginLoadContext(pack).LoadImplementation(pack.Manifest.Runtime!.Assembly);
        return Activator.CreateInstance(assembly.GetType(FactoryName(pack.Manifest), throwOnError: true)!) as T
            ?? throw new InvalidDataException("The entry point does not implement the shared plugin contract.");
    }

    /// <summary>Proves that a package loads, without replacing the implementation in use. Activation later
    /// creates a fresh instance, so it reads the profiles as they are at that moment.</summary>
    internal void Verify(GamePackDefinition pack)
    {
        if (!Supports(pack.Manifest)) throw new InvalidDataException("This package has no compatible implementation.");
        if (_loaded.ContainsKey(pack.ManifestSha256) || _loadedSources.ContainsKey(pack.ManifestSha256)) return;
        if (pack.Manifest.GameId.Length == 0) _ = CreateSource(pack); else _ = Create(pack);
    }
    internal bool IsActive(string manifestSha256) =>
        _active.Select(item => item.Pack).Concat(_activeSources.Select(item => item.Pack))
            .Any(pack => pack.ManifestSha256.Equals(manifestSha256, StringComparison.OrdinalIgnoreCase));

    internal string WorkflowPath(string gameId, string role = "train")
    {
        var item = Require(gameId); var runtime = item.Pack.Manifest.Runtime!;
        string path = role switch { "train" => runtime.TrainingEntry, "audit" => runtime.AuditEntry, "experiments" => runtime.ExperimentsEntry,
            _ => throw new InvalidOperationException("Unsupported plugin workflow role.") };
        if (path.Length == 0) throw new InvalidOperationException("The selected plugin does not provide this workflow.");
        // Revalidate the Python files before each explicit job, not on the frame-processing path.
        foreach (var asset in item.Pack.Manifest.Assets.Where(a => a.Kind == GamePackAssetKind.Workflow)) _ = ReadChecked(item.Pack, asset);
        return item.Pack.ResourcePath(item.Pack.Manifest.Assets.Single(a => a.Path == path));
    }
    internal VisionCaptureModelSet? FeedbackModels(string gameId)
    {
        var pack = Require(gameId).Pack;
        string? Hash(string name) => pack.Manifest.Assets.FirstOrDefault(a =>
            a.Kind == GamePackAssetKind.CaptureModel && a.Path == "capture-models/" + name)?.Sha256;
        return Hash("pose.onnx") is { } pose && Hash("text-det.onnx") is { } detector && Hash("text-rec.onnx") is { } recognizer
            ? new("feedback-" + pack.ManifestSha256, pose, detector, recognizer, Hash("hand.onnx")) : null;
    }
    internal string ModelDirectory(string gameId) => Path.Combine(Require(gameId).Pack.DirectoryPath, "capture-models");
    private Loaded Require(string gameId) => _active.FirstOrDefault(item => item.Vision.Id == gameId)
        ?? throw new InvalidOperationException("The game implementation is not installed.");

    internal byte[]? ReadUi(Uri uri)
    {
        if (uri.Scheme != "https" || uri.Host != "plugins.accessrelay.test" || !uri.IsDefaultPort || uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        var item = _active.FirstOrDefault(item => uri.AbsoluteUri.StartsWith(BaseUrl(item.Pack), StringComparison.Ordinal));
        if (item is null) return null;
        string path = uri.AbsoluteUri[BaseUrl(item.Pack).Length..];
        var asset = item.Pack.Manifest.Assets.FirstOrDefault(a => a.Kind == GamePackAssetKind.Ui && a.Path == path);
        return asset is null ? null : ReadChecked(item.Pack, asset);
    }
    private static byte[] ReadChecked(GamePackDefinition pack, GamePackAsset asset)
    {
        string path = pack.ResourcePath(asset); GamePackDefinition.RejectLinks(pack.DirectoryPath, path);
        using var file = File.OpenRead(path);
        if (file.Length != asset.Bytes) throw new InvalidDataException("Plugin resource length changed: " + asset.Path);
        byte[] data = new byte[file.Length]; file.ReadExactly(data);
        if (!Convert.ToHexStringLower(SHA256.HashData(data)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Plugin resource hash changed: " + asset.Path);
        return data;
    }
    // Published packages from before the rename refer to the shared contract by
    // Studio's earlier namespace. Translate the checked bytes in memory only.
    // Both names have the same length, so every metadata offset stays valid.
    private const string EarlierNamespace = "EliteScriptStudio.", CurrentNamespace = "AccessRelayStudio.";
    internal static bool UsesEarlierNamespace(GamePackManifest manifest) =>
        manifest.Runtime?.Factory.StartsWith(EarlierNamespace, StringComparison.Ordinal) == true;
    internal static string FactoryName(GamePackManifest manifest) => UsesEarlierNamespace(manifest)
        ? CurrentNamespace + manifest.Runtime!.Factory[EarlierNamespace.Length..] : manifest.Runtime!.Factory;
    private static byte[] TranslateNamespace(byte[] assembly)
    {
        ReadOnlySpan<byte> earlier = "EliteScriptStudio."u8, current = "AccessRelayStudio."u8;
        for (int at = 0, next; (next = assembly.AsSpan(at).IndexOf(earlier)) >= 0; at += next + earlier.Length)
            current.CopyTo(assembly.AsSpan(at + next));
        return assembly;
    }

    private sealed class PluginLoadContext(GamePackDefinition pack) : AssemblyLoadContext(isCollectible: false)
    {
        internal Assembly LoadImplementation(string path)
        {
            byte[] assembly = ReadChecked(pack, pack.Manifest.Assets.Single(a => a.Kind == GamePackAssetKind.Runtime && a.Path == path));
            return LoadFromStream(new MemoryStream(UsesEarlierNamespace(pack.Manifest) ? TranslateNamespace(assembly) : assembly));
        }
        protected override Assembly? Load(AssemblyName name)
        {
            var contract = typeof(IGamePluginFactory).Assembly;
            if (name.Name == contract.GetName().Name) return contract;
            var asset = pack.Manifest.Assets.FirstOrDefault(a => a.Kind == GamePackAssetKind.Runtime
                && Path.GetFileNameWithoutExtension(a.Path).Equals(name.Name, StringComparison.OrdinalIgnoreCase));
            return asset is null ? null : LoadImplementation(asset.Path);
        }
    }
}
