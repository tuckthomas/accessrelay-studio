using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.Vision;

// The managed task consumes display and history snapshots. Polling can stop for
// arbitrarily long periods without delaying capture, inference or output.
internal sealed partial class VisionSession
{
    private sealed record NativeCapture(RustMediaPeer? Peer, CaptureSource? Source,
        IVisionCaptureProfile? Profile, VisionSettings Settings, EngineVisionPlan Plan,
        Action<RustEngineSession?> HistoryOwner, string Name);
    private Task? _nativeLoop;
    private NativeCapture? _nativeCapture;
    private RustEngineSession? _captureOwner;
    private volatile VisionObjectTelemetry _nativeObjects = VisionObjectTelemetry.Off;
    private VisionControllerAction? _nativeAction;
    private long _nativeSource;
    private bool BusyLocked => _worker?.IsAlive == true || _nativeLoop is { IsCompleted: false };

    internal void StartNative(RustMediaPeer? peer, CaptureSource? source, IVisionCaptureProfile? profile,
        VisionSettings settings, IVisionLivePredictor? descriptor, EngineVisionPlan plan, Action<RustEngineSession?> historyOwner)
    {
        settings.Validate();
        if ((peer is null) == (source is null)) throw new InvalidOperationException("Choose one gameplay source.");
        string name = descriptor?.Name ?? (plan.Mode == EngineVisionMode.Live
            ? $"Rust temporal model ({settings.ExecutionProvider})" : "Rust capture");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (BusyLocked || _nativeOpening || _nativeDiagnostic is { Finished: false } || _nativeTraining is { Finished: false })
                throw new InvalidOperationException("Wait for the previous capture and recording to finish.");
            _nativeAction = descriptor?.Action;
            var run = _runtime.BeginNativeCapture(settings, _nativeAction, peer);
            var capture = new NativeCapture(peer, source, profile, settings, plan with { RunId = run, ObservePredictor = descriptor is not null }, historyOwner, name);
            _basePlan = capture.Plan;
            _nativeCapture = capture;
            _stop?.Dispose();
            _stop = new();
            var stop = _stop.Token;
            _stopping = false;
            _activeSettings = settings;
            _nativeSource = 0;
            _rejectedSamples = _sampleLoss = 0; _lastVision = default;
            _trainingInhibited = false;
            AnalysisEnabled = plan.Mode == EngineVisionMode.Live;
            _poseEnabled = plan.EnablePose;
            _directTelemetry = peer is not null;
            _modelHash = null; _lastModelEvents = [];
            _nativeDiagnostic = null;
            _nativeTraining = null;
            _nativeObjects = VisionObjectTelemetry.Off;
            ClearNativeViewLocked();
            _status = new(true, false, false, "Preparing native capture.", 0, 0, 0, 0, 0);
            _metricCount = _metricIndex = 0;
            _performanceReleaseBaseline = _performanceMissBaseline = _performanceReplacedFrames = 0;
            _lockMeasurementToken = _runtime.BeginLockMeasurements();
            ResetNativePerformanceLocked(capture, default, null);
            _nativeLoop = Task.Run(() => ObserveNativeAsync(capture, stop));
        }
    }

    // Sample the bounded timing windows only when the detector panel requests them.
    // Never sort timings on a frame, preview or controller thread.
    private VisionObjectTelemetry ReadNativeObjects()
    {
        RustEngineSession? owner;
        VisionObjectTelemetry info;
        lock (_gate) { owner = _captureOwner; info = _nativeObjects; }
        if (owner == null || info.MetricsId == 0 || owner != _runtime.NativeEngine) return info;
        var measured = owner.ReadObjectMetrics(info);
        lock (_gate)
            return owner == _captureOwner && owner == _runtime.NativeEngine && _nativeObjects.MetricsId == info.MetricsId
                ? measured : _nativeObjects;
    }

    private void ClearNativeViewLocked()
    {
        _preview?.Dispose(); _preview = null;
        ClearNativeAnalysisLocked();
    }

    private void ClearNativeAnalysisLocked()
    {
        ActivePoseModel = MovementPoseModel = null;
        Volatile.Write(ref _signal, null);
        Volatile.Write(ref _tracking, null);
        Volatile.Write(ref _pose, null);
        Volatile.Write(ref _scene, null);
        _manualGuides = null;
        _nativeObjects = VisionObjectTelemetry.Off;
    }

    private async Task ObserveNativeAsync(NativeCapture capture, CancellationToken stop)
    {
        RustEngineSession? owner = null;
        Exception? failure = null;
        bool started = false;
        try
        {
            owner = await _runtime.RequireNativeEngineAsync(stop).ConfigureAwait(false);
            if (owner.Settings.Vision != capture.Settings || capture.Peer is not null && owner.Peer != capture.Peer)
                throw new InvalidOperationException("The selected controller or source changed. Start preview again.");
            capture.HistoryOwner(owner);
            await owner.StartVisionAsync(capture.Profile, capture.Source?.Hwnd ?? 0, capture.Source?.ProcessId ?? 0,
                stop, capture.Plan).ConfigureAwait(false);
            started = true;
            lock (_gate)
            {
                if (_stopping || stop.IsCancellationRequested) throw new OperationCanceledException(stop);
                if (owner != _runtime.NativeEngine || !ReferenceEquals(_nativeCapture, capture))
                    throw new InvalidOperationException("The selected controller or source changed. Start preview again.");
                _captureOwner = owner;
            }
            long lastRead = 0;
            while (!stop.IsCancellationRequested)
            {
                if (owner != _runtime.NativeEngine)
                    throw new InvalidOperationException("Controller configuration changed. Restart preview before enabling assistance.");
                Change? change;
                lock (_gate) change = _change;
                if (change != null)
                {
                    DrainNativeMetrics(owner);
                    capture = await ApplyNativeChangeAsync(capture, owner, change, stop).ConfigureAwait(false);
                    lastRead = 0;
                }
                owner.RefreshAnalysis(capture.Plan.RunId, _poseEnabled, ObjectPolicy, stop);
                var state = owner.ReadVision();
                if (state.Failed != 0) throw new InvalidOperationException("The native capture or analysis worker stopped. Reopen the gameplay source.");
                _runtime.ObserveNativeVision(owner, state);
                if (capture.Plan.Movement != null) _runtime.ObserveNativeMovement(owner, owner.ReadMovement());
                bool picture, visible;
                lock (_gate)
                {
                    visible = _previewEnabled || _poseOverlayActive && _poseEnabled;
                    picture = _previewEnabled && _preview == null || _cropRequests.Count != 0 || _multiCropRequests.Count != 0;
                    if (state.SourceEpoch != 0 && (long)state.SourceEpoch != _nativeSource)
                    {
                        _nativeSource = (long)state.SourceEpoch;
                        ClearNativeViewLocked();
                        lastRead = 0;
                    }
                }
                if (state.Capture > 0 && (lastRead == 0 || Stopwatch.GetElapsedTime(lastRead).TotalMilliseconds >= 350))
                {
                    DrainNativeMetrics(owner, oneBatch: true);
                    lastRead = Stopwatch.GetTimestamp();
                }
                var display = owner.Presentation(state, picture, _poseOverlayActive && _poseEnabled);
                bool transferred = false;
                try
                {
                    lock (_gate)
                    {
                        if (_stopping || stop.IsCancellationRequested) break;
                        if (_change != null) continue;
                        if (owner != _runtime.NativeEngine || owner != _captureOwner)
                            throw new InvalidOperationException("Controller configuration changed. Restart preview before enabling assistance.");
                        UpdateNativeStatusLocked(capture, state, display);
                        if (!_status.SourceStale && display?.Picture is { } pixels)
                        {
                            ServeNativeCropsLocked(pixels);
                            if (_previewEnabled && _preview == null) { _preview = pixels; transferred = true; }
                        }
                    }
                }
                finally
                {
                    if (!transferred) display?.Picture?.Dispose();
                }
                await Task.Delay(picture || visible ? 50 : 100, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) { if (!stop.IsCancellationRequested) failure = error; }
        finally
        {
            Task? opening;
            lock (_gate)
            {
                _stopping = true; _captureOwner = null;
                _recordingStart?.Cancel();
                opening = _opened?.Task;
            }
            if (opening != null) await opening.ConfigureAwait(false);
            if (started && owner != null)
            {
                owner.RevokeNow();
                DrainNativeMetrics(owner);
                try { await owner.StopVisionAsync().ConfigureAwait(false); }
                catch (Exception error) { if (owner == _runtime.NativeEngine) failure ??= error; }
            }
            if (owner is not null) _runtime.ReleaseNativeMovement(owner, "Preview stopped.");
            capture.HistoryOwner(null);
            if (owner == _runtime.NativeEngine) _runtime.InvalidateVisionSession("Observation stopped.");
            _performance.Finish();
            _runtime.FinishLockMeasurements(_lockMeasurementToken);
            lock (_gate)
            {
                if (_trainingInhibited) _runtime.SetVisionTrainingRecording(false);
                _trainingInhibited = false;
                _directTelemetry = false;
                _nativeCapture = null;
                ActivePoseModel = MovementPoseModel = null;
                _basePlan = null;
                if (failure == null) _change?.Ready.TrySetCanceled(stop);
                else _change?.Ready.TrySetException(failure);
                _change = null;
                ClearNativeViewLocked();
                foreach (var item in _cropRequests) item.Completion.TrySetResult(null);
                foreach (var item in _multiCropRequests) item.Completion.TrySetResult(null);
                _cropRequests.Clear();
                _multiCropRequests.Clear();
                _status = _status with
                {
                    Running = false, CanArm = false, ModelReady = false, CaptureFailed = failure != null,
                    ModelLoadFailed = failure != null && !started && AnalysisEnabled,
                    Message = failure?.Message ?? "Observation is off."
                };
            }
        }
    }

    private void UpdateNativeStatusLocked(NativeCapture capture, VisionSnapshot state, EngineDisplay? display)
    {
        long now = Stopwatch.GetTimestamp();
        bool stale = state.Capture > 0 && (state.Capture > now ||
            Stopwatch.GetElapsedTime(state.Capture, now).TotalMilliseconds > capture.Settings.MaximumFrameAgeMs);
        if (_trainingInhibited && _nativeTraining is { Finished: true })
        {
            _runtime.SetVisionTrainingRecording(false);
            _trainingInhibited = false;
        }
        var models = _captureOwner?.CurrentModels;
        static string? ActiveModel(string? initial, uint rank) =>
            rank > 0 && rank <= RtmoModel.All.Length ? RtmoModel.All[(int)rank - 1].Id : initial;
        string? analysisError = models?.Error;
        ActivePoseModel = ActiveModel(models?.Primary, (state.Modes >> 17) & 7);
        MovementPoseModel = ActiveModel(models?.Movement, (state.Modes >> 20) & 7);
        if (stale) ClearNativeViewLocked();
        else if (analysisError != null) ClearNativeAnalysisLocked();
        else if (display != null)
        {
            Volatile.Write(ref _signal, display.Signal);
            Volatile.Write(ref _tracking, display.Tracking);
            Volatile.Write(ref _pose, _poseOverlayActive && _poseEnabled ? display.Pose : null);
            Volatile.Write(ref _scene, _poseOverlayActive && _poseEnabled ? display.Scene : null);
            _manualGuides = display.Guides;
            var info = models?.Telemetry ?? VisionObjectTelemetry.Off;
            _nativeObjects = display.ObjectState == VisionObjectState.Off || models?.Detector == null ? info :
                new(display.Objects?.ModelId ?? info.ModelId, display.ObjectState, (state.Modes & 2048) != 0 ? "CUDA" : "CPU",
                    display.ObjectState == VisionObjectState.Failed ? "Native object detection failed." : null, info.Consumers)
                { MetricsId = info.MetricsId, MetricsAvailable = false };
        }
        bool loaded = analysisError == null && (state.Modes & 5) != 0;
        bool ready = loaded && !stale && !_trainingInhibited && state.Capture > 0 &&
            state.Ready != 0 && _runtime.NativeStatus.ProviderReady;
        string message = analysisError != null ? analysisError :
            state.Capture == 0 ? "Waiting for gameplay frames." :
            stale ? "Source paused or stale. Waiting for fresh frames." :
            _trainingInhibited ? "Manual recording in progress. Assistance is off." :
            ready ? "Native analysis is ready." :
            capture.Plan.TrackPlayer && Tracking is not { Valid: true } ? Tracking?.Message ?? "Acquiring the selected player." :
            loaded ? "Waiting for valid model evidence before arming." : "Observing gameplay.";
        if (state.WorkerFailures != 0) message += $" Analysis worker failure (0x{state.WorkerFailures:x}).";
        _status = new(true, loaded, ready, message, (long)state.Observed, (long)state.Decisions, CaptureLoss(state),
            state.Capture > 0 ? Stopwatch.GetElapsedTime(state.Capture, state.Completed).TotalMilliseconds : 0,
            state.Capture, (int)state.Width, (int)state.Height, (long)state.Expired + _sampleLoss,
            ModelLoadFailed: analysisError != null, SourceStale: stale,
            CapturePipeline: new CapturePipelineSnapshot(now, (long)state.Received, (long)state.Received,
                (long)state.Superseded, (long)state.Observed, (long)state.CaptureDrops, 0, 0, null, null)
            { CaptureTimeBasis = capture.Peer != null ? CapturePipelineSnapshot.DecoderReceipt : CapturePipelineSnapshot.WindowReceipt });
    }

    private void ServeNativeCropsLocked(VisionPreview frame)
    {
        CapturedCropFrame Slice(VisionCrop crop)
        {
            int x = Math.Clamp((int)Math.Floor(crop.Left * frame.Width), 0, frame.Width - 1);
            int y = Math.Clamp((int)Math.Floor(crop.Top * frame.Height), 0, frame.Height - 1);
            int w = Math.Clamp((int)Math.Ceiling((crop.Left + crop.Width) * frame.Width), x + 1, frame.Width) - x;
            int h = Math.Clamp((int)Math.Ceiling((crop.Top + crop.Height) * frame.Height), y + 1, frame.Height) - y;
            int stride = checked(w * 4);
            var copy = new byte[checked(h * stride)];
            for (int row = 0; row < h; row++)
                frame.Pixels.AsSpan((y + row) * frame.Stride + x * 4, stride).CopyTo(copy.AsSpan(row * stride));
            return new(copy, w, h, stride, frame.CaptureTicks);
        }
        foreach (var item in _cropRequests)
            if (!item.Completion.Task.IsCompleted) item.Completion.TrySetResult(Slice(item.Crop));
        _cropRequests.Clear();
        foreach (var group in _multiCropRequests)
        {
            if (group.Completion.Task.IsCompleted) continue;
            var values = new Dictionary<string, CapturedCropFrame>(StringComparer.Ordinal);
            foreach (var item in group.Crops) values[item.Key] = Slice(item.Crop);
            group.Completion.TrySetResult(values);
        }
        _multiCropRequests.Clear();
    }
}
