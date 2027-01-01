using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Vision;

internal sealed partial class VisionSession
{
    private sealed record Change(EngineVisionPlan Plan, TaskCompletionSource Ready, CancellationToken Cancellation);
    private Change? _change;
    private EngineVisionPlan? _basePlan;

    internal Task StageMovementAsync(EngineMovement selection, string id, VisionCaptureModelSet models,
        string root, CancellationToken cancellation)
    {
        lock (_gate)
        {
            if (_basePlan is not { } initial || initial.TrackPlayer)
                throw new InvalidOperationException("Start live preview with a compatible pose source first.");
            if (initial.Models is { } selected && selected.PoseSha256 != models.PoseSha256)
                throw new InvalidOperationException("This capture uses a different pose model.");
            return QueueNativeChangeLocked(initial with
            {
                Models = initial.Models ?? models, Root = initial.Models == null ? root : initial.Root,
                MovementId = id, Movement = selection, Guides = GuideProvider, Pose = PosePolicy,
                Objects = ObjectPolicy, EnablePose = _poseEnabled, Overlay = _poseOverlayActive
            }, cancellation);
        }
    }

    private Task QueueNativeChangeLocked(EngineVisionPlan plan, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_disposed || _stopping || _captureOwner == null || _captureOwner != _runtime.NativeEngine ||
            !_status.Running || _nativeCapture is null || _change != null)
            throw new InvalidOperationException("Wait for the current preview to finish starting.");
        if (_nativeOpening || _nativeTraining is { Finished: false } || _nativeDiagnostic is { Finished: false })
            throw new InvalidOperationException("Finish the training or diagnostic recording before changing analysis.");
        _change = new(plan, new(TaskCreationOptions.RunContinuationsAsynchronously), cancellation);
        _status = new(true, false, false, "Preparing native analysis.", 0, 0, 0, 0, 0);
        _captureOwner.RevokeNow();
        ClearNativeViewLocked();
        return _change.Ready.Task;
    }

    private async Task<NativeCapture> ApplyNativeChangeAsync(NativeCapture capture, RustEngineSession owner,
        Change change, CancellationToken stop)
    {
        // Finish an in-flight history read before the engine can be restaged.
        lock (_metricReader)
        {
            lock (_gate) _captureOwner = null;
        }
        _runtime.ReleaseNativeMovement(owner, "Analysis configuration changed.");
        await owner.StopVisionAsync().ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        var revised = capture with { Plan = change.Plan };
        Exception? failure = null;
        async Task Open(NativeCapture next, CancellationToken token)
        {
            if (owner != _runtime.NativeEngine) throw new InvalidOperationException("The controller owner changed.");
            await owner.StartVisionAsync(next.Profile, next.Source?.Hwnd ?? 0, next.Source?.ProcessId ?? 0,
                token, next.Plan).ConfigureAwait(false);
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, change.Cancellation);
        try { await Open(revised, linked.Token).ConfigureAwait(false); }
        catch (Exception error) when (!stop.IsCancellationRequested && _basePlan != null && owner == _runtime.NativeEngine)
        {
            // An incompatible model or cancelled start must not re-enable old controls.
            failure = error;
            revised = capture with { Plan = _basePlan! };
            await Open(revised, stop).ConfigureAwait(false);
        }
        lock (_gate)
        {
            if (_stopping || stop.IsCancellationRequested) throw new OperationCanceledException(stop);
            _captureOwner = owner;
            _nativeCapture = revised;
            _nativeSource = 0;
            _rejectedSamples = _sampleLoss = 0;
            _lastVision = default;
            _metricCount = _metricIndex = 0;
            ResetNativePerformanceLocked(revised, default, null);
            _change = null;
            _status = new(true, false, false, "Waiting for fresh gameplay.", 0, 0, 0, 0, 0);
            if (failure == null) change.Ready.TrySetResult();
            else if (failure is OperationCanceledException) change.Ready.TrySetCanceled(change.Cancellation);
            else change.Ready.TrySetException(failure);
        }
        return revised;
    }
}
