using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace AccessRelayStudio.Core;

/// <summary>Loads checked, installed extensions. Native/.NET plugins are trusted code, not a sandbox.</summary>
internal sealed class InstalledGamePlugins(
    string directory,
    Func<string, string?> dataDirectory,
    StudioNotifications? notifications = null,
    Func<IStudioLlmService>? llmService = null,
    Action<string, WorkspacePluginEvent>? onWorkspaceEvent = null,
    Func<string, PluginHistoryChannel>? history = null)
{
    private sealed record Loaded(GamePackDefinition Pack, IVisionGamePlugin Vision, PluginHistoryChannel? History);
    private sealed record LoadedWorkspace(GamePackDefinition Pack, IWorkspacePlugin Plugin);
    private readonly Dictionary<string, Loaded> _loaded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoadedWorkspace> _loadedWorkspaces = new(StringComparer.Ordinal);
    // Entry points that already passed Verify. Loading the same assembly again would keep a second copy.
    private readonly Dictionary<string, object> _factories = new(StringComparer.Ordinal);
    private sealed record LoadedSource(GamePackDefinition Pack, IAudioSourcePlugin Source);
    private sealed record LoadedAiProvider(GamePackDefinition Pack, IAiProviderPlugin Provider);
    private readonly Dictionary<string, LoadedSource> _loadedSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoadedAiProvider> _loadedAiProviders = new(StringComparer.Ordinal);
    private LoadedSource[] _activeSources = [];
    private LoadedWorkspace[] _activeWorkspaces = [];
    private LoadedAiProvider[] _activeAiProviders = [];
    /// <summary>Installed add-ons that supply audio. They belong to no game.</summary>
    internal IReadOnlyList<IAudioSourcePlugin> AudioSources => _activeSources.Select(item => item.Source).ToArray();
    /// <summary>Installed non-game add-ons that contribute a sidebar workspace page.</summary>
    internal IReadOnlyList<IWorkspacePlugin> WorkspacePlugins => _activeWorkspaces.Select(item => item.Plugin).ToArray();
    /// <summary>Installed non-game add-ons that register an AI provider.</summary>
    internal IReadOnlyList<IAiProviderPlugin> AiProviders => _activeAiProviders.Select(item => item.Provider).ToArray();
    internal IWorkspacePlugin? FindWorkspacePlugin(string id) =>
        _activeWorkspaces.FirstOrDefault(item => item.Plugin.Id == id || item.Pack.Manifest.Runtime?.SidebarPage?.Id == id)?.Plugin;
    internal IAiProviderPlugin? FindAiProvider(string id) =>
        _activeAiProviders.FirstOrDefault(item => item.Provider.Id == id)?.Provider;
    internal void DisposeWorkspaces()
    {
        foreach (var item in _loadedWorkspaces.Values)
        {
            try { item.Plugin.Dispose(); }
            catch (Exception) { }
        }
        _loadedWorkspaces.Clear();
        _activeWorkspaces = [];
        foreach (var item in _loadedAiProviders.Values)
        {
            try { item.Provider.Dispose(); }
            catch (Exception) { }
        }
        _loadedAiProviders.Clear();
        _activeAiProviders = [];
    }
    private Loaded[] _active = [];
    // Different add-ons for a game usually have different adapter IDs. Use
    // the canonical Xbox title shared by the player menu for game preferences.
    internal PoseGame[] PoseGames() => _active
        .Where(item => item.Pack.Manifest.Assets.Any(a => a.Shared && a.Path == SharedPoseStore.AssetPath))
        .Select(item => PoseGame.From(item.Pack.Manifest, item.Vision is IVisionMovementPlugin { UsesRightStick: true }))
        .ToArray();
    // Contract 36. Only an add-on that declares its classes can subscribe to the title's detector.
    internal VisionObjectSubscriber[] ObjectConsumers() => _active
        .Where(item => item.Vision is IVisionObjectConsumer { ObjectClasses.Count: > 0 })
        .Select(item => new VisionObjectSubscriber(PoseGame.From(item.Pack.Manifest, item.Vision is IVisionMovementPlugin { UsesRightStick: true }),
            ((IVisionObjectConsumer)item.Vision).ObjectClasses[0]))
        .ToArray();
    internal VisionObjectComparison? ObjectComparison(string pluginId) =>
        (_active.FirstOrDefault(item => item.Vision.Id == pluginId)?.Vision as IVisionObjectConsumer)?.Comparison;
    // A package can depend on a detector. Its weights live in shared storage, so add-ons for
    // one title resolve the same digest to one file. A bad manifest leaves the detector off.
    internal VisionObjectManifest[] ObjectManifests() => _active.Select(item =>
        {
            var assets = item.Pack.Manifest.Assets;
            if (assets.FirstOrDefault(a => a.Kind == GamePackAssetKind.Data && a.Path == SharedPoseStore.ObjectsManifestPath) is not { } entry) return null;
            try
            {
                var detector = VisionObjectManifest.Parse(ReadChecked(item.Pack, entry));
                bool Declared(VisionObjectWeights? weights, bool half) => weights is null || assets.Contains(weights.Asset(half));
                return detector.TitleKey == PoseGame.From(item.Pack.Manifest, false).Key && Declared(detector.Fp16, true) && Declared(detector.Fp32, false)
                    ? detector : throw new InvalidDataException("The detector differs from its package declaration.");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Object detector ignored ({0}: {1}).", item.Pack.Manifest.Id, error.Message);
                return null;
            }
        }).OfType<VisionObjectManifest>().ToArray();

    internal IReadOnlyList<IVisionGamePlugin> Plugins => _active.Select(item => item.Vision).ToArray();
    internal string? VersionOf(IVisionGamePlugin? plugin) =>
        _active.FirstOrDefault(item => ReferenceEquals(item.Vision, plugin))?.Pack.Manifest.Version;
    internal IReadOnlyList<IGameControllerPlugin> ControllerAdapters => _active.Select(item => item.Vision).OfType<IGameControllerPlugin>().ToArray();
    internal IReadOnlyList<IVisionGamePlugin> PrerequisitesFor(string id)
    {
        var owner = _active.FirstOrDefault(item => item.Vision.Id == id);
        if (owner is null || owner.Pack.Manifest.Prerequisites.IsDefaultOrEmpty) return [];
        return Plugins.Where(plugin => owner.Pack.Manifest.Prerequisites.Contains(plugin.Id)).ToArray();
    }

    internal string[] Errors { get; private set; } = [];
    internal PlayerPluginCatalog Player { get; private set; } = new([]);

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

    internal object Presentations(Func<GamePackManifest, string?> libraryCover) => _active.Select(item => new {
        id = item.Vision.Id, packageId = item.Pack.Manifest.Id, version = item.Pack.Manifest.Version,
        gameName = item.Pack.Manifest.GameName,
        uiModule = BaseUrl(item.Pack) + item.Pack.Manifest.Runtime!.UiEntry,
        replayPracticeAvailable = item.Pack.Manifest.ControllerTrainer is null ? (bool?)null : item.Vision.ReplayPractice is not null,
        coverUrl = libraryCover(item.Pack.Manifest)
    }).ToArray();
    internal object WorkspacePresentations => _activeWorkspaces
        .OrderBy(item => item.Pack.Manifest.Runtime!.SidebarPage!.Order)
        .ThenBy(item => item.Pack.Manifest.Runtime!.SidebarPage!.Label, StringComparer.OrdinalIgnoreCase)
        .Select(item =>
        {
            var page = item.Pack.Manifest.Runtime!.SidebarPage!;
            return new {
                id = item.Plugin.Id,
                packageId = item.Pack.Manifest.Id,
                name = item.Pack.Manifest.Name,
                version = item.Pack.Manifest.Version,
                uiModule = BaseUrl(item.Pack) + item.Pack.Manifest.Runtime!.UiEntry,
                coverUrl = FindCover(item.Pack) is { } cover ? BaseUrl(item.Pack) + cover.Path : null,
                sidebarPage = new { id = page.Id, label = page.Label, icon = page.Icon, order = page.Order }
            };
        }).ToArray();
    internal static bool Supports(GamePackManifest manifest) => manifest is
        { SchemaVersion: 2, ApiVersion: 2, Runtime.ContractVersion: >= 1 and <= GamePackManifest.MaximumRuntimeContract }
        && (manifest.Runtime.Factory != NativeVisionRuntime.Entry ||
            manifest.Runtime.ContractVersion == NativeVisionRuntime.RequiredContract);
    private static string BaseUrl(GamePackDefinition pack) => "https://plugins.accessrelay.test/plugins/" + pack.Manifest.Id + "/" + pack.ManifestSha256 + "/";
    private static GamePackAsset? FindCover(GamePackDefinition pack) => pack.Manifest.GameId.Length != 0 ? null : pack.Manifest.Assets.FirstOrDefault(a =>
        a.Kind == GamePackAssetKind.Data && a.Path is "data/cover.jpg" or "data/cover.jpeg" or "data/cover.png" or "data/cover.webp");
    private IEnumerable<GamePackDefinition> UiPacks => _active.Select(item => item.Pack).Concat(_activeWorkspaces.Select(item => item.Pack));
    private IEnumerable<GamePackDefinition> CoverPacks =>
        UiPacks.Concat(_activeSources.Select(item => item.Pack)).Concat(_activeAiProviders.Select(item => item.Pack));
    internal (byte[] Bytes, string ContentType)? ReadCover(Uri uri)
    {
        if (uri.Scheme != "https" || uri.Host != "plugins.accessrelay.test" || !uri.IsDefaultPort || uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        var pack = UiPacks.FirstOrDefault(entry => uri.AbsoluteUri.StartsWith(BaseUrl(entry), StringComparison.Ordinal));
        if (pack is null) return null;
        string path = uri.AbsoluteUri[BaseUrl(pack).Length..];
        var asset = FindCover(pack);
        if (asset is null || !string.Equals(asset.Path, path, StringComparison.Ordinal)) return null;
        return (ReadChecked(pack, asset), ContentTypeForImage(asset.Path));
    }
    internal (byte[] Bytes, string ContentType)? ReadCoverByPackage(string id, string version)
    {
        var pack = CoverPacks.FirstOrDefault(entry => entry.Manifest.Id == id && entry.Manifest.Version == version);
        if (pack is null) return null;
        var asset = FindCover(pack);
        return asset is null ? null : (ReadChecked(pack, asset), ContentTypeForImage(asset.Path));
    }
    internal bool HasCover(string id, string version) =>
        CoverPacks.Any(entry => entry.Manifest.Id == id && entry.Manifest.Version == version && FindCover(entry) is not null);
    internal static string ContentTypeForImage(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };

    internal GamePackInventory Reload() => Activate(new GamePackLibrary(directory).Scan());

    internal bool HasInventory { get; private set; }
    internal string LibraryDirectory => directory;
    internal GamePackInventory Activate(GamePackInventory inventory)
    {
        HasInventory = true;
        using var timing = BenchmarkTrace.Measure("plugins.activate");
        var errors = inventory.Errors.ToList(); var active = new List<Loaded>(); var sources = new List<LoadedSource>(); var workspaces = new List<LoadedWorkspace>(); var aiProviders = new List<LoadedAiProvider>();
        foreach (var group in inventory.Packs.Where(pack => Supports(pack.Manifest)).GroupBy(pack => (pack.Manifest.GameId, pack.Manifest.GameId.Length == 0 ? pack.Manifest.Id : "")))
        {
            // New implementations supersede older enabling manifests without deleting user data.
            var pack = group.OrderByDescending(p => p.Manifest.Version, GamePackVersions.Order).First();
            try
            {
                if (pack.Manifest.GameId.Length == 0)
                {
                    if (pack.Manifest.Runtime?.AiProvider == true)
                    {
                        if (!_loadedAiProviders.TryGetValue(pack.ManifestSha256, out var aiProvider))
                        {
                            foreach (var superseded in _loadedAiProviders.Where(kv => string.Equals(kv.Value.Pack.Manifest.Id, pack.Manifest.Id, StringComparison.Ordinal)).ToArray())
                            {
                                _loadedAiProviders.Remove(superseded.Key);
                                try { superseded.Value.Provider.Dispose(); } catch (Exception) { }
                            }
                            aiProvider = new(pack, CreateAiProvider(pack)); _loadedAiProviders.Add(pack.ManifestSha256, aiProvider);
                        }
                        aiProviders.Add(aiProvider);
                    }
                    else if (pack.Manifest.Runtime?.SidebarPage is not null)
                    {
                        if (!_loadedWorkspaces.TryGetValue(pack.ManifestSha256, out var workspace))
                        {
                            workspace = new(pack, CreateWorkspace(pack)); _loadedWorkspaces.Add(pack.ManifestSha256, workspace);
                        }
                        workspaces.Add(workspace);
                    }
                    else
                    {
                        if (!_loadedSources.TryGetValue(pack.ManifestSha256, out var source))
                        {
                            source = new(pack, CreateSource(pack)); _loadedSources.Add(pack.ManifestSha256, source);
                        }
                        sources.Add(source);
                    }
                    continue;
                }
                if (!_loaded.TryGetValue(pack.ManifestSha256, out var loaded))
                {
                    loaded = Create(pack); _loaded.Add(pack.ManifestSha256, loaded);
                }
                active.Add(loaded);
            }
            catch (Exception error) { errors.Add(pack.Manifest.Name + ": " + error.GetBaseException().Message); }
        }
        foreach (var previous in _active)
            if (!active.Contains(previous)) previous.History?.SetActive(false);
        foreach (var current in active) current.History?.SetActive(true);
        var activeAiKeys = aiProviders.Select(item => item.Pack.ManifestSha256).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in _loadedAiProviders.Where(kv => !activeAiKeys.Contains(kv.Key)).ToArray())
        {
            _loadedAiProviders.Remove(removed.Key);
            try { removed.Value.Provider.Dispose(); } catch (Exception) { }
        }
        _active = active.ToArray(); _activeSources = sources.ToArray(); _activeWorkspaces = workspaces.ToArray(); _activeAiProviders = aiProviders.ToArray(); Errors = errors.ToArray();
        // Read checked launch metadata once per inventory, never on player refresh.
        Player = new(_active.Select(item => new PlayerPlugin(item.Vision, item.Pack.Manifest.XboxTitleId,
            TitleIds(item.Pack))).ToArray());
        return inventory;
    }

    private Loaded Create(GamePackDefinition pack)
    {
        var runtime = pack.Manifest.Runtime!;
        var factory = Factory<IGamePluginFactory>(pack);
        var channel = runtime.ContractVersion >= 34 ? history?.Invoke(pack.Manifest.GameId) : null;
        var plugin = factory.Create(new(pack.DirectoryPath, dataDirectory(Path.Combine("Plugins", pack.Manifest.GameId, "Profiles")))
            {
                Notifications = Channel(pack.Manifest.GameId, pack, hasPage: true),
                History = (IPluginHistory?)channel ?? NoPluginHistory.Instance,
                ResolveMovement = id => !pack.Manifest.Prerequisites.IsDefaultOrEmpty && pack.Manifest.Prerequisites.Contains(id)
                    ? Plugins.FirstOrDefault(plugin => plugin.Id == id) as IVisionMovementPlugin : null
            });
        if (plugin.Id != pack.Manifest.GameId || plugin.OutputContract != pack.Manifest.VisionAdapter
            || plugin.TrainingWorkflowFile != Path.GetFileName(runtime.TrainingEntry))
            throw new InvalidDataException("The loaded implementation does not match its package declaration.");
        if (runtime.ContractVersion >= 32)
        {
            var pose = pack.Manifest.Assets.SingleOrDefault(a => a.Shared && a.Path == SharedPoseStore.AssetPath);
            if ((plugin is IVisionMovementPlugin movement && movement.MovementModels.PoseSha256 != pose?.Sha256) ||
                (plugin is IVisionAutopilotPlugin pilot && pilot.AutopilotModels.PoseSha256 != pose?.Sha256))
                throw new InvalidDataException("The tracker and its shared pose dependency disagree.");
        }
        if (plugin is IHistoryPlugin provider) channel?.Bind(provider);
        _factories[pack.ManifestSha256] = factory;
        return new(pack, plugin, channel);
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

    private IWorkspacePlugin CreateWorkspace(GamePackDefinition pack)
    {
        string id = pack.Manifest.Id;
        var factory = Factory<IWorkspacePluginFactory>(pack);
        string dataRoot = dataDirectory("") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio");
        string data = dataDirectory(Path.Combine("Plugins", id)) ?? Path.Combine(dataRoot, "Plugins", id);
        var context = new GamePluginContext(pack.DirectoryPath, data)
        {
            DataDirectory = data,
            AppDirectory = AppContext.BaseDirectory,
            Notifications = Channel(id, pack, hasPage: true),
            Llm = llmService?.Invoke() ?? NullStudioLlmService.Instance,
            PublishEvent = evt => onWorkspaceEvent?.Invoke(id, evt),
            GetStudioInfo = () => BuildStudioInfo(dataRoot)
        };
        var plugin = factory.Create(context);
        if (plugin.Id != id) throw new InvalidDataException("The loaded implementation does not match its package declaration.");
        _factories[pack.ManifestSha256] = factory;
        return plugin;
    }

    private IAiProviderPlugin CreateAiProvider(GamePackDefinition pack)
    {
        string id = pack.Manifest.Id;
        var factory = Factory<IAiProviderPluginFactory>(pack);
        string dataRoot = dataDirectory("") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio");
        // Keep Plugins\<id> identical to workspace add-ons so existing sign-ins and venvs carry over seamlessly.
        string data = dataDirectory(Path.Combine("Plugins", id)) ?? Path.Combine(dataRoot, "Plugins", id);
        var context = new GamePluginContext(pack.DirectoryPath, data)
        {
            DataDirectory = data,
            AppDirectory = AppContext.BaseDirectory,
            Notifications = Channel(id, pack, hasPage: false),
            PublishEvent = evt => onWorkspaceEvent?.Invoke(id, evt),
            GetStudioInfo = () => BuildStudioInfo(dataRoot)
        };
        var provider = factory.Create(context);
        if (provider.Id != id) throw new InvalidDataException("The loaded implementation does not match its package declaration.");
        _factories[pack.ManifestSha256] = factory;
        return provider;
    }

    private StudioWorkspaceInfo BuildStudioInfo(string dataRoot)
    {
        var installed = _active.Select(item => new StudioInstalledPluginInfo(
            item.Pack.Manifest.Id,
            item.Pack.Manifest.Name,
            item.Pack.Manifest.Version,
            item.Pack.DirectoryPath,
            item.Pack.Manifest.GameId,
            item.Pack.Manifest.Runtime?.TrainingEntry,
            item.Pack.Manifest.Runtime?.AuditEntry,
            item.Pack.Manifest.Runtime?.ExperimentsEntry))
            .Concat(_activeWorkspaces.Select(item => new StudioInstalledPluginInfo(
                item.Pack.Manifest.Id,
                item.Pack.Manifest.Name,
                item.Pack.Manifest.Version,
                item.Pack.DirectoryPath,
                null, null, null, null)))
            .Concat(_activeAiProviders.Select(item => new StudioInstalledPluginInfo(
                item.Pack.Manifest.Id,
                item.Pack.Manifest.Name,
                item.Pack.Manifest.Version,
                item.Pack.DirectoryPath,
                null, null, null, null)))
            .ToArray();
        return new(AppContext.BaseDirectory, dataRoot, directory, installed);
    }

    private IPluginNotifications Channel(string id, GamePackDefinition pack, bool hasPage) =>
        notifications?.For(id, pack.Manifest.Name, hasPage) ?? NoPluginNotifications.Instance;

    private T Factory<T>(GamePackDefinition pack) where T : class
    {
        if (_factories.TryGetValue(pack.ManifestSha256, out var known)) return (T)known;
        if (pack.Manifest.Runtime!.Factory == NativeVisionRuntime.Entry)
        {
            if (typeof(T) != typeof(IGamePluginFactory) || pack.Manifest.Runtime.ContractVersion != NativeVisionRuntime.RequiredContract)
                throw new InvalidDataException("Unsupported native game implementation.");
            return (T)(object)new NativeVisionRuntime(pack);
        }
        var assembly = new PluginLoadContext(pack).LoadImplementation(pack.Manifest.Runtime.Assembly);
        return Activator.CreateInstance(assembly.GetType(FactoryName(pack.Manifest), throwOnError: true)!) as T
            ?? throw new InvalidDataException("The entry point does not implement the shared add-on contract.");
    }

    /// <summary>Proves that a package loads, without replacing the implementation in use. Activation later
    /// creates a fresh instance, so it reads the profiles as they are at that moment.</summary>
    internal void Verify(GamePackDefinition pack)
    {
        if (!Supports(pack.Manifest)) throw new InvalidDataException("This package has no compatible implementation.");
        if (_loaded.ContainsKey(pack.ManifestSha256) || _loadedSources.ContainsKey(pack.ManifestSha256) || _loadedWorkspaces.ContainsKey(pack.ManifestSha256)) return;
        if (pack.Manifest.GameId.Length == 0)
        {
            if (pack.Manifest.Runtime?.SidebarPage is not null)
            {
                using var created = CreateWorkspace(pack);
            }
            else _ = CreateSource(pack);
        }
        else _ = Create(pack);
    }
    internal bool IsActive(string manifestSha256) =>
        _active.Select(item => item.Pack).Concat(_activeSources.Select(item => item.Pack)).Concat(_activeWorkspaces.Select(item => item.Pack))
            .Any(pack => pack.ManifestSha256.Equals(manifestSha256, StringComparison.OrdinalIgnoreCase));

    internal string WorkflowPath(string gameId, string role = "train")
    {
        var item = Require(gameId); var runtime = item.Pack.Manifest.Runtime!;
        string path = role switch { "train" => runtime.TrainingEntry, "audit" => runtime.AuditEntry, "experiments" => runtime.ExperimentsEntry,
            _ => throw new InvalidOperationException("Unsupported add-on workflow role.") };
        if (path.Length == 0) throw new InvalidOperationException("The selected add-on does not provide this workflow.");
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
    internal string? PoseDirectory(string hash)
    {
        var match = (from item in _active
                     from asset in item.Pack.Manifest.Assets
                     where asset.Kind == GamePackAssetKind.CaptureModel && asset.Path == SharedPoseStore.AssetPath &&
                         string.Equals(asset.Sha256, hash, StringComparison.OrdinalIgnoreCase)
                     orderby asset.Shared descending
                     select item.Pack.ResourcePath(asset)).FirstOrDefault();
        return Path.GetDirectoryName(match);
    }
    internal string? CaptureModelsDirectory(VisionCaptureModelSet models)
    {
        static bool HasAsset(Loaded item, string name, string hash) =>
            string.IsNullOrEmpty(hash) || item.Pack.Manifest.Assets.Any(a =>
                a.Kind == GamePackAssetKind.CaptureModel && a.Path == "capture-models/" + name &&
                string.Equals(a.Sha256, hash, StringComparison.OrdinalIgnoreCase));
        var match = _active.FirstOrDefault(item =>
            HasAsset(item, "pose.onnx", models.PoseSha256)
            && HasAsset(item, "text-det.onnx", models.TextDetectorSha256)
            && HasAsset(item, "text-rec.onnx", models.TextRecognizerSha256));
        return match is not null ? ModelDirectory(match.Vision.Id)
            : string.IsNullOrEmpty(models.TextDetectorSha256) && string.IsNullOrEmpty(models.TextRecognizerSha256)
                ? PoseDirectory(models.PoseSha256)
                : null;
    }
    internal string ModelDirectory(string gameId)
    {
        var pack = Require(gameId).Pack;
        if (pack.Manifest.Assets.FirstOrDefault(a => a.Shared && a.Path == SharedPoseStore.AssetPath) is { } pose &&
            !pack.Manifest.Assets.Any(a => a.Kind == GamePackAssetKind.CaptureModel && !a.Shared))
            return Path.GetDirectoryName(pack.ResourcePath(pose))!;
        return Path.Combine(pack.DirectoryPath, "capture-models");
    }
    private Loaded Require(string gameId) => _active.FirstOrDefault(item => item.Vision.Id == gameId)
        ?? throw new InvalidOperationException("The game implementation is not installed.");

    internal byte[]? ReadUi(Uri uri)
    {
        if (uri.Scheme != "https" || uri.Host != "plugins.accessrelay.test" || !uri.IsDefaultPort || uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        var pack = UiPacks.FirstOrDefault(item => uri.AbsoluteUri.StartsWith(BaseUrl(item), StringComparison.Ordinal));
        if (pack is null) return null;
        string path = uri.AbsoluteUri[BaseUrl(pack).Length..];
        var asset = pack.Manifest.Assets.FirstOrDefault(a => a.Kind == GamePackAssetKind.Ui && a.Path == path);
        return asset is null ? null : ReadChecked(pack, asset);
    }
    internal FileStream OpenPolicy(IVisionGamePlugin plugin)
    {
        var item = Require(plugin.Id);
        if (!ReferenceEquals(plugin, item.Vision))
            throw new InvalidOperationException("The selected policy changed. Restart capture.");
        var pack = item.Pack;
        string path = $"runtime/{pack.Manifest.Id}-motion.dll";
        var asset = pack.Manifest.Assets.SingleOrDefault(a => a.Kind == GamePackAssetKind.Runtime &&
            a.Path == path && !a.Shared && a.Bytes is > 0 and <= GamePackManifest.MaximumRuntimeBytes)
            ?? throw new InvalidDataException($"Install the matching Experimental version of {plugin.Name}.");
        return NativeVisionRuntime.CheckedImage(pack, asset);
    }

    private static byte[] ReadChecked(GamePackDefinition pack, GamePackAsset asset)
    {
        string path = pack.ResourcePath(asset); GamePackDefinition.RejectLinks(pack.DirectoryPath, path);
        using var file = File.OpenRead(path);
        if (file.Length != asset.Bytes) throw new InvalidDataException("Add-on resource length changed: " + asset.Path);
        byte[] data = new byte[file.Length]; file.ReadExactly(data);
        if (!Convert.ToHexStringLower(SHA256.HashData(data)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Add-on resource hash changed: " + asset.Path);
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
