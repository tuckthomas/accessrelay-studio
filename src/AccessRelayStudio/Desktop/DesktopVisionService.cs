using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using Microsoft.UI;
using Microsoft.Windows.Storage.Pickers;

namespace AccessRelayStudio.Desktop;

/// <summary>Desktop presentation adapter. Capture, inference and controller arbitration remain in their native workers.</summary>
internal sealed partial class DesktopVisionService : IDesktopModule
{
    internal DesktopHistoryStore? History { get; init; }
    private HistoryContext? _historyContext;
    private sealed record PreviewImage(DesktopMedia Media, long Sequence, int SourceWidth, int SourceHeight, long CapturedAt, long SourceCaptureTicks, VisionRegionObservation? Tracking, VisionSignalObservation? Signal = null);
    private sealed record FrozenImage(string Token, PreviewImage Image, string SourceId, Guid ProfileId, string Fingerprint, VisionSettings Settings, VisionSettings? PreviousSettings = null, VisionSettings? AutomaticProposal = null);
    private Task? _areaDetection;
    private sealed record CalibrationProposal(string Token, VisionCalibrationImport Import, VisionCalibrationEstimate Estimate,
        VisionSettings Settings, string ManifestHash, VisionModelManifest Manifest, string SourceId, int Width, int Height);
    private readonly WindowId _owner;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private readonly Func<StudioRuntime?> _runtime;
    private readonly Func<StudioProfile> _activeProfile;
    private readonly Func<Task> _connectOutput;
    private readonly Func<IReadOnlyList<IVisionGamePlugin>> _plugins;
    private readonly InstalledGamePlugins? _installedPlugins;
    private IVisionGamePlugin? _plugin;
    private IVisionCaptureProfile? _profile => _plugin?.SelectedProfile;
    private readonly VisionSettingsStore _settingsStore = new(DesktopEnvironment.DataDirectory("Vision"));
    private readonly VisionModelLibrary _library = new(DesktopEnvironment.DataDirectory("VisionModels"));
    private readonly object _mediaGate = new();
    private readonly DesktopTrainingJob _trainingJob = new();
    private VisionSettings _settings = VisionSettings.Default;
    private Guid _settingsProfile;
    private CaptureSource[] _sources = [];
    private string _selectedSourceId = "", _lastObservedSourceId = "";
    private VisionModelLibraryEntry[] _models = [];
    private string[] _modelErrors = [];
    private bool _modelScanComplete, _visible, _disposed, _waitingToArm, _resumeAssistance, _tryRestoreWindowSource = true;
    private bool _startingAutopilot;
    private VisionSession? _session;
    private PreviewImage? _preview;
    private FrozenImage? _frozen;
    private DesktopVisionDataset? _review;
    private VisionPerformanceRun? _baseline;
    private CalibrationProposal? _calibration;
    private VisionPerformanceSnapshot? _performance;
    private LiveFeedbackOcr? _feedbackOcr;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _strokeCaptureHudTimer;
    private string _lastStrokeHudPhase = "", _lastStrokeHudOutcome = "";
    private int _lastStrokeHudCountdown = -1, _lastStrokeHudKept = -1, _lastStrokeHudDiscarded = -1;
    private bool _strokeHudCompletionNotified;
    private object? _lastOcrFeedback, _lastFinishedEntry;
    private (IVisionFeedbackSession Policy, VisionActionReceipt Receipt, object? Result, long Captured, double ProcessingMs)? _lastFinishedShot;
    private string? _feedbackActionKey;
    private volatile bool _poseOverlayDesired;
    private double? _sessionCorrection;
    private double? _sessionTempoCorrection;
    private readonly List<object> _ocrHistory = [];
    private static readonly string OcrHistoryPath = Path.Combine(DesktopEnvironment.DataDirectory("Vision") ?? AppContext.BaseDirectory, "ShotFeedbackHistory.jsonl");
    private readonly object _ocrGate = new();
    private string _notice = "Choose a capture source to preview gameplay.";
    private int _busy, _encodingPreview, _version;
    private long _sourcesRefreshedAt, _performanceRefreshedAt;
    private CancellationTokenSource _operation = new();
    private bool HasActiveClipRecording => _session?.TrainingSnapshot.IsRecording == true || _session?.DiagnosticSnapshot is { IsFinalized: false };
    internal bool HasActiveTrainingRecording => HasActiveClipRecording || HasActiveGameRecording;
    internal bool AssistantBusy => Volatile.Read(ref _busy) != 0 || _session?.IsStopping == true || _trainingJob.Running;
    internal (bool Running, bool ModelReady, bool CanArm, bool SourceStale) AssistantFacts =>
        (_session?.Status.Running == true, _session?.Status.ModelReady == true, _session?.Status.CanArm == true, _session?.Status.SourceStale == true);

    internal DesktopVisionService(WindowId owner, Func<StudioRuntime?> runtime, Func<StudioProfile> activeProfile,
        Func<Task> connectOutput, Func<IReadOnlyList<IVisionGamePlugin>> plugins, InstalledGamePlugins? installedPlugins = null,
        DesktopControllerService? controller = null)
    {
        _owner = owner; _runtime = runtime; _activeProfile = activeProfile; _connectOutput = connectOutput; _plugins = plugins; _installedPlugins = installedPlugins; _luaController = controller;
        if (controller is not null)
        {
            controller.Output.Console = AttachXboxController;
            controller.Output.NativeConsole = NativeXboxPeer;
            controller.Output.ConsoleSelected = () => _direct;
        }
        LoadSettings();
        if (!DesktopEnvironment.XboxUnavailable && _selection.RestoreDirect())
        {
            _direct = true;
            _signedIn = _xboxAccount.HasAccount;
        }
    }

    private bool _discoveryStarted;
    private int _modelScanRequest;
    internal void Prepare()
    {
        if (_discoveryStarted || _disposed) return;
        using var timing = BenchmarkTrace.Measure("vision.discover");
        RefreshSources();
        _discoveryStarted = true;
        _ = RefreshModelsAsync(background: true);
    }

    internal object HomeState() => new
    {
        status = GetStatus(), selectedSourceId = _selectedSourceId,
        selectedModelId = _models.FirstOrDefault(m => m.ManifestPath == _settings.ModelManifestPath) is { } selected ? ModelId(selected) : ""
    };

    // Installing never changes the implementation in use. Move to the active one once nothing runs on it.
    internal void AdoptInstalledPlugin()
    {
        if (_plugin is null || AssistantBusy || _session?.Status.Running == true) return;
        var installed = _plugins().FirstOrDefault(item => item.Id == _plugin.Id);
        if (!ReferenceEquals(installed, _plugin)) { _plugin = installed; _version++; LoadSettings(); RegisterHistory(); }
    }

    public object GetState()
    {
        AdoptInstalledPlugin();
        if (_profile is null && _settingsProfile != _activeProfile().Id) LoadSettings();
        var fingerprint = _profile?.ConfigurationFingerprint;
        if (_historyContext is { } context)
            _historyContext = context with { ProfileId = _profile?.Id.ToString(), ProfileRevision = fingerprint };
        var selectedModel = _models.FirstOrDefault(m => m.ManifestPath == _settings.ModelManifestPath);
        return new
        {
            plugins = _plugins().Select(plugin => new { plugin.Id, plugin.Name, plugin.OutputContract, movement = plugin is IVisionMovementPlugin, autopilot = plugin is IVisionAutopilotPlugin }), pluginErrors = _installedPlugins?.Errors ?? [], selectedPluginId = _plugin?.Id ?? "",
            profiles = _plugin?.Profiles.Select(profile => profile.ExportProfile()) ?? [],
            selectedProfile = _profile?.ExportProfile(), selectedFingerprint = fingerprint,
            xbox = XboxSnapshot(), sources = _sources.Select(s => new { id = SourceId(s), s.Title, s.ProcessId }), selectedSourceId = _selectedSourceId,
            settings = _settings, settingsProfileId = _settingsProfile, cameraViews = _plugin?.CameraViews ?? [], supportsProfileControls = true,
            supportsFeedbackTuning = true, supportsFeedbackPreferences = true,
            historyRevision = History is { CompareOnly: false } ? HistoryEvent.Revision : 0,
            assistance = _profile?.DescribeLiveAssistance(_settings),
            luaCalibration = LuaCalibrationSnapshot(),
            models = _models.Select(m => new { id = ModelId(m), name = m.DisplayName, version = m.ModelVersion,
                compatible = m.IsCompatible, evidenceAccepted = m.EvidenceAccepted, m.Status }),
            selectedModelId = selectedModel is null ? "" : ModelId(selectedModel), modelScanComplete = _modelScanComplete,
            modelErrors = _modelErrors, review = _review?.Snapshot(),
            trainingSetup = _trainingJob.Configuration, trainingJob = _trainingJob.Snapshot,
            calibration = _calibration is { } c ? new { token = c.Token, estimate = c.Estimate, procedure = c.Import.ProcedureVersion } : null,
            baseline = _baseline is { } b ? new { b.Label, b.CreatedAtUtc, b.Snapshot.ExecutionProvider } : null,
            status = GetStatus()
        };
    }

    public object GetStatus()
    {
        if (!_disposed && _direct && _selectedSourceId.Length != 0 && _xbox?.Peer is null)
        {
            InvalidateSource("");
        }
        if (!_disposed && !_direct && _visible && _session?.Status.Running != true &&
            (_sourcesRefreshedAt == 0 || Stopwatch.GetElapsedTime(_sourcesRefreshedAt).TotalSeconds >= 2)) RefreshSources();
        UpdatePreview();
        if (_session is not null && (_performanceRefreshedAt == 0 || Stopwatch.GetElapsedTime(_performanceRefreshedAt).TotalSeconds >= 1))
        { _performance = _session.Performance; _performanceRefreshedAt = Stopwatch.GetTimestamp(); }
        var output = _runtime()?.VisionStatus;
        if (_historyContext is { } context && History != null)
        {
            if (_session?.Status.Running != true || output == null)
                EndHistorySession();
            else
            {
                if (context.Generation != output.Value.SessionGeneration)
                    _historyContext = context with { Generation = output.Value.SessionGeneration };
                History.Sessions.Observe(_historyContext);
                ObserveVisionHistory();
            }
        }
        var preview = _direct ? null : Volatile.Read(ref _preview);
        VisionPerformanceComparison? comparison = _baseline is not null && _session is not null && _performance is { TotalFrames: > 0 }
            ? VisionPerformanceRuns.Compare(_baseline, new VisionPerformanceRun { Label = "Current observation", Snapshot = _performance }) : null;
        return new
        {
            notice = _notice, busy = Volatile.Read(ref _busy) != 0 || _areaDetection is { IsCompleted: false }, session = _session?.Status,
            xbox = XboxSnapshot(), sources = _sources.Select(source => new { id = SourceId(source), source.Title, source.ProcessId }),
            selectedSourceId = _selectedSourceId, captureLayoutConfirmed = _settings.TrainingCapture.Configured,
            stopping = _session?.IsStopping == true, output,
            movement = _runtime()?.MovementStatus,
            autopilot = _runtime()?.AutopilotStatus,
            guideControls = _session?.GuideProvider?.GuideControls,
            guides = _session?.Guides,
            controllerConnection = new { connected = ControllerReady,
                inputConnected = _runtime()?.Latest?.Input.IsConnected == true,
                message = _runtime()?.Latest?.OutputStatus ?? "Controller output is off." },
            training = _session?.TrainingSnapshot, diagnosticRecording = _session?.DiagnosticSnapshot,
            gameRecording = GameRecordingSnapshot(),
            diagnosticShotClips = _session?.UsesShotClips == true, performance = _performance, comparison,
            tracking = preview?.Tracking ?? _session?.Tracking,
            signal = _session?.Signal, lastAction = _runtime()?.LastVisionAction, lastAttempt = _runtime()?.LastVisionAttempt,
            streamTelemetry = _runtime()?.VisionStreamTelemetry,
            streamTelemetryReader = _session?.StreamTelemetryReaderStatus,
            ocrFeedback = DisplayedHistoryOwner == null || DisplayedHistoryOwner == _plugin?.Id ? Volatile.Read(ref _lastOcrFeedback) : null,
            ocrReaderStatus = _session?.Status.Running == true
                ? _nativeVision?.HasFeedback == true
                    ? "Native feedback reader active."
                    : _feedbackOcr?.Status ?? (_feedbackActionKey is null ? null : "This add-on has no feedback reader. Check Marketplace for an update.")
                : null,
            ocrEffectiveTimingMs = EffectiveCorrection(),
            ocrEffectiveTempoMs = EffectiveTempoCorrection(),
            ocrHistory = DisplayedHistoryOwner == null || DisplayedHistoryOwner == _plugin?.Id ? SnapshotOcrHistory() : [],
            history = VisibleHistory(),
            ocrHistoryPath = OcrHistoryPath,
            strokeCapture = _runtime()?.StrokeCaptureSnapshot(),
            luaCalibration = LuaCalibrationSnapshot(),
            captureProposal = AutomaticProposal(),
            trainingJob = _trainingJob.Snapshot,
            preview = preview is null ? null : new { url = "https://media.accessrelay.test/vision/preview?v=" + preview.Sequence,
                sequence = preview.Sequence, sourceWidth = preview.SourceWidth, sourceHeight = preview.SourceHeight, signal = preview.Signal }
        };
    }

    // Direct Xbox playback already presents the decoded stream in its own player.
    // Only a window source needs a second full-frame copy for the Studio preview.
    private bool PresentPreview => _visible && !_direct;

    public void SetVisible(bool visible)
    {
        _visible = visible && !_disposed;
        _session?.SetPreviewEnabled(PresentPreview);
    }

    // Only configuration survives a restart. Enabling movement always requires an explicit command.
    private JsonElement? MovementPreferences(string id)
    {
        var path = PreferenceFile($"movement-{id}.json");
        if (File.Exists(path)) return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
        return _plugins().FirstOrDefault(p => p.Id == id && p is IVisionMovementPlugin)?.EnablePlayerAssistance(_settings)
            ?? throw new InvalidOperationException("Set up the activation control in the movement add-on first.");
    }

    public async Task<object?> InvokeAsync(string action, JsonElement args)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (action is "streamHistory" or "streamPreview" or "streamApply" or "streamOpen")
            return DisplayedHistoryOwner == null ? await StreamHistoryAsync(action, args) : new { state = "badRequest", reason = "pluginId" };
        if (action is "historyDataset" or "historyBenchmarks") return await CatalogCommandAsync(action, args);
        if (action is "historyRecordings" or "historyCatalogRefresh")
            return DisplayedHistoryOwner == null ? await CatalogCommandAsync(action, args) : new { state = "badRequest", reason = "pluginId" };
        if (action.StartsWith("history", StringComparison.Ordinal)) return await HistoryCommandAsync(action, args);
        if (action == "movementConfigure")
        {
            var id = args.Text("id");
            if (_plugins().FirstOrDefault(p => p.Id == id) is not IVisionMovementPlugin provider)
                throw new InvalidOperationException("Choose an installed movement add-on.");
            var settings = args.GetProperty("settings");
            if (!Enum.TryParse<ControlId>(settings.Text("control"), out var control) || !Enum.IsDefined(control))
                throw new InvalidOperationException("Choose an activation control.");
            _ = provider.CreateMovementTracker(settings);
            var path = PreferenceFile($"movement-{id}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", settings.GetRawText());
            File.Move(path + ".tmp", path, overwrite: true);
            return null;
        }
        if (action == "movementSet")
        {
            var rt = _runtime();
            if (!args.Flag("enabled"))
            {
                if (_startingAutopilot) CancelOperation();
                rt?.ConfigureMovement(null);
                return null;
            }
            if (_startingAutopilot) throw new InvalidOperationException("Autopilot is starting.");
            if (rt is null || _session?.Status is not { Running: true, SourceStale: false, Frames: > 0 } || _session.IsStopping)
                throw new InvalidOperationException("Start live capture and wait for fresh frames.");
            var id = args.Text("id");
            if (_plugins().FirstOrDefault(p => p.Id == id) is not IVisionMovementPlugin provider)
                throw new InvalidOperationException("Choose an installed movement add-on.");
            if (!Enum.TryParse<ControlId>(args.Text("control"), out var control) || !Enum.IsDefined(control))
                throw new InvalidOperationException("Choose an activation control.");
            var models = provider.MovementModels;
            if (_profile?.PoseModels is { } selected && selected.PoseSha256 != models.PoseSha256)
                throw new InvalidOperationException("This capture profile uses a different pose model.");
            var root = _installedPlugins?.PoseDirectory(models.PoseSha256) ?? Path.Combine(AppContext.BaseDirectory, "CaptureModels", models.Id);
            if (!File.Exists(Path.Combine(root, "pose.onnx")))
                throw new InvalidOperationException("Install the shared pose model before enabling movement.");
            var settings = args.GetProperty("settings").Clone();
            _ = provider.CreateMovementTracker(settings);
            var binding = new VisionMovement.Binding(id, control, provider, settings, root);
            if (rt.UsesNativeEngine) await rt.StartNativeHoldAsync(_session, binding, _operation.Token);
            else rt.ConfigureMovement(binding);
            return rt.MovementStatus;
        }
        if ((action is "autopilotState" or "autopilotConfigure" or "autopilotResetProgress" ||
            action == "autopilotSet" && args.Flag("enabled")) &&
            _plugins().FirstOrDefault(p => p.Id == args.Text("id")) is IProfiledAutopilot profiled)
            profiled.SelectControllerProfile(_activeProfile().Id);
        if (action == "autopilotState")
        {
            var id = args.Text("id");
            if (_plugins().FirstOrDefault(p => p.Id == id) is not IVisionAutopilotPlugin provider)
                throw new InvalidOperationException("Choose an installed autopilot add-on.");
            return new { state = provider.ExportAutopilotState(), live = _runtime()?.AutopilotStatus };
        }
        if (action == "autopilotConfigure")
        {
            var id = args.Text("id");
            if (_plugins().FirstOrDefault(p => p.Id == id) is not IVisionAutopilotPlugin provider)
                throw new InvalidOperationException("Choose an installed autopilot add-on.");
            var settings = args.GetProperty("settings").Clone();
            var updated = provider.UpdateAutopilotSettings(settings);
            _runtime()?.ClearTerminalProgress(id);
            if (provider is IVisionGuideProvider) RefreshGuideProvider();
            return new { state = updated, live = _runtime()?.AutopilotStatus };
        }
        if (action == "autopilotResetProgress")
        {
            var id = args.Text("id");
            if (_plugins().FirstOrDefault(p => p.Id == id) is not IVisionAutopilotPlugin provider)
                throw new InvalidOperationException("Choose an installed autopilot add-on.");
            if (_runtime()?.Autopilot.Active != null)
                throw new InvalidOperationException("Stop Autopilot before resetting goal progress.");
            var updated = provider.ResetAutopilotProgress(args);
            _runtime()?.ClearTerminalProgress(id);
            return new { state = updated, live = _runtime()?.AutopilotStatus };
        }
        if (action == "autopilotSet" && !args.Flag("enabled"))
        {
            if (_startingAutopilot) CancelOperation();
            var rt = _runtime();
            rt?.StopAutopilot("Autopilot stopped by player.");
            return rt?.AutopilotStatus;
        }
        if (action == "xboxCancel")
        {
            if (_consoleCheck != null) _consoleCheck.Cancel();
            else CancelOperation();
            return null;
        }
        if (action.StartsWith("luaCalibration", StringComparison.Ordinal)) return InvokeLuaCalibration(action, args);
        if (action == "trainingCancel") { _trainingJob.Cancel(); return null; }
        // Stop never waits behind model import, native pickers or startup waits.
        if (action == "diagnosticStop")
        {
            _session?.StopDiagnosticRecording();
            if (_gameRecordingForDiagnostics) StopGameRecording();
            return null;
        }
        if (action.StartsWith("gameRecord", StringComparison.Ordinal) || action is "diagnosticList" or "diagnosticFolder" or "diagnosticOpen") return await InvokeGameRecordingAsync(action, args);
        if (action == "windowOverlaysSet") { SetWindowOverlays(args.Flag("enabled")); return null; }
        // Recording only observes the live session, so it never waits its turn behind another action.
        // The library never touches live view. A start waits for the game, so it must not hold up plugin selection.
        if (action == "accountLoad") return await LoadAccountAsync();
        if (action == "libraryLoad") return await LoadLibraryAsync(args.Flag("refresh"));
        if (action == "libraryPlay") return await PlayFromLibraryAsync(args.Text("id"), args.Flag("replace"));
        if (action == "strokeCaptureStart")
        {
            if (_session?.Status.Running != true)
                throw new InvalidOperationException("Start live gameplay capture before recording flicks.");
            if (!LiveFeedback)
                throw new InvalidOperationException("Shot feedback reader is not ready yet.");
            var rt = _runtime() ?? throw new InvalidOperationException("Connect a physical controller before recording flicks.");
            if (rt.Latest?.Input.IsConnected != true)
                throw new InvalidOperationException("Connect a physical controller before recording flicks.");
            if (rt.VisionStatus.Armed)
                throw new InvalidOperationException("Turn off live assistance before recording flicks.");
            int targetCount = Math.Clamp(args.Number("targetCount", 15), 1, 32);
            int existingCount = Math.Clamp(args.Number("existingCount", 0), 0, 32);
            int countdownSeconds = Math.Clamp(args.Number("countdownSeconds", 3), 0, 10);
            string profileId = args.Text("profileId");
            if (profileId.Length == 0 && _profile is { } prof) profileId = prof.Id.ToString();
            var snapshot = await rt.StartStrokeCaptureAsync(true, targetCount, existingCount, countdownSeconds, profileId, _operation.Token);
            StartStrokeCaptureHudTimer();
            return snapshot;
        }
        if (action == "strokeCaptureStop")
        {
            StopStrokeCaptureHudTimer(clearHud: true);
            return _runtime()?.StopStrokeCapture();
        }
        if (action == "strokeCaptureClear")
        {
            StopStrokeCaptureHudTimer(clearHud: true);
            return _runtime()?.ClearStrokeCapture();
        }
        if (action == "diagnosticStart") { await StartDiagnosticsAsync(args, _operation.Token); return null; }
        // Pausing never waits behind a profile change that is about to turn assistance back on.
        if ((action == "armedSet" && !args.Flag("armed")) ||
            (action == "playerControlSet" && args.Text("controlId") == "assistance" && !args.Flag("value")))
        {
            _resumeAssistance = false;
            if (_waitingToArm || _startingAutopilot) CancelOperation();
            _runtime()?.SetVisionArmed(false);
            _notice = "Live assistance is off.";
            return null;
        }
        if (action is "stop" or "recordStop")
        {
            CancelOperation();
            if (action == "recordStop") { _session?.StopTraining(); _notice = "Saving your clip. Keep the window open until it is saved."; }
            else
            {
                _runtime()?.StopAutopilot("Live view stopped.");
                _runtime()?.StopStrokeCapture();
                StopStrokeCaptureHudTimer(clearHud: true);
                _feedbackOcr?.Stop(); _session?.StopTraining(); _session?.Stop(); _runtime()?.SetVisionArmed(false); _runtime()?.PauseLuaCalibrationTrial(); _notice = "Live view stopped. Saved clip status is shown below.";
            }
            return null;
        }
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("Another vision action is finishing. Stop remains available.");
        int version = _version;
        CancellationToken cancellation = _operation.Token;
        try
        {
            if (action == "captureMode" || action.StartsWith("xbox", StringComparison.Ordinal))
            { await XboxActionAsync(action, args, cancellation); return null; }
            switch (action)
            {
                case "trainingConfigure":
                {
                    RequireStopped(); string kind = args.Text("kind"), path;
                    if (kind is "dataset" or "workspace") path = (await new FolderPicker(_owner).PickSingleFolderAsync())?.Path ?? "";
                    else if (kind == "python") { var picker = new FileOpenPicker(_owner); picker.FileTypeFilter.Add(".exe"); path = (await picker.PickSingleFileAsync())?.Path ?? ""; }
                    else throw new InvalidDataException("Choose a training data folder, output folder or Python interpreter.");
                    CheckOperation(version, cancellation); if (path.Length != 0) _trainingJob.Configure(kind, path); return null;
                }
                case "trainingStart":
                {
                    RequireStopped(); var plugin = RequirePlugin(); var profile = _profile ?? throw new InvalidOperationException("Choose the profile to train.");
                    int epochs = args.Number("epochs", 20); string device = args.Text("device", "cpu");
                    if (epochs is < 1 or > 200 || device is not ("cpu" or "cuda")) throw new InvalidDataException("Choose CPU/CUDA and 1–200 epochs.");
                    _trainingJob.Start(_installedPlugins?.WorkflowPath(plugin.Id) ?? throw new InvalidOperationException("This add-on has no installed training workflow."),
                        JsonSerializer.SerializeToElement(new { epochs, device, profile = profile.ExportProfile(), targetProvider = _settings.ExecutionProviderName,
                            _settings.MinimumConfidence, _settings.MaximumUncertaintyMs, _settings.MaximumFrameAgeMs }, DesktopJson.Options));
                    return null;
                }
                case "trainingOpenFolder":
                {
                    using var snapshot = JsonDocument.Parse(JsonSerializer.Serialize(_trainingJob.Snapshot, DesktopJson.Options));
                    string directory = snapshot.RootElement.GetProperty("directory").GetString() ?? "";
                    if (directory.Length != 0 && Directory.Exists(directory)) await Windows.System.Launcher.LaunchFolderPathAsync(directory); return null;
                }
                case "trainingImport":
                {
                    RequireStopped(); string path = _trainingJob.CandidateManifest;
                    if (_trainingJob.Running || !File.Exists(path)) throw new InvalidOperationException("Finish training before importing its candidate.");
                    var (manifest, _) = VisionModelManifest.Read(path);
                    var matching = RequirePlugin().Profiles.FirstOrDefault(profile => profile.AnimationProfile == manifest.AnimationProfile);
                    if (matching is null) throw new InvalidOperationException("Save the matching profile before importing this candidate.");
                    SelectProfile(matching.Id);
                    int importVersion = _version;
                    var candidate = await Task.Run(() => _library.Import(path, _settings, cancellation), cancellation);
                    CheckOperation(importVersion, cancellation); await RefreshModelsAsync();
                    _settings = _settings with { ModelManifestPath = candidate.ManifestPath, CorrectionMs = 0 }; SaveSettings();
                    _notice = "Trained candidate imported for observation. Hardware and release acceptance remain unverified."; return null;
                }
                case "pluginSelect":
                {
                    string pluginId = args.Text("id");
                    var plugin = pluginId.Length == 0 ? null : _plugins().FirstOrDefault(item => item.Id == pluginId)
                        ?? throw new InvalidOperationException("Choose an installed game add-on.");
                    await SelectPluginAsync(plugin);
                    return null;
                }
                case "sourceRefresh": RefreshSources(); return null;
                case "sourceSelect":
                    RequireStopped();
                    _tryRestoreWindowSource = false;
                    string sourceId = args.Text("id");
                    RefreshSources();
                    if (sourceId.Length != 0 && !_sources.Any(s => SourceId(s) == sourceId))
                        throw new InvalidOperationException("That window closed. Choose another capture source.");
                    if (_direct || sourceId != _selectedSourceId)
                    {
                        if (_direct)
                        {
                            await CancelDiscoveryAsync();
                            await DisconnectXboxAsync();
                            _direct = false;
                            _selection.RememberSource(false);
                            _notice = "";
                        }
                        InvalidateSource(sourceId); SaveSettings();
                    }
                    return null;
                case "profileSelect":
                {
                    var target = RequireSavedProfile(args.Id());
                    var (resume, resumeModel) = await PrepareRestartIfRunningAsync(
                        version, args.Flag("restart"), "Finish the recording before switching profiles.", cancellation);
                    RequireStopped();
                    await SelectAndResumeAsync(target, resume, resumeModel, cancellation);
                    return null;
                }
                case "profileSave":
                {
                    var plugin = RequirePlugin();
                    var draft = args.GetProperty("profile");
                    var expected = args.Text("expectedFingerprint");
                    if (_session?.TrainingSnapshot is { HasTake: true, IsFinalized: false })
                        throw new InvalidOperationException("Finish saving the current clip before saving the profile.");
                    if (_session?.IsStopping == true)
                    {
                        await WaitStoppedAsync(cancellation);
                        CheckOperation(version, cancellation);
                    }
                    // Capture owns the old profile's predictor. Pause just that session,
                    // leaving the player, controller connection and editor in place.
                    bool stopOnly = args.Flag("stopDetection") || (args.TryGetProperty("restart", out var restartArg) && restartArg.ValueKind is JsonValueKind.False);
                    bool resume = false, resumeModel = false;
                    if (stopOnly)
                        await StopSessionForSaveAsync(version, "Finish the recording before saving the profile.", cancellation);
                    else
                        (resume, resumeModel) = await PrepareRestartIfRunningAsync(
                            version, true, "Finish the recording before saving the profile.", cancellation);
                    RequireStopped();
                    IVisionCaptureProfile profile;
                    try
                    {
                        profile = args.TryGetProperty("controls", out var controls)
                            ? _settingsStore.SaveWithSettings(plugin, draft, expected, (saved, current) =>
                                ApplyProfileControls(saved, SettingsForProfile(saved, current), controls))
                            : plugin.SaveProfile(draft, expected);
                    }
                    catch
                    {
                        // A rejected draft stays open. Restore the previous preview
                        // without hiding the original validation error.
                        if (resume)
                        {
                            ResumeAfterSave(version, resumeModel, cancellation, saved: false);
                            await ResumeAssistanceAsync(cancellation);
                        }
                        throw;
                    }
                    SelectProfile(profile.Id); ClearPreview(); _calibration = null;
                    if (args.TryGetProperty("controls", out _) && (!resume || _runtime()?.UsesNativeEngine != true)) _runtime()?.ConfigureVision(_settings);
                    int selectedVersion = _version;
                    _notice = "Game add-on profile saved.";
                    await RefreshModelsAsync(background: true);
                    if (resume)
                    {
                        ResumeAfterSave(selectedVersion, resumeModel, cancellation, saved: true);
                        await ResumeAssistanceAsync(cancellation);
                    }
                    return profile.ExportProfile();
                }
                case "profileDuplicate":
                {
                    var duplicateSourceId = RequireSavedProfile(args.Id());
                    string name = args.Text("name").Trim();
                    if (name.Length == 0) throw new InvalidDataException("Enter a name for the new profile.");
                    var (resume, resumeModel) = await PrepareRestartIfRunningAsync(
                        version, args.Flag("restart"), "Finish the recording before duplicating a profile.", cancellation);
                    RequireStopped();
                    var copy = RequirePlugin().DuplicateProfile(duplicateSourceId, name);
                    var sourceSettings = duplicateSourceId == _settingsProfile ? _settings : _settingsStore.Load(duplicateSourceId);
                    _settingsStore.Save(copy.Id, sourceSettings);
                    bool resumed = await SelectAndResumeAsync(copy.Id, resume, resumeModel, cancellation);
                    _notice = "Profile duplicated with its calibrated timing." + (resumed ? "" : " " + _notice);
                    return copy.ExportProfile();
                }
                case "profileDelete":
                    await StopSessionForSaveAsync(version, "Finish the recording before deleting a profile.", cancellation);
                    RequireStopped();
                    var deleteId = args.Id(); bool selected = _profile?.Id == deleteId;
                    RequirePlugin().DeleteProfile(deleteId);
                    if (selected) { LoadSettings(); ClearPreview(); _calibration = null; }
                    await RefreshModelsAsync();
                    _notice = "Game add-on profile deleted. Recorded clips are unchanged."; return null;
                case "streamTelemetrySet":
                {
                    RequireStopped();
                    if (args.Id("profileId") != _settingsProfile)
                        throw new InvalidOperationException("The active profile changed. Review the stream settings again.");
                    var telemetry = args.GetProperty("streamTelemetry").Read<StreamTelemetrySettings>();
                    telemetry.Validate();
                    var updated = _settings with { StreamTelemetry = telemetry };
                    _settingsStore.Save(_settingsProfile, updated);
                    _settings = updated;
                    _version++;
                    _runtime()?.ConfigureVision(updated);
                    _notice = "Stream statistics settings saved.";
                    return null;
                }
                case "settingsSave":
                    RequireStopped();
                    var edited = args.GetProperty("settings").Read<VisionSettings>();
                    edited = edited with { ModelManifestPath = _settings.ModelManifestPath,
                        AnimationProfile = _settings.AnimationProfile, CameraView = _settings.CameraView };
                    edited.Validate();
                    if ((edited with { CorrectionMs = 0, TempoCorrectionMs = 0 }) != (_settings with { CorrectionMs = 0, TempoCorrectionMs = 0 }))
                        edited = edited with { CorrectionMs = 0, TempoCorrectionMs = 0 };
                    _settings = edited; _calibration = null; SaveSettings(); _version++;
                    await RefreshModelsAsync(); _notice = "Vision settings saved."; return null;
                case "settingsExport": return await ExportSettingsAsync();
                case "feedbackTuningSet":
                {
                    bool? enabled = args.TryGetProperty("enabled", out var toggle) ? toggle.GetBoolean() : null;
                    if (args.TryGetProperty("preferences", out var preferences) == enabled.HasValue)
                        throw new InvalidDataException("Send either the tuning toggle or feedback preferences.");
                    if (enabled == true) RequireAssistanceForTuning();
                    // Serialize the save with grading. A late result cannot race
                    // the snapshot, and no controller or capture restart is needed.
                    lock (_ocrGate)
                    {
                        if (_profile is not { } target || target.Id != args.Id("profileId") || target.Id != _settingsProfile)
                            throw new InvalidOperationException("The selected profile changed. Reopen it before saving.");
                        bool live = LiveFeedback;
                        if (live && _feedbackActionKey != args.Text("configurationKey"))
                            throw new InvalidOperationException("The active settings changed. Refresh the profile before saving.");
                        _settings = enabled is { } value
                            ? _settingsStore.SaveFeedbackTuning(target, _settings, value,
                                live ? _runtime()?.VisionStatus.SessionGeneration : null, _feedbackActionKey, _sessionCorrection)
                            : _settingsStore.SaveFeedbackPreferences(target, _settings, preferences);
                        if (live) NotifyFeedbackChanged();
                        _session?.SetPoseEnabled(target.IsPoseDetectionEnabled(_settings) ?? false);
                        _version++;
                        _notice = enabled switch
                        {
                            true => "Automatic timing adjustments are on.",
                            false => "Timing saved. Automatic adjustments are off.",
                            null => "Feedback preferences saved."
                        };
                    }
                    return null;
                }
                case "signalConfigure":
                {
                    bool stopOnly = args.Flag("stopDetection");
                    bool restart = !stopOnly && args.Flag("restart") && _session?.Status.Running == true;
                    if (args.Flag("controlsOnly"))
                    {
                        bool resumeControls = false, resumeControlsModel = false;
                        if (restart)
                            (resumeControls, resumeControlsModel) = await PrepareRestartIfRunningAsync(
                                version, true, "Finish the recording before changing profile controls.", cancellation);
                        else
                            await StopSessionForSaveAsync(version, "Finish the recording before changing profile controls.", cancellation);
                        RequireStopped();
                        var target = _profile ?? throw new InvalidOperationException("Choose a saved game profile first.");
                        if (target.Id != args.Id("profileId"))
                            throw new InvalidOperationException("The selected profile changed. Reopen it before saving.");
                        var editedControls = ApplyProfileControls(target, _settings, args);
                        target.ValidateLiveAssistance(editedControls);
                        _settingsStore.Save(target.Id, editedControls);
                        _settings = editedControls; _version++;
                        if (!resumeControls || _runtime()?.UsesNativeEngine != true) _runtime()?.ConfigureVision(_settings);
                        _notice = "Profile controls saved.";
                        if (resumeControls)
                        {
                            ResumeAfterSave(_version, resumeControlsModel, cancellation, saved: true);
                            await ResumeAssistanceAsync(cancellation);
                        }
                        return null;
                    }
                    var candidate = _settings with { PluginAssistance = (_profile ?? throw new InvalidOperationException("Choose a saved game profile first."))
                            .ConfigureLiveAssistance(_settings, args.GetProperty("configuration")),
                        PreprocessingBackend = VisionPreprocessingBackend.Cpu,
                        EstimatedVideoDelayMs = args.GetProperty("videoDelayMs").GetDouble(),
                        EstimatedInputDelayMs = args.GetProperty("inputDelayMs").GetDouble(),
                        CorrectionMs = args.GetProperty("correctionMs").GetDouble(),
                        TempoCorrectionMs = args.TryGetProperty("tempoCorrectionMs", out var tempoProp) && tempoProp.ValueKind == JsonValueKind.Number
                            ? tempoProp.GetDouble() : _settings.TempoCorrectionMs,
                        StreamTelemetry = args.TryGetProperty("streamTelemetry", out var streamStats)
                            ? streamStats.Deserialize<StreamTelemetrySettings>(DesktopJson.Options) ?? new() : _settings.StreamTelemetry,
                        MinimumConfidence = args.GetProperty("minimumConfidence").GetDouble(),
                        MaximumUncertaintyMs = args.GetProperty("maximumUncertaintyMs").GetDouble(),
                        ShootButton = args.GetProperty("shootButton").Read<ControlId>() };
                    candidate.Validate();
                    (_profile ?? throw new InvalidOperationException("Choose a saved game profile first.")).ValidateLiveAssistance(candidate);
                    bool resume = false;
                    if (restart)
                    {
                        (resume, _) = await PrepareRestartIfRunningAsync(
                            version, true, "Finish the recording before changing assistance settings.", cancellation);
                    }
                    else
                    {
                        await StopSessionForSaveAsync(version, "Finish the recording before changing assistance settings.", cancellation);
                    }
                    RequireStopped();
                    _settings = candidate; SaveSettings(resume); _version++;
                    if (resume) Start(loadModel: true);
                    _notice = "Settings saved. Assistance is off.";
                    if (resume) await ResumeAssistanceAsync(cancellation);
                    return null;
                }
                case "signalFeedback":
                {
                    if (_runtime()?.VisionStatus.Armed == true) throw new InvalidOperationException("Disable assistance before saving calibration feedback.");
                    var receipt = _runtime()?.LastVisionAttempt ?? throw new InvalidOperationException("Complete a calibration action first.");
                    if (receipt.Outcome != VisionActionOutcome.Completed || !receipt.EligibleForFeedback)
                        throw new InvalidOperationException("The latest attempt was cancelled or its output timing was not validated. Complete a new calibration action first.");
                    if ((args.TryGetProperty("receiptId", out var expectedId) && expectedId.GetInt64() != receipt.Id)
                        || (args.TryGetProperty("runId", out var expectedRun) && expectedRun.GetString() != receipt.RunId))
                        throw new InvalidOperationException("A newer attempt completed. Enter feedback for the latest attempt.");
                    var signal = _session?.Signal ?? throw new InvalidOperationException("No capture observation is available.");
                    var configuration = (_profile ?? throw new InvalidOperationException("Choose a saved game profile first."))
                        .ApplyLiveCalibration(_settings, args.GetProperty("feedback"), receipt, signal);
                    _settings = _settings with { PluginAssistance = configuration }; _settings.Validate();
                    // Persist the result without reconfiguring an active session. Its immutable predictor
                    // changes on the next explicit Start; saving feedback never starts or arms output.
                    _settingsStore.Save(_settingsProfile, _settings); _notice = "Calibration feedback saved."; return null;
                }
                case "settingsImport": return await ImportSettingsAsync(version, cancellation);
                case "modelRefresh": await RefreshModelsAsync(); return null;
                case "modelImport":
                {
                    RequireStopped(); var folder = await new FolderPicker(_owner).PickSingleFolderAsync();
                    CheckOperation(version, cancellation); if (folder is null) return null;
                    var context = _settings;
                    var model = await Task.Run(() => _library.Import(Path.Combine(folder.Path, "manifest.json"), context, cancellation), cancellation);
                    CheckOperation(version, cancellation);
                    await RefreshModelsAsync();
                    _settings = _settings with { ModelManifestPath = model.ManifestPath, CorrectionMs = 0, TempoCorrectionMs = 0 }; SaveSettings();
                    _notice = "Model package imported. " + model.Status; return null;
                }
                case "modelSelect":
                {
                    RequireStopped(); string id = args.Text("id");
                    var model = id.Length == 0 ? null : _models.FirstOrDefault(m => ModelId(m) == id)
                        ?? throw new InvalidOperationException("Import this model package before selecting it.");
                    _settings = _settings with { ModelManifestPath = model?.ManifestPath ?? "", CorrectionMs = 0, TempoCorrectionMs = 0 };
                    SaveSettings(); _calibration = null; return null;
                }
                case "start":
                {
                    bool loadModel = args.Flag("loadModel", true);
                    bool arm = args.Flag("armed", false);
                    Start(loadModel);
                    if (arm) await ArmWhenReadyAsync(cancellation);
                    return null;
                }
                case "connectOutput":
                    await _connectOutput();
                    if (_runtime() is { UsesNativeEngine: true } connecting) await connecting.WaitForNativeOutputAsync(cancellation);
                    if (_runtime()?.HasOutput != true || (_xbox?.Peer is not null && !ControllerReady)) throw new InvalidOperationException("Controller output did not connect. Check the controller page for the device error.");
                    _notice = "Controller output is connected.";
                    return new { connected = true, message = _notice };
                case "autopilotSet":
                    _startingAutopilot = true;
                    try { return await StartAutopilotAsync(args, cancellation); }
                    finally { _startingAutopilot = false; }
                case "armedSet":
                    await ArmWhenReadyAsync(cancellation);
                    return null;
                case "playerControlSet":
                    await ApplyPlayerControlAsync(args.Text("controlId"), args.GetProperty("value"), version, cancellation);
                    return null;
                case "detectAreas":
                    if (_areaDetection is { IsCompleted: false }) throw new InvalidOperationException("Capture area detection is already running.");
                    _areaDetection = DetectAreasForUiAsync(version, cancellation); return null;
                case "layoutCancel":
                {
                    FrozenImage? frozen; lock (_mediaGate) { frozen = _frozen; _frozen = null; }
                    if (frozen is { PreviousSettings: { } previous } && frozen.Settings == _settings && frozen.SourceId == _selectedSourceId && frozen.ProfileId == _profile?.Id)
                    { _settings = previous; SaveSettings(); }
                    return null;
                }
                case "freeze": return await FreezeAsync(version, cancellation, args.Flag("nextShot"));
                case "layoutSave": SaveLayout(args); await RefreshModelsAsync(); return null;
                case "recordStart": return await RecordAsync(version, cancellation);
                case "openDiagnosticFolder":
                {
                    string folder = _session?.DiagnosticSnapshot?.DirectoryPath ?? "";
                    if (folder.Length == 0 || !Directory.Exists(folder)) throw new InvalidOperationException("Record diagnostics first.");
                    await Windows.System.Launcher.LaunchFolderPathAsync(folder); return null;
                }
                case "reviewOpen": return await ReviewOpenAsync(args, version, cancellation);
                case "reviewSave":
                    if (_review is null || args.Text("token") != _review.Token) throw new InvalidOperationException("Open the clip before saving its review.");
                    _review.Save(args.GetProperty("labels").Read<DesktopVisionDataset.LabelDocument>());
                    _notice = "Reviewed labels saved with this clip.";
                    return _review.Snapshot();
                case "reviewClose": _review?.Dispose(); _review = null; return null;
                case "openClipFolder":
                    string clipFolder = _session?.TrainingSnapshot.DirectoryPath ?? "";
                    if (clipFolder.Length == 0 || !Directory.Exists(clipFolder)) throw new InvalidOperationException("Record a clip first.");
                    await Windows.System.Launcher.LaunchFolderPathAsync(clipFolder); return null;
                case "performanceSave": return await SavePerformanceAsync(args.Text("label", "Vision performance run"), version, cancellation);
                case "performanceLoad": return await LoadPerformanceAsync(version, cancellation);
                case "performanceClear": _baseline = null; return null;
                case "diagnosticsExport": return await ExportDiagnosticsAsync(version, cancellation);
                case "calibrationExport": return await ExportCalibrationAsync(version, cancellation);
                case "calibrationImport": return await ImportCalibrationAsync(version, cancellation);
                case "calibrationApply": return ApplyCalibration(args);
                case "calibrationCancel": _calibration = null; return null;
                default: throw new InvalidOperationException("This vision action is not supported.");
            }
        }
        finally
        {
            // A cancelled reference capture may have temporarily requested a full frame.
            if (action == "freeze") _session?.SetPreviewEnabled(PresentPreview);
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private async Task StartDiagnosticsAsync(JsonElement args, CancellationToken cancellation)
    {
        // Another action may be starting or restarting the session.
        long began = Stopwatch.GetTimestamp();
        while (_session?.Status.Running != true && Volatile.Read(ref _busy) != 0 && Stopwatch.GetElapsedTime(began).TotalSeconds < 10)
            await Task.Delay(25, cancellation);
        var session = _session ?? throw new InvalidOperationException("Start the preview before recording diagnostics.");
        string destination = DiagnosticRoot();
        // Shot clips keep working when the whole game cannot be saved, for example on a full drive.
        string gameProblem = "";
        bool startedGame = false;
        if (args.ValueKind == JsonValueKind.Object && args.Flag("wholeGame") && !HasActiveGameRecording)
            try { await StartGameRecordingAsync(args, forDiagnostics: true, cancellation: cancellation); startedGame = true; }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
            { gameProblem = " The whole game is not being recorded. " + error.Message; }
        var context = new { pluginId = _plugin?.Id, game = _plugin?.Name, profile = _profile?.ExportProfile(), source = SelectedSourceTitle,
            gameRecording = ActiveGameFolder };
        try { await session.StartDiagnosticRecordingAsync(destination, context, cancellation); }
        catch { if (startedGame) StopGameRecording(); throw; }
        _notice = (session.DiagnosticSnapshot?.Message ?? "Recording diagnostics.") + gameProblem;
    }

    private async Task SelectPluginAsync(IVisionGamePlugin? plugin)
    {
        RequireStopped();
        if (plugin == _plugin) return;
        _runtime()?.SetVisionArmed(false);
        _session?.Dispose(); _session = null; _review?.Dispose(); _review = null;
        _plugin = plugin; _version++; ClearPreview(); _calibration = null; _baseline = null; _performance = null;
        LoadSettings(); await RefreshModelsAsync();
        _notice = "";
    }

    private async Task<object> StartAutopilotAsync(JsonElement args, CancellationToken cancellation)
    {
        var rt = _runtime();
        if (rt is null || !ControllerReady)
            throw new InvalidOperationException("Connect controller output before starting Autopilot.");
        var id = args.Text("id");
        if (_plugins().FirstOrDefault(p => p.Id == id) is not IVisionAutopilotPlugin provider)
            throw new InvalidOperationException("Choose an installed autopilot add-on.");
        var models = provider.AutopilotModels;
        var root = _installedPlugins?.CaptureModelsDirectory(models) ?? Path.Combine(AppContext.BaseDirectory, "CaptureModels", models.Id);
        if (!File.Exists(SharedPoseStore.ForInference(root, models.PoseSha256))
            || !File.Exists(Path.Combine(root, "text-det.onnx"))
            || !File.Exists(Path.Combine(root, "text-rec.onnx")))
            throw new InvalidOperationException("Install the required capture models before enabling Autopilot.");
        var settings = args.TryGetProperty("settings", out var s)
            ? provider.UpdateAutopilotSettings(s.Clone())
            : provider.ExportAutopilotState();
        // Use the add-ons declared by this package, regardless of which workspace is open.
        var dependencies = _installedPlugins?.PrerequisitesFor(id) ?? [];
        var movement = dependencies.FirstOrDefault(p => p is IVisionMovementPlugin);
        if (movement != null)
        {
            var values = settings.Deserialize<Dictionary<string, JsonElement>>() ?? [];
            if (MovementPreferences(movement.Id) is { } preferences)
                values["movementSettings"] = preferences;
            settings = JsonSerializer.SerializeToElement(values);
        }
        var session = provider.CreateAutopilotSession(settings);
        var actions = rt.UsesNativeEngine ? null : AutopilotActions.Prepare(session, _activeProfile(), _plugins());
        var assistance = dependencies.FirstOrDefault(p => p.OutputContract != "none");
        if (assistance is not null && assistance != _plugin)
        {
            await StopSessionForSaveAsync(_version, "Finish recording before starting Autopilot.", cancellation);
            await SelectPluginAsync(assistance);
            cancellation.ThrowIfCancellationRequested();
        }
        if (!rt.VisionStatus.Armed)
            await PreparePlayerAssistanceAsync(cancellation);

        var capture = _session ?? throw new InvalidOperationException("Start gameplay capture before starting Autopilot.");
        if (rt.UsesNativeEngine) await rt.WaitForNativeOutputAsync(cancellation);
        await capture.WaitForArmReadinessAsync(cancellation, rt.UsesNativeEngine ? 10 : 3);
        cancellation.ThrowIfCancellationRequested();
        if (rt != _runtime() || capture != _session || capture.IsStopping || !ControllerReady)
            throw new InvalidOperationException("Capture or controller output changed during Autopilot startup.");
        var binding = new VisionAutopilot.Binding(id, provider, settings, root, models, actions, movement?.Id);
        if (rt.UsesNativeEngine) await rt.StartNativePilotAsync(capture, binding, session, cancellation);
        else await rt.StartAutopilotAsync(binding, session, cancellation);
        _notice = "Live assistance is on.";
        return rt.AutopilotStatus;
    }

    private async Task PreparePlayerAssistanceAsync(CancellationToken cancellation)
    {
        var plugin = RequirePlugin();
        var target = _profile ?? throw new InvalidOperationException("Choose a saved profile first.");
        using var predictor = target.CreateLivePredictor(_settings);
        var assisted = predictor is null ? plugin.EnablePlayerAssistance(_settings) : null;
        // A preview may have a predictor for observations without running release analysis.
        if (assisted is null && _session is { AnalysisEnabled: true, Status.Running: true, Status.ModelReady: true })
            return;

        await StopSessionForSaveAsync(_version, "Finish recording before enabling assistance.", cancellation);
        if (assisted is { } enabled)
        {
            _settings = _settings with { PluginAssistance = enabled };
            _version++;
        }
        Start(loadModel: true);
    }

    private async Task ApplyPlayerControlAsync(string controlId, JsonElement value, int version, CancellationToken cancellation)
    {
        switch (controlId)
        {
            case "profile":
            {
                if (value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var id))
                    throw new InvalidDataException("Choose a valid profile.");
                var target = RequireSavedProfile(id);
                if (target == _profile?.Id) return;
                var (resume, resumeModel) = await PrepareRestartIfRunningAsync(
                    version, _session?.Status.Running == true, "Finish the recording before switching profiles.", cancellation);
                RequireStopped();
                await SelectAndResumeAsync(target, resume, resumeModel, cancellation);
                return;
            }
            case "assistance":
            {
                bool arm = value.ValueKind is JsonValueKind.True;
                if (!arm)
                {
                    if (_waitingToArm) CancelOperation();
                    _runtime()?.SetVisionArmed(false);
                    _notice = "Live assistance is off.";
                    return;
                }
                await PreparePlayerAssistanceAsync(cancellation);
                await ArmWhenReadyAsync(cancellation);
                return;
            }
            case "autoTune":
            {
                bool enabled = value.ValueKind is JsonValueKind.True;
                if (enabled) RequireAssistanceForTuning();
                lock (_ocrGate)
                {
                    var target = _profile ?? throw new InvalidOperationException("Choose a saved profile first.");
                    bool live = LiveFeedback;
                    _settings = _settingsStore.SaveFeedbackTuning(target, _settings, enabled,
                        live ? _runtime()?.VisionStatus.SessionGeneration : null, _feedbackActionKey, _sessionCorrection);
                    if (live) NotifyFeedbackChanged();
                    _version++;
                }
                return;
            }
            default:
            {
                var plugin = RequirePlugin();
                var preferences = plugin.PreparePlayerControlPreferences(controlId, value)
                    ?? throw new InvalidDataException("This add-on control is not supported.");
                if (plugin.PlayerControlRequiresRestart(controlId))
                {
                    var (resume, resumeModel) = await PrepareRestartIfRunningAsync(
                        version, _session?.Status.Running == true, "Finish the recording before changing controls.", cancellation);
                    RequireStopped();
                    int savedVersion;
                    lock (_ocrGate)
                    {
                        var target = _profile ?? throw new InvalidOperationException("Choose a saved profile first.");
                        _settings = _settingsStore.SaveFeedbackPreferences(target, _settings, preferences);
                        _sessionCorrection = null;
                        _sessionTempoCorrection = null;
                        savedVersion = ++_version;
                    }
                    if (resume)
                    {
                        CheckOperation(savedVersion, cancellation);
                        Start(loadModel: resumeModel, resumingProfile: true);
                        await ResumeAssistanceAsync(cancellation);
                    }
                    return;
                }
                lock (_ocrGate)
                {
                    var target = _profile ?? throw new InvalidOperationException("Choose a saved profile first.");
                    bool live = LiveFeedback;
                    _settings = _settingsStore.SaveFeedbackPreferences(target, _settings, preferences);
                    if (live) NotifyFeedbackChanged();
                    _session?.SetPoseEnabled(target.IsPoseDetectionEnabled(_settings) ?? false);
                    _version++;
                }
                return;
            }
        }
    }

    private IVisionGamePlugin RequirePlugin() => _plugin ?? throw new InvalidOperationException("Choose a game add-on for this action.");
    internal string OfflineWorkflow(string role) => _installedPlugins?.WorkflowPath(RequirePlugin().Id, role)
        ?? throw new InvalidOperationException("Choose an installed training add-on.");
    private Guid RequireSavedProfile(Guid id) => RequirePlugin().Profiles.Any(profile => profile.Id == id)
        ? id : throw new InvalidOperationException("That profile is no longer available. Choose a saved profile.");

    private void RequireAssistanceForTuning()
    {
        if (_runtime()?.VisionStatus.Armed != true)
            throw new InvalidOperationException("Turn on auto-assistance before turning on auto-tuning.");
    }

    private async Task<bool> SelectAndResumeAsync(Guid id, bool resume, bool resumeModel, CancellationToken cancellation)
    {
        SelectProfile(id);
        int selectedVersion = _version;
        await RefreshModelsAsync();
        if (!resume) return true;
        // Stop can run while model files are being read. Never start a new
        // capture on behalf of a request the user already stopped.
        CheckOperation(selectedVersion, cancellation);
        Start(loadModel: resumeModel, resumingProfile: true);
        return await ResumeAssistanceAsync(cancellation);
    }

    // A profile change restarts detection, which turns assistance off. Turn it
    // back on only if it was on before and nobody paused or stopped it since.
    // Returns false when it should be on but could not be; the notice says why.
    private async Task<bool> ResumeAssistanceAsync(CancellationToken cancellation)
    {
        if (!_resumeAssistance) return true;
        try
        {
            // A failed restart already left its own notice.
            if (_session?.Status.Running != true) return false;
            if (_feedbackActionKey is null && _settings.ModelManifestPath.Length == 0)
                throw new InvalidOperationException("This profile is not set up for live assistance.");
            // The new profile may load its models first.
            await ArmWhenReadyAsync(cancellation, maximumSeconds: 10);
            return true;
        }
        catch (OperationCanceledException) { return true; }
        catch (InvalidOperationException error)
        {
            _notice = "Assistance could not turn back on. " + error.Message;
            return false;
        }
        finally { _resumeAssistance = false; }
    }

    private void ResumeAfterSave(int version, bool loadModel, CancellationToken cancellation, bool saved)
    {
        // Stop or a source change during the model scan takes precedence.
        if (_disposed || cancellation.IsCancellationRequested || version != _version) return;
        try { Start(loadModel, resumingProfile: true); }
        catch (Exception error)
        {
            // A disconnected source cannot undo a profile already written to disk.
            _notice = (saved ? "Profile saved. " : "") + "Could not resume preview. " + error.Message;
        }
    }

    private async Task StopSessionForSaveAsync(int version, string activeRecordingError, CancellationToken cancellation)
    {
        if (_runtime()?.VisionStatus.Armed == true)
            _runtime()?.SetVisionArmed(false);
        if (_session is not { } session || (!session.Status.Running && !session.IsStopping))
            return;
        if (session.IsRecordingTraining)
            throw new InvalidOperationException(activeRecordingError);
        if (session.DiagnosticSnapshot is { IsFinalized: false })
            throw new InvalidOperationException("Finish saving the diagnostic recording before changing its setup.");
        _feedbackOcr?.Stop();
        session.Stop();
        await WaitStoppedAsync(cancellation);
        CheckOperation(version, cancellation);
        await session.FinishDiagnosticRecordingAsync(cancellation);
        CheckOperation(version, cancellation);
    }

    private async Task<(bool Resume, bool ResumeModel)> PrepareRestartIfRunningAsync(int version, bool restartRequested,
        string activeRecordingError, CancellationToken cancellation)
    {
        _resumeAssistance = false;
        if (!restartRequested || _session?.Status.Running != true)
            return (false, false);
        if (_session.IsRecordingTraining)
            throw new InvalidOperationException(activeRecordingError);
        if (_session.DiagnosticSnapshot is { IsFinalized: false })
            throw new InvalidOperationException("Finish saving the diagnostic recording before changing its setup.");
        bool resumeModel = _session.Status.ModelReady;
        _resumeAssistance = _runtime()?.VisionStatus.Armed == true;
        if (_resumeAssistance) _runtime()?.SetVisionArmed(false);
        _session.Stop();
        await WaitStoppedAsync(cancellation);
        CheckOperation(version, cancellation);
        if (_session is { } stoppedSession)
            await stoppedSession.FinishDiagnosticRecordingAsync(cancellation);
        CheckOperation(version, cancellation);
        return (true, resumeModel);
    }

    private void SelectProfile(Guid id)
    {
        string? previous = _profile?.ConfigurationFingerprint;
        RequirePlugin().SelectProfile(id); LoadSettings();
        _runtime()?.StopStrokeCapture();
        _runtime()?.ClearStrokeCapture();
        StopStrokeCaptureHudTimer(clearHud: true);
        Volatile.Write(ref _lastOcrFeedback, null);
        if (previous != _profile?.ConfigurationFingerprint) { ClearPreview(); _calibration = null; }
        _version++;
    }
    private static VisionSettings ApplyProfileControls(IVisionCaptureProfile profile, VisionSettings current, JsonElement args)
    {
        // An edit to the input binding must not import another profile's timing
        // or replace the current model's preprocessing and calibration settings.
        var updated = current with
        {
            PluginAssistance = profile.ConfigureLiveAssistance(current, args.GetProperty("configuration")),
            ShootButton = args.GetProperty("shootButton").Read<ControlId>()
        };
        if (!current.PluginAssistance.HasValue && args.Flag("initialize"))
            updated = updated with
            {
                EstimatedVideoDelayMs = args.GetProperty("videoDelayMs").GetDouble(),
                EstimatedInputDelayMs = args.GetProperty("inputDelayMs").GetDouble(),
                MinimumConfidence = args.GetProperty("minimumConfidence").GetDouble(),
                MaximumUncertaintyMs = args.GetProperty("maximumUncertaintyMs").GetDouble()
            };
        return updated;
    }

    private static VisionSettings SettingsForProfile(IVisionCaptureProfile profile, VisionSettings loaded)
    {
        string animation = profile.AnimationProfile;
        if (loaded.CameraView != profile.CameraView)
            loaded = loaded with { TrainingCapture = loaded.TrainingCapture with { Configured = false } };
        if (loaded.AnimationProfile != animation) loaded = loaded with { ModelManifestPath = "", CorrectionMs = 0 };
        return loaded with { AnimationProfile = animation, CameraView = profile.CameraView };
    }

    private void LoadSettings()
    {
        _settingsProfile = _profile?.Id ?? _activeProfile().Id;
        var loaded = _settingsStore.Load(_settingsProfile);
        if (_profile is { } profile)
            loaded = SettingsForProfile(profile, loaded);
        else
            loaded = loaded with { AnimationProfile = "Default", CameraView = "", ModelManifestPath = "", CorrectionMs = 0,
                Crop = new VisionCrop(0, 0, 1, 1), TrainingCapture = new VisionTrainingCaptureSettings() };
        _settings = loaded;
    }
    private void SaveSettings(bool resuming = false)
    {
        _settings.Validate();
        _settingsStore.Save(_settingsProfile, _settings);
        var runtime = _runtime();
        if (!resuming || runtime?.UsesNativeEngine != true) runtime?.ConfigureVision(_settings);
    }
    private Task<VisionModelLibrarySnapshot> DiscoverModelsAsync(VisionSettings context) => Task.Run(() =>
    {
#if STUDIO_PLAYBACK_FIXTURE
        PlaybackFixture.WaitForModelScan();
#endif
        return _library.Discover(context);
    });
    private async Task RefreshModelsAsync(bool background = false)
    {
        int request = ++_modelScanRequest;
        try
        {
            while (!_disposed && request == _modelScanRequest)
            {
                var context = _settings;
                var found = await DiscoverModelsAsync(context);
                if (_disposed || request != _modelScanRequest) return;
                // Source identity and live timing corrections do not change model
                // compatibility. Only repeat validation if its actual inputs changed.
                if (found.Models.Count != 0 && !VisionModelLibrary.SameCriteria(context, _settings)) continue;
                _models = found.Models.ToArray(); _modelErrors = found.Errors.ToArray(); _modelScanComplete = true;
                return;
            }
        }
        catch (Exception) when (background)
        {
            if (_disposed || request != _modelScanRequest) return;
            _modelErrors = ["The model library could not be read. Use Refresh models to try again."];
            _modelScanComplete = true;
        }
    }
    private static string SourceId(CaptureSource source) => source.Hwnd.ToInt64().ToString("x") + "-" + source.ProcessId;
    private static string ModelId(VisionModelLibraryEntry model) => Path.GetFileName(Path.GetDirectoryName(model.ManifestPath))!;
    private CaptureSource SelectedSource() => _sources.FirstOrDefault(s => SourceId(s) == _selectedSourceId)
        ?? throw new InvalidOperationException("Choose a gameplay window.");
    private string WindowSourceKey(CaptureSource source)
    {
        string process;
        try { using var owner = Process.GetProcessById(checked((int)source.ProcessId)); process = owner.ProcessName; }
        catch (ArgumentException) { process = source.ProcessId.ToString(); }
        catch (InvalidOperationException) { process = source.ProcessId.ToString(); }
        catch (System.ComponentModel.Win32Exception) { process = source.ProcessId.ToString(); }
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(process + "\n" + source.Title)));
    }
    private string WindowSourceKey(string id)
    {
        var source = _sources.FirstOrDefault(s => SourceId(s) == id);
        return source is null ? "" : WindowSourceKey(source);
    }

    private void RefreshSources()
    {
        _sourcesRefreshedAt = Stopwatch.GetTimestamp();
        var sources = RemotePlayCapture.EnumerateWindows().ToArray();
        if (!_direct && _selectedSourceId.Length != 0 && !sources.Any(s => SourceId(s) == _selectedSourceId))
        {
            _version++; _selectedSourceId = ""; _calibration = null; ClearPreview(); _tryRestoreWindowSource = false;
            _settings = _settings with { TrainingCapture = _settings.TrainingCapture with { Configured = false } };
            _notice = "The selected window closed. Choose the window showing Remote Play.";
        }
        else if (_tryRestoreWindowSource && !_direct && _selectedSourceId.Length == 0 && _settings.CaptureSourceKey.Length > 0)
        {
            var match = sources.FirstOrDefault(s => WindowSourceKey(s) == _settings.CaptureSourceKey);
            if (match is not null)
            {
                _selectedSourceId = SourceId(match);
                _tryRestoreWindowSource = false;
                _notice = "";
            }
        }
        _sources = sources;
    }
    private void RequireStopped()
    {
        if (_session?.DiagnosticSnapshot is { IsFinalized: false })
            throw new InvalidOperationException("Finish saving the diagnostic recording before changing its setup.");
        if (_session?.TrainingSnapshot is { HasTake: true, IsFinalized: false })
            throw new InvalidOperationException("Finish saving the current clip before changing its setup.");
        if (_session?.Status.Running == true || _session?.IsStopping == true)
            throw new InvalidOperationException("Stop live view before changing its add-on, profile, source, model or timing settings.");
    }
    internal void RequirePluginIdle()
    {
        RequireStopped();
        if (AssistantBusy) throw new InvalidOperationException("Finish the active vision operation before installing a game implementation.");
    }
    private async Task ArmWhenReadyAsync(CancellationToken cancellation, double maximumSeconds = 3)
    {
        var session = _session ?? throw new InvalidOperationException("Start gameplay capture before enabling assistance.");
        var controller = _runtime() ?? throw new InvalidOperationException("The controller is unavailable.");
        _waitingToArm = true;
        try
        {
            if (controller.UsesNativeEngine) await controller.WaitForNativeOutputAsync(cancellation);
            if (!ControllerReady) throw new InvalidOperationException("Connect controller output before enabling assistance.");
            await session.WaitForArmReadinessAsync(cancellation,
                controller.UsesNativeEngine ? Math.Max(10, maximumSeconds) : maximumSeconds);
            cancellation.ThrowIfCancellationRequested();
            if (controller != _runtime() || session != _session || session.IsStopping || !ControllerReady ||
                !controller.SetVisionArmed(true)) throw new InvalidOperationException(controller.VisionStatus.Message);
            if (controller.UsesNativeEngine) await controller.WaitForNativeArmAsync(cancellation);
            _notice = "Live assistance is on.";
        }
        finally { _waitingToArm = false; }
    }

    private void EndHistorySession()
    {
        EndVisionHistory();
        _historyContext = null;
        History?.Sessions.End();
    }

    private void Start(bool loadModel, bool resumingProfile = false)
    {
        if (_trainingJob.Running) throw new InvalidOperationException("Stop the offline training job before starting gameplay capture.");
        RequireStopped(); RefreshSources();
        var peer = _direct ? _xbox?.Peer ?? throw new InvalidOperationException("Connect to the Xbox first.") : null;
        var source = _direct ? null : SelectedSource();
        _settings = _settings with { CaptureSourceKey = _direct ? DirectSourceId : WindowSourceKey(_selectedSourceId) };
        var predictor = _profile?.CreateLivePredictor(_settings);
        // Probe once and transfer that predictor to the session. An untrained
        // profile may still resume the preview without enabling analysis.
        if (resumingProfile && predictor is null && _settings.ModelManifestPath.Length == 0) loadModel = false;
        if (loadModel && predictor is null)
        {
            var plugin = RequirePlugin();
            if (_settings.TrainingCapture.EvidenceMode == VisionEvidenceMode.SceneFirst)
                throw new InvalidOperationException("Scene-first capture collects tracking data. A validated player tracker and tracked model input are required before live release analysis.");
            if (_profile is null) throw new InvalidOperationException("Choose a game add-on profile before starting analysis.");
            if (_settings.ModelManifestPath.Length == 0) throw new InvalidOperationException("Choose a model before starting analysis.");
            var (manifest, _) = VisionModelManifest.Read(_settings.ModelManifestPath);
            bool anchored = _settings.TrainingCapture.EvidenceMode is VisionEvidenceMode.Anchored or VisionEvidenceMode.Automatic;
            string regionPolicy = _settings.TrainingCapture.EvidenceMode switch { VisionEvidenceMode.Automatic => "identity-pose-v1", VisionEvidenceMode.Anchored => "visual-anchors-v1", _ => "fixed-region-v1" };
            if (manifest.InputRegionPolicy != regionPolicy) throw new InvalidDataException("The model's input-region policy differs from the configured capture anchors.");
            if (anchored && !_settings.TrainingCapture.Configured) throw new InvalidOperationException("Acquire the capture anchors before starting the tracked model.");
            if (anchored && _settings.PreprocessingBackend != VisionPreprocessingBackend.Cpu)
                throw new InvalidOperationException("Tracked crops currently require CPU image preparation. CUDA model inference remains available.");
            if (manifest.OutputContract != plugin.OutputContract) throw new InvalidDataException("The model does not match this game add-on's vision contract.");
        }
        _feedbackOcr?.Dispose(); _feedbackOcr = null;
        _sessionCorrection = null;
        _sessionTempoCorrection = null;
        _feedbackActionKey = predictor?.Action.ConfigurationKey;
        var captureSettings = _settings.WithActiveFeedback(EffectiveCorrection(), EffectiveTempoCorrection());
        Volatile.Write(ref _lastOcrFeedback, null);
        var runtime = _runtime() ?? throw new InvalidOperationException("The controller engine is unavailable.");
        SaveSettings(resuming: true);
        ClearPreview();
        var poseProfile = _profile;
        var poseModels = poseProfile?.PoseModels;
        var poseRoot = _installedPlugins is not null && _plugin is { } activePlugin ? _installedPlugins.ModelDirectory(activePlugin.Id) : null;
        bool poseEnabled = (predictor as IVisionPosePredictor)?.PoseDetectionEnabled ??
            poseProfile?.IsPoseDetectionEnabled(_settings) ?? false;
        _session ??= new VisionSession(runtime); _session.SetPreviewEnabled(PresentPreview);
        _session.PosePolicy = PosePolicy(captureSettings.ExecutionProvider);
        ApplyObjectPolicy(captureSettings.ExecutionProvider);
        _session.PosePluginId = _plugin?.Id;
        RefreshGuideProvider();
        _session.IsPriorityOcrBusy = () => _feedbackOcr?.IsGradingShot == true;
        _session.SetPoseOverlayActive(_poseOverlayDesired);
        var captureProvider = _settings.ExecutionProvider;
        if (runtime.UsesNativeEngine)
        {
            using (predictor)
            {
                if (peer != null && peer is not RustMediaPeer)
                    throw new InvalidOperationException("Experimental needs the Rust Xbox media backend. Reconnect before starting capture.");
                var evidence = captureSettings.TrainingCapture.EvidenceMode;
                bool track = predictor is null && evidence is VisionEvidenceMode.Anchored or VisionEvidenceMode.Automatic;
                bool grading = loadModel && predictor is not null && poseProfile is INativeLiveProfile;
                var feedbackModels = grading && _plugin is not null ? _installedPlugins?.FeedbackModels(_plugin.Id) : null;
                if (grading && feedbackModels is null)
                    throw new InvalidOperationException("Install the matching native feedback model assets before starting analysis.");
                var mode = loadModel ? EngineVisionMode.Live : track ? EngineVisionMode.Acquisition : EngineVisionMode.CaptureOnly;
                var plan = new EngineVisionPlan(mode, _plugin?.Id, Root: poseRoot, Models: poseModels,
                    Pose: _session.PosePolicy, Objects: _session.ObjectPolicy, Overlay: _poseOverlayDesired,
                    EnablePose: poseEnabled, TrackPlayer: track, Feedback: grading, OnHistory: AcceptEngineHistory,
                    FeedbackModels: feedbackModels, FeedbackRoot: poseRoot, Installed: _installedPlugins, Guides: _session.GuideProvider);
                _session.StartNative(peer as RustMediaPeer, source, poseProfile, captureSettings, predictor, plan,
                    owner => { lock (_ocrGate) { _nativeVision = owner; _nativeLastEntry = null; } });
            }
        }
        else try
        {
            var tracker = predictor is null ? _profile?.CreateRegionTracker(_settings,
                models => CaptureAnalysis(models, captureProvider, _session.PosePolicy)) : null;
            var sceneAnalyzer = poseProfile?.CreateSceneAnalyzer(_settings);
            if (peer is not null) _session.StartDirect(peer, captureSettings, loadModel, tracker, predictor, poseRoot, poseModels, poseEnabled, sceneAnalyzer);
            else _session.Start(source!.Hwnd, captureSettings, loadModel, tracker, predictor, poseRoot, poseModels, poseEnabled, sceneAnalyzer);
        }
        catch { predictor?.Dispose(); throw; }
        if (History != null)
        {
            EndHistorySession();
            _historyContext = new(runtime.HistoryRunId, runtime.VisionStatus.SessionGeneration, _plugin?.Name,
                _plugin?.Id, _installedPlugins?.VersionOf(_plugin), BuildInfo.Version, poseProfile?.Id.ToString(),
                poseProfile?.ConfigurationFingerprint, _feedbackActionKey,
                (_plugin as IHistoryPlugin)?.HistoryMode(_settings), ActiveHistoryConnection,
                (_plugin as IHistoryPlugin)?.HistoryGameBuild(_settings), (_plugin as IHistoryPlugin)?.HistoryModelHash(_settings));
            History.Sessions.Observe(_historyContext);
            ObserveVisionHistory();
        }
        if (!runtime.UsesNativeEngine && loadModel && predictor is not null) StartFeedbackOcr(_session, runtime);
        _capturedWindow = source?.Hwnd ?? 0;
        ShowGameOverlay();
        _lastObservedSourceId = _selectedSourceId;
        _notice = loadModel && (predictor is not null || _settings.ModelManifestPath.Length != 0)
            ? "Preparing live analysis. Assistance stays off until you turn it on."
            : "Preview is live. Frames are not being saved.";
    }
    private void UpdatePreview(bool force = false)
    {
        if (_disposed || (!force && !PresentPreview) || _session is null || Volatile.Read(ref _encodingPreview) != 0) return;
        if (_session.TakePreview() is not { } preview) return;
        if (Interlocked.CompareExchange(ref _encodingPreview, 1, 0) != 0) { preview.Dispose(); return; }
        int version = _version;
        _ = Task.Run(() =>
        {
            using (preview)
            {
                try
                {
                    var media = DesktopVisionBitmap.Encode(preview.Pixels, preview.Width, preview.Height, preview.Stride);
                    lock (_mediaGate)
                        if (!_disposed && version == _version)
                            Volatile.Write(ref _preview, new(media, preview.Sequence, preview.Width, preview.Height, Stopwatch.GetTimestamp(), preview.CaptureTicks, preview.Tracking, preview.Signal));
                }
                finally { Interlocked.Exchange(ref _encodingPreview, 0); }
            }
        });
    }
    private void ClearPreview() { lock (_mediaGate) { Volatile.Write(ref _preview, null); _frozen = null; } }
    private object? AutomaticProposal()
    {
        lock (_mediaGate)
        {
            if (_frozen is not { AutomaticProposal: { } proposal } frozen) return null;
            return new { automatic = true, token = frozen.Token, url = "https://media.accessrelay.test/vision/frozen/" + frozen.Token,
                sourceWidth = frozen.Image.SourceWidth, sourceHeight = frozen.Image.SourceHeight, sequence = frozen.Image.Sequence,
                player = proposal.Crop, layout = proposal.TrainingCapture, tracking = frozen.Image.Tracking };
        }
    }
    private async Task DetectAreasForUiAsync(int version, CancellationToken cancellation)
    {
        try { await DetectAreasAsync(version, cancellation); }
        catch (OperationCanceledException) { if (!_disposed) _notice = "Capture area detection stopped."; }
        catch (Exception error) { if (!_disposed) _notice = (_session?.TrainingSnapshot is { IsComplete: true } ? "Calibration clip saved. " : "") + error.Message; }
    }
    private async Task<object> DetectAreasAsync(int version, CancellationToken cancellation)
    {
        RequireStopped(); var profile = _profile ?? throw new InvalidOperationException("Select a saved profile before detecting capture regions.");
        if (!Path.IsPathFullyQualified(_trainingJob.Configuration.WorkspaceRoot)) throw new InvalidOperationException("Choose the model output folder before detecting capture areas.");
        if (!Path.IsPathFullyQualified(_trainingJob.Configuration.DatasetRoot)) throw new InvalidOperationException("Choose the training data folder before detecting capture areas.");
        var previous = _settings; bool proposed = false;
        _settings = profile.PrepareAutomaticCapture(_settings); var acquisitionSettings = _settings;
        string diagnostics = Path.Combine(_trainingJob.Configuration.WorkspaceRoot, "acquisition-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        var savedPhases = new HashSet<string>(StringComparer.Ordinal);
        bool calibrationStarted = false, playerAcquired = false;
        long shotStartedAt = 0;
        long lastReferenceAt = 0, lastReferenceSequence = -1;
        int referenceCount = 0;
        try
        {
            Start(loadModel: false); _session!.SetPreviewEnabled(true);
            _notice = _plugin?.AcquisitionInstructions ?? "Return to gameplay and perform one action to capture the calibration clip.";
            long began = Stopwatch.GetTimestamp(); PreviewImage? image, detected = null;
            while (true)
            {
                CheckOperation(version, cancellation); _session.SetPreviewEnabled(true); UpdatePreview(force: true);
                image = Volatile.Read(ref _preview);
                if (image is not null && image.Sequence != lastReferenceSequence
                    && (lastReferenceAt == 0 || Stopwatch.GetElapsedTime(lastReferenceAt).TotalMilliseconds >= 400))
                {
                    // Retain the entire setup interval even if the input trigger or a region detector misses.
                    string reference = Path.Combine(diagnostics, "frames", (referenceCount++ % 300).ToString("D4"));
                    var retained = image;
                    await Task.Run(() => { Directory.CreateDirectory(Path.GetDirectoryName(reference)!);
                        File.WriteAllBytes(reference + ".bmp", retained.Media.Bytes);
                        File.WriteAllBytes(reference + ".json", JsonSerializer.SerializeToUtf8Bytes(new { retained.Sequence, retained.SourceCaptureTicks,
                            retained.SourceWidth, retained.SourceHeight, retained.Tracking }, DesktopJson.Options)); }, cancellation);
                    lastReferenceAt = Stopwatch.GetTimestamp(); lastReferenceSequence = image.Sequence;
                }
                playerAcquired |= _session.Tracking is { Valid: true, Identity: not null };
                if (!calibrationStarted && _session.Status is { CaptureWidth: > 0, CaptureHeight: > 0 } source)
                {
                    ControllerState? physical = _runtime()?.Latest?.Input is { IsConnected: true } connected ? connected.State : null;
                    if (profile.CalibrationTriggered(physical, _session.Tracking))
                    {
                        var calibration = profile.PrepareCalibrationCapture(_settings, source.CaptureWidth, source.CaptureHeight);
                        await _session.StartTrainingAsync(_trainingJob.Configuration.DatasetRoot, profile, SelectedSourceTitle, cancellation, calibration);
                        calibrationStarted = true;
                        shotStartedAt = Stopwatch.GetTimestamp();
                        _notice = "Saving the full calibration clip, including the attempt and feedback, while detecting capture areas.";
                    }
                }
                if (image?.Tracking is { } snapshot)
                {
                    string phase = snapshot.AcquisitionComplete ? "complete" : snapshot.Feedback is not null ? "feedback" : snapshot.MeterDetected ? "meter" : snapshot.Valid ? "identity" : "acquiring";
                    if (savedPhases.Add(phase))
                        await Task.Run(() => { Directory.CreateDirectory(diagnostics);
                            File.WriteAllBytes(Path.Combine(diagnostics, phase + ".bmp"), image.Media.Bytes);
                            File.WriteAllBytes(Path.Combine(diagnostics, phase + ".json"), JsonSerializer.SerializeToUtf8Bytes(snapshot, DesktopJson.Options)); }, cancellation);
                }
                // Freeze an actual observed meter, never a cached projection after pose changes.
                // Keep that exact image while the full calibration clip finishes saving.
                if (detected is null && image?.Tracking is { Valid: true, AcquisitionComplete: true } observation
                    && (!profile.UsesSupervisionOverlay || observation.MeterDetected)
                    && Stopwatch.GetElapsedTime(image.CapturedAt).TotalSeconds < 1) detected = image;
                if (detected is not null && _session.TrainingSnapshot is not { IsRecording: true }) { image = detected; break; }
                if (_session.Status.CaptureFailed) throw new InvalidOperationException(_session.Status.Message);
                // Keep an acquired subject while waiting for the requested action.
                // Stop/profile/source changes still cancel; references rotate in 300 slots.
                if ((!playerAcquired && Stopwatch.GetElapsedTime(began).TotalSeconds >= 120
                    || calibrationStarted && Stopwatch.GetElapsedTime(shotStartedAt).TotalSeconds >= 30)
                    && _session.TrainingSnapshot is not { IsRecording: true })
                    throw new InvalidOperationException("Capture areas were not all detected. " + (_session.Tracking?.Message ?? "Keep the source visible and check the tracking settings."));
                await Task.Delay(40, cancellation);
            }
            _session.StopTraining(); _session.Stop(); await WaitStoppedAsync(cancellation); CheckOperation(version, cancellation);
            var proposal = profile.CompleteAutomaticCapture(_settings, image.Tracking!, image.SourceWidth, image.SourceHeight);
            var frozen = new FrozenImage(Guid.NewGuid().ToString("N"), image, _selectedSourceId, profile.Id, profile.ConfigurationFingerprint, _settings, previous, proposal);
            lock (_mediaGate) _frozen = frozen;
            proposed = true; _notice = _plugin?.ReviewInstructions ?? "Review the detected capture regions.";
            return new { automatic = true, token = frozen.Token, url = "https://media.accessrelay.test/vision/frozen/" + frozen.Token,
                sourceWidth = image.SourceWidth, sourceHeight = image.SourceHeight, sequence = image.Sequence,
                player = proposal.Crop, layout = proposal.TrainingCapture, tracking = image.Tracking };
        }
        finally
        {
            if (!proposed)
            {
                _session?.StopTraining(); _session?.Stop(); await WaitStoppedAsync(CancellationToken.None);
                if (!_disposed && _settings == acquisitionSettings && _profile?.Id == profile.Id) { _settings = previous; SaveSettings(); }
            }
        }
    }
    private async Task<object> FreezeAsync(int version, CancellationToken cancellation, bool nextShot = false)
    {
        if (_profile is null) throw new InvalidOperationException("Choose a game add-on profile before marking training areas.");
        if (_session?.TrainingSnapshot is { HasTake: true, IsFinalized: false })
            throw new InvalidOperationException("Finish the current clip before changing its capture areas.");
        if (_session?.Status.Running != true) Start(loadModel: false);
        _session!.SetPreviewEnabled(true);
        long minimumCapture = 0;
        if (nextShot)
        {
            long waiting = Stopwatch.GetTimestamp(); bool neutral = false;
            _notice = _plugin?.ReferenceInstructions ?? "Return to gameplay. Waiting for fresh physical input to save a reference frame.";
            while (true)
            {
                CheckOperation(version, cancellation); _session.SetPreviewEnabled(true); UpdatePreview(force: true);
                var input = _runtime()?.Latest?.Input;
                if (input is not { IsConnected: true } connected) throw new InvalidOperationException("Connect the physical controller before capturing an action reference.");
                bool pressed = _profile.ReferenceTriggered(connected.State);
                if (!pressed) neutral = true;
                if (neutral && pressed) { minimumCapture = Stopwatch.GetTimestamp() + (long)(_profile.ReferenceDelayMs * Stopwatch.Frequency / 1000d); break; }
                if (Stopwatch.GetElapsedTime(waiting).TotalSeconds > 20) throw new InvalidOperationException("No new input arrived. Try capture setup again when ready.");
                await Task.Delay(16, cancellation);
            }
        }
        long began = Stopwatch.GetTimestamp();
        PreviewImage? image;
        while ((image = Volatile.Read(ref _preview)) is null || image.SourceCaptureTicks < minimumCapture || Stopwatch.GetElapsedTime(image.CapturedAt).TotalSeconds > 1)
        {
            CheckOperation(version, cancellation); _session.SetPreviewEnabled(true); UpdatePreview(force: true);
            if (_session.Status.CaptureFailed || Stopwatch.GetElapsedTime(began).TotalSeconds > 4)
                throw new InvalidOperationException("No fresh gameplay preview arrived. Restore the selected window and try again.");
            await Task.Delay(40, cancellation);
        }
        CheckOperation(version, cancellation);
        _runtime()?.SetVisionArmed(false); _session.Stop();
        await WaitStoppedAsync(cancellation);
        var frozen = new FrozenImage(Guid.NewGuid().ToString("N"), image, _selectedSourceId, _profile.Id,
            _profile.ConfigurationFingerprint, _settings);
        lock (_mediaGate) _frozen = frozen;
        _notice = "Preview paused. Mark the game add-on capture areas, then save the layout.";
        return new { token = frozen.Token, url = "https://media.accessrelay.test/vision/frozen/" + frozen.Token,
            sourceWidth = image.SourceWidth, sourceHeight = image.SourceHeight, sequence = image.Sequence,
            player = _settings.Crop, layout = _settings.TrainingCapture };
    }
    private object SaveLayout(JsonElement args)
    {
        RequireStopped(); FrozenImage frozen;
        lock (_mediaGate) frozen = _frozen ?? throw new InvalidOperationException("Open capture area setup on a fresh preview first.");
        if (args.Text("token") != frozen.Token || frozen.SourceId != _selectedSourceId || _profile is null ||
            frozen.ProfileId != _profile.Id || frozen.Fingerprint != _profile.ConfigurationFingerprint || frozen.Settings != _settings)
            throw new InvalidOperationException("The capture context changed. Open a fresh preview to mark the areas again.");
        var layout = args.GetProperty("layout").Read<VisionTrainingCaptureSettings>() with
        { Configured = true, SourceWidth = frozen.Image.SourceWidth, SourceHeight = frozen.Image.SourceHeight };
        var crop = layout.EvidenceMode == VisionEvidenceMode.SceneFirst ? layout.GameplayRegion : args.GetProperty("player").Read<VisionCrop>();
        crop.Validate(); layout = _profile.ConfigureCapture(layout, frozen.Image.Media.Bytes); _profile.ValidateCapture(layout);
        if (!VisionTrainingCaptureSettings.Contains(layout.GameplayRegion, crop))
            throw new InvalidDataException("Keep the player area inside the gameplay area.");
        _settings = _settings with { Crop = crop, TrainingCapture = layout, CorrectionMs = 0 }; SaveSettings(); _calibration = null;
        _notice = "Capture areas saved.";
        return null!;
    }
    private async Task<object?> RecordAsync(int version, CancellationToken cancellation)
    {
        var profile = _profile ?? throw new InvalidOperationException("Choose a game add-on profile first.");
        profile.ValidateCapture(_settings.TrainingCapture);
        var runtime = _runtime() ?? throw new InvalidOperationException("The controller engine is unavailable.");
        if (runtime.ScriptsEnabled || runtime.Recording.IsRecording)
            throw new InvalidOperationException("Turn off macro scripts and finish macro recording before collecting manual gameplay clips.");
        if (_session?.TrainingSnapshot is { HasTake: true, IsFinalized: false })
            throw new InvalidOperationException("Wait for the current clip to finish saving.");
        var settings = _settings; string sourceId = _selectedSourceId;
        string folderPath = _trainingJob.Configuration.DatasetRoot;
        if (folderPath.Length == 0)
        {
            var folder = await new FolderPicker(_owner).PickSingleFolderAsync();
            CheckOperation(version, cancellation); if (folder is null) return null;
            folderPath = folder.Path;
        }
        if (_settings != settings || _profile?.ConfigurationFingerprint != profile.ConfigurationFingerprint || sourceId != _selectedSourceId)
            throw new InvalidOperationException("The add-on profile or source changed while selecting a folder. Review the setup and try again.");
        RefreshSources(); var source = _direct ? null : SelectedSource();
        if (_session?.Status.Running != true) Start(loadModel: false);
        if (source is not null && !SetForegroundWindow(source.Hwnd))
            throw new InvalidOperationException("The gameplay window could not receive focus. Return to Studio and start the recording again.");
        _notice = "Waiting for the gameplay capture size to settle.";
        long began = Stopwatch.GetTimestamp(), stableAt = began, initialFrames = _session!.Status.Frames;
        int width = 0, height = 0;
        while (true)
        {
            CheckOperation(version, cancellation);
            var captured = _session.Status;
            if (!captured.Running || captured.CaptureFailed || Stopwatch.GetElapsedTime(began).TotalSeconds > 4)
                throw new InvalidOperationException("The gameplay capture did not settle. Keep its window at a stable size before recording.");
            if (captured.CaptureWidth != width || captured.CaptureHeight != height)
            { width = captured.CaptureWidth; height = captured.CaptureHeight; stableAt = Stopwatch.GetTimestamp(); }
            if (width > 0 && height > 0 && captured.Frames >= initialFrames + 3 && Stopwatch.GetElapsedTime(stableAt).TotalMilliseconds >= 500)
                break;
            await Task.Delay(40, cancellation);
        }
        CheckOperation(version, cancellation);
        await _session.StartTrainingAsync(folderPath, profile, SelectedSourceTitle, cancellation);
        _notice = "Recording up to 10 seconds in the selected gameplay window.";
        return null;
    }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);
    private async Task<object?> ReviewOpenAsync(JsonElement args, int version, CancellationToken cancellation)
    {
        string? folder = null;
        if (args.Flag("latest"))
        {
            var latest = _session?.TrainingSnapshot;
            if (latest is not { IsFinalized: true, IsComplete: true }) throw new InvalidOperationException("Wait for a completed saved clip before opening its review.");
            folder = latest.Value.DirectoryPath;
        }
        else folder = (await new FolderPicker(_owner).PickSingleFolderAsync())?.Path;
        CheckOperation(version, cancellation); if (folder is null) return null;
        string? preparationError = null;
        using (var raw = await Task.Run(() => new DesktopVisionDataset(folder), cancellation))
        {
            if (raw.RequiresPlayerPreparation)
            {
                var profile = _profile ?? throw new InvalidOperationException("Choose the player profile used for this clip before preparing its training regions.");
                var settings = _settings;
                _session?.Stop(); await WaitStoppedAsync(cancellation); CheckOperation(version, cancellation);
                _notice = "Preparing player and HUD regions from the saved gameplay.";
                try
                {
                    folder = await Task.Run(() => VisionTrainingPreparation.Prepare(folder, profile, settings, cancellation,
                        (done, total) => _notice = $"Preparing player and HUD regions: {done * 100 / total}%.",
                        models => CaptureAnalysis(models, settings.ExecutionProvider, PosePolicy(settings.ExecutionProvider))), cancellation);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                { preparationError = "The raw gameplay is available for review. Player-region preparation failed: " + error.Message; }
                CheckOperation(version, cancellation);
            }
        }
        var dataset = await Task.Run(() => new DesktopVisionDataset(folder), cancellation);
        try { CheckOperation(version, cancellation); }
        catch { dataset.Dispose(); throw; }
        var previous = _review; _review = dataset; previous?.Dispose(); _notice = preparationError ?? "Clip opened. Review each attempt and its feedback on the shared timeline.";
        return dataset.Snapshot();
    }
    private async Task<object?> SavePerformanceAsync(string label, int version, CancellationToken cancellation)
    {
        var run = _session?.SavePerformanceRun(label) ?? throw new InvalidOperationException("Start a preview before saving performance measurements.");
        var picker = SavePicker("AccessRelay-Vision-Performance", "Performance run");
        var file = await picker.PickSaveFileAsync(); CheckOperation(version, cancellation); if (file is null) return null;
        await Task.Run(() => VisionPerformanceRuns.Write(file.Path, run), cancellation);
        _notice = "Performance run saved. It measures the PC pipeline, not Xbox frame age or receipt."; return null;
    }
    private async Task<object?> LoadPerformanceAsync(int version, CancellationToken cancellation)
    {
        var file = await OpenJsonPicker().PickSingleFileAsync(); CheckOperation(version, cancellation); if (file is null) return null;
        _baseline = await Task.Run(() => VisionPerformanceRuns.Read(file.Path), cancellation);
        _notice = "Performance baseline loaded. Matching configuration and 100 model decisions per run are required for comparison."; return null;
    }
    private async Task<object?> ExportDiagnosticsAsync(int version, CancellationToken cancellation)
    {
        if (_session is null) throw new InvalidOperationException("Start a preview before exporting diagnostics.");
        var file = await SavePicker("AccessRelay-Vision-Diagnostics", "Vision diagnostics").PickSaveFileAsync();
        CheckOperation(version, cancellation); if (file is null) return null;
        await Task.Run(() => _session.ExportDiagnostics(file.Path), cancellation); _notice = "Vision diagnostics exported."; return null;
    }
    private (VisionSessionStatus Source, VisionModelManifest Manifest, string Hash) CalibrationContext()
    {
        RequireStopped(); var source = _session?.Status;
        if (source is not { CaptureWidth: > 0, CaptureHeight: > 0 } || _selectedSourceId != _lastObservedSourceId)
            throw new InvalidOperationException("Preview the selected source, then stop it before measuring calibration.");
        var (manifest, hash) = VisionModelManifest.Read(_settings.ModelManifestPath);
        if (manifest.AnimationProfile != _settings.AnimationProfile ||
            (_settings.CameraView.Length != 0 && manifest.CameraConfiguration != _settings.CameraView))
            throw new InvalidDataException("Choose the model for this player and camera first.");
        return (source.Value, manifest, hash);
    }
    internal async Task ImportGamePackModelAsync(string path)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) throw new InvalidOperationException("Another vision action is finishing. Try again shortly.");
        int version = _version; CancellationToken cancellation = _operation.Token;
        try
        {
            RequireStopped(); var context = _settings;
            var model = await Task.Run(() => _library.Import(path, context, cancellation), cancellation);
            CheckOperation(version, cancellation); await RefreshModelsAsync();
            _settings = _settings with { ModelManifestPath = model.ManifestPath, CorrectionMs = 0 }; SaveSettings(); _calibration = null;
            _notice = "Pack model imported. " + model.Status;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }
    private async Task<object?> ExportCalibrationAsync(int version, CancellationToken cancellation)
    {
        var (source, manifest, hash) = CalibrationContext();
        var template = new VisionCalibrationImport
        {
            ModelManifestHash = hash, AnimationProfile = _settings.AnimationProfile, GameVersion = manifest.GameVersion,
            CameraConfiguration = manifest.CameraConfiguration, ExecutionProvider = _settings.ExecutionProviderName,
            CaptureWidth = source.CaptureWidth, CaptureHeight = source.CaptureHeight, Crop = _settings.Crop,
            PreviousCorrectionMs = _settings.CorrectionMs, EstimatedVideoDelayMs = _settings.EstimatedVideoDelayMs,
            EstimatedInputDelayMs = _settings.EstimatedInputDelayMs
        };
        var file = await SavePicker("AccessRelay-Measured-Calibration", "Measured calibration").PickSaveFileAsync();
        CheckOperation(version, cancellation); if (file is null) return null;
        await File.WriteAllTextAsync(file.Path, JsonSerializer.Serialize(template, VisionModelManifest.Json), cancellation);
        _notice = "Calibration template exported. Add reviewed measured millisecond errors; early/late feedback alone is insufficient."; return null;
    }
    private async Task<object?> ImportCalibrationAsync(int version, CancellationToken cancellation)
    {
        var (source, manifest, hash) = CalibrationContext();
        var file = await OpenJsonPicker().PickSingleFileAsync(); CheckOperation(version, cancellation); if (file is null) return null;
        var imported = JsonSerializer.Deserialize<VisionCalibrationImport>(
            await Task.Run(() => VisionModelManifest.ReadBounded(file.Path, 256 * 1024), cancellation), VisionModelManifest.Json)
            ?? throw new InvalidDataException("The measured calibration file is empty.");
        imported.ValidateContext(hash, manifest, _settings, source.CaptureWidth, source.CaptureHeight);
        var estimate = VisionCalibration.Estimate(imported.Attempts, _settings.CorrectionMs);
        _calibration = new(Guid.NewGuid().ToString("N"), imported, estimate, _settings, hash, manifest,
            _selectedSourceId, source.CaptureWidth, source.CaptureHeight);
        _notice = "Measured calibration is ready for your review."; return new { token = _calibration.Token, estimate };
    }
    private object? ApplyCalibration(JsonElement args)
    {
        RequireStopped(); var proposal = _calibration ?? throw new InvalidOperationException("Import measured calibration first.");
        if (args.Text("token") != proposal.Token || proposal.Settings != _settings || proposal.SourceId != _selectedSourceId)
            throw new InvalidOperationException("Calibration context changed. Import the measurements again.");
        var (_, currentHash) = VisionModelManifest.Read(_settings.ModelManifestPath);
        if (currentHash != proposal.ManifestHash) throw new InvalidDataException("The selected model changed since calibration review.");
        _settings = _settings with { CorrectionMs = proposal.Estimate.RecommendedCorrectionMs }; SaveSettings();
        string directory = DesktopEnvironment.DataDirectory("Calibration") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AccessRelayStudio", "Vision", "Calibration");
        VisionCalibration.Save(Path.Combine(directory, _settingsProfile.ToString("N") + ".json"), new VisionCalibrationRecord
        {
            ModelManifestHash = proposal.ManifestHash, AnimationProfile = _settings.AnimationProfile,
            GameVersion = proposal.Manifest.GameVersion, CameraConfiguration = proposal.Manifest.CameraConfiguration,
            ExecutionProvider = _settings.ExecutionProviderName, ProcedureVersion = proposal.Import.ProcedureVersion,
            CaptureWidth = proposal.Width, CaptureHeight = proposal.Height, Crop = _settings.Crop,
            CreatedAtUtc = DateTimeOffset.UtcNow, Estimate = proposal.Estimate
        });
        _calibration = null; _notice = "Measured correction saved. Validate it in a new practice session."; return null;
    }
    private async Task<object?> ExportSettingsAsync()
    {
        RequireStopped(); var file = await SavePicker("AccessRelay-Vision-Settings", "Vision settings").PickSaveFileAsync();
        if (file is not null) _settingsStore.Export(file.Path, _settingsProfile, _settings); return null;
    }
    private async Task<object?> ImportSettingsAsync(int version, CancellationToken cancellation)
    {
        RequireStopped(); var file = await OpenJsonPicker().PickSingleFileAsync(); CheckOperation(version, cancellation); if (file is null) return null;
        var imported = _settingsStore.Import(file.Path);
        if (imported.AnimationProfile != _settings.AnimationProfile || imported.CameraView != _settings.CameraView)
            throw new InvalidDataException("Choose the player/camera matching these settings before importing them.");
        if (imported.ModelManifestPath.Length != 0 && !_models.Any(m => m.ManifestPath == imported.ModelManifestPath))
            throw new InvalidDataException("Import the model package into the library before importing its settings.");
        _settings = imported with { CorrectionMs = 0, TempoCorrectionMs = 0, TrainingCapture = imported.TrainingCapture with { Configured = false } };
        SaveSettings(); _calibration = null; await RefreshModelsAsync(); _notice = "Settings imported. Confirm capture areas on this PC."; return null;
    }
    private FileSavePicker SavePicker(string name, string label)
    { var picker = new FileSavePicker(_owner) { SuggestedFileName = name }; picker.FileTypeChoices.Add(label, [".json"]); return picker; }
    private FileOpenPicker OpenJsonPicker()
    { var picker = new FileOpenPicker(_owner); picker.FileTypeFilter.Add(".json"); return picker; }
    private void CheckOperation(int version, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(_disposed, this);
        if (version != _version) throw new OperationCanceledException("The vision action was stopped or its context changed.");
    }
    private void CancelOperation()
    {
        _resumeAssistance = false;
        _version++; var old = _operation; _operation = new(); old.Cancel(); old.Dispose();
    }
    private async Task WaitStoppedAsync(CancellationToken cancellation)
    {
        long began = Stopwatch.GetTimestamp();
        while (_session?.IsStopping == true)
        {
            if (Stopwatch.GetElapsedTime(began).TotalSeconds > 4)
                throw new InvalidOperationException("Live view is still stopping. Try again when it has stopped.");
            await Task.Delay(40, cancellation);
        }
        EndHistorySession();
    }
    public DesktopMedia? ReadMedia(string path)
    {
        if (_disposed) return null;
        if (path == "preview") return Volatile.Read(ref _preview)?.Media;
        if (path.StartsWith("frozen/", StringComparison.Ordinal))
        { lock (_mediaGate) return _frozen is { } image && path == "frozen/" + image.Token ? image.Image.Media : null; }
        var parts = path.Split('/');
        if (parts is ["review", var token, var region, var frame] && _review is { } review && review.Token == token
            && int.TryParse(frame, out int index)) return review.ReadFrame(region, index);
        return null;
    }
    private void StartFeedbackOcr(VisionSession session, StudioRuntime runtime)
    {
        var plugins = _installedPlugins;
        var id = _plugin?.Id;
        var policy = _plugin?.CreateFeedbackSession(_settings);
        var monitor = _plugin?.CreateEnvironmentMonitor(_settings);
        if (policy is null && monitor is null) return;
        _feedbackOcr = new(policy, (session, receipt, result, captured, elapsed, disposition) => HandleOcrFeedback(session, receipt, result, captured, elapsed, disposition),
            ReviewLastShot, monitor, QueueEnvironmentUpdate, OnStrokeCaptureResolved);
        _feedbackOcr.Start(session, runtime, () =>
        {
            if (plugins is null || id is null || plugins.FeedbackModels(id) is not { } set)
                throw new InvalidDataException("The installed add-on does not declare its feedback model assets.");
            return new(set, VisionExecutionProvider.Cpu, plugins.ModelDirectory(id), loadPose: false);
        });
    }

    private void QueueEnvironmentUpdate(VisionEnvironmentUpdate update) => QueueEnvironmentUpdate(update, null, 0);

    private void QueueEnvironmentUpdate(VisionEnvironmentUpdate update, RustEngineSession? owner, ulong epoch)
    {
        if (_disposed) return;
        if (_dispatcher is { } dispatcher)
            dispatcher.TryEnqueue(() => _ = ApplyEnvironmentUpdateAsync(update, owner, epoch));
        else
            _ = Task.Run(() => ApplyEnvironmentUpdateAsync(update, owner, epoch));
    }

    private async Task ApplyEnvironmentUpdateAsync(VisionEnvironmentUpdate update, RustEngineSession? owner, ulong epoch)
    {
        if (_disposed || Volatile.Read(ref _busy) != 0) return;
        try
        {
            if (owner is null)
            {
                var runtime = _runtime();
                if (_session?.Status.Running != true || runtime is null || !runtime.VisionStatus.Armed || runtime.VisionStatus.ShotToken != 0) return;
            }
            else
            {
                if (!ReferenceEquals(owner, _nativeVision)) return;
                var current = owner.Read(0, [], out _);
                if (current.Epoch != epoch || !current.Armed || current.Token != 0) return;
            }
            await InvokeAsync("playerControlSet", JsonSerializer.SerializeToElement(new
            {
                controlId = update.ControlId,
                value = update.OptionId
            }));
        }
        catch
        {
            // Transient UI/capture races will naturally be re-verified on the next polling interval.
        }
    }

    private object[] SnapshotOcrHistory() { lock (_ocrGate) return [.. _ocrHistory]; }

    private void RecordOcrEntryLocked(object entry, VisionActionReceipt receipt, bool review, string? outcome, object? replaces = null)
    {
        // A review describes the last shot again. It is not another shot.
        if (replaces is not null && _ocrHistory.LastIndexOf(replaces) is >= 0 and var index) _ocrHistory[index] = entry;
        else _ocrHistory.Add(entry);
        if (_ocrHistory.Count > 100) _ocrHistory.RemoveAt(0);
        Volatile.Write(ref _lastOcrFeedback, entry);
        var offered = History != null && _plugin is IHistoryPlugin provider
            ? History.Feedback(_plugin.Id, provider.History, entry, review, receipt.RunId, receipt.Id, receipt.ActualStartedTimestamp, outcome)
            : HistoryOffer.Unavailable;
        if (offered != HistoryOffer.Queued || History?.CompareOnly == true) QueueFeedback(entry);
    }

    private double EffectiveCorrection()
    {
        lock (_ocrGate)
        {
            if (_session?.Status.Running == true && _sessionCorrection is { } current)
                return current;
            bool useSaved = _plugin?.UseSavedFeedback(_settings) == true;
            if (!useSaved || string.IsNullOrEmpty(_feedbackActionKey))
                return 0;
            if (_settings.FeedbackTimingCorrections?.ContainsKey(_feedbackActionKey) == true)
                return _settings.FeedbackCorrection(_feedbackActionKey, true);
            return _plugin?.InitialFeedbackCorrection(_settings, _feedbackActionKey) ?? 0;
        }
    }

    private double EffectiveTempoCorrection()
    {
        lock (_ocrGate)
        {
            if (_session?.Status.Running == true && _sessionTempoCorrection is { } current)
                return current;
            bool useSaved = _plugin?.UseSavedFeedback(_settings) == true;
            if (!useSaved || string.IsNullOrEmpty(_feedbackActionKey))
                return _settings.TempoCorrectionMs;
            return _settings.FeedbackTempoCorrection(_feedbackActionKey, true);
        }
    }

    private void HandleOcrFeedback(IVisionFeedbackSession policy, VisionActionReceipt receipt,
        object? result, long captured, double processingMs, string? disposition, bool review = false)
    {
        lock (_ocrGate)
        {
            var runtime = _runtime();
            if (!review && receipt.Outcome == VisionActionOutcome.Completed)
                _lastFinishedShot = (policy, receipt, result, captured, processingMs);
            bool current = !_disposed && _session?.Status.Running == true && runtime?.LastVisionAttempt is { } active
                && receipt.ConfigurationKey == _feedbackActionKey && active.SessionGeneration == receipt.SessionGeneration
                && (review || active.Id == receipt.Id) && active.RunId == receipt.RunId;
            // A result read after assistance was paused is recorded, but never tunes timing.
            if (!review && result is not null && runtime?.VisionStatus.Armed != true)
                disposition ??= "Auto-assistance is off. Timing held.";
            var before = EffectiveCorrection();
            var beforeTempo = EffectiveTempoCorrection();
            // This shot may already have moved the timing. A review starts from the value now in use.
            if (review) receipt = receipt with { CorrectionMs = before, TempoCorrectionMs = beforeTempo };
            else if (current && result is not null && disposition is null) SaveTimingPing(receipt);
            var context = new FeedbackContext(receipt, result, captured, processingMs, disposition,
                _settings with { TempoCorrectionMs = beforeTempo },
                before, current, runtime?.VisionAction.HasAssignedTrigger == true, _profile?.Id, _profile?.Name);
            if ((review ? policy.ReviewLast(context) : policy.Evaluate(context)) is not { } plan)
            { ShowReview("This add-on cannot re-examine shots. Check Marketplace for an update."); return; }
            string message = plan.Message;
            var applied = before;
            string? outcome = null;
            if (plan.ProposedCorrectionMs.HasValue || plan.ProposedTempoCorrectionMs.HasValue)
            {
                outcome = "rejected";
                double targetTiming = plan.ProposedCorrectionMs ?? before;
                double? targetTempo = plan.ProposedTempoCorrectionMs;
                // A plugin proposes a correction. Only the host can validate and stage it for the next attempt.
                if ((plan.ProposedCorrectionMs.HasValue && !context.CanAdjust(targetTiming)) ||
                    (targetTempo.HasValue && !context.CanAdjustTempo(targetTempo.Value)) ||
                    (plan.AcceptTimingSettings is not null && (_profile is null || _profile.Id != _settingsProfile)) ||
                    runtime?.StageVisionFeedbackTiming(receipt, targetTiming, review, targetTempo) != true)
                    message = "Timing update was not applied because the result or controller session changed.";
                else
                {
                    outcome = plan.SessionOnly ? "sessionOnly" : "persisted";
                    if (plan.ProposedCorrectionMs.HasValue)
                    {
                        applied = targetTiming;
                        _sessionCorrection = targetTiming;
                    }
                    if (targetTempo is { } nextTempo)
                        _sessionTempoCorrection = nextTempo;
                    if (!plan.SessionOnly)
                    {
                        var saved = plan.ProposedCorrectionMs.HasValue
                            ? _settings.WithFeedbackCorrection(_feedbackActionKey, targetTiming)
                            : _settings;
                        if (targetTempo is { } savedTempo)
                            saved = saved.WithFeedbackTempoCorrection(_feedbackActionKey, savedTempo);
                        try
                        {
                            // The approved shared timing and any accompanying
                            // group settings must survive a restart together.
                            if (_profile is { } owner && owner.Id == _settingsProfile &&
                                context.ProfileId == owner.Id && plan.AcceptTimingSettings?.Invoke() is { } combined)
                                _settings = _settingsStore.SaveFeedback(owner, saved, combined);
                            else
                            {
                                _settingsStore.Save(_settingsProfile, saved);
                                _settings = saved;
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                        { outcome = "saveFailed"; message += " Applied for this session. Saving the correction failed. " + ex.Message; }
                    }
                    _version++;
                    _notice = message;
                }
            }
            else if (!plan.SessionOnly && context.CanAdjust(before) && _profile is { } profile &&
                profile.Id == _settingsProfile && context.ProfileId == profile.Id)
            {
                // The plugin has already applied an absolute group timing. Do not
                // stage that value as the shared correction for every shot.
                try
                {
                    if (policy.CaptureTimingSettings(context) is { } settings)
                    {
                        _settings = _settingsStore.SaveFeedback(profile, _settings, settings);
                        _notice = message;
                        _version++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    message += " Applied for this session. Saving the shot group failed. " + ex.Message;
                    _notice = message;
                }
            }
            var entry = plan.Describe(applied, message);
            _session?.RecordDiagnosticFeedback(receipt, captured, entry);
            RecordOcrEntryLocked(entry, receipt, review, outcome, replaces: review ? _lastFinishedEntry : null);
            if (review || receipt.Outcome == VisionActionOutcome.Completed) _lastFinishedEntry = entry;
            if (review) ShowReview(message);
            else if (plan.Notify?.Invoke(applied, message) is { Length: > 0 } notice) ShowResult(notice);
        }
    }

    // Without a saved copy the arbiter keeps this level for the session, and the next result tries again.
    private void SaveTimingPing(VisionActionReceipt receipt)
    {
        var updated = _settings.RememberTimingPing(_feedbackActionKey, receipt);
        if (ReferenceEquals(updated, _settings)) return;
        try
        {
            _settingsStore.Save(_settingsProfile, updated);
            _settings = updated;
            _version++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Called by the feedback reader after any result still being read, so the
    // assigned script and the player's button always correct the same shot.
    private void ReviewLastShot(IVisionFeedbackSession? policy, string? unavailable)
    {
        lock (_ocrGate)
        {
            if (unavailable is not null) ShowReview(unavailable);
            else if (policy is null || _lastFinishedShot is not { } shot || shot.Policy != policy) ShowReview("No finished shot to re-examine yet.");
            else HandleOcrFeedback(policy, shot.Receipt, shot.Result, shot.Captured, shot.ProcessingMs, null, review: true);
        }
    }

    private bool CanReviewLastShot => _session?.Status.Running == true && _profile is not null &&
        (_feedbackOcr is not null || _nativeVision?.HasFeedback == true);

    private void RequestShotReview()
    {
        if (!CanReviewLastShot) throw new InvalidOperationException("Start assistance and take a shot first.");
        if (_nativeVision is { } native) native.Command(EngineCommand.Review);
        else _feedbackOcr!.RequestReview();
    }

    // Someone playing cannot see the Capture page, so answer where their notifications go too.
    private void ShowReview(string message)
    {
        _notice = message; _version++;
        ShowResult(message, requested: true);
    }

    // Only the latest result stays under the bell. The add-on keeps its own history.
    private void ShowResult(string message, bool requested = false)
    {
        if (_plugin is { } plugin)
            Notifications?.Post(plugin.Id, plugin.Name, new(message) { Key = "studio.result", LiveOnly = true, OffersPage = true }, requested);
    }

    internal StudioNotifications? Notifications { private get; init; }

    private void OnStrokeCaptureResolved(StrokeCaptureStatus status)
    {
        if (_disposed) return;
        if (_dispatcher is { } dispatcher)
            dispatcher.TryEnqueue(() => UpdateStrokeCaptureHud(status));
    }

    private void StartStrokeCaptureHudTimer()
    {
        _lastStrokeHudPhase = _lastStrokeHudOutcome = "";
        _lastStrokeHudCountdown = _lastStrokeHudKept = _lastStrokeHudDiscarded = -1;
        _strokeHudCompletionNotified = false;
        if (_dispatcher is not { } dispatcher) return;
        dispatcher.TryEnqueue(() =>
        {
            if (_disposed) return;
            if (_strokeCaptureHudTimer is null)
            {
                _strokeCaptureHudTimer = dispatcher.CreateTimer();
                _strokeCaptureHudTimer.Interval = TimeSpan.FromMilliseconds(200);
                _strokeCaptureHudTimer.Tick += (_, _) => TickStrokeCaptureHud();
            }
            TickStrokeCaptureHud();
            if (!_strokeCaptureHudTimer.IsRunning) _strokeCaptureHudTimer.Start();
        });
    }

    private void StopStrokeCaptureHudTimer(bool clearHud)
    {
        if (_dispatcher is not { } dispatcher) return;
        dispatcher.TryEnqueue(() =>
        {
            _strokeCaptureHudTimer?.Stop();
            if (clearHud) _xboxPlayer?.UpdateStrokeCaptureHud(null);
        });
    }

    private void TickStrokeCaptureHud()
    {
        if (_disposed || _runtime() is not { } rt) { _strokeCaptureHudTimer?.Stop(); return; }
        UpdateStrokeCaptureHud(rt.StrokeCaptureStatusSnapshot());
    }

    private void UpdateStrokeCaptureHud(StrokeCaptureStatus status)
    {
        if (_disposed) return;
        _xboxPlayer?.UpdateStrokeCaptureHud(status);
        bool changed = status.Phase != _lastStrokeHudPhase
            || status.CountdownSeconds != _lastStrokeHudCountdown
            || status.LastOutcome != _lastStrokeHudOutcome
            || status.TotalKept != _lastStrokeHudKept
            || status.DiscardedCount != _lastStrokeHudDiscarded;
        _lastStrokeHudPhase = status.Phase;
        _lastStrokeHudCountdown = status.CountdownSeconds;
        _lastStrokeHudOutcome = status.LastOutcome;
        _lastStrokeHudKept = status.TotalKept;
        _lastStrokeHudDiscarded = status.DiscardedCount;
        if (status.Completed && !_strokeHudCompletionNotified)
        {
            _strokeHudCompletionNotified = true;
            if (_xboxPlayer is null)
                ShowPlayerNotice($"Capture complete: {status.TotalKept}/{status.TargetCount} verified flicks ready. Save your profile in Studio.");
            _strokeCaptureHudTimer?.Stop();
            return;
        }
        if (!status.Active && !status.Completed)
        {
            _strokeCaptureHudTimer?.Stop();
            return;
        }
        if (changed && _xboxPlayer is null)
        {
            string message = status.Phase == "Countdown" && status.CountdownSeconds > 0
                ? $"Recording flicks in {status.CountdownSeconds}..."
                : status.Message;
            ShowPlayerNotice(message);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _poseWork?.Cancel();
        // Closing Studio is not a disconnect. The next start restores this player.
        if (!DesktopEnvironment.IsVerification && _direct && _xbox is { Stopping: false, Peer: not null }) _selection.RememberPlayer();
        _disposed = true; _captions?.Dispose(); CancelOperation();
        _libraryAccount.Cancel();
        _libraryAccount.Dispose();
        _strokeCaptureHudTimer?.Stop();
        CloseGameOverlay();
        StopGameRecording();
        if (_luaController is not null) { _luaController.Output.Console = null; _luaController.Output.NativeConsole = null; _luaController.Output.ConsoleSelected = null; }
        _playerClosedByUser = true;
        if (_xbox is null) CloseDisconnectedPlayer();
        else _xbox.Cancel();
        _feedbackOcr?.Dispose();
        _trainingJob.Dispose();
        _session?.Dispose(); EndHistorySession(); _review?.Dispose(); _operation.Dispose(); ClearPreview();
    }
}
