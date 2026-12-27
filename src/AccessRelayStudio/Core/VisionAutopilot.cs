using System.Text.Json;

namespace AccessRelayStudio.Core;

// Contract 26. The host owns capture, pose/OCR inference, safety guards and all controller access.
// Live hands-free autopilot is restricted to offline sessions and yields immediately on manual input.
public readonly record struct VisionAutopilotHudCrop(string Key, VisionCrop Crop);

public readonly record struct VisionAutopilotHudSample(long CaptureTicks, IReadOnlyDictionary<string, VisionTextRegion[]> Regions);

public readonly record struct VisionAutopilotDecision(
    string Status,
    double X = 0,
    double Y = 0,
    bool Active = false,
    ControlId TapButton = 0,
    int TapDurationMs = 70,
    bool TriggerVisionAction = false,
    bool StopRequired = false,
    bool OfflineEligible = true)
{
    public AutopilotActionRequest? ActionRequest { get; init; }
    // Physical right trigger, independent of the virtual shot action.
    public bool Sprint { get; init; }
    // Optional controller axes belong to this observation only. They never
    // synthesize a physical trigger or take priority over an active shot.
    public byte LeftTrigger { get; init; }
    public int TriggerPressMs { get; init; }
    public int TriggerRestMs { get; init; }
    public short RightX { get; init; }
    public short RightY { get; init; }
    // Queue a second tap on a new button request. Keep true on subsequent
    // observations while that second press remains appropriate.
    public bool RepeatTap { get; init; }
}

public interface IVisionAutopilotSession
{
    IReadOnlyList<VisionAutopilotHudCrop> HudCrops { get; }
    void ObserveHud(in VisionAutopilotHudSample hud);
    VisionAutopilotDecision Analyze(in VisionSceneInput scene, ReadOnlySpan<byte> frame, int stride);
    JsonElement ExportStatus();
}

public interface IVisionAutopilotPlugin
{
    VisionCaptureModelSet AutopilotModels { get; }
    IVisionAutopilotSession CreateAutopilotSession(JsonElement settings);
    JsonElement ExportAutopilotState();
    JsonElement UpdateAutopilotSettings(JsonElement settings);
    JsonElement ResetAutopilotProgress(JsonElement request);
}

// Single-owner hands-free controller state machine. Any physical input, staleness,
// online-mode cue or host stop immediately ends the active run.
internal sealed class VisionAutopilot
{
    internal sealed record Binding(
        string Id,
        IVisionAutopilotPlugin Plugin,
        JsonElement Settings,
        string ModelRoot,
        VisionCaptureModelSet Models,
        AutopilotActions? Actions = null, string? MovementId = null, StickDeadzone Deadzone = default, bool WirelessRemotePlay = false);

    internal sealed record Result(long Ticks, VisionAutopilotDecision Decision);

    internal sealed class Run(Binding binding, long started, IVisionAutopilotSession session)
    {
        internal readonly Binding Owner = binding;
        internal readonly long Started = started;
        internal readonly IVisionAutopilotSession Session = session;
        internal volatile Result? Latest;
        internal volatile bool ControllerDisconnected;
        internal volatile string? AbortReason;
        internal volatile bool CancelPendingAction;
        private long _delivered;

        internal IReadOnlyList<VisionAutopilotHudCrop> HudCrops => Session.HudCrops;

        internal void ObserveHud(in VisionAutopilotHudSample hud)
        {
            try
            {
                Session.ObserveHud(hud);
                if (Session is IAutopilotActionSession actions)
                {
                    if (actions.AbortReason is { } reason) AbortReason = reason;
                    CancelPendingAction = actions.CancelPendingAction;
                }
            }
            catch (Exception)
            {
                // Background HUD read failures must not crash capture or live shot timing.
            }
        }

        internal void Observe(in VisionSceneInput scene, ReadOnlySpan<byte> frame, int stride)
        {
            var ticks = scene.Sample.CaptureTicks;
            if (ticks < Started || (Latest is { } prior && ticks <= prior.Ticks)) return;
            try
            {
                if (Owner.Actions?.Result is { } completed && completed.Sequence > _delivered &&
                    ticks > completed.Ticks && Session is IAutopilotActionSession actions)
                {
                    actions.ActionFinished(completed);
                    _delivered = completed.Sequence;
                }
                var result = Session.Analyze(scene, frame, stride);
                if (!double.IsFinite(result.X) || !double.IsFinite(result.Y))
                    result = new("Invalid autopilot sample. Autopilot stopped.", StopRequired: true);
                Latest = new(ticks, result);
            }
            catch (Exception)
            {
                Latest = new(ticks, new VisionAutopilotDecision("Autopilot analysis failed. Autopilot stopped.", StopRequired: true));
            }
        }

        internal JsonElement? ExportStatus()
        {
            try
            {
                return Session.ExportStatus();
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private volatile Run? _run;
    private Result? _approved;
    private long? _pulseStart;
    private bool _pulse;
    private long _lastTapResultTicks, _tapUntil, _repeatAfter;
    private ushort _tapButton;
    private (ushort Button, long Duration) _repeatTap;
    private bool _virtualTriggerActive;
    private long _triggerStartedAt, _triggerAttemptBaseline, _triggerCooldownUntil;
    private volatile string _message = "Off";

    internal Run? Active => _run;
    internal bool VirtualTriggerHeld => _virtualTriggerActive;

    internal object Snapshot
    {
        get
        {
            var run = _run;
            return new
            {
                id = run?.Owner.Id,
                active = run != null,
                virtualTriggerHeld = _virtualTriggerActive,
                message = run?.ControllerDisconnected == true
                    ? "Controller disconnected. Autopilot is still running. Press F9 or use Stop All to stop."
                    : run?.Latest?.Decision.Status ?? _message,
                details = run?.ExportStatus(),
            };
        }
    }

    internal static string? ActiveControl(ControllerState physical, PaddleButtons paddles, StickDeadzone deadzone)
    {
        if (physical.Buttons != 0 || paddles != PaddleButtons.None)
        {
            foreach (var control in ControlMap.TriggerOrder)
                if (ControlMap.IsPressed(control, physical, paddles)) return ControlMap.Label(control);
            return "Guide button";
        }
        if (physical.LeftTrigger > 25) return "left trigger";
        if (physical.RightTrigger > 25) return "right trigger";
        var sticks = deadzone.Apply(physical);
        static bool Moved(short x, short y) => (long)x * x + (long)y * y > 5000L * 5000;
        if (Moved(sticks.LeftX, sticks.LeftY)) return "left stick";
        if (Moved(sticks.RightX, sticks.RightY)) return "right stick";
        return null;
    }

    // Called under the same controller lock as Sample.
    internal void Start(Binding binding, IVisionAutopilotSession session, long now)
    {
        _approved = null;
        _lastTapResultTicks = 0;
        _repeatAfter = 0;
        _repeatTap = default;
        _tapButton = 0;
        _tapUntil = 0;
        _virtualTriggerActive = false;
        _triggerStartedAt = 0;
        _triggerAttemptBaseline = 0;
        _triggerCooldownUntil = 0;
        _run?.Owner.Actions?.Cancel(now);
        _pulseStart = null;
        _run = new(binding, now, session);
        _message = "Autopilot active. Move any physical control or press F9 to stop.";
    }

    internal void Stop(string message)
    {
        _run?.Owner.Actions?.Cancel(System.Diagnostics.Stopwatch.GetTimestamp());
        _run = null;
        _pulseStart = null;
        _repeatTap = default;
        _approved = null;
        _tapButton = 0;
        _tapUntil = 0;
        _virtualTriggerActive = false;
        _triggerStartedAt = 0;
        _triggerCooldownUntil = 0;
        _message = message;
    }

    internal void Poll(
        ControllerState physical,
        ControllerState composed,
        PaddleButtons heldPaddles,
        PaddleButtons pressedPaddles,
        bool eligible,
        bool visionArmed,
        bool shotInFlight,
        long lastAttemptId,
        bool holdingCancelledTrigger,
        double maxShotDurationMs,
        long now,
        long frequency)
    {
        _approved = null;
        if (_run is not { } run)
        {
            _virtualTriggerActive = false;
            _tapButton = 0;
            _tapUntil = 0;
            return;
        }
        if (run.AbortReason is { } reason)
        {
            Stop(reason);
            return;
        }
        var actions = run.Owner.Actions;
        if (!eligible)
        {
            Stop("Autopilot stopped: controller input, output, or capture became unavailable.");
            return;
        }
        if (ActiveControl(physical, heldPaddles | pressedPaddles, run.Owner.Deadzone) != null)
        {
            Stop("Manual input detected. Autopilot stopped.");
            return;
        }
        if (_virtualTriggerActive)
        {
            long maxTriggerTicks = (long)Math.Ceiling(Math.Clamp(maxShotDurationMs, 400, 3000) * frequency / 1000.0);
            if (!visionArmed || holdingCancelledTrigger || lastAttemptId > _triggerAttemptBaseline || now - _triggerStartedAt > maxTriggerTicks)
            {
                _virtualTriggerActive = false;
                _triggerCooldownUntil = now + (long)Math.Round(0.45 * frequency);
            }
        }
        // A single controller poll can be shorter than a game frame. Keep
        // steering active through a visible button-up interval between taps.
        var repeat = _repeatTap;
        _repeatTap = default;
        bool releasedThisPoll = _tapButton != 0 && now >= _tapUntil;
        if (releasedThisPoll)
        {
            if (repeat.Button != 0) _repeatAfter = now + (long)Math.Ceiling(.020 * frequency);
            _tapButton = 0;
            _tapUntil = 0;
        }
        if (run.Latest is { } sample)
        {
            if (!sample.Decision.OfflineEligible)
            {
                Stop(string.IsNullOrWhiteSpace(sample.Decision.Status) ? "Offline mode required. Autopilot stopped." : sample.Decision.Status);
                return;
            }
            if (sample.Decision.StopRequired)
            {
                Stop(string.IsNullOrWhiteSpace(sample.Decision.Status) ? "Autopilot stopped." : sample.Decision.Status);
                return;
            }
            long ageTicks = now - sample.Ticks;
            if (now < sample.Ticks || ageTicks > frequency / 5)
            {
                actions?.Cancel(now);
                _approved = null;
                _tapButton = 0;
                _tapUntil = 0;
                if (!_virtualTriggerActive && !shotInFlight && ageTicks > frequency * 2)
                    Stop("Autopilot timed out waiting for fresh video.");
                return;
            }
            if (sample.Decision.ActionRequest is { } request)
            {
                _tapButton = 0;
                _tapUntil = 0;
                if (_virtualTriggerActive || shotInFlight || run.CancelPendingAction) actions?.Cancel(now);
                else actions?.Poll(request, now, frequency);
                return;
            }
            if (actions is { Running: true })
            {
                actions.Cancel(now);
                return;
            }
            // Require a newly captured pose after relinquishing script output.
            if (actions?.Result is { } finished && sample.Ticks <= finished.Ticks) return;
            _approved = sample;
            if (sample.Decision.LeftTrigger == 0 || sample.Decision.Sprint || shotInFlight || _virtualTriggerActive)
                _pulseStart = null;
            else
                _pulse = VisionAxisAssist.Pressed(now - (_pulseStart ??= now), frequency,
                    sample.Decision.TriggerPressMs, sample.Decision.TriggerRestMs);
            if (!_virtualTriggerActive && !shotInFlight)
            {
                if (sample.Decision.TriggerVisionAction && visionArmed && now >= _triggerCooldownUntil)
                {
                    _virtualTriggerActive = true;
                    _triggerStartedAt = now;
                    _triggerAttemptBaseline = lastAttemptId;
                    _tapButton = 0;
                    _tapUntil = 0;
                }
                else if (sample.Decision.TapButton != 0 && sample.Ticks != _lastTapResultTicks)
                {
                    uint raw = (uint)sample.Decision.TapButton;
                    if (raw > 0 && raw <= ushort.MaxValue)
                    {
                        _lastTapResultTicks = sample.Ticks;
                        _tapButton = (ushort)raw;
                        int durationMs = Math.Clamp(sample.Decision.TapDurationMs, 30, 180);
                        _tapUntil = now + (long)Math.Ceiling(durationMs * frequency / 1000.0);
                        if (sample.Decision.RepeatTap) _repeatTap = (_tapButton, _tapUntil - now);
                    }
                }
                else if (repeat.Button != 0 && sample.Decision.RepeatTap)
                {
                    if (_tapButton != 0 || now < _repeatAfter)
                        _repeatTap = repeat;
                    else
                    {
                        _tapButton = repeat.Button;
                        _tapUntil = now + repeat.Duration;
                    }
                }
            }
        }
        else if (!_virtualTriggerActive && !shotInFlight && now - run.Started > frequency * 20)
        {
            Stop("Autopilot timed out waiting for player poses.");
        }
    }

    internal ControllerState Apply(ControllerState state, bool shotActive)
    {
        if (_run is null || shotActive || _virtualTriggerActive) return state;
        if (_run.Owner.Actions is { Running: true } actions) return actions.Output;
        var next = state;
        if (_approved?.Decision is { Active: true } move)
        {
            static short Axis(double n) => (short)Math.Round(Math.Clamp(n, -1, 1) * short.MaxValue);
            next = next with { LeftX = Axis(move.X), LeftY = Axis(move.Y) };
            if (move.LeftTrigger != 0 && _pulse && !move.Sprint && state.RightTrigger == 0) next = next with { LeftTrigger = move.LeftTrigger };
            if (move.RightX != 0 || move.RightY != 0)
                next = next with { RightX = move.RightX, RightY = move.RightY };
            if (move.Sprint && move.Y > .25) next = next with { RightTrigger = byte.MaxValue };
        }
        if (_tapButton != 0)
            next = next with { Buttons = (ushort)(next.Buttons | _tapButton) };
        return next;
    }
}
