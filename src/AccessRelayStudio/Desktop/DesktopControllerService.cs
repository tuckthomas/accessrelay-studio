using System.Collections.Immutable;
using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using AccessRelayStudio.Output;
using Microsoft.UI;
using Microsoft.Windows.Storage.Pickers;

namespace AccessRelayStudio.Desktop;

/// <summary>Application commands for the web interface; real-time input stays in StudioRuntime.</summary>
internal sealed class DesktopControllerService : IDesktopModule, IMarketplaceInstallation
{
    private readonly WindowId _owner;
    private readonly Func<StudioRuntime?> _runtime;
    private readonly Func<Task> _stopAll;
    private readonly ProfileStore _store;
    private readonly Func<IReadOnlyList<IGameControllerPlugin>> _gamePlugins;
    private readonly Func<IReadOnlyList<IVisionGamePlugin>> _visionPlugins;
    private IReadOnlyList<StudioProfile> _profiles = [];
    private StudioProfile _active = StudioProfile.CreateDefault(), _persisted;
    private StickDeadzone _deadzone;
    private FeedbackSettings _feedbackSettings;
    private CoPilotSettings _coPilotSettings;
    private GameSwitchSettings _gameSwitches;
    private readonly ControllerAutoConnect _arrivals = new();
    private bool _autoConnect;
    private string? _autoConnectError;
    private readonly ControllerIsolationPolicy _hidingPolicy = new();
    private readonly ControllerIsolation _isolation;
    private volatile bool _hideController, _nativeLostInput;
    private volatile string? _hideError;
    private Task _hiding = Task.CompletedTask;
    private readonly CancellationTokenSource _lifetime = new();
    private string _notice = "Ready. Controller output and scripts start only when you turn them on.";
    private bool _disposed;
    private int _revision;
    private readonly GamePackLibrary _packLibrary = new(DesktopEnvironment.GamePackDirectory);
    private readonly Func<string, Task>? _importPackModel;
    private ImmutableArray<GamePackDefinition> _packs = [];
    private ImmutableArray<string> _packErrors = [];
    private ImmutableArray<DeferredGamePack> _history = [];
    private Task<GamePackInventory>? _historyLoad;
    private CancellationTokenSource? _packOperation;
    private sealed record TrainerRecording(string Key, Guid ProfileId, string ShotId, string ShotInput);
    private TrainerRecording? _trainerRecording;

    internal StudioProfile RuntimeProfile => ControllerActionResolver.Resolve(_active, _installedPlugins);
    internal StudioProfile ActiveProfile => _active;
    internal void SaveCalibratedLua(Guid profileId, ControlId control, string expectedKey, LuaControllerScript script)
    {
        if (_active.Id != profileId || _active.GetBinding(control).LuaScriptId != script.Id
            || !_active.LuaScripts.TryGetValue(script.Id, out var current)
            || ReplayIdentity.ConfigurationKey(profileId, control, current) != expectedKey)
            throw new InvalidOperationException("The controller profile or Lua changed. Run a new practice trial before saving feedback.");
        Save(_active.WithLuaScript(script));
    }
    internal long AssistantRevision => _revision;
    internal bool AssistantStarting => Output.Opening || _packOperation is not null;
    internal void ApplyAssistantProfile(StudioProfile profile)
    {
        if (profile.Id != _active.Id) throw new InvalidOperationException("The selected setup changed.");
        if (_runtime()?.HasOutput == true || _runtime()?.ScriptsEnabled == true) throw new InvalidOperationException("Stop output and sequences first.");
        Save(profile with { ScriptsEnabled = false });
    }
    internal StickDeadzone Deadzone => _deadzone;
    internal FeedbackSettings FeedbackSettings => _feedbackSettings;
    internal string ProfileDirectory => _store.DirectoryPath;
    internal bool CanCheckUpdates => !_disposed && !AssistantStarting
        && _runtime()?.IsVisionTrainingRecording != true
        && _runtime()?.Recording is not { IsRecording: true } and not { Pending: not null };
    public bool HasMarketplacePack(string id, string version, string hash) => _packs.Any(pack => pack.Manifest.Id == id && pack.Manifest.Version == version && pack.ManifestSha256.Equals(hash, StringComparison.OrdinalIgnoreCase));
    public GamePackDefinition? InstalledMarketplacePack(string id) => _packs
        .Where(pack => pack.Manifest.Id == id)
        .OrderByDescending(pack => pack.Manifest.Version, GamePackVersions.Order)
        .FirstOrDefault();
    /// <summary>The newest version of each installed theme.</summary>
    internal IReadOnlyList<InstalledTheme> Themes => [.. _packs.Where(pack => pack.Theme is not null).GroupBy(pack => pack.Manifest.Id)
        .Select(group => group.OrderByDescending(pack => pack.Manifest.Version, GamePackVersions.Order).First())
        .OrderBy(pack => pack.Manifest.Name, StringComparer.OrdinalIgnoreCase)
        .Select(pack => new InstalledTheme(pack.Manifest.Id, pack.Manifest.Name, pack.Manifest.Version, pack.Theme!))];
    public async Task ImportMarketplacePackAsync(string path, MarketplaceEntry entry, InstalledGamePlugins plugins,
        Action? requireIdle, CancellationToken cancellation)
    {
        if (requireIdle is not null) RequireEditable();
        if (_packOperation is not null) throw new InvalidOperationException("A game add-on is already being imported.");
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _packOperation = operation;
        int revision = _revision;
        var pin = _active.GamePack;
        try
        {
            var inventory = await Task.Run(() =>
            {
                var pack = GamePackDefinition.Read(path);
                if (pack.Manifest.Id != entry.Id || pack.Manifest.Version != entry.Version ||
                    !pack.ManifestSha256.Equals(entry.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The downloaded package changed before import.");
                if (entry.Kind == "training-plugin" && !InstalledGamePlugins.Supports(pack.Manifest))
                    throw new InvalidOperationException("This package has no compatible game implementation. Choose an updated implementation add-on.");
                foreach (var asset in pack.Manifest.Assets.Where(asset => asset.Kind == GamePackAssetKind.VisionManifest))
                    _ = AccessRelayStudio.Vision.VisionModelManifest.Read(pack.ResourcePath(asset));
                _packLibrary.Import(pack, operation.Token);
                return _packLibrary.Refresh(pin, (entry.Id, entry.Version), operation.Token);
            }, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            CheckRevision(revision, requireEditable: requireIdle is not null);
            requireIdle?.Invoke();
            if (!inventory.Packs.Any(pack => pack.Manifest.Id == entry.Id && pack.Manifest.Version == entry.Version
                && pack.ManifestSha256.Equals(entry.ManifestSha256, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The package changed before activation. Refresh the library.");
            // The current player keeps its implementation until the new inventory is safe to activate.
            ApplyInventory(plugins.Activate(inventory));
            _notice = "Installed " + entry.Name + ".";
        }
        finally { _packOperation = null; }
    }

    public async Task UninstallMarketplacePackAsync(GamePackDefinition pack, InstalledGamePlugins plugins, Action? requireIdle,
        CancellationToken cancellation)
    {
        if (requireIdle is not null) RequireEditable();
        if (_disposed || _packOperation != null) throw new InvalidOperationException("An add-on operation is already running.");
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _packOperation = operation;
        int revision = _revision;
        try
        {
            await _packLibrary.UninstallAsync(pack, _active.GamePack, inventory =>
            {
                CheckRevision(revision, requireEditable: requireIdle is not null);
                requireIdle?.Invoke();
                ApplyInventory(plugins.Activate(inventory));
            }, operation.Token);
        }
        finally { _packOperation = null; }
    }

    // An explicit Marketplace refresh also reconciles removed or replaced versions.
    // The catalog can still be read during playback, but active implementations may
    // only be swapped while idle. Validate again at commit after the asynchronous scan.
    public async Task RefreshInstalledPacksAsync(InstalledGamePlugins plugins, Action? requireIdle,
        CancellationToken cancellation, (string Id, string Version)? changed = null)
    {
        if (_disposed || _packOperation is not null) return;
        try { RequireEditable(); requireIdle?.Invoke(); }
        catch (InvalidOperationException) { return; }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _packOperation = operation;
        int revision = _revision;
        var pin = _active.GamePack;
        try
        {
            var inventory = await Task.Run(() => _packLibrary.Refresh(pin, changed, operation.Token), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (_disposed || revision != _revision) return;
            try { RequireEditable(); requireIdle?.Invoke(); }
            catch (InvalidOperationException) { return; }
            ApplyInventory(plugins.Activate(inventory));
        }
        finally { _packOperation = null; }
    }

    private IVisionGamePlugin[] _installedPlugins = [];
    internal void ApplyInventory(GamePackInventory inventory)
    {
        var plugins = _visionPlugins();
        if (!_installedPlugins.SequenceEqual(plugins))
        {
            _installedPlugins = plugins.ToArray();
            _runtime()?.Apply(ControllerActionResolver.Resolve(_active, _installedPlugins));
        }
        _packs = inventory.Packs;
        _packErrors = inventory.Errors;
        _history = inventory.Deferred;
        _historyLoad = null;
    }

    internal async Task EnsurePinAsync(GamePackReference? pin, CancellationToken cancellation)
    {
        if (pin is null || _disposed) return;
        while (!_disposed && _history.Any(entry => entry.Id == pin.Id && entry.Version == pin.Version))
        {
            var previous = new GamePackInventory(_packs, _packErrors) { Deferred = _history };
            var resolved = await Task.Run(() => previous.Resolve(cancellation, pin), cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!_disposed && previous.Packs == _packs) ApplyInventory(resolved);
        }
    }

    internal async Task EnsureHistoryAsync(CancellationToken cancellation)
    {
        while (!_history.IsEmpty && !_disposed)
        {
            var previous = new GamePackInventory(_packs, _packErrors) { Deferred = _history };
            var load = _historyLoad ??= Task.Run(() => previous.Resolve(cancellation), cancellation);
            try
            {
                var complete = await load;
                cancellation.ThrowIfCancellationRequested();
                // An import or update may have replaced the inventory while the hashes were being checked.
                if (!_disposed && _historyLoad == load && previous.Packs == _packs) ApplyInventory(complete);
            }
            finally { if (_historyLoad == load) _historyLoad = null; }
        }
    }

    internal sealed record StartupProfiles(ProfileStore Store, IReadOnlyList<StudioProfile> Profiles, string? Error);

    internal static Task<StartupProfiles> ReadProfilesAsync(CancellationToken cancellation) => Task.Run(() =>
    {
        using var timing = BenchmarkTrace.Measure("profiles.read");
        var isolated = DesktopEnvironment.DataDirectory("ControllerProfiles");
        var store = new ProfileStore(isolated);
        if (isolated is null)
        {
            // Try again on the next start if a file is in use. Current profiles still open.
            try { store.ImportEarlierProfiles(ProfileStore.EarlierDirectory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        try { return new StartupProfiles(store, store.LoadAll(cancellation), null); }
        catch (Exception error) when (error is not OperationCanceledException)
        { return new StartupProfiles(store, [], error.Message); }
    }, cancellation);

    internal DesktopControllerService(WindowId owner, StartupProfiles startup, GamePackInventory inventory, Func<StudioRuntime?> runtime, Func<Task> stopAll, Func<string, Task>? importPackModel = null, Func<IReadOnlyList<IGameControllerPlugin>>? gamePlugins = null, Func<IReadOnlyList<IVisionGamePlugin>>? visionPlugins = null)
    {
        _owner = owner; _runtime = runtime; _stopAll = stopAll; _importPackModel = importPackModel; _gamePlugins = gamePlugins ?? (() => []); _visionPlugins = visionPlugins ?? (() => []);
        _store = startup.Store;
        Output = new(runtime, cancellation => VirtualOutput.TryOpenAsync(cancellation))
        { Stopped = message => _notice = _autoConnectError = "The controller stopped because it could not return to this PC: " + message };
        _deadzone = _store.LoadStickDeadzone();
        _feedbackSettings = _store.LoadFeedbackSettings();
        _coPilotSettings = _store.LoadCoPilotSettings();
        _gameSwitches = _store.LoadGameSwitches();
        _autoConnect = _store.LoadAutoConnect();
        _hideController = _store.LoadHideController();
        _isolation = new(new HidHideDriver(), () => HidHideDriver.KernelPath(Environment.ProcessPath!), Path.Combine(_store.DirectoryPath, "hidden-controller.restore"));
        // Undo a session that ended without cleaning up.
        if (StudioRuntime.Experimental)
        {
            var stop = _lifetime.Token;
            _hiding = Task.Run(() => WatchNativeIsolationAsync(stop));
        }
        else if (_isolation.NeedsRestore) _hiding = Task.Run(() => ChangeIsolation(_isolation.Release));
        ApplyInventory(inventory);
        try
        {
            using var timing = BenchmarkTrace.Measure("profiles.migrate");
            if (startup.Error != null) throw new InvalidDataException(startup.Error);
            _profiles = _store.MigrateLoadedProfiles(startup.Profiles);
            if (_profiles.Count == 0) { _store.Save(_active); _profiles = [_active]; }
            var selected = _store.LoadSelectedId();
            _persisted = _profiles.FirstOrDefault(profile => profile.Id == selected) ?? _profiles[0];
            _active = _persisted with { ScriptsEnabled = false };
        }
        catch (Exception error)
        {
            _persisted = _active;
            _notice = "Some saved setups could not be read. Existing files were kept: " + error.Message;
        }
    }

    internal object HomeState() => new
    {
        activeProfile = new { _active.Id, _active.Name },
        controls = ControlMap.All.Select(control => new { id = EnumName(control), label = ControlMap.Label(control), mask = (uint)control }),
        driverAvailable = VirtualMicDriver.IsAvailable,
        status = GetStatus(dashboard: true)
    };

    public object GetState() => new
    {
        profiles = _profiles.Select(profile => new { profile.Id, profile.Name }),
        activeProfile = new
        {
            _active.Id, _active.Name,
            _active.GamePack,
            stickyControls = _active.StickyControls.OrderBy(control => (uint)control),
            _active.Smoothing,
            bindings = ControlMap.All.Select(control =>
            {
                var binding = _active.GetBinding(control);
                return new { control = EnumName(control), label = ControlMap.Label(control), binding.Script,
                    binding.Enabled, binding.Consume, binding.RecordingId, binding.LuaScriptId,
                    binding.PluginId, binding.PluginActionId };
            }),
            luaScripts = _active.LuaScripts.Values.OrderBy(script => script.Name).Select(script => new { script.Id, script.Name,
                training = script.Training?.Summary(script.Source),
                addOnSteps = ControllerActionResolver.Steps(script.Source, _visionPlugins()).Select(item => new { pluginId = item.PluginId, actionId = item.ActionId }),
                referencedPluginActions = LuaControllerScript.ReferencedPluginActions(script.Source).Select(item => new { pluginId = item.PluginId, actionId = item.ActionId }) })
        },
        devices = _runtime()?.Latest?.Input.Devices ?? [], selectedDeviceId = _runtime()?.Latest?.Input.DeviceId,
        autoConnect = _autoConnect, hideController = _hideController, canHideController = HidHideDriver.IsInstalled, deadzone = _deadzone, feedback = _feedbackSettings,
        gameSwitches = _gameSwitches,
        coPilot = _coPilotSettings with { Enabled = _runtime()?.CoPilotSettings.Enabled == true },
        gamePacks = _packs.Where(pack => pack.Theme is null && pack.Manifest.TrainingAdapter == "none" && pack.Manifest.Runtime is null && string.IsNullOrEmpty(pack.Manifest.GameId)).Select(pack => new { key = pack.Manifest.Id + "@" + pack.Manifest.Version, manifest = pack.Manifest,
            pack.ManifestSha256, models = pack.Manifest.Assets.Where(asset => asset.Kind == GamePackAssetKind.VisionManifest).Select(asset => asset.Path) }),
        trainerPacks = _packs.Where(pack => pack.Manifest.ControllerTrainer is not null).Select(pack => new { key = pack.Manifest.Id + "@" + pack.Manifest.Version, manifest = pack.Manifest,
            pack.ManifestSha256 }),
        gamePackErrors = _packErrors,
        controls = ControlMap.All.Select(control => new { id = EnumName(control), label = ControlMap.Label(control), mask = (uint)control }),
        scripts = new[] { new { id = "passthrough", label = "Normal input" }, new { id = "lua", label = "Lua script" } },
        builtInScripts = BuiltInScripts.All.Select(script => new { script.Id, script.Name, source = script.Source }),
        pluginActions = ControllerActionResolver.Actions(_visionPlugins()).Select(item =>
        {
            var (plugin, action) = item;
            return new
            {
                pluginId = plugin.Id,
                pluginName = plugin.Name,
                formerPluginId = action.FormerPluginId,
                id = action.Id,
                label = action.Label,
                kind = EnumName(action.Kind),
                luaScriptId = action.Script?.Id,
                source = action.Script?.Source,
                tuning = action.Script is { } installed ? installed.Tuning.SetItems(_active.LuaScripts.GetValueOrDefault(installed.Id)?.Tuning ?? installed.Tuning) : null,
                description = action.Description ?? ""
            };
        }),
        recordingChannels = Enum.GetValues<RecordingChannels>().Where(value => value != RecordingChannels.None)
            .Select(value => new { id = EnumName(value), label = ChannelLabel(value) }),
        driverAvailable = VirtualMicDriver.IsAvailable, profileDirectory = _store.DirectoryPath, status = GetStatus(),
        limits = new { maximumRecordings = MacroRecording.MaxRecordingsPerProfile, maximumRecordingMs = InputRecorder.MaxDurationMs,
            maximumLuaScripts = LuaControllerScript.MaxScripts, maximumSourceLength = LuaControllerScript.MaxSourceLength }
    };

    public object GetStatus() => GetStatus(dashboard: false);

    internal object GetStatus(bool dashboard)
    {
        var runtime = _runtime();
        var navigation = runtime?.NavigationStatus;
        // The clock is used to time switch presses only while controller scanning is enabled.
        if (dashboard && navigation is { Enabled: false }) navigation = navigation with { NowMs = 0 };
        var sample = runtime?.Latest;
        var recording = runtime?.Recording;
        return new
        {
            connected = sample?.Input.IsConnected == true, deviceName = sample?.Input.Device?.Name ?? (runtime?.SwitchesConnected == true ? "Adaptive switches" : "No controller connected"),
            switchesConnected = runtime?.SwitchesConnected == true,
            devices = sample?.Input.Devices ?? [], selectedDeviceId = sample?.Input.DeviceId,
            input = sample?.Input.State ?? default, output = sample?.Output ?? default,
            engine = runtime?.ActiveControllerEngine,
            outputActive = runtime?.HasOutput == true, scriptsEnabled = runtime?.ScriptsEnabled == true,
            isStarting = Output.Opening, autoConnectError = _autoConnectError, hideControllerError = HideError, outputStatus = sample?.OutputStatus ?? "Controller output is off.",
            macro = sample?.Macro, meanPollMs = dashboard ? null : sample?.MeanPollMs,
            p95PollMs = dashboard ? null : sample?.P95PollMs, p99PollMs = dashboard ? null : sample?.P99PollMs,
            paddles = sample?.Input.HeldPaddles ?? PaddleButtons.None, paddlePulse = sample?.PaddlePulse ?? 0,
            lastPaddles = sample?.LastPaddles ?? PaddleButtons.None, supportsEliteKeypad = sample?.Input.IsPaddleInterfacePresent == true,
            visibleControls = sample?.VisibleControls ?? 0,
            supportsBackgroundInput = sample?.Input.SupportsBackgroundInput == true,
            training = runtime?.IsVisionTrainingRecording == true,
            navigation,
            feedback = runtime?.FeedbackStatus,
            coPilot = new { enabled = runtime?.CoPilotSettings.Enabled == true,
                primaryConnected = sample?.Input.PrimaryConnected == true,
                companionConnected = sample?.Input.CompanionConnected == true },
            recording = new { isRecording = recording?.IsRecording == true, hasInput = recording?.HasInput == true,
                elapsedMs = recording?.ElapsedMs ?? 0, pending = recording?.Pending is { } pending ? RecordingSummary(pending) : null,
                note = recording?.Note }, trainerRecording = _trainerRecording, message = _notice
        };
    }

    public async Task<object?> InvokeAsync(string action, JsonElement args)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        switch (action)
        {
            case "state": return GetState();
            case "deviceRefresh": _runtime()?.RefreshNativeDevices(); return GetState();
            case "navigationSet":
                Runtime.ConfigureNavigation(new(args.Flag("enabled"), args.EnumValue<ControlId>("step"),
                    args.EnumValue<ControlId>("activate"), args.GetProperty("debounceMs").GetInt32(), args.Flag("automatic")));
                _notice = args.Flag("enabled") ? "Controller input is navigating Studio; gameplay output is neutral." : "Controller navigation is off. Release controls before returning to the game.";
                return Runtime.NavigationStatus;
            case "feedbackSave":
            {
                var settings = args.GetProperty("settings").Read<FeedbackSettings>(); settings.Validate();
                var runtime = Runtime;
                if (runtime.FeedbackStatus is null) throw new InvalidOperationException("Feedback devices are unavailable.");
                _store.SaveFeedbackSettings(settings); runtime.ConfigureFeedback(settings); _feedbackSettings = settings;
                _notice = "Feedback preferences saved."; break;
            }
            case "feedbackTest":
                return new { queued = Runtime.TestFeedback(), status = Runtime.FeedbackStatus };
            case "gameSwitchDetect":
                RequireEditable();
                if (Runtime.UsesNativeEngine)
                {
                    var native = await Runtime.RequireNativeEngineAsync(_lifetime.Token);
                    return await native.DetectSwitchAsync(_lifetime.Token);
                }
                var switchReader = Runtime.Switches ?? throw new InvalidOperationException("Keyboard switch input is unavailable.");
                return await switchReader.DetectAsync(_lifetime.Token);
            case "gameSwitchSave":
            {
                RequireEditable();
                var settings = args.GetProperty("settings").Read<GameSwitchSettings>();
                settings.Validate();
                var runtime = Runtime;
                bool apply = settings.Enabled || _gameSwitches.Enabled;
                if (apply) runtime.ConfigureSwitches(settings);
                try { _store.SaveGameSwitches(settings); }
                catch
                {
                    if (apply) runtime.ConfigureSwitches(_gameSwitches);
                    throw;
                }
                _gameSwitches = settings;
                _notice = settings.Enabled ? "Gameplay switches enabled. Release all controls." : "Gameplay switches off.";
                break;
            }
            case "coPilotSave":
            {
                RequireEditable();
                var settings = args.GetProperty("settings").Read<CoPilotSettings>(); settings.Validate();
                var runtime = Runtime;
                var previous = runtime.CoPilotSettings;
                string primaryBefore = runtime.Latest?.Input.DeviceId ?? previous.PrimaryDeviceId;
                bool apply = settings.Enabled || previous.Enabled;
                try
                {
                    if (apply) runtime.ConfigureCoPilot(settings);
                    _store.SaveCoPilotSettings(settings); _coPilotSettings = settings;
                }
                catch
                {
                    if (apply)
                    {
                        try { runtime.ConfigureCoPilot(previous with { PrimaryDeviceId = previous.Enabled ? previous.PrimaryDeviceId : primaryBefore }); }
                        catch { runtime.ConfigureCoPilot(new CoPilotSettings { PrimaryDeviceId = primaryBefore }); }
                    }
                    throw;
                }
                _notice = settings.Enabled ? "Co-pilot inputs connected. Release controls before returning to gameplay." : "Co-pilot input is off.";
                break;
            }
            case "deviceSelect": Runtime.SelectController(args.Text("id")); _notice = "Input controller selected."; break;
            case "packImport":
            {
                RequireEditable(); if (_packOperation is not null) throw new InvalidOperationException("A game pack is already being imported.");
                using var packCancellation = new CancellationTokenSource(); _packOperation = packCancellation; int packRevision = _revision;
                try
                {
                    var picker = new FileOpenPicker(_owner); picker.FileTypeFilter.Add(".json");
                    var chosen = await picker.PickSingleFileAsync(); CheckRevision(packRevision); packCancellation.Token.ThrowIfCancellationRequested();
                    if (chosen is null) break;
                    var importedPack = await Task.Run(() =>
                    {
                        var validated = GamePackDefinition.Read(chosen.Path);
                        if (validated.Manifest.Runtime is not null) throw new InvalidOperationException("Install implementation add-ons through Marketplace. This importer accepts controller packs.");
                        var installed = _packs.FirstOrDefault(pack => pack.Manifest.Id == validated.Manifest.Id && pack.Manifest.Version == validated.Manifest.Version);
                        if (installed is not null)
                        {
                            if (installed.ManifestSha256 != validated.ManifestSha256) throw new InvalidDataException("This pack/version already exists with another hash. Use a new version.");
                            // The installed bytes may have changed without changing the manifest or timestamp.
                            var current = GamePackDefinition.Read(Path.Combine(installed.DirectoryPath, "pack.json"));
                            if (current.ManifestSha256 != validated.ManifestSha256)
                                throw new InvalidDataException("The installed manifest changed. Refresh the library.");
                            return current;
                        }
                        foreach (var asset in validated.Manifest.Assets.Where(asset => asset.Kind == GamePackAssetKind.VisionManifest))
                            _ = AccessRelayStudio.Vision.VisionModelManifest.Read(validated.ResourcePath(asset));
                        return _packLibrary.Import(validated, packCancellation.Token);
                    }, packCancellation.Token);
                    CheckRevision(packRevision); packCancellation.Token.ThrowIfCancellationRequested();
                    // Invalidate any in-flight history check, including an older entry
                    // with the same identity, before exposing the newly verified bytes.
                    var imported = importedPack.Manifest;
                    _historyLoad = null;
                    _history = [.. _history.Where(p => p.Id != imported.Id || p.Version != imported.Version)];
                    _packs = [.. _packs.Where(pack => pack.Manifest.Id != imported.Id || pack.Manifest.Version != imported.Version), importedPack];
                    _notice = importedPack.Theme is not null ? "Theme imported. Choose it in Settings → General."
                        : "Game pack imported. Review its resources and tuning before creating a setup. Nothing was activated.";
                }
                finally { _packOperation = null; }
                break;
            }
            case "packCreateSetup":
            {
                RequireEditable(); var pack = FindPack(args.Text("key"));
                var values = args.GetProperty("values").Read<Dictionary<string, double>>();
                var setup = pack.CreateProfile(values); _store.Save(setup); Runtime.SetScriptsEnabled(false); SelectProfile(setup);
                _notice = "Pack setup created. Sequences, vision and voice commands remain off until explicitly enabled."; break;
            }
            case "packTune":
            {
                RequireEditable(); var pack = FindPack(args.Text("key"));
                var values = args.GetProperty("values").Read<Dictionary<string, double>>();
                Runtime.SetScriptsEnabled(false); Save(pack.Retune(_active, values));
                _notice = "Pack tuning saved. Sequences are paused; enable them explicitly when ready."; break;
            }
            case "trainerStart":
            {
                RequireEditable();
                var pack = RequireTrainer(args.Text("key"));
                string shotId = args.Text("shotId"), input = args.Text("shotInput");
                _ = TrainingShot(pack, shotId);
                if (input is not ("rightStick" or "a" or "b" or "x" or "y")) throw new InvalidDataException("Choose the recorded input.");
                Runtime.SetScriptsEnabled(false);
                await Runtime.StartRecordingAsync(RecordedInputTraining.ChannelsFor(input), _lifetime.Token);
                _trainerRecording = new(args.Text("key"), _active.Id, shotId, input);
                _notice = "Recording one physical attempt. Release the selected input before stopping.";
                break;
            }
            case "trainerConvert":
            {
                RequireEditable(allowPending: true);
                var pack = RequireTrainer(args.Text("key"));
                var context = _trainerRecording;
                if (context is null || context.ProfileId != _active.Id || context.Key != args.Text("key") || context.ShotId != args.Text("shotId")
                    || Runtime.Recording.IsRecording)
                    throw new InvalidOperationException("Record and stop a baseline for this action first.");
                var pending = Runtime.Recording.Pending ?? throw new InvalidOperationException("No physical attempt is available. Record a new baseline.");
                if (!string.IsNullOrEmpty(Runtime.Recording.Note)) throw new InvalidOperationException("This recording was interrupted. Discard it and record a complete attempt.");
                var trainer = pack.Manifest.ControllerTrainer!;
                string timing = args.Text("timingFeedback"), tempo = context.ShotInput == "rightStick" ? args.Text("tempoFeedback") : "none";
                _ = trainer.Adjustment(timing); _ = trainer.Adjustment(tempo, tempo: true);
                var shot = TrainingShot(pack, context.ShotId);
                var previous = _active.LuaScripts.Values.FirstOrDefault(script => script.Training is { } training && training.PackId == pack.Manifest.Id && training.ShotId == shot.Id);
                var training = RecordedInputTraining.Create(pack.Manifest.Id, shot.Id, context.ShotInput, pending, timing, tempo);
                // Conversion preserves the measured attempt. Corrections happen only after a subsequent practice attempt.
                var script = training.ToScript(previous?.Id ?? Guid.NewGuid(), shot.Label);
                Runtime.SetScriptsEnabled(false); Save(_active.WithLuaScript(script), allowPending: true);
                Runtime.DiscardRecording(); _trainerRecording = null;
                _notice = "Baseline converted to Lua. Assign an input, then practice and tune from feedback.";
                return script;
            }
            case "trainerTune":
            {
                RequireEditable();
                var pack = RequireTrainer(args.Text("key"));
                var script = TrainerScript(pack, args.Id());
                var training = script.Training!;
                if (args.Flag("feedback"))
                {
                    string timing = args.Text("timingFeedback"), tempo = args.Text("tempoFeedback");
                    int holdAdjustment = pack.Manifest.ControllerTrainer!.Adjustment(timing);
                    int tempoAdjustment = pack.Manifest.ControllerTrainer.Adjustment(tempo, tempo: true);
                    if (training.TempoMs is null && tempo != "none") throw new InvalidDataException("This recording has no measured stick stroke to tune. Choose No tempo feedback.");
                    training = training with { HoldMs = training.HoldMs + holdAdjustment,
                        TempoMs = training.TempoMs is int duration ? duration + tempoAdjustment : null, TimingFeedback = timing, TempoFeedback = tempo };
                }
                else training = training with { HoldMs = args.GetProperty("holdMs").GetInt32(),
                    TempoMs = training.TempoMs is null ? null : args.GetProperty("tempoMs").GetInt32() };
                var updated = training.ToScript(script.Id, script.Name);
                Save(_active.WithLuaScript(updated));
                _notice = "Lua updated. Run scripts keeps its current state.";
                return updated;
            }
            case "trainerAssign":
            {
                RequireEditable();
                var pack = RequireTrainer(args.Text("key"));
                var script = TrainerScript(pack, args.Id());
                var control = args.EnumValue<ControlId>("control");
                var existing = _active.GetBinding(control);
                if (existing.Script != ScriptKind.Passthrough && existing.LuaScriptId != script.Id)
                    throw new InvalidOperationException("That input already has a mapping. Choose another input or change its mapping on Button mapping first.");
                if (control is ControlId.SmallLeft or ControlId.SmallRight or ControlId.LargeLeft or ControlId.LargeRight
                    && Runtime.Latest?.Input.IsPaddleInterfacePresent != true)
                    throw new InvalidOperationException("Paddle input is unavailable on the selected controller. Choose a button or connect a supported paddle controller.");
                var profile = _active with { Bindings = _active.Bindings.RemoveRange(_active.Bindings.Where(pair => pair.Value.LuaScriptId == script.Id).Select(pair => pair.Key)) };
                Save(profile.WithBinding(control, new(ScriptKind.Lua, true, true, null, script.Id)));
                _notice = "Action assigned. Start controller and enable Run scripts when ready to practice.";
                break;
            }
            case "packModelImport":
            {
                RequireEditable(); if (_packOperation is not null) throw new InvalidOperationException("Another game-pack operation is finishing.");
                using var packCancellation = new CancellationTokenSource(); _packOperation = packCancellation; int packRevision = _revision;
                try
                {
                    var selectedPack = FindPack(args.Text("key"));
                    var pack = await Task.Run(() => GamePackDefinition.Read(Path.Combine(selectedPack.DirectoryPath, "pack.json")), packCancellation.Token);
                    CheckRevision(packRevision); packCancellation.Token.ThrowIfCancellationRequested();
                    if (pack.ManifestSha256 != selectedPack.ManifestSha256) throw new InvalidDataException("The pack manifest changed. Re-import a new version before using its models.");
                    var asset = pack.Manifest.Assets.FirstOrDefault(asset => asset.Path == args.Text("path") && asset.Kind == GamePackAssetKind.VisionManifest)
                        ?? throw new InvalidDataException("Choose a declared model manifest from the pack.");
                    if (_importPackModel is null) throw new InvalidOperationException("Vision model import is unavailable.");
                    await _importPackModel(pack.ResourcePath(asset)); _notice = "Pack model imported into Remote Play. Existing validation/calibration gates still apply.";
                }
                finally { _packOperation = null; }
                break;
            }
            case "autoConnectSet":
                _store.SaveAutoConnect(args.Flag("enabled")); _autoConnect = args.Flag("enabled"); _autoConnectError = null;
                _notice = _autoConnect ? "The controller starts by itself the next time it connects." : "The controller starts only when you choose Start controller.";
                break;
            case "hideControllerSet":
                if (args.Flag("enabled") && !HidHideDriver.IsInstalled) throw new InvalidOperationException("Install HidHide to hide the controller from other apps.");
                _store.SaveHideController(args.Flag("enabled")); _hideController = args.Flag("enabled"); _hideError = null;
                _notice = _hideController ? "Studio hides the original controller from other apps while the controller is started." : "Other apps can use the original controller.";
                break;
            case "outputStart": await StartOutputAsync(); break;
            case "outputStop": StopOutput(); break;
            case "stopAll": await _stopAll(); break;
            case "scriptsSet":
                if (args.Flag("enabled")) { await StartControllerAsync(); break; }
                Runtime.SetScriptsEnabled(false);
                _notice = "Scripts are paused. Manual controller input still passes through.";
                break;
            case "profileSelect":
            {
                RequireEditable(); int revision = _revision;
                var loaded = _store.Load(args.Id());
                await EnsurePinAsync(loaded.GamePack, _lifetime.Token);
                CheckRevision(revision);
                SelectProfile(loaded); break;
            }
            case "profileCreate":
                RequireEditable();
                var created = StudioProfile.CreateDefault(args.Text("name", "New controller setup").Trim());
                _store.Save(created); SelectProfile(created); break;
            case "profileDuplicate":
                RequireEditable();
                var duplicate = _active with { Id = Guid.NewGuid(), Name = args.Text("name", _active.Name + " copy").Trim(), ScriptsEnabled = false };
                _store.Save(duplicate); SelectProfile(duplicate); break;
            case "profileRename": Save(_active with { Name = args.Text("name").Trim() }); break;
            case "profileDelete":
                RequireEditable();
                Guid deleteId = args.Id();
                if (_profiles.Count <= 1) throw new InvalidOperationException("Keep at least one controller setup.");
                if (!_profiles.Any(profile => profile.Id == deleteId)) throw new InvalidOperationException("That setup no longer exists.");
                if (_active.Id == deleteId) SelectProfile(_store.Load(_profiles.First(profile => profile.Id != deleteId).Id));
                _store.Delete(deleteId); RefreshProfiles(); _notice = "Controller setup deleted."; break;
            case "profileImport":
            {
                RequireEditable(); int revision = _revision;
                var picker = new FileOpenPicker(_owner); picker.FileTypeFilter.Add(".json");
                if (await picker.PickSingleFileAsync() is { } file)
                {
                    CheckRevision(revision);
                    var imported = _store.Import(file.Path);
                    await EnsurePinAsync(imported.GamePack, _lifetime.Token);
                    CheckRevision(revision);
                    SelectProfile(imported);
                }
                break;
            }
            case "profileExport":
            {
                var profile = _active;
                var picker = new FileSavePicker(_owner) { SuggestedFileName = "AccessRelay-Setup" };
                picker.FileTypeChoices.Add("Controller setup", [".json"]);
                if (await picker.PickSaveFileAsync() is { } file) _store.Export(profile, file.Path);
                _notice = "Controller setup export finished."; break;
            }
            case "bindingSave":
            {
                var control = args.EnumValue<ControlId>("control");
                var script = args.EnumValue<ScriptKind>("script");
                if (script is not (ScriptKind.Passthrough or ScriptKind.Lua or ScriptKind.PluginAction))
                    throw new InvalidDataException("Choose normal input, a Lua script, or an add-on action.");
                if (script == ScriptKind.PluginAction)
                {
                    string pluginId = args.Text("pluginId").Trim();
                    string pluginActionId = args.Text("pluginActionId").Trim();
                    if (!GamePackManifest.Identifier(pluginId, 60) || !GamePackManifest.Identifier(pluginActionId, 60))
                        throw new InvalidDataException("Choose a supported add-on action.");
                    var existingBinding = _active.GetBinding(control);
                    bool alreadySaved = existingBinding.Script == ScriptKind.PluginAction
                        && existingBinding.PluginId == pluginId && existingBinding.PluginActionId == pluginActionId;
                    bool exposed = _visionPlugins().Any(plugin => plugin.Id == pluginId && plugin.ControllerActions.Any(
                        item => item.Kind == PluginControllerActionKind.VisionTrigger && item.Id == pluginActionId));
                    if (!exposed && !alreadySaved)
                        throw new InvalidDataException("That add-on action is not currently installed.");
                    Save(_active.WithBinding(control, new(ScriptKind.PluginAction, args.Flag("enabled", true), false, null, null, pluginId, pluginActionId)));
                    _notice = ControlMap.Label(control) + " mapping saved."; break;
                }
                Guid? recordingId = Guid.TryParse(args.Text("recordingId"), out var rid) ? rid : null;
                Guid? luaId = Guid.TryParse(args.Text("luaScriptId"), out var lid) ? lid : null;
                var profile = script == ScriptKind.Lua && luaId is { } chosen ? BuiltInScripts.Include(_active, chosen) : _active;
                if (script == ScriptKind.Lua && luaId is { } pluginLuaId && !profile.LuaScripts.ContainsKey(pluginLuaId))
                {
                    var actionScript = ControllerActionResolver.Actions(_visionPlugins()).Select(item => item.Action)
                        .FirstOrDefault(item => item.Kind == PluginControllerActionKind.LuaScript && item.Script?.Id == pluginLuaId)?.Script;
                    if (actionScript is not null) profile = profile.WithLuaScript(actionScript);
                }
                Save(profile.WithBinding(control, new(script, args.Flag("enabled", true), args.Flag("consume"), recordingId, luaId)));
                _notice = ControlMap.Label(control) + " mapping saved."; break;
            }
            case "stickySave":
            {
                var controls = args.GetProperty("controls").Read<ControlId[]>();
                if (controls is null || controls.Length > 16 || controls.Any(control => !StickyButtons.Supports(control)))
                    throw new InvalidDataException("Choose gamepad buttons or triggers for sticky input.");
                Save(_active with { StickyControls = controls.ToImmutableHashSet() });
                _notice = "Sticky controls saved. Release the controls before pressing to latch.";
                break;
            }
            case "smoothingSave":
            {
                var settings = args.GetProperty("settings").Read<StickSmoothing>();
                settings.Validate(); Save(_active with { Smoothing = settings });
                _notice = "Stick smoothing saved. Stronger smoothing adds response delay.";
                break;
            }
            case "deadzoneSave":
            {
                double left = args.GetProperty("leftPercent").GetDouble(), right = args.GetProperty("rightPercent").GetDouble();
                var settings = new StickDeadzone(left, right);
                if (!settings.IsValid) throw new InvalidDataException("Choose a valid stick deadzone.");
                RequireNoTraining(); _store.SaveStickDeadzone(settings); Runtime.SetStickDeadzone(settings); _deadzone = settings;
                _notice = "Stick deadzones saved."; break;
            }
            case "recordStart":
            {
                RecordingChannels channels = RecordingChannels.None;
                if (args.TryGetProperty("channels", out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var item in list.EnumerateArray())
                    {
                        if (!Enum.TryParse<RecordingChannels>(item.GetString(), true, out var value) || !Enum.IsDefined(value))
                            throw new InvalidDataException("Choose supported recording controls.");
                        channels |= value;
                    }
                if (channels == RecordingChannels.None) throw new InvalidDataException("Choose at least one control to record.");
                await Runtime.StartRecordingAsync(channels, _lifetime.Token); _trainerRecording = null; _notice = "Recording physical controller input."; break;
            }
            case "recordStop": Runtime.StopRecording(); _notice = "Recording stopped. Save it or discard it."; break;
            case "recordDiscard": Runtime.DiscardRecording(); _trainerRecording = null; _notice = "Unsaved recording discarded."; break;
            case "recordSave":
            {
                var pending = Runtime.Recording.Pending ?? throw new InvalidOperationException("Record and stop controller input first.");
                var script = RecordedLua.Convert(pending with { Name = args.Text("name", "Recorded input").Trim() });
                Save(_active.WithLuaScript(script), allowPending: true);
                Runtime.DiscardRecording(); _trainerRecording = null; _notice = "Recording saved as a Lua script."; return script;
            }
            case "recordImport":
            case "luaImport":
            {
                RequireEditable(); int revision = _revision;
                var picker = new FileOpenPicker(_owner); picker.FileTypeFilter.Add(".lua"); picker.FileTypeFilter.Add(".json");
                if (await picker.PickSingleFileAsync() is not { } file) return null;
                CheckRevision(revision);
                using var stream = File.OpenRead(file.Path);
                if (stream.Length is <= 0 or > 2 * 1024 * 1024) throw new InvalidDataException("The script file is empty or too large.");
                LuaControllerScript script;
                if (Path.GetExtension(file.Path).Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    var recording = JsonSerializer.Deserialize<MacroRecording>(stream, DesktopJson.Options)
                        ?? throw new InvalidDataException("The recording file is invalid.");
                    script = RecordedLua.Convert(recording with { Id = Guid.NewGuid() });
                }
                else
                {
                    using var reader = new StreamReader(stream);
                    script = new(Guid.NewGuid(), Path.GetFileNameWithoutExtension(file.Path), await reader.ReadToEndAsync());
                }
                _ = new LuaControllerProgram(script); Save(_active.WithLuaScript(script)); return script;
            }
            case "luaExport":
            {
                var script = _active.LuaScripts.TryGetValue(args.Id(), out var found) ? found : throw new InvalidOperationException("Choose a saved Lua script.");
                var picker = new FileSavePicker(_owner) { SuggestedFileName = "AccessRelay-Script" };
                picker.FileTypeChoices.Add("Lua script", [".lua"]);
                if (await picker.PickSaveFileAsync() is { } file) await File.WriteAllTextAsync(file.Path, script.Source);
                break;
            }
            case "luaGet":
                return _active.LuaScripts.TryGetValue(args.Id(), out var existingLua) ? existingLua : throw new InvalidOperationException("That Lua script no longer exists.");
            case "luaNew": return LuaControllerScript.Create();
            case "luaValidate":
            {
                var candidate = new LuaControllerScript(Guid.NewGuid(), "Syntax check", args.Text("source"));
                _ = new LuaControllerProgram(candidate); return new { valid = true, message = "Lua syntax and controller APIs checked. Runtime behavior still needs testing." };
            }
            case "luaSave":
            {
                var source = args.GetProperty("script").Read<LuaControllerScript>();
                if (source.Id == Guid.Empty) source = source with { Id = Guid.NewGuid() };
                _ = new LuaControllerProgram(source); Save(_active.WithLuaScript(source));
                return new { message = _notice, id = source.Id, script = source };
            }
            case "luaDelete":
                if (!_active.LuaScripts.ContainsKey(args.Id())) throw new InvalidOperationException("That Lua script no longer exists.");
                Save(_active.WithoutLuaScript(args.Id())); break;
            case "packAction":
            default:
            {
                var plugin = _gamePlugins().FirstOrDefault(item => item.Id == _active.GamePack?.Id);
                var command = action == "packAction" ? args.Text("action") : plugin?.ResolveLegacyControllerAction(action);
                if (command is null) throw new InvalidOperationException("This controller action is not supported: " + action);
                if (plugin is null) throw new InvalidOperationException("This action requires a matching game pack setup.");
                var result = plugin.ApplyControllerAction(_active, command, args);
                Save(result.Profile); return result.Result;
            }
        }
        return new { message = _notice };
    }

    internal ControllerOutputRouter Output { get; }

    private async Task StartControllerAsync()
    {
        RequireNoTraining();
        await StartOutputAsync();
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireNoTraining();
        if (!Runtime.HasOutput) throw new InvalidOperationException("Controller output could not connect. Scripts remain paused.");
        Runtime.SetScriptsEnabled(true);
        _autoConnectError = null;
        _notice = "Controller output is connected and mapped scripts are enabled.";
    }

    /// <summary>True once for each new connection that should start the controller.</summary>
    internal bool AutoConnectDue()
    {
        if (_disposed || _runtime() is not { Latest: { } sample } runtime) return false;
        bool gamepadConnected = sample.Input.IsConnected &&
            (!runtime.SwitchesEnabled || sample.Input.PrimaryConnected || sample.Input.CompanionConnected);
        return _arrivals.Observe(_autoConnect, gamepadConnected, runtime.HasOutput || Output.On || Output.Opening,
            runtime.IsVisionTrainingRecording || runtime.Recording.IsRecording, Environment.TickCount64);
    }

    private string? HideError => (StudioRuntime.Experimental ? _nativeLostInput : _hidingPolicy.LostInput)
        ? "Studio stopped receiving the controller after hiding it, so it is visible to other apps again." : _hideError;

    // The desktop owns the recovery journal in both modes. In Experimental one
    // worker serializes changes and watches the actual controller even when the
    // dispatcher is blocked. The window timer remains the sole owner in Stable.
    private async Task WatchNativeIsolationAsync(CancellationToken stop)
    {
        bool restore = _isolation.NeedsRestore;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (restore) restore = !ChangeIsolation(_isolation.Release);
                    if (!restore) restore = !UpdateNativeIsolation(stop);
                }
                catch (Exception error)
                {
                    // A retired owner may disappear between obtaining it and
                    // reading its snapshot. Keep the journal until release works.
                    _hidingPolicy.Observe(false, false, null, Environment.TickCount64);
                    restore = !ChangeIsolation(_isolation.Release);
                    System.Diagnostics.Trace.TraceWarning("Controller isolation interrupted. {0}", error.GetType().Name);
                }
                await Task.Delay(restore ? 1000 : 500, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { ChangeIsolation(_isolation.Release); }
    }

    private bool UpdateNativeIsolation(CancellationToken stop)
    {
        var runtime = _runtime();
        var owner = _hideController ? runtime?.NativeEngine : null;
        var state = owner is null ? default : owner.Read(0, [], out _);
        bool valid = owner is not null && !state.Failed && runtime?.NativeEngine == owner
            && state.At > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(state.At).TotalSeconds < 2;
        bool live = valid && state.Live && state.RouteReady;
        Guid first = (state.Connected & 1) == 0 ? Guid.Empty : owner!.Settings.PrimaryContainer;
        Guid second = (state.Connected & 2) == 0 ? Guid.Empty : owner!.Settings.CompanionContainer;
        string? connection = state.Physical.Connected != 0 && (first != Guid.Empty || second != Guid.Empty)
            ? $"{state.Generation}|{state.Physical.DeviceEpoch}|{first}|{second}" : null;
        var step = _hidingPolicy.Observe(valid, live, connection, Environment.TickCount64);
        _nativeLostInput = _hidingPolicy.LostInput;
        if (step == IsolationStep.Release) return ChangeIsolation(_isolation.Release);
        if (step != IsolationStep.Hide || owner is null) return true;

        _hideError = null;
        if (ChangeIsolation(() =>
        {
            var devices = new[] { first, second }.Where(id => id != Guid.Empty).Distinct()
                .Select(PhysicalGamepadInventory.FindInstances).ToArray();
            if (devices.Length == 0 || devices.Any(list => list.Length == 0))
                throw new InvalidOperationException("A selected controller disappeared.");
            var current = owner.Read(0, [], out _);
            if (stop.IsCancellationRequested || !_hideController || runtime?.NativeEngine != owner
                || current.Failed || !current.Live || !current.RouteReady || current.Epoch != state.Epoch
                || current.Physical.DeviceEpoch != state.Physical.DeviceEpoch || current.Connected != state.Connected)
                throw new InvalidOperationException("The controller changed during setup.");
            _isolation.Hide([.. devices.SelectMany(list => list)]);
        })) return true;
        _hidingPolicy.Failed();
        return ChangeIsolation(_isolation.Release);
    }

    /// <summary>Hides or shows the physical controller to match controller output. Called regularly from the window thread.</summary>
    internal void UpdateHiding()
    {
        if (StudioRuntime.Experimental || _disposed || !_hiding.IsCompleted) return;
        var input = _runtime()?.Latest?.Input;
        Guid[] containers = input is null ? [] : [.. new[] { input.Value.Container, input.Value.CompanionContainer }.Where(id => id != Guid.Empty)];
        string? controller = input is { IsConnected: true } connected ? $"{connected.ConnectionVersion}|{string.Join('|', containers)}" : null;
        switch (_hidingPolicy.Observe(_hideController, _runtime()?.HasOutput == true, controller, Environment.TickCount64))
        {
            case IsolationStep.Hide:
                _hideError = null;
                _hiding = HideAsync(containers);
                break;
            case IsolationStep.Release:
                _hiding = Task.Run(() => ChangeIsolation(_isolation.Release));
                break;
        }
    }

    private async Task HideAsync(Guid[] containers)
    {
        if (!await Task.Run(() => ChangeIsolation(() => _isolation.Hide([.. containers.SelectMany(PhysicalGamepadInventory.FindInstances)]))))
            _hidingPolicy.Failed();
    }

    private bool ChangeIsolation(Action change)
    {
        try { change(); return true; }
        catch (Exception error) { _hideError = "The original controller could not be hidden or shown: " + error.Message; return false; }
    }

    internal async Task AutoStartAsync()
    {
        _autoConnectError = null;
        try { await StartControllerAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!_disposed) _notice = _autoConnectError = "The controller could not start by itself: " + error.Message;
        }
    }

    internal void UpdateOutput() { if (!_disposed) Output.Update(Environment.TickCount64); }

    internal async Task StartOutputAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _notice = "Connecting the controller…";
        await Output.StartAsync();
        ObjectDisposedException.ThrowIf(_disposed, this);
        _notice = "Controller output is connected.";
    }

    internal void StopOutput()
    {
        _packOperation?.Cancel();
        Output.Stop();
        _notice = "Controller output stopped.";
    }

    internal Task WaitForOutputAsync() => Output.Pending;
    private StudioRuntime Runtime => _runtime() ?? throw new InvalidOperationException("The controller engine is not available.");
    private GamePackDefinition FindPack(string key) => _packs.FirstOrDefault(pack => pack.Manifest.Id + "@" + pack.Manifest.Version == key)
        ?? throw new InvalidOperationException("Choose an installed game pack.");
    private GamePackDefinition RequireTrainer(string key)
    {
        var pack = FindPack(key);
        if (pack.Manifest.ControllerTrainer is null || _active.GamePack is not { } reference || reference.Id != pack.Manifest.Id
            || reference.Version != pack.Manifest.Version || reference.ManifestSha256 != pack.ManifestSha256)
            throw new InvalidOperationException("Create a controller profile from this trainer first.");
        return pack;
    }
    private static ControllerTrainingShot TrainingShot(GamePackDefinition pack, string shotId) => pack.Manifest.ControllerTrainer!.Shots.FirstOrDefault(shot => shot.Id == shotId)
        ?? throw new InvalidDataException("Choose an action from this trainer.");
    private LuaControllerScript TrainerScript(GamePackDefinition pack, Guid id)
    {
        if (!_active.LuaScripts.TryGetValue(id, out var script) || script.Training is not { } training || training.PackId != pack.Manifest.Id)
            throw new InvalidOperationException("Record a baseline for this action first.");
        _ = TrainingShot(pack, training.ShotId);
        if (!training.MatchesGeneratedSource(script.Source))
            throw new InvalidOperationException("This Lua source was edited outside the trainer. Record a new baseline to tune it without overwriting custom code.");
        return script;
    }
    private static object RecordingSummary(MacroRecording recording) => new
    { recording.Id, recording.Name, recording.DurationMs, recording.Channels, frameCount = recording.Frames.Length };

    private void Save(StudioProfile profile, bool allowPending = false)
    {
        RequireEditable(allowPending); profile = LuaProfileMigration.Convert(profile) with { ScriptsEnabled = _runtime()?.ScriptsEnabled == true };
        profile.Validate(); foreach (var script in profile.LuaScripts.Values) _ = new LuaControllerProgram(script);
        _store.SaveRecordingEdit(_persisted, profile);
        _runtime()?.Apply(ControllerActionResolver.Resolve(profile, _installedPlugins)); _active = _persisted = profile; _revision++;
        RefreshProfiles(); _notice = "Saved " + profile.Name + ".";
    }

    private void SelectProfile(StudioProfile profile)
    {
        RequireEditable(); var migrated = LuaProfileMigration.Convert(profile); if (!ReferenceEquals(migrated, profile)) _store.Save(migrated); profile = migrated; profile.Validate();
        _persisted = profile;
        _active = profile with { ScriptsEnabled = _runtime()?.ScriptsEnabled == true };
        _packOperation?.Cancel();
        _runtime()?.Apply(ControllerActionResolver.Resolve(_active, _installedPlugins)); _store.SaveSelectedId(profile.Id); _revision++;
        RefreshProfiles(); _notice = "Using " + profile.Name + ".";
    }

    private void RefreshProfiles() => _profiles = _store.LoadAll();
    private void RequireNoTraining()
    { if (_runtime()?.IsVisionTrainingRecording == true) throw new InvalidOperationException("Finish the gameplay training clip before changing controller processing."); }
    private void RequireEditable(bool allowPending = false)
    {
        RequireNoTraining();
        if (_runtime()?.Recording is { } recording && (recording.IsRecording || (!allowPending && recording.Pending is not null)))
            throw new InvalidOperationException("Finish and save or discard the recorded sequence before changing this setup.");
    }
    private void CheckRevision(int revision, bool requireEditable = true)
    { if (requireEditable) RequireEditable(); if (_disposed || _revision != revision) throw new InvalidOperationException("The selected setup changed while choosing a file. Try again."); }

    internal static string EnumName<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
    private static string ChannelLabel(RecordingChannels value) => value switch
    { RecordingChannels.All => "All controls", RecordingChannels.Buttons => "All buttons", _ => SplitLabel(value.ToString()) };
    private static string SplitLabel(string value) => System.Text.RegularExpressions.Regex.Replace(value, "(?<=[a-z])(?=[A-Z])", " ");
    public void SetVisible(bool visible) { }
    public DesktopMedia? ReadMedia(string path) => null;
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _lifetime.Cancel(); Output.Stop(); _packOperation?.Cancel(); _lifetime.Dispose();
        // Runs on the thread pool, so a pending change finishes first without needing this thread.
        // The record on disk covers a change that takes longer.
        Task.Run(async () => { await _hiding.ConfigureAwait(false); ChangeIsolation(_isolation.Release); }).Wait(TimeSpan.FromSeconds(3));
    }
}
