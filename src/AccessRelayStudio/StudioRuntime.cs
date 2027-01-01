using System.Diagnostics;
using System.Buffers;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using AccessRelayStudio.Output;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio;

internal sealed record RuntimeSample(ControllerSample Input, ControllerState Output, bool OutputActive,
    string OutputStatus, MacroStatus Macro, double MeanPollMs, double P95PollMs, double P99PollMs,
    long PaddlePulse, PaddleButtons LastPaddles, uint VisibleControls);

internal readonly record struct RecorderState(bool Connected, bool IsRecording, bool HasInput, bool SupportsBackgroundInput, int ElapsedMs,
    MacroRecording? Pending, string? Note);

internal sealed record LuaCalibrationAction(long Id, string RunId, string Key, Guid ProfileId, ControlId Control,
    Guid ScriptId, string SourceSha256, long StartedAtMs, long CompletedAtMs);

internal sealed partial class StudioRuntime : IDisposable, IAsyncDisposable
{
    private readonly IControllerInput _input;
    private bool _configuringInput, _inputNeedsNeutral;
    private readonly MacroEngine _engine = new();
    private readonly StickyButtons _sticky = new();
    private readonly StickSmoother _smoother = new();
    private readonly SwitchNavigationInput _navigation = new();
    private XboxOverlayNavigation? _playerNavigation;
    private bool _inPlayerMenu;

    internal void SetPlayerNavigation(XboxOverlayNavigation? navigation)
    {
        lock (_sync)
        {
            if (UsesNativeEngine)
            {
                if (_playerNavigation is not null) _playerNavigation.ViewChanged -= NativeMenuChanged;
                if (navigation is not null) navigation.ViewChanged += NativeMenuChanged;
                NativeMenuChanged(navigation?.View ?? 0);
            }
            _playerNavigation = navigation;
        }
    }
    private readonly VoiceCommandArbiter _voiceCommands = new(Stopwatch.Frequency);
    private RustEngineSpeech.Listener? _nativeListener;
    private readonly RuntimeLockMeasurements _lockMeasurements = new();
    private long _lockMeasurementToken;
    private readonly FeedbackDispatcher? _feedback;
    private FeedbackIdentity? _lockedFeedback;
    private long _profileFeedbackToken, _testFeedbackToken, _lastReleaseFeedback;
    private bool _navigationNeedsNeutral;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread? _worker;
    private readonly ManagedControllerSteps? _managedSteps;
    private readonly TaskCompletionSource _pollingEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _applicationExiting;
    private readonly object _shutdown = new();
    private Exception? _shutdownFailure;
    private bool _finalized;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ControllerOutputArbiter _vision = new(Stopwatch.Frequency);
    private string _requestedRunId = Guid.NewGuid().ToString("N");
    internal string HistoryRunId => UsesNativeEngine ? Volatile.Read(ref _requestedRunId) : _vision.RunId;
    internal string BeginNativeCapture(VisionSettings settings, VisionControllerAction? action, RustMediaPeer? peer)
    {
        lock (_sync)
        {
            if (!UsesNativeEngine) throw new InvalidOperationException("Experimental controller is unavailable.");
            bool changed = peer is not null && peer != _nativePeer;
            if (changed)
            {
                _nativePeer = peer;
                if (_requestedRoute != EngineRoute.Observe) _requestedRoute = EngineRoute.Remote;
            }
            long generation = _requestedGeneration;
            ConfigureVision(settings, action);
            if ((changed || _nativeError is not null) && generation == _requestedGeneration) RestartNativeLocked();
            InvalidateVisionSession("Preparing native observation.");
            Volatile.Write(ref _requestedRunId, Guid.NewGuid().ToString("N"));
            return _requestedRunId;
        }
    }
    private readonly VisionStrokeCapture _strokeCapture = new(Stopwatch.Frequency);
    // Keep the owner with each signal. The object detector's mode belongs to the add-on.
    internal volatile PoseSignalSource[] PoseSignals = [];
    private static PoseSignalSource[] SignalsFor(StudioProfile profile) =>
        profile.Bindings.Values.Where(b => b.Enabled && b.Script == ScriptKind.Lua && b.LuaScriptId.HasValue)
            .SelectMany(b => profile.LuaScripts[b.LuaScriptId!.Value].PoseSignals?.Select(s => new PoseSignalSource(s.Key, s.Value)) ?? [])
            .Distinct().ToArray();

    internal VisionMovement Movement => _vision.Movement;
    internal VisionAutopilot Autopilot => _vision.Autopilot;
    internal void CancelMovementHold()
    {
        lock (_sync) Movement.Cancel("Video paused. Release and hold again.");
    }
    // The session owns its coordinated tracker. Keep any standalone hold binding for manual play.
    internal string? EnabledMovementId => Autopilot.Active?.Owner.MovementId ?? Movement.Current?.Id;
    internal object MovementStatus => Autopilot.Active?.Owner.MovementId is { } id
        ? new { id, enabled = true, held = false, control = (string?)null, message = "Autopilot is controlling movement." }
        : UsesNativeEngine ? NativeMovementStatus : Movement.Snapshot;

    internal async Task StartAutopilotAsync(VisionAutopilot.Binding binding, IVisionAutopilotSession session,
        CancellationToken cancellation)
    {
        // The menu command can arrive on the same poll as the press that selected it.
        // Require a fresh neutral sample after the overlay gives control back to gameplay.
        long began = Stopwatch.GetTimestamp();
        while (true)
        {
            await Task.Delay(16, cancellation);
            lock (_sync)
            {
                cancellation.ThrowIfCancellationRequested();
                if (_latest?.Input is not { IsConnected: true } input)
                    throw new InvalidOperationException("Connect your physical controller before starting autopilot.");
                if (_output?.IsAvailable != true)
                    throw new InvalidOperationException("Connect controller output before starting autopilot.");
                if (_visionTrainingRecording || RecordingLocked)
                    throw new InvalidOperationException("Stop recording before starting autopilot.");
                if (_navigation.Enabled || _navigationNeedsNeutral || _voiceCommands.Enabled || _configuringInput || _inputNeedsNeutral || _luaCalibrationControl.HasValue || _luaCalibrationPickupAt != 0)
                    throw new InvalidOperationException("Exit navigation, voice commands, and calibration trials before starting autopilot.");
                if (_engine.Status.IsActive)
                    throw new InvalidOperationException("Stop active macro scripts before starting autopilot.");
                var control = VisionAutopilot.ActiveControl(input.State, input.HeldPaddles | input.PressedPaddles, _stickDeadzone);
                if (!_inPlayerMenu && control is null && _latestInputSampleTicks > began)
                {
                    if (VisionArmBlockerLocked(autopilot: true) is { } blocker)
                        throw new InvalidOperationException(blocker);
                    if (!_vision.Status.Armed && !SetVisionArmedLocked(true))
                        throw new InvalidOperationException(_vision.Status.Message);
                    if (Movement.Active is not null) Movement.Cancel("Autopilot is controlling movement.");
                    Autopilot.Start(binding with
                    {
                        Deadzone = _stickDeadzone,
                        WirelessRemotePlay = _output is IXboxStreamOutput && !_input.CoPilotSettings.Enabled
                            && input.Device is { Transport: "Wireless adapter" }
                    }, session, Stopwatch.GetTimestamp());
                    break;
                }
                if (Stopwatch.GetElapsedTime(began).TotalSeconds >= 1.5)
                    throw new InvalidOperationException(control is not null
                        ? $"Controller input detected ({control}). Release it before starting Autopilot."
                        : _inPlayerMenu ? "Close player controls before starting Autopilot."
                        : "Waiting for a fresh controller sample. Check the controller connection.");
            }
        }
        _releaseScheduler?.Signal();
    }
    internal void StopAutopilot(string reason = "Autopilot stopped.")
    {
        lock (_sync)
        {
            if (UsesNativeEngine)
            {
                if (_motionStarting || Autopilot.Active != null) StopNativeMovementLocked(reason);
            }
            else Autopilot.Stop(reason);
        }
    }
    private void ValidateHoldLocked(VisionMovement.Binding binding)
    {
        if (_visionProfile.StickyControls.Contains(binding.Control) ||
            _engine.ScriptsEnabled && _visionProfile.GetBinding(binding.Control) is { Enabled: true, Script: not ScriptKind.Passthrough })
            throw new InvalidOperationException("Choose a control without a script or sticky binding.");
        if ((_vision.Action.Kind == VisionActionKind.ButtonRelease && binding.Control == _vision.Settings.ShootButton) ||
            binding.Control == _vision.Action.TriggerControl ||
            ((uint)binding.Control & _vision.Action.TriggerControlsMask) != 0 ||
            ((uint)binding.Control & ((uint)_vision.Action.ReservedPaddles << 18)) != 0)
            throw new InvalidOperationException("Choose a control that is not assigned to the shot trigger.");
    }
    internal void ConfigureMovement(VisionMovement.Binding? binding)
    {
        lock (_sync)
        {
            if (UsesNativeEngine)
            {
                if (binding is not null) throw new InvalidOperationException("Stage the movement policy on the native capture.");
                StopNativeMovementLocked("Movement off.");
                return;
            }
            if (binding is not null)
            {
                // The overlay suspends output during polling, but may configure assistance.
                // Use the same conflict check as shot arming, which excludes the menu itself.
                if (VisionArmBlockerLocked() is { } blocker) throw new InvalidOperationException(blocker);
                RequireTrainingStoppedLocked("enabling movement");
                ValidateHoldLocked(binding);
            }
            if (Autopilot.Active is not null)
                Autopilot.Stop("Movement assistance changed. Autopilot stopped.");
            Movement.Configure(binding);
        }
    }
    internal VisionDiagnosticEvents VisionDiagnostics => _vision.Diagnostics;
    private readonly ReleaseScheduler? _releaseScheduler;
    private StudioProfile _visionProfile;
    private VisionControllerAction _baseVisionAction = new();
    private StickDeadzone _stickDeadzone;
    private IControllerOutput? _output;
    private string _outputStatus = "Virtual output off";
    private RuntimeSample? _latest;
    private InputRecorder? _recorder;
    private MacroRecording? _pending;
    private string? _recordingNote;
    private long _recordingConnection;
    private long _recordingBeganAt;
    private int _selectionVersion;
    private bool _visionTrainingRecording;
    private VisionTrainingTrace? _visionTrainingTrace;
    private GameInputLog? _gameInputLog;
    private long _visionTrainingTraceAttachedAt, _latestInputSampleTicks;
    private ControlId? _luaCalibrationControl, _luaCalibrationTrigger, _luaCalibrationConsumed;
    private Guid _luaCalibrationScript;
    private string _luaCalibrationKey = "", _luaCalibrationHash = "";
    private long _luaCalibrationConnection, _luaCalibrationStarted, _luaCalibrationAfterReceipt, _luaCalibrationTriggerAt;
    private bool _luaCalibrationRunning, _luaCalibrationButtonDown;
    private long _luaCalibrationPickupAt, _luaCalibrationPickupConnection;
    private ushort _practiceButton;
    private int _practiceDurationMs;
    private string _luaCalibrationMessage = "Choose a saved replay to calibrate.";
    private LuaCalibrationAction? _lastLuaCalibrationAction;

    public bool LuaCalibrationArmed { get { lock (_sync) return _luaCalibrationControl.HasValue; } }
    public string LuaCalibrationMessage { get { lock (_sync) return _luaCalibrationMessage; } }
    public LuaCalibrationAction? LastLuaCalibrationAction { get { lock (_sync) return _lastLuaCalibrationAction; } }
    public bool LuaCalibrationPickupActive { get { lock (_sync) return _luaCalibrationPickupAt != 0; } }

    public void SchedulePracticeInput(PracticeInput request, int delayMs = 3000)
    {
        if (!Enum.IsDefined(request.Control) || (uint)request.Control > ushort.MaxValue
            || request.DurationMs is < 1 or > 500)
            throw new InvalidOperationException("Practice requires a digital control and a bounded duration.");
        lock (_sync)
        {
            RequireTrainingStoppedLocked("sending a preparation input");
            if (_latest?.Input is not { IsConnected: true } input || (UsesNativeEngine ? !NativeOutputActive : _output?.IsAvailable != true)
                || RecordingLocked || _navigation.Enabled || _navigationNeedsNeutral || _inputNeedsNeutral
                || _voiceCommands.Enabled || (UsesNativeEngine ? _latest?.Macro.IsActive == true : _engine.Status.IsActive) || _luaCalibrationControl.HasValue || _luaCalibrationPickupAt != 0
                || !LuaCalibrationNeutral(input.State) || input.HeldPaddles != PaddleButtons.None)
                throw new InvalidOperationException("Finish the current trial and release controls before sending a preparation input.");
            _lastLuaCalibrationAction = null;
            _vision.SetArmed(false); _releaseScheduler?.Signal();
            if (UsesNativeEngine) StartNativeTrialLocked(request.Control, request.DurationMs, Math.Clamp(delayMs, 3000, 10000));
            _practiceButton = (ushort)request.Control;
            _practiceDurationMs = request.DurationMs;
            _luaCalibrationPickupConnection = input.ConnectionVersion;
            _luaCalibrationPickupAt = _clock.ElapsedMilliseconds + Math.Clamp(delayMs, 3000, 10000);
            _luaCalibrationMessage = $"Preparation input in {Math.Clamp(delayMs, 3000, 10000) / 1000} seconds. Resume the game and keep the controller neutral.";
        }
    }

    public void StartLuaCalibrationTrial(ControlId control, bool automatic, string expectedKey, int delayMs = 3000)
    {
        lock (_sync)
        {
            RequireTrainingStoppedLocked("starting a paddle calibration trial");
            if (_latest?.Input is not { IsConnected: true } input || (UsesNativeEngine ? !NativeOutputActive : _output?.IsAvailable != true) || !_engine.ScriptsEnabled)
                throw new InvalidOperationException("Connect controller output and enable Run scripts before starting a paddle trial.");
            if (RecordingLocked || _navigation.Enabled || _navigationNeedsNeutral || _inputNeedsNeutral || _voiceCommands.Enabled || (UsesNativeEngine ? _latest?.Macro.IsActive == true : _engine.Status.IsActive) || _luaCalibrationPickupAt != 0)
                throw new InvalidOperationException("Finish the running script, recording or navigation before starting a paddle trial.");
            if (!LuaCalibrationNeutral(input.State) || input.HeldPaddles != PaddleButtons.None)
                throw new InvalidOperationException("Release the controller controls before starting the complete scripted replay.");
            var binding = _visionProfile.GetBinding(control);
            if (!binding.Enabled || binding.Script != ScriptKind.Lua || binding.LuaScriptId is not { } id
                || !_visionProfile.LuaScripts.TryGetValue(id, out var script) || ReplayIdentity.ConfigurationKey(_visionProfile.Id, control, script) != expectedKey)
                throw new InvalidOperationException("Choose an enabled recorded Lua replay.");
            // Recheck the selected script under the polling lock without running plugin code there.
            _ = RecordedLua.ReadCanonicalReplay(script);
            CancelLuaCalibrationLocked("Previous paddle trial cleared.", clearReceipt: true);
            // Arming observes a neutral sample under the polling lock, so a first
            // button edge immediately after Apply is not mistaken for an old hold.
            if (UsesNativeEngine) StartNativeTrialLocked(control, 0, automatic ? Math.Clamp(delayMs, 3000, 10000) : 0);
            else _engine.Tick(input.State, PaddleButtons.None, true, _clock.ElapsedMilliseconds);
            _vision.SetArmed(false); _releaseScheduler?.Signal();
            _luaCalibrationControl = control; _luaCalibrationTrigger = automatic ? control : null;
            _luaCalibrationConsumed = control; _luaCalibrationButtonDown = false;
            _luaCalibrationScript = id; _luaCalibrationHash = ReplayIdentity.SourceSha256(script);
            _luaCalibrationKey = ReplayIdentity.ConfigurationKey(_visionProfile.Id, control, script);
            _luaCalibrationConnection = input.ConnectionVersion;
            _luaCalibrationStarted = _clock.ElapsedMilliseconds;
            _luaCalibrationAfterReceipt = _engine.LastLuaCompletion?.Id ?? 0;
            _luaCalibrationTriggerAt = _luaCalibrationStarted + (automatic ? Math.Clamp(delayMs, 3000, 10000) : 0);
            _luaCalibrationRunning = false;
            _luaCalibrationMessage = automatic ? $"One complete scripted replay starts in {Math.Clamp(delayMs, 3000, 10000) / 1000} seconds. Resume the game and keep the controller neutral."
                : "Press the selected paddle once. The script performs the complete replay; leave the controls neutral.";
        }
    }

    public void PauseLuaCalibrationTrial()
    {
        lock (_sync) CancelLuaCalibrationLocked("Paddle trial paused.", clearReceipt: false);
    }

    private bool LuaCalibrationNeutral(ControllerState state) => _stickDeadzone.Apply(state) == default;

    private void CancelLuaCalibrationLocked(string message, bool clearReceipt = true)
    {
        if (_trialRequest != 0) { _trialRequest = 0; _nativeOwner?.RevokeNow(); }
        if (_luaCalibrationPickupAt != 0) { _luaCalibrationPickupAt = 0; NeutralizeLocked(_output); }
        if (_luaCalibrationControl is { } control)
        {
            _engine.CancelLua(control);
            if (_luaCalibrationRunning) NeutralizeLocked(_output);
        }
        _luaCalibrationControl = _luaCalibrationTrigger = null; _luaCalibrationRunning = false;
        _luaCalibrationMessage = message;
        if (clearReceipt) _lastLuaCalibrationAction = null;
    }

    private bool SampleLuaCalibrationPickupLocked(ControllerSample input, long now, out ControllerState state)
    {
        state = default;
        if (_luaCalibrationPickupAt == 0) return false;
        if (!input.IsConnected || input.ConnectionVersion != _luaCalibrationPickupConnection || _output?.IsAvailable != true
            || _recorder is not null || _visionTrainingRecording || _navigation.Enabled || _navigationNeedsNeutral
            || _configuringInput || _inputNeedsNeutral || _voiceCommands.Enabled || _engine.Status.IsActive
            || !LuaCalibrationNeutral(input.State) || input.HeldPaddles != PaddleButtons.None || input.PressedPaddles != PaddleButtons.None)
        { CancelLuaCalibrationLocked("Preparation input cancelled because input or output changed."); return false; }
        if (now >= _luaCalibrationPickupAt + _practiceDurationMs)
        { _luaCalibrationPickupAt = 0; _luaCalibrationMessage = "Preparation input sent. Check the result before starting a trial."; }
        else if (now >= _luaCalibrationPickupAt) state = default(ControllerState) with { Buttons = _practiceButton };
        return true;
    }

    private ControlId? SampleLuaCalibrationLocked(ControllerSample input, long now)
    {
        if (_luaCalibrationControl is not { } control) return null;
        var paddles = input.HeldPaddles | input.PressedPaddles;
        bool down = ControlMap.IsPressed(control, input.State, input.HeldPaddles);
        if (down) _luaCalibrationConsumed = control;
        bool anotherPress = _luaCalibrationRunning && down && !_luaCalibrationButtonDown;
        _luaCalibrationButtonDown = down;
        if (!input.IsConnected || input.ConnectionVersion != _luaCalibrationConnection || _output?.IsAvailable != true
            || !_engine.ScriptsEnabled || _recorder is not null || _visionTrainingRecording || _navigation.Enabled
            || _navigationNeedsNeutral || _configuringInput || _inputNeedsNeutral || _voiceCommands.Enabled
            || !LuaCalibrationNeutral(ControlMap.Consume(input.State, (uint)control))
            || (_luaCalibrationRunning && input.PressedPaddles != PaddleButtons.None)
            || anotherPress
            || (ControlMap.PressedMask(default, paddles) & ~(uint)control) != 0)
        {
            CancelLuaCalibrationLocked("Trial cancelled because physical input, connection or output changed."); return null;
        }
        if (_engine.Status is { IsActive: true } active && (active.Control != control || active.Script != ScriptKind.Lua))
        { CancelLuaCalibrationLocked("Trial cancelled because another script started."); return null; }
        if (now - _luaCalibrationStarted > 30000)
        { CancelLuaCalibrationLocked("Paddle trial expired. Start a new trial when ready."); return null; }
        if (now < _luaCalibrationTriggerAt) return null;
        var trigger = _luaCalibrationTrigger; _luaCalibrationTrigger = null;
        return trigger;
    }

    private void CompleteLuaCalibrationLocked(ControllerSample input, ControllerState output, bool accepted, long now)
    {
        if (_luaCalibrationControl is not { } control)
        {
            if (_lastLuaCalibrationAction is { } previous && (_engine.Status.IsActive
                || !LuaCalibrationNeutral(ControlMap.Consume(input.State, (uint)previous.Control))))
            { _lastLuaCalibrationAction = null; _luaCalibrationMessage = "A newer action started. Complete a new calibration trial before saving feedback."; }
            return;
        }
        if (!accepted) { CancelLuaCalibrationLocked("Trial cancelled because output did not accept the report."); return; }
        var status = _engine.Status;
        if (status.IsActive)
        {
            if (status.Control != control || status.Script != ScriptKind.Lua)
            { CancelLuaCalibrationLocked("Trial cancelled because another script started."); return; }
            _luaCalibrationRunning = true;
        }
        if (status.Error is not null)
        { CancelLuaCalibrationLocked("Lua trial failed: " + status.Error); return; }
        var completion = _engine.LastLuaCompletion;
        if (!_luaCalibrationRunning || completion is null || completion.Id <= _luaCalibrationAfterReceipt || status.IsActive) return;
        if (!_luaCalibrationRunning || completion.Control != control || completion.ScriptId != _luaCalibrationScript
            || completion.SourceSha256 != _luaCalibrationHash || input.ConnectionVersion != _luaCalibrationConnection
            || output.RightX != 0 || output.RightY != 0)
        { CancelLuaCalibrationLocked("Trial did not complete the selected script at neutral."); return; }
        _lastLuaCalibrationAction = new(completion.Id, completion.RunId, _luaCalibrationKey, _visionProfile.Id,
            control, completion.ScriptId, completion.SourceSha256, completion.StartedAtMs, completion.CompletedAtMs);
        _luaCalibrationControl = _luaCalibrationTrigger = null; _luaCalibrationRunning = false;
        _luaCalibrationMessage = "Complete scripted replay delivered. Save the game's result to adjust its timing.";
    }

    public RuntimeSample? Latest => Volatile.Read(ref _latest);
    public bool HasOutput { get { lock (_sync) return UsesNativeEngine ? NativeOutputActive : _output is not null; } }
    public bool ScriptsEnabled => _engine.ScriptsEnabled;
    public bool IsVisionTrainingRecording { get { lock (_sync) return _visionTrainingRecording; } }
    public double? RecentOutputHandoffMs { get { lock (_sync) return UsesNativeEngine ? (_nativeState.MaxHandoffUs > 0 ? _nativeState.MaxHandoffUs / 1000d : null) : (_output as UsbipXboxOutput)?.RecentHandoffMs; } }
    public VisionStatusSnapshot VisionStatus
    {
        get
        {
            long token = Volatile.Read(ref _lockMeasurementToken), requested = token != 0 ? Stopwatch.GetTimestamp() : 0;
            lock (_sync) { if (token != 0) _lockMeasurements.Record(RuntimeLockPath.VisionRead, token, requested, Stopwatch.GetTimestamp()); return UsesNativeEngine ? NativeVisionStatusLocked() : _vision.Status; }
        }
    }
    internal long BeginLockMeasurements()
    { lock (_sync) { long token = _lockMeasurements.Begin(); Volatile.Write(ref _lockMeasurementToken, token); return token; } }
    internal void FinishLockMeasurements(long token)
    { lock (_sync) { if (_lockMeasurements.Finish(token)) Volatile.Write(ref _lockMeasurementToken, 0); } }
    internal RuntimeLockSnapshot? LockMeasurements(long token)
    {
        if (token <= 0) return null;
        var samples = ArrayPool<RuntimeLockSample>.Shared.Rent(RuntimeLockMeasurements.Storage);
        try
        {
            Span<int> counts = stackalloc int[RuntimeLockMeasurements.Paths], next = stackalloc int[RuntimeLockMeasurements.Paths];
            Span<long> totals = stackalloc long[RuntimeLockMeasurements.Paths]; bool collecting;
            lock (_sync) if (!_lockMeasurements.Copy(token, samples, counts, next, totals, out collecting)) return null;
            return RuntimeLockMeasurements.Summarize(token, collecting, samples, counts, next, totals, Stopwatch.Frequency);
        }
        finally { ArrayPool<RuntimeLockSample>.Shared.Return(samples); }
    }
    internal SwitchNavigationSnapshot NavigationStatus { get { lock (_sync) return UsesNativeEngine ? new(Catalog.Navigation.Enabled, _navRevision, _nativeState.NowMs, [.. _navEdges], _latest?.Input.NavigationConnected == true) : _navigation.Snapshot(_clock.ElapsedMilliseconds, _latest?.Input.NavigationConnected == true); } }
    internal FeedbackStatus? FeedbackStatus
    {
        get
        {
            if (!UsesNativeEngine) return _feedback?.Status;
            lock (_sync) return new((long)_nativeState.CueCount, (long)_nativeState.CuesLost, _nativeError, 0);
        }
    }
    internal CoPilotSettings CoPilotSettings => _input.CoPilotSettings;
    internal Guid ActiveProfileId { get { lock (_sync) return _visionProfile.Id; } }
    internal string ActiveProfileName { get { lock (_sync) return _visionProfile.Name; } }
    internal VoiceCommandOutputStatus VoiceCommandStatus
    {
        get
        {
            lock (_sync)
                return _nativeListener?.Read().Output ?? _voiceCommands.Status;
        }
    }
    internal void StartNativeVoiceCommands(RustEngineSession owner, RustEngineSpeech.Listener listener, long generation)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(owner, NativeEngine) || !_voiceCommands.Enabled || generation != _voiceCommands.Generation)
                throw new InvalidOperationException("Controller setup changed. Restart local commands.");
            listener.Start();
            _nativeListener = listener;
        }
    }
    private void ResetVoiceCommandsLocked(string reason)
    {
        _nativeListener?.Dispose();
        _nativeListener = null;
        _voiceCommands.Reset(reason);
        _engine.CancelExternal();
    }
    internal long ActivateVoiceCommands(VoiceCommandSettings settings)
    {
        settings.Validate();
        lock (_sync)
        {
            RequireTrainingStoppedLocked("activating voice commands");
            if (_latest?.Input.IsConnected != true || (UsesNativeEngine ? !HasOutput : _output?.IsAvailable != true) || RecordingLocked
                || _navigation.Enabled || _navigationNeedsNeutral || _inputNeedsNeutral)
                throw new InvalidOperationException("Connect physical input and output, finish recording and navigation, and release controls before enabling voice commands.");
            if (settings.Bindings.Any(binding => binding.Action == VoiceCommandAction.Sequence && (!_engine.ScriptsEnabled
                || !_visionProfile.GetBinding(binding.Control).Enabled || _visionProfile.GetBinding(binding.Control).Script == ScriptKind.Passthrough)))
                throw new InvalidOperationException("Map each sequence command to an enabled sequence/Lua control and enable sequences before listening.");
            InvalidateVisionLocked("Voice commands enabled. Vision assistance is off.");
            return _voiceCommands.Activate(settings);
        }
    }
    internal bool EnqueueVoiceCommand(long generation, VoiceCommandObservation observation)
    { lock (_sync) return _voiceCommands.Enqueue(generation, observation, Stopwatch.GetTimestamp()); }
    internal void StopVoiceCommands(long? generation = null)
    { lock (_sync) { if (generation.HasValue && generation.Value != _voiceCommands.Generation) return; ResetVoiceCommandsLocked("Voice commands stopped."); } }
    internal GameSwitchInput? Switches => _input.Switches;

    internal void ConfigureSwitches(GameSwitchSettings settings)
    {
        settings.Validate();
        if (UsesNativeEngine) { ConfigureInputs(() => Catalog.Keys = settings); return; }
        var reader = Switches ?? throw new InvalidOperationException("Keyboard switch input is unavailable.");
        ConfigureInputs(() => reader.Configure(settings));
    }

    internal void ConfigureCoPilot(CoPilotSettings settings)
    {
        settings.Validate();
        ConfigureInputs(() => _input.ConfigureCoPilot(settings));
    }

    private void ConfigureInputs(Action configure)
    {
        bool begun = false;
        try
        {
            lock (_sync)
            {
                RequireTrainingStoppedLocked("changing input devices");
                if (RecordingLocked) throw new InvalidOperationException("Finish macro recording before changing input contributors.");
                _configuringInput = true; _inputNeedsNeutral = true; begun = true;
                Interlocked.Increment(ref _selectionVersion);
                _engine.SetEnabled(false); _sticky.Reset(); _smoother.Reset(); _navigation.ResetInput();
                InvalidateVisionLocked("Input composition changed. Release controls and explicitly enable assistance again.");
                NeutralizeLocked(_output);
            }
            // Native enumeration/disposal may wait for a reader. Never hold the
            // controller/deadline lock while configuring physical devices.
            configure();
        }
        finally
        {
            if (begun) lock (_sync) { _configuringInput = false; _navigation.ResetInput(); Interlocked.Increment(ref _selectionVersion); RestartNativeLocked(); }
        }
    }
    internal void ConfigureFeedback(FeedbackSettings settings)
    {
        settings.Validate();
        if (UsesNativeEngine)
        {
            lock (_sync) { Catalog.Feedback = settings; RestartNativeLocked(); }
            return;
        }
        (_feedback ?? throw new InvalidOperationException("Feedback devices are unavailable.")).Configure(settings);
    }
    internal bool TestFeedback() => UsesNativeEngine ? NativeEngine?.TryCommand(NativeStatus.Epoch, EngineCommand.PreviewCue) == true : _feedback?.TryPublish(FeedbackCueKind.Test, new(-1, Interlocked.Increment(ref _testFeedbackToken)),
        _latest?.Input.ConnectionVersion ?? 0) == true;

    internal void ConfigureNavigation(SwitchNavigationSettings settings)
    {
        settings.Validate();
        lock (_sync)
        {
            if (settings.Enabled && _latest?.Input.NavigationConnected != true)
                throw new InvalidOperationException("Connect the selected physical controller before using controller switches.");
            if (_configuringInput) throw new InvalidOperationException("Controller inputs are being configured. Try again shortly.");
            if (settings.Enabled && (_visionTrainingRecording || RecordingLocked))
                throw new InvalidOperationException("Finish recording before routing controller input to Studio navigation.");
            bool wasEnabled = _navigation.Enabled;
            _navigation.Configure(settings);
            if (UsesNativeEngine) Catalog.Navigation = settings;
            _navigationNeedsNeutral |= wasEnabled || settings.Enabled;
            _sticky.Reset(); _smoother.Reset();
            if (settings.Enabled) _engine.SetEnabled(false);
            InvalidateVisionLocked("Controller navigation changed. Assistance is off.");
            RestartNativeLocked();
            NeutralizeLocked(_output);
        }
    }

    private bool IsLuaPluginTriggerActiveLocked() =>
        _engine.ActivePluginTrigger is { } active
        && string.Equals(active.PluginId, _vision.Action.ControllerActionPluginId, StringComparison.Ordinal)
        && string.Equals(active.ActionId, _vision.Action.ControllerActionId, StringComparison.Ordinal);

    private VisionControllerAction ResolveVisionActionLocked(VisionControllerAction action)
    {
        if (action.ControllerActionPluginId is not { Length: > 0 } pluginId || action.ControllerActionId is not { Length: > 0 } actionId)
            return action;
        uint mask = 0;
        bool hasVirtualTrigger = false;
        foreach (var (control, binding) in _visionProfile.Bindings)
        {
            if (!binding.Enabled) continue;
            if (binding.Script == ScriptKind.PluginAction
                && string.Equals(binding.PluginId, pluginId, StringComparison.Ordinal)
                && string.Equals(binding.PluginActionId, actionId, StringComparison.Ordinal))
            {
                mask |= (uint)control;
            }
            else if (binding.Script == ScriptKind.Lua
                && binding.LuaScriptId is { } scriptId
                && _visionProfile.LuaScripts.TryGetValue(scriptId, out var script)
                && LuaControllerScript.ReferencedPluginActions(script.Source).Any(item =>
                    string.Equals(item.PluginId, pluginId, StringComparison.Ordinal)
                    && string.Equals(item.ActionId, actionId, StringComparison.Ordinal)))
            {
                hasVirtualTrigger = true;
            }
        }
        return action with { TriggerControlsMask = mask, AllowVirtualTrigger = hasVirtualTrigger, TriggerControl = null, TriggerPaddle = PaddleButtons.None, TriggerDirection = null };
    }

    public void ConfigureVision(VisionSettings settings, VisionControllerAction? action = null)
    {
        lock (_sync)
        {
            CancelLuaCalibrationLocked("Capture configuration changed.");
            _feedback?.Stop();
            bool restart = UsesNativeEngine && (_vision.Settings != settings || _baseVisionAction != (action ?? new()));
            _baseVisionAction = action ?? new();
            _vision.Configure(settings, ResolveVisionActionLocked(_baseVisionAction));
            if (restart) RestartNativeLocked();
        }
        _releaseScheduler?.Signal();
    }

    public bool TryAdjustVisionTiming(Func<VisionSettings, VisionSettings> update, VisionControllerAction? action = null)
    {
        lock (_sync)
        {
            var resolved = action is null ? null : ResolveVisionActionLocked(action);
            if (!_vision.TryAdjustTiming(update, resolved)) return false;
            if (action is not null) _baseVisionAction = action;
            RestartNativeLocked();
        }
        _releaseScheduler?.Signal();
        return true;
    }

    public VisionActionReceipt? LastVisionAction { get { lock (_sync) return UsesNativeEngine ? _lastNativeAction : _vision.LastAction; } }
    internal bool StageVisionFeedbackTiming(VisionActionReceipt receipt, double timing, bool review = false, double? tempo = null)
    { lock (_sync) return _vision.StageFeedbackTiming(receipt, timing, review, tempo); }
    internal event Action<Guid> SoundRequested
    {
        add => _engine.SoundRequested += value;
        remove => _engine.SoundRequested -= value;
    }

    internal long ShotReviewRequests => _engine.ShotReviewRequests;
    public StreamTelemetryAssessment VisionStreamTelemetry
    {
        get
        {
            lock (_sync) return UsesNativeEngine
                ? _nativeState.Stream.Display(_vision.Settings.StreamTelemetry.Enabled, _nativePeer?.LatestTelemetry)
                : _vision.StreamTelemetry(Stopwatch.GetTimestamp());
        }
    }
    internal void ObserveVisionStreamTelemetry(DirectStreamMetrics reading) { lock (_sync) _vision.ObserveStreamTelemetry(reading); }
    public void ObserveVisionStreamTelemetry(StreamTelemetryReading reading) { lock (_sync) _vision.ObserveStreamTelemetry(reading); }
    public VisionActionReceipt? LastVisionAttempt { get { lock (_sync) return UsesNativeEngine ? _lastNativeAttempt : _vision.LastAttempt; } }
    internal VisionActionReceipt[] VisionAttemptsAfter(long id) { lock (_sync) return UsesNativeEngine ? _attempts.Where(a => a.Id > id).ToArray() : _vision.AttemptsAfter(id); }
    internal void NoteVisionForecastLimit(long generation, long token, string reason)
    { lock (_sync) _vision.NoteForecastLimit(generation, token, reason); }
    public VisionControllerAction VisionAction { get { lock (_sync) return _vision.Action; } }
    public long LatestInputTimestamp => Volatile.Read(ref _latestInputSampleTicks);
    public VisionSignalContext ReadVisionSignalContext()
    {
        lock (_sync)
        {
            var status = _vision.Status;
            return new(_latest?.Input is { IsConnected: true } input ? input.State : null,
                _latestInputSampleTicks, status.SessionGeneration, status.ShotToken, status.ShotStartedTimestamp, status.Armed)
            {
                HoldStartedTimestamp = _vision.HoldStartedTimestamp, TriggerSample = _vision.TriggerSample,
                StrokeAnchorTimestamp = _vision.StrokeAnchorTimestamp,
                MinimumStrokeLeadMs = _vision.MinimumStrokeLeadMs, StreamDelayAdjustmentMs = _vision.StreamDelayAdjustmentMs,
                HeldPaddles = _latest?.Input is { IsConnected: true } connectedInput ? connectedInput.HeldPaddles : PaddleButtons.None,
                AssignedTriggerMask = _vision.Action.TriggerControlsMask | (IsLuaPluginTriggerActiveLocked() && _engine.ActiveLuaControl is { } luaControl ? (uint)luaControl : 0u),
                VirtualTriggerHeld = IsLuaPluginTriggerActiveLocked() || _vision.Autopilot.VirtualTriggerHeld
            };
        }
    }

    public long BeginVisionSession()
    {
        long generation;
        lock (_sync) { CancelLuaCalibrationLocked("Capture session changed."); _feedback?.Stop(); generation = _vision.BeginSession(); }
        _releaseScheduler?.Signal();
        return generation;
    }

    public void InvalidateVisionSession(string reason)
    {
        lock (_sync) { CancelLuaCalibrationLocked(reason); _feedback?.Stop(); _vision.Invalidate(reason, sourceLost: true, disarm: true); _nativeOwner?.RevokeNow(); }
        _releaseScheduler?.Signal();
    }

    internal void PauseVisionCapture(VisionSignalContext observed, long? backupAnchor, bool allowTiming)
    {
        lock (_sync)
        {
            CancelLuaCalibrationLocked("Waiting for fresh capture.");
            _feedback?.Stop();
            _vision.PauseCapture(observed, backupAnchor, allowTiming, Stopwatch.GetTimestamp());
        }
        _releaseScheduler?.Signal();
    }

    public object StartStrokeCapture(bool requireFeedback = false, int targetCount = 15, int existingCount = 0,
        int countdownSeconds = 0, string profileId = "")
    {
        lock (_sync)
        {
            long now = Stopwatch.GetTimestamp();
            _strokeCapture.Start(now, requireFeedback, targetCount, existingCount, countdownSeconds, profileId);
            return _strokeCapture.Snapshot(now);
        }
    }
    public object StopStrokeCapture() { lock (_sync) { if (UsesNativeEngine) return NativeStrokesLocked(stop: true); _strokeCapture.Stop(); return _strokeCapture.Snapshot(Stopwatch.GetTimestamp()); } }
    public object ClearStrokeCapture() { lock (_sync) { if (UsesNativeEngine) return NativeStrokesLocked(clear: true); _strokeCapture.Clear(); return _strokeCapture.Snapshot(Stopwatch.GetTimestamp()); } }
    public object StrokeCaptureSnapshot() { lock (_sync) return UsesNativeEngine ? NativeStrokesLocked() : _strokeCapture.Snapshot(Stopwatch.GetTimestamp()); }
    internal (long Id, long CompletedAt)? PendingCapturedStroke { get { lock (_sync) return _strokeCapture.PendingStroke(Stopwatch.GetTimestamp()); } }
    internal StrokeCaptureStatus? ResolveCapturedStroke(long id, bool accepted, string label) { lock (_sync) return _strokeCapture.ResolvePending(id, accepted, label, Stopwatch.GetTimestamp()); }
    internal StrokeCaptureStatus StrokeCaptureStatusSnapshot() { lock (_sync) return UsesNativeEngine ? NativeStrokesLocked() : _strokeCapture.Status(Stopwatch.GetTimestamp()); }

    public bool SetVisionArmed(bool armed)
    {
        bool accepted;
        lock (_sync)
        {
            if (UsesNativeEngine)
            {
                if (!armed) StopNativeMovementLocked("Assistance disabled.");
                return NativeArmLocked(armed);
            }
            if (armed && VisionArmBlockerLocked() is { } blocker)
            {
                InvalidateVisionLocked(blocker);
                return false;
            }
            accepted = SetVisionArmedLocked(armed);
        }
        _releaseScheduler?.Signal();
        return accepted;
    }

    private bool SetVisionArmedLocked(bool armed)
    {
        if (armed)
        {
            _strokeCapture.Stop();
            CancelLuaCalibrationLocked("Physical-stick assistance selected.");
        }
        _feedback?.Stop();
        if (!armed && Autopilot.Active is not null)
            Autopilot.Stop("Shot assistance disabled. Autopilot stopped.");
        return _vision.SetArmed(armed, suspendedByOverlay: armed && _inPlayerMenu);
    }

    public bool SubmitVisionPrediction(VisionPrediction prediction)
    {
        bool accepted;
        long token = Volatile.Read(ref _lockMeasurementToken);
        long requested = token != 0 || _managedSteps is not null ? Stopwatch.GetTimestamp() : 0;
        lock (_sync)
        {
            if (token != 0) _lockMeasurements.Record(RuntimeLockPath.VisionSubmission, token, requested, Stopwatch.GetTimestamp());
            var before = _vision.Status;
            accepted = _vision.Submit(prediction, Stopwatch.GetTimestamp());
            if (accepted && _vision.StrokeStartDue(Stopwatch.GetTimestamp())) AdvanceVisionDeadlineLocked(requested);
            CancelLostLockFeedbackLocked(before);
            var identity = new FeedbackIdentity(prediction.SessionGeneration, prediction.ShotToken);
            if (accepted && _lockedFeedback != identity)
            {
                _lockedFeedback = identity;
                _feedback?.TryPublish(FeedbackCueKind.PlayerLocked, identity, _latest?.Input.ConnectionVersion ?? 0);
            }
        }
        _releaseScheduler?.Signal();
        return accepted;
    }

    public void SetVisionTrainingRecording(bool recording)
    {
        lock (_sync)
        {
            // The entry check and all script/recording transitions share this lock, so training
            // cannot race an enable request after VisionSession's earlier UI eligibility check.
            if (recording && (_engine.ScriptsEnabled || RecordingLocked || _navigation.Enabled || _navigationNeedsNeutral || _configuringInput || _inputNeedsNeutral || _voiceCommands.Enabled))
                throw new InvalidOperationException("Turn off sequences and controller navigation, release controls, and finish macro recording before recording manual gameplay training data.");
            _visionTrainingRecording = recording;
            _sticky.Reset();
            _smoother.Reset();
            _feedback?.Stop();
            _vision.SetTrainingRecording(recording);
        }
        _releaseScheduler?.Signal();
    }

    // The input loop writes under the same lock, so detaching also fences the last change.
    internal void AttachGameInputLog(GameInputLog log) { lock (_sync) _gameInputLog = log; }
    internal void DetachGameInputLog(GameInputLog log) { lock (_sync) if (_gameInputLog == log) _gameInputLog = null; }

    internal void SetVisionTrainingTrace(VisionTrainingTrace? trace)
    {
        // Polling and scheduled output use the same lock. Returning from detach fences every
        // producer, allowing the caller to finalize the trace without post-detach records.
        lock (_sync)
        {
            _visionTrainingTrace = trace;
            trace?.SetInputComposition(_input.CoPilotSettings, _latest?.Input.PrimaryConnected == true, _latest?.Input.CompanionConnected == true);
            _visionTrainingTraceAttachedAt = Stopwatch.GetTimestamp();
        }
    }

    public RecorderState Recording
    {
        get
        {
            lock (_sync)
                return UsesNativeEngine ? new(_latest?.Input.IsConnected == true, _nativeTake is not null || _startingTake,
                    _takeHasInput, _latest?.Input.SupportsBackgroundInput == true, _takeElapsed, _pending, _recordingNote)
                    : new(_latest?.Input.IsConnected == true, _recorder is not null, _recorder?.HasInput == true,
                    _latest?.Input.SupportsBackgroundInput == true,
                    _recorder?.ElapsedMs ?? 0, _pending, _recordingNote);
        }
    }

    public StudioRuntime(IControllerInput input, StudioProfile initial, StickDeadzone stickDeadzone, FeedbackDispatcher? feedback = null)
    {
        _input = input;
        _feedback = feedback;
        _stickDeadzone = stickDeadzone;
        _visionProfile = initial;
        _engine.Apply(initial);
        PoseSignals = SignalsFor(initial);
        _sticky.Configure(initial.StickyControls);
        _smoother.Configure(initial.Smoothing);
        if (UsesNativeEngine)
        {
            if (!Experimental) throw new InvalidOperationException("Native controller ownership requires Experimental.");
            _ = Task.Run(RunNativeDesktopAsync);
            return;
        }
        if (ControllerStepTrace.Enabled) _managedSteps = new();
        _releaseScheduler = new ReleaseScheduler(GetReleaseDeadline, AdvanceReleaseDeadline, HighResolutionReleaseTimer.TryCreate());
        _worker = new Thread(RunPoller) { IsBackground = true, Name = "Gamepad Studio input" };
        _worker.Start();
    }

    public void Apply(StudioProfile profile)
    {
        lock (_sync)
        {
            RequireTrainingStoppedLocked("applying or changing a macro profile");
            bool changed = _visionProfile.Id != profile.Id;
            _engine.Apply(profile);
            PoseSignals = SignalsFor(profile);
            _sticky.Configure(profile.StickyControls);
            _smoother.Configure(profile.Smoothing);
            _visionProfile = profile;
            _vision.UpdateAction(ResolveVisionActionLocked(_baseVisionAction));
            _navigation.ResetInput();
            InvalidateVisionLocked("Controller profile changed. Release the activation button, then turn vision assistance back on.");
            if (changed && UsesNativeEngine) _nextCue = ++_profileFeedbackToken;
            RestartNativeLocked();
            if (changed) _feedback?.TryPublish(FeedbackCueKind.ProfileChanged, new(0, ++_profileFeedbackToken), _latest?.Input.ConnectionVersion ?? 0);
        }
    }

    public void SetScriptsEnabled(bool enabled)
    {
        lock (_sync)
        {
            if (enabled) RequireTrainingStoppedLocked("enabling macro scripts");
            _engine.SetEnabled(enabled);
            InvalidateVisionLocked("Macro script state changed. Turn vision assistance back on when the conflict is resolved.");
            if (UsesNativeEngine)
            {
                if (_nativeOwner is null) RestartNativeLocked();
                else if (!enabled) _nativeOwner.DisableScriptsNow();
                else
                {
                    try { _nativeOwner.Command(EngineCommand.Scripts, 1); }
                    catch { _engine.SetEnabled(false); throw; }
                }
            }
        }
    }

    public void SetStickDeadzone(StickDeadzone settings)
    {
        lock (_sync) { CancelLuaCalibrationLocked("Controller response changed."); _stickDeadzone = settings; _smoother.Reset(); RestartNativeLocked(); }
    }

    public void SelectController(string? id)
    {
        lock (_sync)
        {
            _input.SelectDevice(id);
            _navigation.ResetInput();
            _sticky.Reset();
            _smoother.Reset();
            Interlocked.Increment(ref _selectionVersion);
            _engine.Tick(default, PaddleButtons.None, false, _clock.ElapsedMilliseconds);
            InvalidateVisionLocked("Physical controller selection changed.");
            RestartNativeLocked();
            NeutralizeLocked(_output);
        }
    }

    public void ReserveVirtualOutput() => _input.SetVirtualOutputActive(true);

    public void ReleaseVirtualOutputReservation()
    {
        lock (_sync)
        {
            if (_output is null)
                _input.SetVirtualOutputActive(false);
        }
    }

    public void StartRecording(RecordingChannels channels, bool replacePending = false)
    {
        lock (_sync)
        {
            RequireTrainingStoppedLocked("starting a macro recording");
            if (_navigation.Enabled || _navigationNeedsNeutral || _inputNeedsNeutral || _voiceCommands.Enabled)
                throw new InvalidOperationException("Exit controller navigation and release the controls before recording manual input.");
            if (_recorder is not null)
                return;
            if (_pending is not null && !replacePending)
                throw new InvalidOperationException("Save or discard the previous recording first.");
            if (_latest?.Input is not { IsConnected: true } input)
                throw new InvalidOperationException("Connect a controller to start a recording.");

            _recorder = new InputRecorder(channels);
            _sticky.Reset();
            _smoother.Reset();
            _pending = null;
            _recordingConnection = input.ConnectionVersion;
            _recordingBeganAt = _clock.ElapsedMilliseconds;
            _recordingNote = null;
            InvalidateVisionLocked("Recording started. Automatic release is off.");
            _engine.Tick(default, PaddleButtons.None, false, _recordingBeganAt);
        }
    }

    public void StopRecording()
    {
        lock (_sync)
        {
            if (UsesNativeEngine) FinishNativeInputLocked();
            else FinishRecording(_clock.ElapsedMilliseconds, null);
        }
    }

    public void DiscardRecording()
    {
        lock (_sync)
        {
            if (UsesNativeEngine) CancelNativeTakeLocked();
            _recorder = null;
            _pending = null;
            _recordingNote = null;
            InvalidateVisionLocked("Recording state changed. Automatic release is off.");
        }
    }

    private void FinishRecording(long now, string? note)
    {
        if (_recorder is null)
            return;
        _pending = _recorder.Stop("Untitled recording", now);
        _recorder = null;
        InvalidateVisionLocked("Recording finished. Automatic release is off.");
        _recordingNote = _pending is not null ? note
            : "No input was captured. Move an included physical control during recording, or choose All inputs and try again.";
    }

    public void Attach(IControllerOutput output)
    {
        if (UsesNativeEngine)
        {
            output.Dispose();
            throw new InvalidOperationException("A managed controller cannot be attached to the native owner.");
        }
        lock (_sync)
        {
            if (_stop.IsCancellationRequested)
            {
                output.Dispose();
                throw new ObjectDisposedException(nameof(StudioRuntime));
            }
            DisconnectOutput();
            _engine.Tick(default, PaddleButtons.None, false, 0);
            _outputStatus = output.Status;
            if (output.IsAvailable)
            {
                _input.SetVirtualOutputActive(output.UsesVirtualDevice);
                _output = output;
            }
            else
            {
                try { output.Dispose(); }
                finally { _input.SetVirtualOutputActive(false); }
            }
        }
    }

    public void StopOutput(bool stopScripts)
    {
        lock (_sync)
        {
            if (UsesNativeEngine)
            {
                RequestNativeOutput(_nativePeer, EngineRoute.Observe);
                if (stopScripts)
                {
                    _engine.SetEnabled(false);
                    CancelNativeTakeLocked();
                    _nativeOwner?.DisableScriptsNow();
                }
                InvalidateVisionLocked("Controller output stopped.");
                return;
            }
            if (stopScripts)
            {
                _engine.SetEnabled(false);
                if (_recorder is not null)
                {
                    _recorder = null;
                    _recordingNote = "Recording cancelled by Stop all.";
                }
            }
            else
                _engine.Tick(default, PaddleButtons.None, false, 0);
            DisconnectOutput();
        }
    }

    private void DisconnectOutput(string status = "Virtual output off")
    {
        _vision.ClearActionReceipt();
        _inputNeedsNeutral |= _input.CoPilotSettings.Enabled || Switches?.Enabled == true;
        _lastReleaseFeedback = _vision.Status.AutomatedReleases;
        if (_navigation.Enabled) { _navigation.Stop(); _navigationNeedsNeutral = true; }
        _sticky.Reset();
        _smoother.Reset();
        InvalidateVisionLocked("Virtual output stopped. Automatic release is off.");
        var output = _output;
        _output = null;
        _outputStatus = status;
        if (output is null)
            return;
        try { NeutralizeLocked(output); }
        finally
        {
            try { output.Dispose(); }
            finally { _input.SetVirtualOutputActive(false); }
        }
    }

    private sealed class PollWait(WaitHandle stop, WaitHandle? changed) : IDisposable
    {
        private readonly WaitHandle[]? _disconnected = changed is null ? null : [stop, changed];
        private PrecisionTimer? _timer;
        private WaitHandle[]? _active;

        public bool Wait(bool idle)
        {
            if (idle && _disconnected is not null)
            {
                Suspend();
                // WGI wakes us immediately on attach. Bound recovery if Windows misses the event.
                return WaitHandle.WaitAny(_disconnected, 100) != 0;
            }
            if (_active is null)
            {
                _timer = PrecisionTimer.TryStart(4);
                _active = _timer is null ? [stop] : [stop, _timer];
            }
            return _timer is null ? !stop.WaitOne(4) : WaitHandle.WaitAny(_active) != 0;
        }

        public void Dispose() => Suspend();

        private void Suspend()
        {
            _timer?.Dispose();
            _timer = null;
            _active = null;
        }
    }

    private void RunPoller()
    {
        try
        {
            _managedSteps?.Start((ulong)_requestedGeneration);
            Poll();
        }
        finally
        {
            List<Action>? releases = _applicationExiting ? [] : null;
            // No further reads or output after cancellation. Native calls can wait on a
            // driver, so keep their whole lifetime on this thread, outside the UI lock.
            try
            {
                try { StopOutput(stopScripts: true); }
                finally
                {
                    using var timing = BenchmarkTrace.Measure("runtime.endPolling");
                    if (releases is null) _input.EndPolling();
                    else _input.EndPollingForExit(releases);
                }
            }
            catch (Exception error) { _shutdownFailure = error; }
            finally
            {
                _managedSteps?.Stop();
                _pollingEnded.TrySetResult();
            }

            // Both readers are detached. From this point the poller owns only
            // detached native references and must not touch the runtime or HWND.
            if (releases is not null)
                foreach (var release in releases)
                {
                    try { release(); }
                    catch (Exception error) { Trace.TraceError("GameInput release failed: {0}", error.Message); }
                }
        }
    }

    private void Poll()
    {
        using var wait = new PollWait(_stop.Token.WaitHandle, _input.DeviceChanged);
        long connection = -1;
        double last = 0;
        double nextStats = 0;
        var intervals = new List<double>(160);
        var feedback = new PhysicalInputFeedback();
        double mean = 0, p95 = 0, p99 = 0;
        long paddlePulse = 0;
        var lastPaddles = PaddleButtons.None;
        while (!_stop.IsCancellationRequested)
        {
            bool idle = false;
            try
            {
                int selection = Volatile.Read(ref _selectionVersion);
                var input = _input.Poll();
                long sampleTicks = Stopwatch.GetTimestamp();
                if (input.PressedPaddles != PaddleButtons.None)
                {
                    paddlePulse++;
                    lastPaddles = input.PressedPaddles;
                }
                double elapsed = _clock.Elapsed.TotalMilliseconds;
                long now = (long)elapsed;
                uint visible = feedback.Sample(input.State, input.HeldPaddles | input.PressedPaddles,
                    input.IsConnected, input.ConnectionVersion, now);
                if (last > 0)
                    intervals.Add(elapsed - last);
                last = elapsed;
                if (elapsed >= nextStats && intervals.Count != 0)
                {
                    intervals.Sort();
                    mean = intervals.Average();
                    p95 = intervals[(int)Math.Ceiling(intervals.Count * .95) - 1];
                    p99 = intervals[(int)Math.Ceiling(intervals.Count * .99) - 1];
                    intervals.Clear();
                    nextStats = elapsed + 500;
                }

                long lockToken = Volatile.Read(ref _lockMeasurementToken), lockRequested = lockToken != 0 ? Stopwatch.GetTimestamp() : 0;
                lock (_sync)
                {
                    if (selection != _selectionVersion)
                        continue;
                    long stepStarted = _managedSteps is not null ? Stopwatch.GetTimestamp() : 0;
                    if (lockToken != 0) _lockMeasurements.Record(RuntimeLockPath.InputPoll, lockToken, lockRequested, Stopwatch.GetTimestamp());
                    if (connection != input.ConnectionVersion)
                    {
                        connection = input.ConnectionVersion;
                        _navigation.ResetInput();
                        _sticky.Reset();
                        _smoother.Reset();
                        _engine.Tick(default, PaddleButtons.None, false, now);
                        // A wireless pad can sleep while the stream and its input channel stay live.
                        // Keep the run through a neutral wake. The arbiter still checks every manual input.
                        if (Autopilot.Active?.Owner.WirelessRemotePlay == true && _output is IXboxStreamOutput { IsAvailable: true }
                            && (!input.IsConnected || input.Device is { Transport: "Wireless adapter" }))
                            _feedback?.Stop();
                        else
                            InvalidateVisionLocked("Physical controller connection changed. Automatic release is off.");
                    }
                    bool inPlayerMenu = _playerNavigation?.Sample(ref input, now) == true;
                    if (inPlayerMenu && !_inPlayerMenu)
                    {
                        CancelLuaCalibrationLocked("Player controls opened.");
                        _sticky.Reset(); _smoother.Reset(); _navigation.ResetInput();
                        _engine.Tick(default, PaddleButtons.None, false, now);
                        _feedback?.Stop();
                        NeutralizeLocked(_output);
                    }
                    _inPlayerMenu = inPlayerMenu;
                    ControllerState state;
                    ControllerState pickupState = default;
                    bool pickingUp = !inPlayerMenu && SampleLuaCalibrationPickupLocked(input, now, out pickupState);
                    if (!_configuringInput && !inPlayerMenu) _navigation.Sample(input.NavigationState, input.HeldPaddles | input.PressedPaddles, input.NavigationConnected, now);
                    if (!_configuringInput && _inputNeedsNeutral && input.IsConnected
                        && ControlMap.PressedMask(input.State, input.HeldPaddles | input.PressedPaddles) == 0
                        && _stickDeadzone.Apply(input.State) is { LeftX: 0, LeftY: 0, RightX: 0, RightY: 0 })
                        _inputNeedsNeutral = false;
                    if (!_navigation.Enabled && _navigationNeedsNeutral && input.IsConnected
                        && ControlMap.PressedMask(input.State, input.HeldPaddles | input.PressedPaddles) == 0
                        && _stickDeadzone.Apply(input.State) is { LeftX: 0, LeftY: 0, RightX: 0, RightY: 0 })
                        _navigationNeedsNeutral = false;
                    var assigned = _vision.Status.Armed && _vision.Action.HasAssignedTrigger ? _vision.Action : null;
                    if (inPlayerMenu || _navigation.Enabled || _navigationNeedsNeutral || _configuringInput || _inputNeedsNeutral)
                        state = default;
                    else if (_recorder is not null)
                    {
                        // Capture from the physical sample before any script or virtual-output processing.
                        // The unfiltered sample remains available for manual play during the take.
                        if (!input.IsConnected || input.ConnectionVersion != _recordingConnection)
                        {
                            _recorder = null;
                            _recordingNote = "Recording cancelled because the controller connection changed.";
                        }
                        else if (now >= _recordingBeganAt && !_recorder.Capture(input.State, now))
                            FinishRecording(now, "Recording limit reached. Review the take before saving.");
                        state = input.IsConnected ? input.State : default;
                    }
                    else if (_visionTrainingRecording)
                        state = input.IsConnected ? input.State : default;
                    else
                    {
                        var calibrationTrigger = SampleLuaCalibrationLocked(input, now);
                        bool manualActive = input.IsConnected && _output?.IsAvailable == true;
                        var bindingInput = assigned?.WithoutAssignedTrigger(input.State) ?? input.State;
                        var manual = _smoother.Sample(_stickDeadzone.Apply(bindingInput), now, manualActive);
                        manual = _sticky.Sample(manual, manualActive);
                        if (assigned is not null) manual = assigned.WithoutAssignedTrigger(manual);
                        var voice = _voiceCommands.Sample(Stopwatch.GetTimestamp());
                        var reserved = assigned?.ReservedPaddles ?? PaddleButtons.None;
                        var engineHeld = input.HeldPaddles & ~reserved;
                        var enginePressed = input.PressedPaddles & ~reserved;
                        state = VoiceCommandArbiter.Compose(_engine.Tick(bindingInput, engineHeld, input.IsConnected, now, enginePressed,
                            manual, calibrationTrigger ?? voice.Sequence,
                            yieldToShot: _engine.ActivePluginTrigger is null && !_luaCalibrationControl.HasValue && !VisionMacroConflict()
                                && _vision.ClaimsShot(input.State, input.HeldPaddles, input.PressedPaddles)), voice.Pulse);
                    }
                    if (pickingUp) state = pickupState;
                    if (_luaCalibrationConsumed is { } consumed && !ControlMap.IsPressed(consumed, input.State, input.HeldPaddles))
                        _luaCalibrationConsumed = null;
                    if (_luaCalibrationControl is { } trialControl) state = ControlMap.Consume(state, (uint)trialControl);
                    else if (_luaCalibrationConsumed is { } heldControl) state = ControlMap.Consume(state, (uint)heldControl);
                    state = _stickDeadzone.Apply(state);
                    var beforeVision = _vision.Status;
                    var beforeSchedule = _vision.ScheduledRelease;
                    if (input.IsConnected && _strokeCapture.Active)
                        _strokeCapture.Observe(input.State, now);
                    if (_engine.Status.IsActive && Movement.Current != null) Movement.Cancel("Script running. Release and hold again.");
                    if (_engine.Status.IsActive && Autopilot.Active != null) Autopilot.Stop("Macro script started. Autopilot stopped.");
                    bool virtualTriggerHeld = IsLuaPluginTriggerActiveLocked();
                    state = _vision.Sample(input.State, state, input.IsConnected, _output?.IsAvailable == true,
                        _recorder is not null || VisionMacroConflict(), Stopwatch.GetTimestamp(), sampleTicks, input.HeldPaddles, input.PressedPaddles,
                        virtualTriggerHeld: virtualTriggerHeld);
                    if (_vision.ScheduledRelease != beforeSchedule) _releaseScheduler?.Signal();
                    CancelLostLockFeedbackLocked(beforeVision);
                    _latestInputSampleTicks = sampleTicks;
                    bool accepted = WriteTracedOutputLocked(state, VisionTrainingTraceKind.Poll, sampleTicks, input, stepStarted);
                    CompleteLuaCalibrationLocked(input, state, accepted, now);
                    PublishReleaseFeedbackLocked();
                    Volatile.Write(ref _latest, new(input, state, _output is not null, _outputStatus,
                        _engine.Status, mean, p95, p99, paddlePulse, lastPaddles, visible));
                    idle = !input.IsConnected && input.Devices is { Count: 0 } && _input.DeviceChanged is not null
                        && !input.NavigationConnected && !_input.CoPilotSettings.Enabled && !_configuringInput
                        && _output is null && _recorder is null && !_visionTrainingRecording && !_vision.Status.Armed
                        && !_engine.Status.IsActive && !_voiceCommands.Enabled && !_navigation.Enabled
                        && !_luaCalibrationRunning && _luaCalibrationPickupAt == 0 && Autopilot.Active == null;
                }
            }
            catch (Exception error)
            {
                lock (_sync)
                {
                    if (_recorder is not null)
                    {
                        _recorder = null;
                        _recordingNote = "Recording cancelled after a controller error.";
                    }
                    _engine.Stop();
                    try { DisconnectOutput($"Input paused. {error.Message}"); }
                    catch { _outputStatus = "Input paused after a controller error"; }
                    var previous = Latest;
                    if (previous is not null)
                        Volatile.Write(ref _latest, previous with
                        {
                            Input = previous.Input with { IsConnected = false, State = default, HeldPaddles = PaddleButtons.None },
                            OutputActive = false, Output = default, OutputStatus = _outputStatus, VisibleControls = 0
                        });
                }
            }
            if (idle)
            {
                // The disconnected interval is not a sample of active controller latency.
                last = mean = p95 = p99 = 0;
                intervals.Clear();
            }
            if (!wait.Wait(idle)) break;
        }
    }

    private void RequestShutdown()
    {
        lock (_shutdown)
            if (!_finalized && !_stop.IsCancellationRequested) { _stop.Cancel(); NativeEngine?.Interrupt(); }
    }

    internal void BeginApplicationExit()
    {
        _applicationExiting = true;
        RequestShutdown();
    }

    public async ValueTask DisposeAsync()
    {
        using var timing = BenchmarkTrace.Measure("runtime.disposeAsync");
        RequestShutdown();
        // Return to the HWND synchronization context before releasing window subscriptions.
        await _pollingEnded.Task;
        FinishShutdown(waitForRelease: !_applicationExiting);
    }

    public void Dispose()
    {
        RequestShutdown();
        FinishShutdown();
    }

    private void FinishShutdown(bool waitForRelease = true)
    {
        lock (_shutdown)
        {
            if (_finalized) return;
            using var timing = BenchmarkTrace.Measure("runtime.dispose");
            if (UsesNativeEngine) _pollingEnded.Task.GetAwaiter().GetResult();
            else if (waitForRelease) using (BenchmarkTrace.Measure("runtime.join")) _worker!.Join();
            _finalized = true;
            try { using (BenchmarkTrace.Measure("runtime.scheduler")) _releaseScheduler?.Dispose(); }
            finally
            {
                try { using (BenchmarkTrace.Measure("runtime.feedback")) _feedback?.Dispose(); }
                finally
                {
                    try { using (BenchmarkTrace.Measure("runtime.input")) _input.Dispose(); }
                    finally { _stop.Dispose(); }
                }
            }
            if (_shutdownFailure is not null)
                throw new InvalidOperationException("Controller shutdown failed.", _shutdownFailure);
        }
    }

    private string? VisionArmBlockerLocked(bool autopilot = false)
    {
        if (_latest?.Input.IsConnected != true)
            return "Connect your physical controller before turning on assistance.";
        if (UsesNativeEngine ? !NativeOutputActive : _output?.IsAvailable != true)
            return "Connect controller output before turning on assistance.";
        if (RecordingLocked)
            return "Stop macro recording before turning on assistance.";
        if (_navigation.Enabled || _navigationNeedsNeutral)
            return "Turn off controller switch navigation and release controls before turning on assistance.";
        if (_voiceCommands.Enabled)
            return "Stop voice commands before turning on assistance.";
        if (_configuringInput || _inputNeedsNeutral)
            return "Release controller controls before turning on assistance.";
        // Autopilot supplies its own virtual shot trigger without a manual button assignment.
        if (!autopilot && !string.IsNullOrEmpty(_baseVisionAction.ControllerActionPluginId) && _vision.Action.TriggerControlsMask == 0 && !_vision.Action.AllowVirtualTrigger)
            return "Assign this add-on (or a chained Lua macro using it) to a button or paddle on the Controls page before turning on assistance.";
        if ((UsesNativeEngine ? _latest?.Macro.IsActive == true : _engine.Status.IsActive) || VisionMacroConflict(includePlayerMenu: false))
            return "Disable conflicting macro scripts or sticky controls before turning on assistance.";
        return null;
    }

    private bool VisionMacroConflict(bool includePlayerMenu = true)
    {
        if ((includePlayerMenu && _inPlayerMenu) || _navigation.Enabled || _navigationNeedsNeutral || _configuringInput || _inputNeedsNeutral || _voiceCommands.Enabled) return true;
        // A running sequence yields when the shot control is pressed, so it does not suspend assistance.
        // A measured Lua trial must finish without an assisted shot.
        if (_luaCalibrationControl.HasValue && _engine.Status.IsActive) return true;
        // Right-axis input does not activate an idle digital-button binding.
        if (_vision.Action.Kind == VisionActionKind.RightStickStroke) return false;
        if (_visionProfile.StickyControls.Contains(_vision.Settings.ShootButton)) return true;
        if (!_engine.ScriptsEnabled) return false;
        var binding = _visionProfile.GetBinding(_vision.Settings.ShootButton);
        return binding.Enabled && binding.Script != ScriptKind.Passthrough;
    }

    private void RequireTrainingStoppedLocked(string action)
    {
        if (_configuringInput) throw new InvalidOperationException("Controller inputs are being configured. Try again shortly.");
        if (_visionTrainingRecording)
            throw new InvalidOperationException($"Finish the gameplay training take before {action}. Training captures manual input only.");
    }

    private void InvalidateVisionLocked(string reason)
    {
        _managedSteps?.Invalidate();
        if (UsesNativeEngine) { _motionRevision++; _motionStarting = false; _motionMessage = reason; _motionDetails = null; }
        _nativeOwner?.RevokeNow();
        Movement.Configure(null);
        Autopilot.Stop(reason);
        CancelLuaCalibrationLocked(reason);
        ResetVoiceCommandsLocked(reason);
        _feedback?.Stop();
        _vision.Invalidate(reason, disarm: true);
        _releaseScheduler?.Signal();
    }

    private ReleaseDeadline? GetReleaseDeadline()
    {
        lock (_sync) return _stop.IsCancellationRequested ? null : _vision.ScheduledRelease;
    }

    private void AdvanceReleaseDeadline(long callbackTimestamp)
    {
        long token = Volatile.Read(ref _lockMeasurementToken), requested = token != 0 ? Stopwatch.GetTimestamp() : 0;
        lock (_sync)
        {
            if (token != 0) _lockMeasurements.Record(RuntimeLockPath.ReleaseDeadline, token, requested, Stopwatch.GetTimestamp());
            AdvanceVisionDeadlineLocked(callbackTimestamp);
        }
    }

    private void AdvanceVisionDeadlineLocked(long started)
    {
        if (_stop.IsCancellationRequested) return;
        var before = _vision.Status;
        // Callback time can precede waiting for this lock. Recheck lateness
        // and physical-input freshness using the clock after ownership is acquired.
        if (!_vision.TryAdvanceDeadline(Stopwatch.GetTimestamp())) { CancelLostLockFeedbackLocked(before); return; }
        try
        {
            WriteTracedOutputLocked(_vision.Output, VisionTrainingTraceKind.DeadlineOutput,
                _latestInputSampleTicks, _latest?.Input ?? default, started);
            PublishReleaseFeedbackLocked();
            if (_latest is { } previous)
                Volatile.Write(ref _latest, previous with { Output = _vision.Output, OutputActive = _output is not null });
        }
        catch (Exception)
        {
            try { DisconnectOutput("Vision release stopped after an output error."); }
            catch { _outputStatus = "Vision release stopped after an output error."; }
        }
    }

    private void PublishReleaseFeedbackLocked()
    {
        var status = _vision.Status;
        if (status.AutomatedReleases == _lastReleaseFeedback) return;
        _lastReleaseFeedback = status.AutomatedReleases;
        if (_output is not null)
            _feedback?.TryPublish(FeedbackCueKind.Released, new(status.SessionGeneration, status.ShotToken), _latest?.Input.ConnectionVersion ?? 0);
    }

    private void CancelLostLockFeedbackLocked(VisionStatusSnapshot before)
    {
        if (before.ShotToken != 0 && _vision.Status.ShotToken == 0
            && before.State is VisionRunState.TrackingShot or VisionRunState.ReleaseScheduled)
            _feedback?.Stop();
    }

    private bool WriteTracedOutputLocked(ControllerState state, VisionTrainingTraceKind kind,
        long sampleTicks, ControllerSample input, long started)
    {
        var trace = _visionTrainingTrace;
        if (trace is null || sampleTicks < _visionTrainingTraceAttachedAt)
        {
            bool sent = WriteOutputLocked(state, kind, sampleTicks, input.IsConnected, started);
            RecordGameInputLocked(state, sampleTicks, input, sent);
            return sent;
        }
        bool outputAvailable = _output?.IsAvailable == true;
        long before = Stopwatch.GetTimestamp();
        bool accepted = false;
        try { accepted = WriteOutputLocked(state, kind, sampleTicks, input.IsConnected, started); return accepted; }
        finally
        {
            long after = Stopwatch.GetTimestamp();
            trace.Record(new(kind, sampleTicks, before, after, input.State, state,
                input.IsConnected, input.ConnectionVersion, input.HeldPaddles, input.PressedPaddles,
                outputAvailable, accepted));
            RecordGameInputLocked(state, sampleTicks, input, accepted);
        }
    }

    private void RecordGameInputLocked(ControllerState state, long sampleTicks, ControllerSample input, bool accepted) =>
        _gameInputLog?.Record(new(sampleTicks, Stopwatch.GetTimestamp(), input.State, state, input.HeldPaddles, input.IsConnected, accepted));

    private void NeutralizeLocked(IControllerOutput? output)
    {
        if (output is null) return;
        if (_managedSteps is not { } steps)
        {
            output.Neutralize();
            return;
        }
        // Neutralize returns void. Record the local handoff, without claiming delivery.
        bool live = output is IXboxStreamOutput or { UsesVirtualDevice: true };
        long before = Stopwatch.GetTimestamp();
        try { output.Neutralize(); }
        finally
        {
            steps.Offer(before, before, before, Stopwatch.GetTimestamp(),
                command: true, live: live, accepted: false, neutral: true);
        }
    }

    private bool WriteOutputLocked(ControllerState state, VisionTrainingTraceKind kind, long sampleTicks,
        bool connected, long started)
    {
        bool command = kind != VisionTrainingTraceKind.Poll;
        long physicalSample = !command && connected ? sampleTicks : 0;
        var output = _output;
        bool accepted = false;
        long completed = 0;
        if (_managedSteps is { } steps)
        {
            // The waiting placeholder accepts writes but has no destination.
            bool live = output is IXboxStreamOutput or { UsesVirtualDevice: true };
            long before = Stopwatch.GetTimestamp();
            try { accepted = Handoff(output, state, physicalSample); }
            finally
            {
                completed = Stopwatch.GetTimestamp();
                steps.Offer(sampleTicks, started, before, completed, command, live, accepted);
            }
        }
        else accepted = Handoff(output, state, physicalSample);
        if (accepted)
        {
            _vision.RecordOutputSubmitted(state, completed != 0 ? completed : Stopwatch.GetTimestamp());
            return true;
        }
        if (output is not null) DisconnectOutput(output.Status);
        return false;
    }

    // The sole report-writing path for polling and deadline wakes alike.
    private static bool Handoff(IControllerOutput? output, ControllerState state, long physicalSample) =>
        output is not null && (physicalSample > 0 && output is ISampledStreamOutput sampled
            ? sampled.TryWriteSampled(state, physicalSample) : output.TryWrite(state));
}
