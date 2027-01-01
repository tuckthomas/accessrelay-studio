using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal sealed partial class RustEngineSession
{
    internal sealed record ModelSelection(ulong Lease, EngineVisionPlan Plan, VisionCaptureModelSet Set,
        string Root, string? Primary, string? Movement, bool Enabled, VisionObjectPolicy Objects,
        VisionObjectPlan? Detector, VisionObjectTelemetry Telemetry,
        (bool Enabled, VisionObjectPolicy Objects)? Rejected = null)
    {
        internal string? Error => Rejected.HasValue
            ? "Analysis settings could not be applied. Change the analysis settings or check the installed models and restart preview."
            : null;

        internal bool AlreadyTried(bool enabled, VisionObjectPolicy objects)
        {
            var (lastEnabled, lastObjects) = Rejected ?? (Enabled, Objects);
            return lastEnabled == enabled && ReferenceEquals(lastObjects, objects);
        }
    }
    private static long _detectorIds;
    private volatile ModelSelection? _modelSelection;
    private Task? _analysisRefresh;
    internal ModelSelection? CurrentModels => _modelSelection;

    // Called by the observer. Coalesce edits during a load. Only the latest saved
    // preferences are admitted on the next pass. Reloading never owns the output.
    internal void RefreshAnalysis(string? run, bool enabled, VisionObjectPolicy objects, CancellationToken stop)
    {
        if (_modelSelection is not { } current || current.Plan.RunId != run || current.Plan.TrackPlayer ||
            current.Plan.Mode is EngineVisionMode.Calibration or EngineVisionMode.Acquisition ||
            current.AlreadyTried(enabled, objects) ||
            _analysisRefresh is { IsCompleted: false } || stop.IsCancellationRequested) return;
        _analysisRefresh = Task.Run(async () =>
        {
            var next = current with { Enabled = enabled, Objects = objects, Rejected = null };
            bool OwnsCapture() => !stop.IsCancellationRequested && _visionActive &&
                Volatile.Read(ref _id) != 0 && ReferenceEquals(current, _modelSelection);
            try
            {
                await _visionTransaction.WaitAsync(stop).ConfigureAwait(false);
                try
                {
                    if (!OwnsCapture()) return;
                    var id = Id;
                    if (enabled && current.Primary == null)
                    {
                        var route = current.Plan.Pose?.For(current.Plan.PrimaryId);
                        string primary = StagePose(id, stop, "pose", current.Set, current.Root, route, current.Lease);
                        next = next with { Primary = primary };
                        StageHand(id, stop, current.Set, current.Root, current.Lease);
                    }
                    var applied = SelectObjects(id, next, stop, live: true);
                    if (OwnsCapture()) _modelSelection = applied;
                }
                catch (Exception error)
                {
                    if (!OwnsCapture()) return;
                    Trace.TraceWarning("Native analysis change failed ({0}).", error.GetType().Name);
                    // Remember the rejected request separately from the applied preferences.
                    // A pose may already be installed, while switching detectors may have
                    // detached the old one. A changed setting must be able to recover.
                    _modelSelection = current with
                    {
                        Primary = next.Primary, Detector = null, Telemetry = VisionObjectTelemetry.Off,
                        Rejected = (enabled, objects)
                    };
                    RevokeNow();
                }
                finally { _visionTransaction.Release(); }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
    }

    private ModelSelection SelectObjects(ulong id, ModelSelection selection, CancellationToken stop, bool live)
    {
        var plan = selection.Plan;
        string[] signals = SignalKeys(_settings.Profile);
        if (signals.Length > 32) throw new InvalidDataException("At most 32 pose signal providers are supported.");
        string?[] consumers = [plan.PrimaryId, plan.Movement?.Plugin.Id ?? plan.MovementId, .. signals];
        byte[] modes = new byte[consumers.Length];
        var policy = selection.Objects;
        VisionObjectPlan? detector = null;
        ulong metricsId = selection.Telemetry.MetricsId;
        int requested = 0;
        string? reason = null;
        bool conflict = false;
        if (selection.Enabled || plan.Movement != null)
        {
            for (int i = 0; i < consumers.Length; i++)
            {
                var key = consumers[i];
                var mode = policy.Mode(key);
                if (mode == VisionObjectMode.Heuristics) continue;
                requested++;
                var candidate = policy.Plan(key);
                if (candidate == null) continue;
                if (detector != null && !detector.Equals(candidate)) { conflict = true; continue; }
                detector = candidate;
                modes[i] = (byte)mode;
            }
        }
        void Configure(byte[] values)
        {
            stop.ThrowIfCancellationRequested();
            if (live)
                ThrowIfFailed(ar_engine_analysis_v1(id, _generation, selection.Lease,
                    selection.Enabled ? 1u : 0u, in values[0], (nuint)values.Length), nameof(ar_engine_analysis_v1));
        }
        if (conflict)
        {
            detector = null;
            reason = "The selected add-ons require different object models for this title.";
        }
        if (detector != null && !detector.Equals(selection.Detector))
        {
            if (selection.Detector != null) Configure(new byte[modes.Length]);
            metricsId = checked((ulong)Interlocked.Increment(ref _detectorIds));
            try { StageObjects(id, stop, detector, modes, live ? selection.Lease : 0, metricsId); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Trace.TraceWarning("Object model unavailable ({0}).", error.GetType().Name);
                reason = error is InvalidOperationException ? error.Message : "Object weights could not be verified or loaded.";
                detector = null;
            }
        }
        if (detector == null) Array.Clear(modes);
        Configure(modes);
        var telemetry = requested == 0 ? VisionObjectTelemetry.Off :
            detector != null ? new VisionObjectTelemetry(detector.Manifest.ModelId, VisionObjectState.Loading, null, null,
                modes.Count(value => value != 0)) { MetricsId = metricsId, MetricsAvailable = false } :
            new VisionObjectTelemetry(null, reason == null ? VisionObjectState.Missing : VisionObjectState.Failed,
                null, reason ?? "Install an object model for the selected add-on.", requested) { MetricsAvailable = false };
        return selection with { Detector = detector, Telemetry = telemetry };
    }
}
