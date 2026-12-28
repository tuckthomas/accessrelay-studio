using System.Text.Json;

namespace AccessRelayStudio.Core;

// Contract 25. The host owns capture, pose inference and all controller access.
// A tracker is created on the pose worker for one physical hold only.
public interface IVisionMovementPlugin
{
    VisionCaptureModelSet MovementModels { get; }
    bool AllowManualSteering => false;
    // Contract 29. X and Y drive only the selected stick. Right-stick trackers
    // receive horizontal flicks and never own walking or buttons.
    bool UsesRightStick => false;
    // Contract 30. Opt in to bounded RT taps during a physical LT hold.
    bool UsesRightTriggerPulses => false;
    VisionCrop? MovementRegion => null;
    IVisionMovementTracker CreateMovementTracker(JsonElement settings);
}

public interface IVisionMovementTracker
{
    VisionMovementDecision Analyze(in VisionSceneInput scene, ReadOnlySpan<byte> frame, int stride);
}

// Contract 27. A coordinator owns a dedicated tracker and forwards its output through
// the existing safety gates. Coordinates are current observations, never cached movement.
public interface ICoordinatedMovementTracker : IVisionMovementTracker
{
    VisionPoint? ScreenMarker { get; }
    VisionPoint? WorldPosition { get; }
    // Observe the same subject between movement turns. Reset clears motion, not learned appearance.
    VisionPersonPose? ObserveSubject(in VisionSceneInput scene, VisionPoint? marker, bool paused);
    void Reset();
    double DistanceScale { set; }
}

public readonly record struct VisionMovementDecision(string Status, double X = 0, double Y = 0, bool Tracked = false, bool ReleaseRequired = false)
{
    public bool Sprint { get; init; }
    public VisionAxisAssist Assist { get; init; }
    // Reuse this observation's spatial filter for coordinated actions.
    public VisionPersonPose[]? Subjects { get; init; }
    public VisionPoint? Target { get; init; }
    // Positive, increasing request number within a hold. Repeated samples
    // with the same number cannot start another tap.
    public int RightTriggerPulse { get; init; }
}

// Optional axes for a tracked movement. Timing runs at controller frequency,
// independent of the camera frame rate. A manual stick always owns its axis.
public readonly record struct VisionAxisAssist(double TriggerLimit, int PressMs, int RestMs,
    short RightY, double NeutralLimit, bool FollowLeftTrigger)
{
    internal bool Enabled => TriggerLimit > 0 || RightY != 0;
    internal static bool Pressed(long elapsed, long frequency, int press, int rest)
    {
        if (press <= 0 || rest <= 0) return true;
        return elapsed * 1000.0 / frequency % ((long)press + rest) < press;
    }

    internal ControllerState Apply(ControllerState state, bool pulse)
    {
        if (state.RightTrigger > 0) return state;
        double speed = Math.Sqrt((double)state.LeftX * state.LeftX + (double)state.LeftY * state.LeftY) / short.MaxValue;
        bool assist = TriggerLimit > 0 && speed < TriggerLimit;
        if (assist && pulse && state.LeftTrigger == 0) state = state with { LeftTrigger = byte.MaxValue };
        if (RightY != 0 && state.RightX == 0 && state.RightY == 0 &&
            (speed <= NeutralLimit || FollowLeftTrigger && (assist || state.LeftTrigger > 25)))
            state = state with { RightY = RightY };
        return state;
    }
}

// The poll owns holds. The worker can only publish to the hold it captured.
// Releasing, overriding or disabling discards that mailbox, including late results.
internal sealed class VisionMovement
{
    internal sealed record Binding(string Id, ControlId Control, IVisionMovementPlugin Plugin, JsonElement Settings, string Root);
    internal sealed record Result(long Ticks, VisionMovementDecision Decision);
    internal sealed class Hold(Binding binding, long started)
    {
        internal readonly Binding Owner = binding;
        internal readonly long Started = started;
        internal volatile Result? Latest;
        private IVisionMovementTracker? _tracker;
        private int _flicks;
        private bool _centered;
        private long? _gesture;
        internal bool ConsumingFlick { get; private set; }
        internal long ResumeAfter { get; private set; }
        private int _lastTriggerPulse;
        private long _triggerStart;
        internal bool TriggerDown { get; private set; }

        internal void PollTrigger(Result? approved, ControllerState physical, ControllerState composed, long now, long frequency)
        {
            if (!Owner.Plugin.UsesRightTriggerPulses) return;
            if (Owner.Control != ControlId.LeftTrigger || physical.LeftTrigger <= 30 || composed.LeftTrigger <= 30 ||
                physical.RightTrigger != 0 || composed.RightTrigger != 0 || ConsumingFlick ||
                approved is not { Decision.Tracked: true } || now - approved.Ticks > frequency / 8)
            {
                TriggerDown = false;
                if (physical.RightTrigger != 0 || composed.RightTrigger != 0 || ConsumingFlick) ResumeAfter = now;
                return;
            }
            int request = approved.Decision.RightTriggerPulse;
            if (TriggerDown && now - _triggerStart >= frequency / 20) TriggerDown = false;
            if (request <= _lastTriggerPulse || (_lastTriggerPulse != 0 && now - _triggerStart < frequency / 5)) return;
            _triggerStart = now;
            TriggerDown = true;
            Volatile.Write(ref _lastTriggerPulse, request);
        }

        // Only the poll thread mutates gesture state. Holding a direction is
        // one edge, even if many inference frames arrive before recentering.
        internal bool ReadRightStick(ControllerState input, ControllerState composed, long now, long frequency)
        {
            int x = input.RightX, y = input.RightY;
            int ax = Math.Abs(x), ay = Math.Abs(y);
            bool moving = ax > 8500 || ay > 8500 ||
                Math.Abs((int)composed.RightX) > 8500 || Math.Abs((int)composed.RightY) > 8500;
            if (!moving)
            {
                _centered = true;
                ConsumingFlick = false;
                _gesture = null;
                return false;
            }
            if (_centered && ax >= 22000 && ax > ay * 1.5)
            {
                _centered = false;
                if (Latest is { Decision.Tracked: true } sample && now >= sample.Ticks && now - sample.Ticks <= frequency / 5)
                {
                    Interlocked.Add(ref _flicks, Math.Sign(x));
                    _gesture = now;
                }
            }
            if (ay >= 19000 && ay > ax) { _centered = false; _gesture = null; }
            ConsumingFlick = _gesture is { } start && now - start < frequency / 5;
            if (!ConsumingFlick) ResumeAfter = now;
            return !ConsumingFlick;
        }

        internal void Observe(in VisionSceneInput scene, ReadOnlySpan<byte> frame, int stride)
        {
            var ticks = scene.Sample.CaptureTicks;
            if (ticks < Started || Latest is { } prior && ticks <= prior.Ticks) return;
            try
            {
                _tracker ??= Owner.Plugin.CreateMovementTracker(Owner.Settings);
                var observation = scene with
                {
                    HorizontalFlicks = Interlocked.Exchange(ref _flicks, 0),
                    LastRightTriggerPulse = Volatile.Read(ref _lastTriggerPulse)
                };
                var result = _tracker.Analyze(observation, frame, stride);
                if (!double.IsFinite(result.X) || !double.IsFinite(result.Y)) result = new("Invalid movement sample.", ReleaseRequired: true);
                Latest = new(ticks, result);
            }
            catch (Exception)
            {
                Latest = new(ticks, new("Tracking failed. Release and try again.", ReleaseRequired: true));
            }
        }
    }

    private volatile Binding? _binding;
    private volatile Hold? _hold;
    private bool _released, _manual, _pulse, _overrideAxes;
    private long? _pulseStart;
    private Result? _approved;
    private volatile string _message = "Off";
    internal Binding? Current => _binding;
    internal Hold? Active => _hold;
    internal object Snapshot => new { id = Current?.Id, enabled = Current != null, held = Active != null,
        control = Current?.Control.ToString(), message = Active?.Latest?.Decision.Status ?? _message };

    // Called under the same controller lock as Sample.
    internal void Configure(Binding? next)
    {
        _pulseStart = null;
        _hold = null;
        _binding = next;
        _released = false;
        _message = next is null ? "Off" : "Release the activation control, then hold it to track.";
    }

    internal void Cancel(string message)
    {
        _pulseStart = null;
        _hold = null;
        _released = false;
        _message = message;
    }

    internal void Poll(ControllerState physical, ControllerState composed, PaddleButtons paddles, bool eligible, long now, long frequency)
    {
        _approved = null;
        if (_binding is not { } binding) return;
        if (!eligible) { Cancel("Waiting for controller output and a clear input path."); return; }
        if (!ControlMap.IsPressed(binding.Control, physical, paddles))
        {
            _pulseStart = null;
            _hold = null;
            _released = true;
            _message = "Ready. Hold the activation control.";
            return;
        }
        static bool Moving(ControllerState s) => (long)s.LeftX * s.LeftX + (long)s.LeftY * s.LeftY > 5000L * 5000;
        _manual = Moving(physical) || Moving(composed);
        _overrideAxes = physical.RightTrigger > 25 || physical.RightX is < -5000 or > 5000 ||
            physical.RightY is < -5000 or > 5000;
        if (_manual && !binding.Plugin.UsesRightStick && !binding.Plugin.AllowManualSteering)
        {
            Cancel("Manual control. Release and hold again.");
            return;
        }
        if (_released)
        {
            _released = false;
            _message = "Waiting for fresh player poses.";
            _hold = new(binding, now);
        }
        if (_hold is { } current && binding.Plugin.UsesRightStick)
            _overrideAxes = current.ReadRightStick(physical, composed, now, frequency);
        if (_hold?.Latest is { } sample)
        {
            if (now < sample.Ticks || now - sample.Ticks > frequency / 5)
                Cancel("Tracking expired. Release and hold again.");
            else if (sample.Decision.ReleaseRequired) Cancel(sample.Decision.Status);
            else if (binding.Plugin.UsesRightStick)
            {
                if (!_overrideAxes && sample.Ticks > _hold.ResumeAfter) _approved = sample;
                _hold.PollTrigger(_approved, physical, composed, now, frequency);
            }
            else
            {
                _approved = sample;
                var assist = sample.Decision.Assist;
                double x = _manual ? composed.LeftX / (double)short.MaxValue : sample.Decision.X;
                double y = _manual ? composed.LeftY / (double)short.MaxValue : sample.Decision.Y;
                if (!sample.Decision.Tracked || _overrideAxes || composed.RightTrigger > 0 ||
                    x * x + y * y >= assist.TriggerLimit * assist.TriggerLimit)
                    _pulseStart = null;
                else
                    _pulse = VisionAxisAssist.Pressed(now - (_pulseStart ??= now), frequency, assist.PressMs, assist.RestMs);
            }
        }
    }

    internal ControllerState Apply(ControllerState state)
    {
        if (_hold is null || _approved?.Decision is not { Tracked: true } move) return state;
        static short Axis(double n) => (short)Math.Round(Math.Clamp(n, -1, 1) * short.MaxValue);
        if (_hold.Owner.Plugin.UsesRightStick)
            return state with { RightX = Axis(move.X), RightY = Axis(move.Y),
                RightTrigger = _hold.TriggerDown && state.RightTrigger == 0 ? byte.MaxValue : state.RightTrigger };
        if (!_manual) state = state with { LeftX = Axis(move.X), LeftY = Axis(move.Y) };
        return _overrideAxes || !move.Assist.Enabled ? state : move.Assist.Apply(state, _pulse);
    }
}
