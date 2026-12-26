using System.Text.Json;

namespace AccessRelayStudio.Core;

// Contract 25. The host owns capture, pose inference and all controller access.
// A tracker is created on the pose worker for one physical hold only.
public interface IVisionMovementPlugin
{
    VisionCaptureModelSet MovementModels { get; }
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

        internal void Observe(in VisionSceneInput scene, ReadOnlySpan<byte> frame, int stride)
        {
            var ticks = scene.Sample.CaptureTicks;
            if (ticks < Started || Latest is { } prior && ticks <= prior.Ticks) return;
            try
            {
                _tracker ??= Owner.Plugin.CreateMovementTracker(Owner.Settings);
                var result = _tracker.Analyze(scene, frame, stride);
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
    private bool _released;
    private Result? _approved;
    private volatile string _message = "Off";
    internal Binding? Current => _binding;
    internal Hold? Active => _hold;
    internal object Snapshot => new { id = Current?.Id, enabled = Current != null, held = Active != null,
        control = Current?.Control.ToString(), message = Active?.Latest?.Decision.Status ?? _message };

    // Called under the same controller lock as Sample.
    internal void Configure(Binding? next)
    {
        _hold = null;
        _binding = next;
        _released = false;
        _message = next is null ? "Off" : "Release the activation control, then hold it to track.";
    }

    internal void Cancel(string message)
    {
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
            _hold = null;
            _released = true;
            _message = "Ready. Hold the activation control.";
            return;
        }
        static bool Moving(ControllerState s) => (long)s.LeftX * s.LeftX + (long)s.LeftY * s.LeftY > 5000L * 5000;
        if (Moving(physical) || Moving(composed)) { Cancel("Manual control. Release and hold again."); return; }
        if (_released)
        {
            _released = false;
            _message = "Waiting for fresh player poses.";
            _hold = new(binding, now);
        }
        if (_hold?.Latest is { } sample)
        {
            if (now < sample.Ticks || now - sample.Ticks > frequency / 5)
                Cancel("Tracking expired. Release and hold again.");
            else if (sample.Decision.ReleaseRequired) Cancel(sample.Decision.Status);
            else _approved = sample;
        }
    }

    internal ControllerState Apply(ControllerState state)
    {
        if (_hold is null || _approved?.Decision is not { Tracked: true } move) return state;
        static short Axis(double n) => (short)Math.Round(Math.Clamp(n, -1, 1) * short.MaxValue);
        return state with { LeftX = Axis(move.X), LeftY = Axis(move.Y) };
    }
}
