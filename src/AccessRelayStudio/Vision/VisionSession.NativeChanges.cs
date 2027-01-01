using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Vision;

internal sealed partial class VisionSession
{
    private sealed record Change(EngineVisionPlan Plan, TaskCompletionSource Ready, CancellationToken Cancellation);
    private Change? _change;
    private EngineVisionPlan? _basePlan;

    internal Task StageMovementAsync(EngineMovement selection, VisionCaptureModelSet models,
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
                // The active policy owns its pose route. An autopilot's companion
                // movement ID belongs to its menu and preferences only.
                MovementId = selection.Plugin.Id, Movement = selection, Guides = GuideProvider, Pose = PosePolicy,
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
        EngineVisionPlan original;
        // Finish an in-flight history read before the engine can be restaged.
        lock (_metricReader)
        {
            lock (_gate)
            {
                EnsureCurrent();
                original = _basePlan ?? throw new InvalidOperationException("The preview configuration changed.");
                _captureOwner = null;
            }
        }
        _runtime.ReleaseNativeMovement(owner, "Analysis configuration changed.");
        await owner.StopVisionAsync().ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();

        void EnsureCurrent()
        {
            if (_stopping || stop.IsCancellationRequested) throw new OperationCanceledException(stop);
            if (owner != _runtime.NativeEngine || !ReferenceEquals(_nativeCapture, capture) || !ReferenceEquals(_change, change))
                throw new InvalidOperationException("The controller or capture owner changed.");
        }

        async Task Open(NativeCapture next, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (_gate) EnsureCurrent();
            await owner.StartVisionAsync(next.Profile, next.Source?.Hwnd ?? 0, next.Source?.ProcessId ?? 0,
                token, next.Plan).ConfigureAwait(false);
        }

        bool Publish(NativeCapture next, Exception? issue)
        {
            lock (_gate)
            {
                EnsureCurrent();
                if (issue == null && change.Cancellation.IsCancellationRequested) return false;
                _captureOwner = owner;
                _nativeCapture = next;
                _nativeSource = 0;
                _rejectedSamples = _sampleLoss = 0;
                _lastVision = default;
                _metricCount = _metricIndex = 0;
                ResetNativePerformanceLocked(next, default, null);
                _change = null;
                _status = new(true, false, false, "Waiting for fresh gameplay.", 0, 0, 0, 0, 0);
                if (issue == null) change.Ready.TrySetResult();
                else if (issue is OperationCanceledException || change.Cancellation.IsCancellationRequested)
                    change.Ready.TrySetCanceled(change.Cancellation);
                else change.Ready.TrySetException(issue);
                return true;
            }
        }

        var revised = capture with { Plan = change.Plan };
        Exception? failure = null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, change.Cancellation);
        try { await Open(revised, linked.Token).ConfigureAwait(false); }
        catch (Exception error) when (!stop.IsCancellationRequested && owner == _runtime.NativeEngine)
        {
            failure = error;
        }
        if (failure == null)
        {
            if (Publish(revised, null)) return revised;
            // Cancellation can win after StartVisionAsync has installed a lease.
            // Close it before restoring the base capture, including its history worker.
            owner.RevokeNow();
            await owner.StopVisionAsync().ConfigureAwait(false);
            failure = new OperationCanceledException(change.Cancellation);
        }

        // Use the lifetime of the preview for recovery. Never restore an older
        // movement policy or report a cancelled request as a successful stage.
        var restored = capture with { Plan = original with { Movement = null, MovementId = null } };
        await Open(restored, stop).ConfigureAwait(false);
        Publish(restored, failure);
        return restored;
    }
}
