using System.Diagnostics;
using System.Buffers;
using System.Text.Json;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

internal readonly record struct VisionSessionStatus(bool Running, bool ModelReady, bool CanArm, string Message,
    long Frames, long Predictions, long DroppedFrames, double LastProcessingMs, long LatestCaptureTicks,
    int CaptureWidth = 0, int CaptureHeight = 0, long ExcludedTimingFrames = 0,
    bool ModelLoadFailed = false, bool SourceStale = false, bool CaptureFailed = false,
    CapturePipelineSnapshot? CapturePipeline = null);

internal sealed class VisionPreview(byte[] pixels, int width, int height, int stride, long sequence, long captureTicks = 0, VisionRegionObservation? tracking = null, VisionSignalObservation? signal = null) : IDisposable
{
    public byte[] Pixels { get; } = pixels;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Stride { get; } = stride;
    public long Sequence { get; } = sequence;
    public long CaptureTicks { get; } = captureTicks;
    public VisionRegionObservation? Tracking { get; } = tracking;
    public VisionSignalObservation? Signal { get; } = signal;
    public int Length => checked(Stride * Height);

    public void Dispose() => ArrayPool<byte>.Shared.Return(Pixels);
}

internal sealed record CapturedCropFrame(byte[] Pixels, int Width, int Height, int Stride, long CaptureTicks);

/// <summary>Capture and inference live outside controller locks. Only StudioRuntime arbitrates output.</summary>
internal sealed partial class VisionSession : IDisposable
{
    private readonly StudioRuntime _runtime;
    private readonly Func<int, int, DiagnosticVideoPipeline> _createDiagnosticEncoder;
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private Thread? _worker;
    private VisionModel? _model;
    private VisionTrainingRecorder? _recorder;
    private DiagnosticRecording? _diagnosticRecorder;
    private VisionRegionObservation? _tracking;
    private IVisionRegionTracker? _regionTracker;
    private IVisionLivePredictor? _livePredictor;
    private VisionSignalObservation? _signal;
    private VisionPoseSample? _pose;
    private VisionSceneView? _scene;
    private volatile bool _poseOverlayActive, _poseEnabled;
    internal RtmoPolicy? PosePolicy { get; set; }
    // The frame loop reads this once per frame. A new mode applies without restarting capture.
    internal volatile VisionObjectPolicy ObjectPolicy = VisionObjectPolicy.None;
    private volatile VisionObjectHost? _objects;
    internal VisionObjectTelemetry ObjectTelemetry => _runtime.UsesNativeEngine ? _nativeObjects : _objects?.Telemetry ?? VisionObjectTelemetry.Off;
    internal string? PosePluginId { get; set; }
    internal volatile string? ActivePoseModel;
    internal volatile string? MovementPoseModel;
    internal VisionSignalObservation? Signal => Volatile.Read(ref _signal);
    internal VisionRegionObservation? Tracking => Volatile.Read(ref _tracking);
    internal VisionPoseSample? Pose => Volatile.Read(ref _pose);
    internal VisionSceneView? Scene => Volatile.Read(ref _scene);
    internal void SetPoseOverlayActive(bool active)
    {
        _poseOverlayActive = active;
        if (!active) { Volatile.Write(ref _pose, null); Volatile.Write(ref _scene, null); }
    }
    internal void SetPoseEnabled(bool enabled)
    {
        _poseEnabled = enabled;
        if (!enabled) { Volatile.Write(ref _pose, null); Volatile.Write(ref _scene, null); }
    }
    private VisionSettings? _activeSettings;
    private bool _trainingInhibited, _stopping;
    private string? _modelHash;
    private VisionDiagnosticEvent[] _lastModelEvents = [];
    // Drain before releasing capture resources, even during cancellation.
    private sealed class PreviewDrain(Func<Task> current) : IDisposable
    {
        public void Dispose() => current().GetAwaiter().GetResult();
    }
    private VisionPreview? _preview;
    private ICompressedVideoSource? _compressedSource;
    private void MaterializePreview(CapturedVisionFrame frame, VisionRegionObservation? regions, VisionSignalObservation? signal,
        CancellationToken cancellation)
    {
        using (frame)
        {
            if (cancellation.IsCancellationRequested) return;
            var copy = ArrayPool<byte>.Shared.Rent(checked(frame.Stride * frame.Height));
            try
            {
                frame.Pixels.Span.CopyTo(copy);
                lock (_gate)
                {
                    if (!_previewEnabled || cancellation.IsCancellationRequested) return;
                    _preview?.Dispose();
                    _preview = new(copy, frame.Width, frame.Height, frame.Stride, frame.Sequence, frame.CaptureTicks, regions, signal);
                    copy = null!;
                }
            }
            catch (Exception ex) { Trace.TraceWarning("Preview skipped: {0}", ex.GetType().Name); }
            finally { if (copy != null) ArrayPool<byte>.Shared.Return(copy); }
        }
    }
    private bool _previewEnabled;
    private VisionSessionStatus _status = new(false, false, false, "Observation is off.", 0, 0, 0, 0, 0);
    private readonly FrameMetric[] _metrics = new FrameMetric[2048];
    private readonly VisionPerformanceBuffer _performance = new();
    private long _lockMeasurementToken;
    private long _performanceReplacedFrames, _performanceDropBaseline, _performanceReleaseBaseline, _performanceMissBaseline;
    private int _metricIndex, _metricCount;
    private long _attemptBeganAt;
    private bool _attemptNeedsNeutral;
    private static int _attemptWritePending;
    private static long _attemptReportNumber;
    private readonly List<(VisionCrop Crop, TaskCompletionSource<CapturedCropFrame?> Completion)> _cropRequests = [];
    private readonly List<(IReadOnlyList<VisionAutopilotHudCrop> Crops, TaskCompletionSource<Dictionary<string, CapturedCropFrame>?> Completion)> _multiCropRequests = [];
    internal Func<bool>? IsPriorityOcrBusy { get; set; }
    private TaskCompletionSource<CapturedVisionFrame?>? _captionRequest;

    // One idle frame, never a backlog. Ownership transfers to the caption thread for
    // cropping and any GPU readback. Release the lease before starting Windows OCR.
    internal CapturedCropFrame? CaptureCaptionCrop(VisionCrop region, Func<bool> yield, CancellationToken stop)
    {
        var request = new TaskCompletionSource<CapturedVisionFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(175);
        using var registration = timeout.Token.Register(() => request.TrySetResult(null));
        Interlocked.Exchange(ref _captionRequest, request)?.TrySetResult(null);
        using var frame = request.Task.GetAwaiter().GetResult();
        Interlocked.CompareExchange(ref _captionRequest, null, request);
        return frame == null || stop.IsCancellationRequested || yield() ? null : SliceCrop(frame, region);
    }
    internal IVisionGuideProvider? GuideProvider { get; set; }
    private volatile VisionGuideFrame? _manualGuides;
    internal VisionGuideFrame? Guides
    {
        get
        {
            if (Status is not { Running: true, SourceStale: false, CaptureFailed: false } status ||
                GuideProvider?.GuideControls.Any(c => c.BoolValue) != true) return null;
            var frame = !_runtime.UsesNativeEngine && _runtime.Autopilot.Active is { } active
                ? (active.Session as IVisionGuideSession)?.Guides : _manualGuides;
            return frame != null && frame.Width == status.CaptureWidth && frame.Height == status.CaptureHeight &&
                Stopwatch.GetElapsedTime(frame.CaptureTicks).TotalMilliseconds is >= 0 and <= 300 ? frame : null;
        }
    }

    private void MeasureGuides(CapturedVisionFrame frame, IVisionGuideProvider provider, CancellationToken cancellation)
    {
        using (frame)
        {
            if (cancellation.IsCancellationRequested) return;
            try
            {
                _manualGuides = provider.MeasureGuides(frame.Pixels.Span, frame.Width, frame.Height, frame.Stride, frame.CaptureTicks);
            }
            catch (Exception) { _manualGuides = null; } // An optional display cannot stop capture.
        }
    }
    private XboxStreamTelemetryReader? _telemetryReader;
    private volatile bool _directTelemetry;
    internal string StreamTelemetryReaderStatus => _runtime.UsesNativeEngine ? _runtime.VisionStreamTelemetry.Message : _directTelemetry ? "Reading Xbox WebRTC statistics." : _telemetryReader?.Status ?? "Stream statistics reader has not started.";
    private bool _disposed;
    // This value identifies the process lifetime across PID reuse. It is never
    // used as a clock for frame durations or subtracted from QPC timestamps.
    private readonly long? _diagnosticProcessStart = ReadDiagnosticProcessStart();
    private static long? ReadDiagnosticProcessStart()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.StartTime.ToFileTimeUtc();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private readonly record struct FrameMetric(long Sequence, long CaptureTicks, long StartedTicks, long CompletedTicks,
        double ProcessingMs, bool PredictionSubmitted, bool PredictionAccepted, VisionStatusSnapshot Output,
        long AllocatedBytes, int Gen0Collections, int Gen1Collections, int Gen2Collections, long? CompositorTicks,
        VisionSignalObservation? Signal, VisionSignalContext? PhysicalContext, ControllerState? RequestedOutput, bool SourceFresh)
    {
        public VisionActionReceipt? LastAttempt { get; init; }
        public StreamTelemetryAssessment? StreamTelemetry { get; init; }
    }

    internal VisionSession(StudioRuntime runtime, Func<int, int, DiagnosticVideoPipeline>? createDiagnosticEncoder = null)
    {
        _runtime = runtime;
        _createDiagnosticEncoder = createDiagnosticEncoder ?? ((width, height) => DiagnosticVideoPipeline.Encoder(width, height));
    }
    internal VisionSessionStatus Status { get { lock (_gate) return _status; } }
    internal bool IsStopping { get { lock (_gate) return BusyLocked && (_stopping || !_status.Running); } }
    internal VisionPerformanceSnapshot Performance
    {
        get
        {
            long replaced, releaseBaseline, missBaseline, lockToken, lost; bool training;
            lock (_gate)
            {
                replaced = _performanceReplacedFrames; releaseBaseline = _performanceReleaseBaseline;
                missBaseline = _performanceMissBaseline; training = _trainingInhibited;
                lockToken = _lockMeasurementToken; lost = _sampleLoss;
            }
            var output = _runtime.VisionStatus;
            return _performance.Snapshot(replaced, Math.Max(0, output.AutomatedReleases - releaseBaseline),
                Math.Max(0, output.MissedDeadlines - missBaseline), _runtime.RecentOutputHandoffMs, output.Armed, training, _runtime.LockMeasurements(lockToken), lostMetricSamples: lost);
        }
    }
    // Only the background sampler asks for an interval. The normal live snapshot stays cumulative.
    internal VisionPerformanceSnapshot HistoryWindow(long afterTicks, long throughTicks)
    {
        // Flush through this boundary before advancing the history cursor.
        bool covered = !_runtime.UsesNativeEngine || throughTicks <= afterTicks || DrainNativeMetrics();
        long replaced, misses, lost;
        lock (_gate)
        {
            replaced = _performanceReplacedFrames;
            misses = _performanceMissBaseline; lost = _sampleLoss;
        }
        var window = _performance.Snapshot(replaced, missedDeadlines: Math.Max(0, _runtime.VisionStatus.MissedDeadlines - misses),
            helperHandoffMs: _runtime.RecentOutputHandoffMs, afterTicks: afterTicks, throughTicks: throughTicks, lostMetricSamples: lost);
        return covered ? window : window with { IncompleteWindow = true };
    }

    internal VisionPerformanceRun SavePerformanceRun(string label)
    {
        var snapshot = Performance;
        if (snapshot.TotalFrames == 0) throw new InvalidOperationException("Observe a source before saving a performance run.");
        return VisionPerformanceRun.Create(string.IsNullOrWhiteSpace(label) ? snapshot.ExecutionProvider + " observation" : label.Trim(), snapshot);
    }
    internal string TrainingStatus { get { lock (_gate) return _nativeTraining?.Training(_nativeAcquisition).Message ?? _recorder?.Message ?? "No training take is recording."; } }
    internal bool AnalysisEnabled { get; private set; }
    internal bool IsRecordingTraining { get { lock (_gate) return _nativeTraining?.Training(_nativeAcquisition).IsRecording ?? _recorder?.IsRecording == true; } }
    internal VisionDiagnosticStatus? DiagnosticSnapshot { get { lock (_gate) return _nativeDiagnostic?.Diagnostic() ?? _diagnosticRecorder?.Snapshot; } }
    // A configured action may use the host's selected button or the physical stick instead
    // of an assigned trigger. Unconfigured preview and model diagnostics keep stills.
    internal bool UsesShotClips { get { lock (_gate) return (_nativeAction ?? _livePredictor?.Action) is
        { HasAssignedTrigger: true } or { ConfigurationKey.Length: > 0 }; } }
    internal VisionTrainingStatus TrainingSnapshot
    {
        get
        {
            lock (_gate) return _nativeTraining?.Training(_nativeAcquisition) ?? _recorder?.Snapshot ?? new(false, false, false, false, "", 0, 0,
                "Viewing only. Observation frames are not saved as training data.");
        }
    }
    internal VisionPreview? TakePreview() { lock (_gate) { var value = _preview; _preview = null; return value; } }

    internal async Task WaitForArmReadinessAsync(CancellationToken cancellation, double maximumSeconds = 3)
    {
        long started = Stopwatch.GetTimestamp();
        var status = Status;
        while (!status.CanArm && status.Running && !status.ModelLoadFailed && !status.CaptureFailed &&
            Stopwatch.GetElapsedTime(started).TotalSeconds < maximumSeconds)
        {
            if (TrainingSnapshot is { HasTake: true, IsFinalized: false })
                throw new InvalidOperationException("Finish saving the training clip before enabling assistance.");
            await Task.Delay(25, cancellation).ConfigureAwait(false);
            status = Status;
        }
        cancellation.ThrowIfCancellationRequested();
        if (!status.CanArm)
            throw new InvalidOperationException(status.Running && status.Frames == 0 && !status.ModelLoadFailed && !status.CaptureFailed
                ? "Waiting for gameplay frames. Start assistance again when the picture is moving."
                : status.Message);
    }

    internal async Task WaitForCaptureReadyAsync(CancellationToken cancellation)
    {
        long started = Stopwatch.GetTimestamp();
        var status = Status;
        while (status.Running && status.CaptureWidth <= 0 && !status.CaptureFailed &&
            Stopwatch.GetElapsedTime(started).TotalSeconds < 3)
        {
            await Task.Delay(25, cancellation).ConfigureAwait(false);
            status = Status;
        }
        cancellation.ThrowIfCancellationRequested();
        if (!status.Running || status.CaptureWidth <= 0)
            throw new InvalidOperationException(status.Running && !status.CaptureFailed
                ? "Waiting for gameplay frames. Start diagnostics again when the picture is moving."
                : status.CaptureFailed ? status.Message : "Start the preview and wait for gameplay before recording diagnostics.");
    }

    // Presentation is optional. Hiding a tab must not stop observation, recording or controller output.
    internal void SetPreviewEnabled(bool enabled)
    {
        lock (_gate)
        {
            _previewEnabled = enabled && !_disposed;
            if (!_previewEnabled) { _preview?.Dispose(); _preview = null; }
        }
    }

    internal async Task<CapturedCropFrame?> CaptureRegionOnceAsync(VisionCrop crop, CancellationToken cancellation)
    {
        crop.Validate();
        TaskCompletionSource<CapturedCropFrame?> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposed || _stopping || !BusyLocked) return null;
            _cropRequests.RemoveAll(r => r.Completion.Task.IsCompleted);
            if (_cropRequests.Count >= 8) return null;
            _cropRequests.Add((crop, tcs));
        }
        using var registration = cancellation.Register(() => tcs.TrySetCanceled(cancellation));
        return await tcs.Task.ConfigureAwait(false);
    }

    internal async Task<Dictionary<string, CapturedCropFrame>?> CaptureRegionsOnceAsync(
        IReadOnlyList<VisionAutopilotHudCrop> crops, CancellationToken cancellation)
    {
        if (crops.Count == 0) return null;
        foreach (var item in crops) item.Crop.Validate();
        TaskCompletionSource<Dictionary<string, CapturedCropFrame>?> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposed || _stopping || !BusyLocked) return null;
            _multiCropRequests.RemoveAll(r => r.Completion.Task.IsCompleted);
            if (_multiCropRequests.Count >= 2) return null;
            _multiCropRequests.Add((crops, tcs));
        }
        using var registration = cancellation.Register(() => tcs.TrySetCanceled(cancellation));
        return await tcs.Task.ConfigureAwait(false);
    }

    internal void Start(nint hwnd, VisionSettings settings, bool loadModel = true, IVisionRegionTracker? regionTracker = null,
        IVisionLivePredictor? predictor = null, string? poseRoot = null, VisionCaptureModelSet? poseModels = null, bool poseEnabled = false,
        IVisionSceneAnalyzer? sceneAnalyzer = null)
    {
        bool gpuFrames = predictor is null && loadModel && !string.IsNullOrWhiteSpace(settings.ModelManifestPath)
            && settings.PreprocessingBackend == VisionPreprocessingBackend.D3D11Cuda;
        Start(() => RemotePlayCapture.Open(hwnd, gpuFrames), "Starting window capture…", settings, loadModel, regionTracker, predictor, poseRoot, poseModels, poseEnabled, sceneAnalyzer);
    }

    internal void StartDirect(IDecodedVideoTrack track, VisionSettings settings, bool loadModel = true,
        IVisionRegionTracker? regionTracker = null, IVisionLivePredictor? predictor = null, string? poseRoot = null,
        VisionCaptureModelSet? poseModels = null, bool poseEnabled = false, IVisionSceneAnalyzer? sceneAnalyzer = null) =>
        Start(() => new DecodedStreamCapture(track, (predictor as IVisionClassifiedPredictor)?.ColorRules),
            "Waiting for Xbox video…", settings, loadModel, regionTracker, predictor, poseRoot, poseModels, poseEnabled, sceneAnalyzer);

    private void Start(Func<IVisionFrameSource> openSource, string startingMessage, VisionSettings settings, bool loadModel,
        IVisionRegionTracker? regionTracker, IVisionLivePredictor? predictor, string? poseRoot, VisionCaptureModelSet? poseModels, bool poseEnabled,
        IVisionSceneAnalyzer? sceneAnalyzer)
    {
        settings.Validate();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (BusyLocked || _runtime.UsesNativeEngine) throw new InvalidOperationException("Use the selected engine and stop any previous observation session first.");
            if (_diagnosticRecorder?.Snapshot is { IsFinalized: false })
                throw new InvalidOperationException("Wait for the diagnostic recording to finish saving.");
            _stopping = false;
            _stop?.Dispose();
            _stop = new CancellationTokenSource();
            var cancellation = _stop.Token;
            AnalysisEnabled = loadModel;
            _runtime.ConfigureVision(settings, predictor?.Action);
            _livePredictor = predictor; Volatile.Write(ref _signal, null); Volatile.Write(ref _pose, null); Volatile.Write(ref _scene, null);
            _poseEnabled = (predictor as IVisionPosePredictor)?.PoseDetectionEnabled ?? poseEnabled;
            _activeSettings = settings;
            Volatile.Write(ref _tracking, null);
            _runtime.InvalidateVisionSession("Preparing capture and model.");
            _telemetryReader = null; _directTelemetry = false;
            _status = new(true, false, false, startingMessage, 0, 0, 0, 0, 0);
            _metricCount = _metricIndex = 0;
            _attemptBeganAt = 0; _attemptNeedsNeutral = false;
            _lockMeasurementToken = _runtime.BeginLockMeasurements();
            _performance.Reset(new(predictor?.Name ?? "Capture only", null, settings.AnimationProfile, settings.CameraView,
                settings.Crop, 0, 0, VisionPerformanceBuffer.Fingerprint(settings), _lockMeasurementToken, settings.PreprocessingBackendName));
            _performanceReplacedFrames = _performanceDropBaseline = 0;
            _performanceReleaseBaseline = _runtime.VisionStatus.AutomatedReleases;
            _performanceMissBaseline = _runtime.VisionStatus.MissedDeadlines;
            _modelHash = null; _lastModelEvents = [];
            _preview?.Dispose(); _preview = null;
            _regionTracker = regionTracker;
            _worker = new Thread(() => Run(openSource, settings, cancellation, loadModel, regionTracker, predictor, poseRoot, poseModels, sceneAnalyzer))
                { IsBackground = true, Name = "AccessRelay vision" };
            try { _worker.Start(); }
            catch
            {
                _performance.Finish(); _runtime.FinishLockMeasurements(_lockMeasurementToken);
                _status = _status with { Running = false, CanArm = false, Message = "Observation worker could not start." };
                throw;
            }
        }
    }

    private void Run(Func<IVisionFrameSource> openSource, VisionSettings settings, CancellationToken cancellation, bool loadModel,
        IVisionRegionTracker? regionTracker, IVisionLivePredictor? predictor, string? poseRoot, VisionCaptureModelSet? poseModels, IVisionSceneAnalyzer? sceneAnalyzer)
    {
        VisionModel? model = null;
        // Capture-only automatic sessions retain the full scene. Analysis samples independently;
        // exact-frame player/HUD crops are generated offline from the retained recording.
        VisionAcquisitionWorker? acquisition = predictor is null && !loadModel && regionTracker is not null
            && settings.TrainingCapture.EvidenceMode == VisionEvidenceMode.Automatic ? new(regionTracker, cancellation) : null;
        bool modelLoadFailed = false;
        Task telemetryWorker = Task.CompletedTask, previewTask = Task.CompletedTask;
        VisionPoseWorker? poses = null;
        var objects = _objects = new VisionObjectHost();
        VisionObjectDetections? lastObjects = null;
        string?[] objectAddons = new string?[8];
        VisionHudOcrWorker? hudOcr = null;
        VisionSceneView? lastScene = null;
        using var telemetryStop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            using var capture = openSource();
            bool experiments = capture is DecodedStreamCapture &&
                Environment.GetEnvironmentVariable("ACCESSRELAY_STREAM_EXPERIMENTS") != "0";
            lock (_gate) _compressedSource = experiments ? ((DecodedStreamCapture)capture).Compressed : null;
            using var previewDrain = new PreviewDrain(() => previewTask);
            Task guides = Task.CompletedTask;
            long guideAt = 0;
            _manualGuides = null;
            using var guideDrain = new PreviewDrain(() => guides);
            var posePredictor = predictor as IVisionPosePredictor;
            var resolvedPoseModels = posePredictor?.PoseModels ?? poseModels;
            var policy = PosePolicy;
            string? primary = PosePluginId;
            (RtmoPlan? Primary, RtmoPlan? Movement) Plans() => policy?.Routes(primary,
                _runtime.Autopilot.Active?.Owner.Id ?? _runtime.Movement.Current?.Id,
                posePredictor?.PoseDetectionEnabled ?? _poseEnabled) ?? default;
            // Leave the model unloaded when detection starts off. A live
            // preference change can enable it without restarting capture.
            void PreparePose()
            {
                if (_runtime.Autopilot.Active is { } autopilotRun && poses is null)
                {
                    poses = new VisionPoseWorker(resolvedPoseModels ?? autopilotRun.Owner.Models,
                        settings.ExecutionProvider, resolvedPoseModels is not null && poseRoot is not null ? poseRoot : autopilotRun.Owner.ModelRoot,
                        sceneAnalyzer, Plans().Primary) { Objects = objects, AnalyzerId = primary };
                    return;
                }
                if (_runtime.Movement.Current is { } binding && poses is null)
                {
                    // Keep optional hand landmarks with the active profile. A movement-only
                    // binding can point directly to the shared body model.
                    var root = resolvedPoseModels is not null && poseRoot is not null ? poseRoot : binding.Root;
                    poses = new VisionPoseWorker(resolvedPoseModels ?? binding.Plugin.MovementModels,
                        settings.ExecutionProvider, root, sceneAnalyzer, Plans().Primary) { Objects = objects, AnalyzerId = primary };
                    return;
                }
                bool allowed = posePredictor?.PoseDetectionEnabled ?? _poseEnabled;
                if (poses is null && (loadModel || _poseOverlayActive || _runtime.PoseSignals.Length > 0) && poseRoot is not null && resolvedPoseModels is not null && allowed)
                    poses = new VisionPoseWorker(resolvedPoseModels, settings.ExecutionProvider, poseRoot, sceneAnalyzer, Plans().Primary)
                    { Objects = objects, AnalyzerId = primary };
            }
            PreparePose();
            var window = capture as RemotePlayCapture;
            _directTelemetry = capture is DecodedStreamCapture;
            if (window is not null)
            {
                _telemetryReader = new();
                telemetryWorker = _telemetryReader.RunAsync(this, _runtime, settings.StreamTelemetry, telemetryStop.Token);
            }
            string modelMessage = predictor?.Status ?? "Capture only. Select a validated animation model to enable assistance.";
            if (predictor is null && loadModel && !string.IsNullOrWhiteSpace(settings.ModelManifestPath))
            {
                try
                {
                    model = VisionModel.Load(settings.ModelManifestPath, settings, cancellation,
                        window is null ? null : (manifest, configuration) => new CudaTemporalFrameInput(manifest, configuration, window.GraphicsDevice,
                            capture.Status.Width, capture.Status.Height));
                    lock (_gate) { _model = model; _modelHash = model.ManifestHash; }
                    modelMessage = model.ValidationSummary;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    modelLoadFailed = true;
                    modelMessage = "Capture only. Model unavailable: " + error.Message;
                    lock (_gate) _status = _status with { ModelLoadFailed = true, Message = modelMessage };
                }
            }
            cancellation.ThrowIfCancellationRequested();
            long previewAt = 0, sourceGeneration = -1, lastTransportSample = 0;
            int sourceWidth = 0, sourceHeight = 0;
            long frames = 0, predictions = 0, excludedTimingFrames = 0;
            bool sourceReady = false;
            long lastFreshCapture = 0;
            var gapTiming = predictor as IVisionCaptureGapTiming;
            void PauseSameSource(long now)
            {
                var observed = _runtime.ReadVisionSignalContext();
                long? backup = gapTiming?.OnCaptureGap(observed);
                _runtime.PauseVisionCapture(observed, backup, gapTiming is not null);
                QueueAttemptDiagnostics(now, "Capture paused while waiting for fresh video.");
                sourceReady = false;
                model?.ResetTracking();
                if (gapTiming is null) predictor?.Reset();
            }
            WaitHandle[] waits = [cancellation.WaitHandle, capture.FrameReady];
            while (!cancellation.IsCancellationRequested)
            {
                // A pending backup can need an earlier wake-up than the normal
                // idle timeout. The predictor updates this budget on each frame.
                double gapLimit = gapTiming?.MaximumGapMs is > 0 and <= 1000
                    ? Math.Min(settings.MaximumFrameAgeMs, gapTiming.MaximumGapMs) : settings.MaximumFrameAgeMs;
                int waitMs = sourceReady && gapTiming is not null && lastFreshCapture > 0
                    ? (int)Math.Clamp(Math.Ceiling(gapLimit - Stopwatch.GetElapsedTime(lastFreshCapture).TotalMilliseconds), 1, 100)
                    : 100;
                if (WaitHandle.WaitAny(waits, waitMs) == 0) break;
                lock (_gate)
                {
                    if (_trainingInhibited && _recorder?.IsFinalized == true)
                    {
                        _runtime.SetVisionTrainingRecording(false);
                        _trainingInhibited = false;
                    }
                }
                if (capture is DecodedStreamCapture { LatestTelemetry: { } measurement }
                    && measurement.CaptureTimestamp > lastTransportSample)
                {
                    // Continue logging the full sample during the baseline arm. Only
                    // the experiment feeds the additional gates to the live arbiter.
                    _runtime.ObserveVisionStreamTelemetry(experiments ? measurement : measurement with
                    { MaxDecodeGapMs = null, VideoGap = null, RecentLost = null, RecoveryRequests = 0 });
                    lastTransportSample = measurement.CaptureTimestamp;
                }
                var source = capture.Status;
                long now = Stopwatch.GetTimestamp();
                bool fresh = source.IsRunning && source.LatestFrameTicks > 0 &&
                    Stopwatch.GetElapsedTime(source.LatestFrameTicks, now).TotalMilliseconds <= settings.MaximumFrameAgeMs &&
                    source.ContentChangedTicks > 0 && Stopwatch.GetElapsedTime(source.ContentChangedTicks, now).TotalMilliseconds < 500;
                // A new frame may already be in the buffer by the time this worker
                // wakes up. Detect the missing interval before feeding that frame to
                // the predictor, even when the new frame itself is fresh.
                bool cadenceGap = gapTiming is not null && lastFreshCapture > 0 &&
                    Stopwatch.GetElapsedTime(lastFreshCapture, source.LatestFrameTicks > lastFreshCapture
                        ? source.LatestFrameTicks : now).TotalMilliseconds > gapLimit;
                if (!fresh && _runtime.Movement.Active != null) _runtime.CancelMovementHold();
                if (sourceReady && (!fresh || cadenceGap) && source.IsRunning &&
                    source.SourceGeneration == sourceGeneration && source.Width == sourceWidth && source.Height == sourceHeight)
                    PauseSameSource(now);
                else if (!fresh && sourceReady)
                {
                    _runtime.InvalidateVisionSession("Capture stopped or changed.");
                    QueueAttemptDiagnostics(now, "Capture became unavailable or stale.");
                    sourceReady = false;
                    model?.ResetTracking();
                    predictor?.Reset();
                }
                if (!fresh)
                    lock (_gate) _status = _status with { CanArm = false, SourceStale = true,
                        Message = "Source is stale or unchanged. " + modelMessage };
                if (capture.TryAcquireLatest(out var frame) && frame is not null)
                {
                    using (frame)
                    {
                        if (frame.CompositorTicks is { } compositor &&
                            Stopwatch.GetElapsedTime(compositor).TotalMilliseconds > settings.MaximumFrameAgeMs)
                        {
                            fresh = false;
                            if (sourceReady) PauseSameSource(now);
                        }
                        if (!fresh && _runtime.Movement.Active != null) _runtime.CancelMovementHold();
                        if (fresh) lastFreshCapture = frame.CaptureTicks;
                        var observedStatus = _runtime.VisionStatus;
                        if (sourceReady && !observedStatus.SourceReady)
                        { sourceReady = false; model?.ResetTracking(); predictor?.Reset(); }
                        long started = Stopwatch.GetTimestamp();
                        long allocatedAtStart = GC.GetAllocatedBytesForCurrentThread();
                        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
                        VisionTrainingRecorder? recorder;
                        lock (_gate) recorder = _recorder;
                        VisionRegionObservation? regions = null;
                        if (acquisition is not null)
                        {
                            if (acquisition.TakeCompleted() is { } analyzed)
                            {
                                var preview = analyzed.Preview;
                                if (analyzed.Generation == frame.SourceGeneration && preview.Width == frame.Width && preview.Height == frame.Height)
                                {
                                    Volatile.Write(ref _tracking, preview.Tracking);
                                    lock (_gate)
                                    {
                                        if (_previewEnabled && !cancellation.IsCancellationRequested && Stopwatch.GetElapsedTime(previewAt).TotalMilliseconds >= 200)
                                        { _preview?.Dispose(); _preview = preview; previewAt = Stopwatch.GetTimestamp(); }
                                        else preview.Dispose();
                                    }
                                }
                                else { preview.Dispose(); Volatile.Write(ref _tracking, null); }
                            }
                            acquisition.TryQueue(frame);
                        }
                        else
                        {
                            regions = regionTracker?.Track(frame.Pixels.Span, frame.Width, frame.Height, frame.Stride, frame.Sequence, frame.SourceGeneration, frame.CaptureTicks);
                            Volatile.Write(ref _tracking, regions);
                        }
                        frame.PlayerCrop = regions is { Valid: true } ? regions.Player : null;
                        recorder?.Capture(frame, observedStatus, regions, source.Pipeline);
                        if (sourceGeneration != frame.SourceGeneration || sourceWidth != frame.Width || sourceHeight != frame.Height)
                        {
                            _runtime.InvalidateVisionSession("Capture source changed. Reacquiring the configured signal.");
                            Volatile.Write(ref _pose, null); Volatile.Write(ref _scene, null);
                            sourceReady = false;
                            sourceGeneration = frame.SourceGeneration;
                            sourceWidth = frame.Width; sourceHeight = frame.Height;
                            model?.ResetTracking();
                            predictor?.Reset();
                            var contextOutput = _runtime.VisionStatus;
                            lock (_gate)
                            {
                                _lockMeasurementToken = _runtime.BeginLockMeasurements();
                                _performance.Reset(new(model?.ExecutionProvider ?? predictor?.Name ?? "Capture only", model?.ManifestHash,
                                    settings.AnimationProfile, settings.CameraView, settings.Crop, frame.Width, frame.Height,
                                    VisionPerformanceBuffer.Fingerprint(settings), _lockMeasurementToken, settings.PreprocessingBackendName));
                                _performanceDropBaseline = source.DroppedFrames; _performanceReplacedFrames = 0;
                                _performanceReleaseBaseline = contextOutput.AutomatedReleases;
                                _performanceMissBaseline = contextOutput.MissedDeadlines;
                            }
                        }
                        // Readiness invalidation from profile/controller/Stop all must never auto-rearm output.
                        if (fresh && (model?.CanArm == true || (loadModel && predictor?.CanArm == true)) && regionTracker is null && !sourceReady)
                        {
                            _runtime.BeginVisionSession();
                            sourceReady = true;
                            observedStatus = _runtime.VisionStatus;
                        }
                        bool accepted = false;
                        bool submitted = false;
                        bool hasDecision = false;
                        DiagnosticRecording? diagnostic;
                        lock (_gate) diagnostic = _diagnosticRecorder;
                        bool diagnosticActive = diagnostic is { AcceptingFrames: true };
                        var sampled = _runtime.ReadVisionSignalContext();
                        var movement = _runtime.Movement.Active;
                        var autopilot = _runtime.Autopilot.Active;
                        if (autopilot != null && autopilot.HudCrops.Count > 0 && hudOcr is null)
                            hudOcr = new VisionHudOcrWorker(this, _runtime, () => IsPriorityOcrBusy?.Invoke() == true, cancellation);
                        bool poseAllowed = (posePredictor?.PoseDetectionEnabled ?? _poseEnabled) || movement != null || autopilot != null;
                        if (poses is null) PreparePose();
                        var observers = _runtime.PoseSignals;
                        if (poses != null) poses.Observers = observers;
                        bool wideScan = poses?.WideScan == true;
                        var overlayPose = poses?.TakeOverlay();
                        VisionSceneView? newScene = null;
                        if (fresh && poseAllowed && poses?.Scene is { } scene && !ReferenceEquals(scene, lastScene))
                            Volatile.Write(ref _scene, lastScene = newScene = scene);
                        if (!fresh || !poseAllowed)
                        {
                            poses?.Cancel();
                            if (!poseAllowed) { Volatile.Write(ref _pose, null); Volatile.Write(ref _scene, null); }
                        }
                        else if (poses?.Take(frame, sampled) is { } pose)
                        {
                            sampled = sampled with { Pose = pose };
                            Volatile.Write(ref _pose, pose);
                        }
                        else if (overlayPose is not null && !wideScan)
                        {
                            if (diagnosticActive) sampled = sampled with { Pose = overlayPose };
                            Volatile.Write(ref _pose, overlayPose);
                        }
                        if (poses is not null)
                        {
                            var plans = Plans();
                            poses.Select(plans.Primary, plans.Movement);
                            ActivePoseModel = poses.ModelId;
                            MovementPoseModel = poses.MovementModelId;
                            if (poses.Failed && _runtime.Movement.Current != null)
                                _runtime.ConfigureMovement(null);
                            if (poses.Failed && autopilot != null)
                                _runtime.StopAutopilot(string.IsNullOrWhiteSpace(poses.FailureReason)
                                    ? "Pose model failed. Autopilot stopped."
                                    : $"Pose model failed: {poses.FailureReason} Autopilot stopped.");
                        }
                        VisionSignalContext? signalContext = sampled with { MinimumStrokeLeadMs = sampled.MinimumStrokeLeadMs
                            + Math.Max(0, Stopwatch.GetElapsedTime(frame.CaptureTicks, Stopwatch.GetTimestamp()).TotalMilliseconds),
                            StreamUncertaintyMs = sampled.ShotToken > 0 && predictor is NativePredictor
                                ? _runtime.VisionStreamTelemetry.AdditionalUncertaintyMs : 0,
                            SourcePtsNs = frame.SourcePtsNs };
                        bool blockOverlayPose = false;
                        if (predictor is not null && (fresh || gapTiming is null))
                        {
                            var context = signalContext.Value;
                            var signal = predictor is IVisionClassifiedPredictor accelerated && frame.Surface is IVisionClassifiedFrame classified
                                ? accelerated.ObserveClassified(classified, frame.Width, frame.Height, frame.Sequence,
                                    frame.SourceGeneration, frame.CaptureTicks, context)
                                : predictor.Observe(frame.Pixels.Span, frame.Width, frame.Height, frame.Stride,
                                    frame.Sequence, frame.SourceGeneration, frame.CaptureTicks, context);
                            blockOverlayPose = signal.HasDecision;
                            if (poses is not null)
                            {
                                if (fresh && poseAllowed)
                                {
                                    if (diagnosticActive && context.Armed && context.ShotToken != 0 &&
                                        poses.OfferWide(frame, context, posePredictor?.PoseRequest is not null)) { }
                                    else if (!signal.HasDecision && posePredictor?.PoseRequest is { } request)
                                        poses.Offer(frame, context, request, allowPostAnchor: diagnosticActive);
                                    else if (diagnosticActive && context.Armed && context.ShotToken != 0 && (!signal.HasDecision || context.StrokeAnchorTimestamp != 0))
                                        poses.Offer(frame, context, posePredictor?.PoseRequest ?? poses.DiagnosticRequest(frame.CaptureTicks), allowPostAnchor: true);
                                    else if (!signal.HasDecision && (_poseOverlayActive || observers.Length > 0 || movement != null || autopilot != null))
                                        poses.OfferOverlay(frame, posePredictor?.SceneFocus, movement: movement, autopilot: autopilot);
                                    else if (!diagnosticActive)
                                        poses.Cancel();
                                }
                                else poses.Cancel();
                            }
                            Volatile.Write(ref _signal, signal); modelMessage = predictor.Status;
                            if (context.ShotToken != 0 && signal.ForecastLimit is { } limit)
                                _runtime.NoteVisionForecastLimit(context.SessionGeneration, context.ShotToken, limit);
                            if (signal.HasDecision)
                            {
                                hasDecision = true; predictions++;
                                if (fresh && sourceReady && predictor.CanArm && context.Armed && context.ShotToken != 0)
                                {
                                    submitted = true;
                                    accepted = _runtime.SubmitVisionPrediction(new(context.SessionGeneration, context.ShotToken,
                                        frame.Sequence, frame.CaptureTicks, Stopwatch.GetTimestamp(), signal.TimeToTargetMs ?? 0,
                                        signal.Confidence, signal.UncertaintyMs, signal.Acquired && !signal.InvalidateAttempt)
                                    { WithdrawPendingForecast = signal.WithdrawPendingForecast, ContinueCommittedAction = signal.ContinueCommittedAction && !signal.InvalidateAttempt,
                                        BackupAnchorTimestamp = signal.BackupAnchorTimestamp,
                                        TrackingFailure = signal.InvalidateAttempt ? signal.Message : null,
                                        ContextLoad = Math.Clamp(double.IsFinite(signal.ContextLoad) ? signal.ContextLoad : 0, 0, 1),
                                        StrokeDurationMs = signal.StrokeDurationMs is { } sd && double.IsFinite(sd) && sd is >= 8 and <= 500 ? sd : null });
                                }
                            }
                        }
                        else if (gapTiming is not null) Volatile.Write(ref _signal, null);
                        if (predictor is null && poses is not null)
                        {
                            if (fresh && (_poseOverlayActive || observers.Length > 0 || movement != null || autopilot != null) && poseAllowed && !blockOverlayPose)
                                poses.OfferOverlay(frame, movement: movement, autopilot: autopilot);
                            else poses.Cancel();
                        }
                        // Shot timing and pose use this frame first. Do not start another GPU job during an armed shot.
                        // Add-ons use their own detection until results are current again.
                        objects.Policy = ObjectPolicy;
                        int addons = 0;
                        if (poses is not null && poseAllowed)
                        {
                            if (autopilot is not null) objectAddons[addons++] = autopilot.Owner.Id;
                            if (movement is not null) objectAddons[addons++] = movement.Owner.Id;
                            if (sceneAnalyzer is not null) objectAddons[addons++] = primary;
                            foreach (var observer in observers)
                                if (addons < objectAddons.Length) objectAddons[addons++] = observer.PluginId;
                        }
                        objects.Update(objectAddons.AsSpan(0, addons));
                        if (fresh && addons > 0 && !(sampled.Armed && sampled.ShotToken != 0))
                            objects.Offer(frame, poses!.SampledTicks == frame.CaptureTicks);
                        if (model is not null && (regions is null || regions.Valid))
                        {
                            var prediction = model.PushFrame(frame, observedStatus);
                            if (prediction is { } observation && !cancellation.IsCancellationRequested)
                            {
                                hasDecision = true;
                                predictions++;
                                if (fresh && sourceReady && model.CanArm)
                                {
                                    submitted = true;
                                    accepted = _runtime.SubmitVisionPrediction(observation);
                                }
                            }
                        }
                        else if (regions is { Valid: false }) model?.ResetTracking();
                        long completed = Stopwatch.GetTimestamp();
                        if (capture is DecodedStreamCapture measured)
                            measured.RecordVisionTiming(frame.CaptureTicks, hasDecision ? completed : 0, frame.OptionalReadbackMs);
                        double processingMs = Stopwatch.GetElapsedTime(started, completed).TotalMilliseconds;
                        lock (_gate) diagnostic = _diagnosticRecorder;
                        // Live inference above always reads the original capture. Do no diagnostic
                        // copying, encoding or extra runtime sampling when recording is off.
                        VisionObjectDetections? newObjects = null;
                        if (diagnostic is { AcceptingFrames: true } && objects.Latest is { } detected && !ReferenceEquals(detected, lastObjects))
                            newObjects = lastObjects = detected;
                        if (diagnostic is { AcceptingFrames: true })
                            diagnostic.Capture(frame, completed, processingMs, predictor is null ? null : _signal,
                                signalContext, _runtime.Latest?.Output, _runtime.VisionStatus, _runtime.LastVisionAction,
                                fresh, submitted, accepted, source.Pipeline is { } pipeline && capture is DecodedStreamCapture directCapture
                                    ? pipeline with { FrameTiming = directCapture.TimingAt(frame.CaptureTicks) } : source.Pipeline,
                                _runtime.LastVisionAttempt, _runtime.VisionStreamTelemetry, newScene, newObjects);
                        double? preprocessingMs = null, inferenceMs = null;
                        model?.Diagnostics.FrameTimings(frame.Sequence, out preprocessingMs, out inferenceMs);
                        if (predictor is not null) { preprocessingMs = _signal?.ProcessingMs; inferenceMs = 0; }
                        frames++;
                        bool buildPreview;
                        (VisionCrop Crop, TaskCompletionSource<CapturedCropFrame?> Completion)[] cropRequests;
                        (IReadOnlyList<VisionAutopilotHudCrop> Crops, TaskCompletionSource<Dictionary<string, CapturedCropFrame>?> Completion)[] multiCropRequests;
                        lock (_gate)
                        {
                            buildPreview = acquisition is null && _previewEnabled && !cancellation.IsCancellationRequested &&
                                Stopwatch.GetElapsedTime(previewAt, completed).TotalMilliseconds >= 200;
                            cropRequests = _cropRequests.ToArray();
                            _cropRequests.Clear();
                            if (!hasDecision && _multiCropRequests.Count > 0)
                            {
                                multiCropRequests = _multiCropRequests.ToArray();
                                _multiCropRequests.Clear();
                            }
                            else multiCropRequests = [];
                        }
                        foreach (var pendingCrop in cropRequests)
                            if (!pendingCrop.Completion.Task.IsCompleted)
                                pendingCrop.Completion.TrySetResult(SliceCrop(frame, pendingCrop.Crop));
                        foreach (var pendingMulti in multiCropRequests)
                        {
                            if (pendingMulti.Completion.Task.IsCompleted) continue;
                            var batch = new Dictionary<string, CapturedCropFrame>(pendingMulti.Crops.Count, StringComparer.Ordinal);
                            foreach (var item in pendingMulti.Crops)
                                if (SliceCrop(frame, item.Crop) is { } sliced) batch[item.Key] = sliced;
                            pendingMulti.Completion.TrySetResult(batch);
                        }
                        lock (_gate)
                        {
                            _metrics[_metricIndex] = new(frame.Sequence, frame.CaptureTicks, started, completed, processingMs,
                                submitted, accepted, _runtime.VisionStatus, GC.GetAllocatedBytesForCurrentThread() - allocatedAtStart,
                                GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2, frame.CompositorTicks,
                                predictor is null ? null : _signal, signalContext, _runtime.Latest?.Output, fresh)
                                { LastAttempt = _runtime.LastVisionAttempt, StreamTelemetry = _runtime.VisionStreamTelemetry };
                            _metricIndex = (_metricIndex + 1) % _metrics.Length;
                            _metricCount = Math.Min(_metricCount + 1, _metrics.Length);
                            _performanceReplacedFrames = Math.Max(0, source.DroppedFrames - _performanceDropBaseline);
                            if (!_performance.Record(new(frame.Sequence, frame.CaptureTicks, started, completed, hasDecision && inferenceMs.HasValue,
                                preprocessingMs, inferenceMs, GC.GetAllocatedBytesForCurrentThread() - allocatedAtStart,
                                Math.Max(0, GC.CollectionCount(0) - gen0), Math.Max(0, GC.CollectionCount(1) - gen1),
                                Math.Max(0, GC.CollectionCount(2) - gen2), _trainingInhibited, frame.CaptureReadbackMs,
                                frame.OptionalReadbackBytes, frame.OptionalReadbackMs, frame.FreshnessReadbackBytes,
                                predictor is not null && fresh && _signal is { Acquired: true, InvalidateAttempt: false } observedSignal
                                    ? observedSignal.Confidence : null))) excludedTimingFrames++;
                            _status = new(true, model is not null || predictor is not null, !cancellation.IsCancellationRequested && !_trainingInhibited && fresh && (model?.CanArm == true || (loadModel && predictor?.CanArm == true)) && sourceReady,
                                fresh ? modelMessage : "Source is stale or unchanged. " + modelMessage,
                                frames, predictions, source.DroppedFrames, processingMs, frame.CaptureTicks, frame.Width, frame.Height,
                                excludedTimingFrames, modelLoadFailed, !fresh, CapturePipeline: source.Pipeline);
                        }
                        if (signalContext is { } physical && predictor is not null)
                        {
                            // Trace ordinary attempts, including unarmed or wrongly directed holds.
                            // Neither this trace nor its disk writer changes controller output.
                            bool active = physical.Physical is { } state && (predictor.Action.Kind == VisionActionKind.RightStickStroke
                                ? (predictor.Action.HasAssignedTrigger
                                    ? predictor.Action.IsTriggerHeld(state, physical.HeldPaddles)
                                    : Math.Abs((int)state.RightY) >= predictor.Action.AxisThreshold || Math.Abs((int)state.RightX) >= predictor.Action.AxisThreshold)
                                : (state.Buttons & (ushort)settings.ShootButton) != 0);
                            if (!active) { QueueAttemptDiagnostics(completed, "Physical input returned below the hold threshold."); _attemptNeedsNeutral = false; }
                            else if (!_attemptNeedsNeutral)
                            {
                                if (_attemptBeganAt == 0) _attemptBeganAt = frame.CaptureTicks;
                                if (Stopwatch.GetElapsedTime(_attemptBeganAt, completed).TotalMilliseconds >= settings.MaximumShotDurationMs)
                                { QueueAttemptDiagnostics(completed, "Maximum attempt duration reached."); _attemptNeedsNeutral = true; }
                            }
                        }
                        if (buildPreview && previewTask.IsCompleted)
                        {
                            previewAt = completed;
                            var lease = frame.Transfer();
                            var signalForPreview = _signal;
                            if (experiments)
                                previewTask = Task.Run(() => MaterializePreview(lease, regions, signalForPreview, cancellation));
                            else
                                MaterializePreview(lease, regions, signalForPreview, cancellation);
                        }
                        // Manual play needs no controller output or pose model.
                        // Use one idle frame at a time after the timing and preview work.
                        else if (fresh && autopilot is null && guides.IsCompleted &&
                            Stopwatch.GetElapsedTime(guideAt, completed).TotalMilliseconds >= 80 &&
                            GuideProvider is { } provider && provider.GuideControls.Any(c => c.BoolValue))
                        {
                            guideAt = completed;
                            var lease = frame.Transfer();
                            guides = Task.Run(() => MeasureGuides(lease, provider, cancellation));
                        }
                        else if (fresh && !hasDecision && sampled.ShotToken == 0 &&
                            Volatile.Read(ref _captionRequest) != null &&
                            Interlocked.Exchange(ref _captionRequest, null) is { } captionRequest)
                        {
                            var lease = frame.Transfer();
                            if (!captionRequest.TrySetResult(lease)) lease.Dispose();
                        }
                    }
                }
                else if (!source.IsRunning)
                    throw new InvalidOperationException(source.Message);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            lock (_gate) _status = _status with { CaptureFailed = !cancellation.IsCancellationRequested,
                Message = cancellation.IsCancellationRequested ? "Observation stopped." : "Observation stopped: " + error.Message };
        }
        finally
        {
            telemetryStop.Cancel();
            telemetryWorker.GetAwaiter().GetResult();
            QueueAttemptDiagnostics(Stopwatch.GetTimestamp(), "Observation ended.");
            StopDiagnosticRecording();
            lock (_gate) { _stopping = true; _compressedSource = null; }
            _performance.Finish();
            _runtime.FinishLockMeasurements(_lockMeasurementToken);
            _runtime.InvalidateVisionSession("Vision observation is stopped.");
            lock (_gate)
            {
                _recorder?.Dispose();
                if (_trainingInhibited) _runtime.SetVisionTrainingRecording(false);
                _trainingInhibited = false;
            }
            lock (_gate)
            {
                Interlocked.Exchange(ref _captionRequest, null)?.TrySetResult(null);
                foreach (var pendingCrop in _cropRequests) pendingCrop.Completion.TrySetResult(null);
                _cropRequests.Clear();
                foreach (var pendingMulti in _multiCropRequests) pendingMulti.Completion.TrySetResult(null);
                _multiCropRequests.Clear();
                if (model is not null) _lastModelEvents = model.Diagnostics.ExportEvents();
                _model = null;
                _status = _status with { Running = false, CanArm = false, CaptureFailed = !cancellation.IsCancellationRequested && _status.CaptureFailed,
                    Message = cancellation.IsCancellationRequested ? "Observation stopped." : _status.Message };
            }
            try { hudOcr?.Dispose(); }
            catch (Exception error) { lock (_gate) _status = _status with { Message = "HUD OCR shutdown failed. " + error.Message }; }
            ActivePoseModel = null;
            MovementPoseModel = null;
            try { poses?.Dispose(); }
            catch (Exception error) { lock (_gate) _status = _status with { Message = "Pose shutdown failed. " + error.Message }; }
            _objects = null;
            try { objects.Dispose(); }
            catch (Exception error) { lock (_gate) _status = _status with { Message = "Object detector shutdown failed. " + error.Message }; }
            try { model?.Dispose(); predictor?.Dispose(); _livePredictor = null; }
            catch (Exception error) { lock (_gate) _status = _status with { Message = "Model shutdown failed: " + error.Message }; }
            try { acquisition?.Dispose(); }
            catch (Exception error) { lock (_gate) _status = _status with { Message = "Capture analysis shutdown failed: " + error.Message }; }
            try { regionTracker?.Dispose(); }
            catch (Exception error) { lock (_gate) _status = _status with { Message = "Capture detector shutdown failed: " + error.Message }; }
            finally { lock (_gate) _regionTracker = null; }
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            _stopping = true;
            _stop?.Cancel();
            _model?.RequestStop();
            _regionTracker?.RequestStop();
            _recorder?.Stop();
            _diagnosticRecorder?.Stop("Preview stopped.");
            _preview?.Dispose(); _preview = null;
            _status = _status with { CanArm = false, Message = "Stopping observation…" };
        }
        _runtime.InvalidateVisionSession("Vision stopped by the player.");
    }

    private void QueueAttemptDiagnostics(long completedAt, string reason)
    {
        long began = _attemptBeganAt; _attemptBeganAt = 0;
        if (began != 0) _attemptNeedsNeutral = true;
        if (began == 0 || Stopwatch.GetElapsedTime(began, completedAt).TotalMilliseconds < (_livePredictor?.Action.HoldQualificationMs ?? 0)
            || Interlocked.CompareExchange(ref _attemptWritePending, 1, 0) != 0) return;
        object report;
        try { report = DiagnosticsReport(began, completedAt, reason); }
        catch (Exception error)
        { Volatile.Write(ref _attemptWritePending, 0); Debug.WriteLine("Vision attempt snapshot: " + error.Message); return; }
        // Keep eight recent reports, written away from both capture and controller threads.
        // No video, audio, training data or user configuration is written here.
        _ = Task.Run(async () =>
        {
            try
            {
                string directory = Path.Combine(AppContext.BaseDirectory, "Diagnostics", "Vision");
                Directory.CreateDirectory(directory);
                long slot = Interlocked.Increment(ref _attemptReportNumber) % 8;
                string path = Path.Combine(directory, $"attempt-{slot}.json"), temporary = path + ".tmp";
                await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                    await JsonSerializer.SerializeAsync(file, report, new JsonSerializerOptions {
                        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception error) { Debug.WriteLine("Vision attempt diagnostics: " + error.Message); }
            finally { Volatile.Write(ref _attemptWritePending, 0); }
        });
    }

    internal void ExportDiagnostics(string path) => File.WriteAllText(path,
        JsonSerializer.Serialize(DiagnosticsReport(0, long.MaxValue, "Manual export"), new JsonSerializerOptions { WriteIndented = true }));

    private object DiagnosticsReport(long fromTimestamp, long throughTimestamp, string reason)
    {
        if (_runtime.UsesNativeEngine) return NativeReport(reason, fromTimestamp, throughTimestamp);
        FrameMetric[] metrics;
        VisionSessionStatus status;
        string? modelHash;
        VisionDiagnosticEvent[] modelEvents;
        lock (_gate)
        {
            int first = (_metricIndex - _metricCount + _metrics.Length) % _metrics.Length;
            int count = 0;
            for (int i = 0; i < _metricCount; i++)
                if (_metrics[(first + i) % _metrics.Length].CaptureTicks is var at && at >= fromTimestamp && at <= throughTimestamp) count++;
            metrics = new FrameMetric[count];
            for (int i = 0, target = 0; i < _metricCount; i++)
            {
                var metric = _metrics[(first + i) % _metrics.Length];
                if (metric.CaptureTicks >= fromTimestamp && metric.CaptureTicks <= throughTimestamp) metrics[target++] = metric;
            }
            status = _status;
            modelHash = _modelHash;
            modelEvents = _model?.Diagnostics.ExportEvents() ?? _lastModelEvents;
        }
        var samples = metrics.Select(item => item.ProcessingMs).Order().ToArray();
        double Percentile(double quantile) => samples.Length == 0 ? 0 : samples[Math.Max(0, (int)Math.Ceiling(samples.Length * quantile) - 1)];
        var report = new
        {
            version = 4, engine = "managed", exportedAtUtc = DateTimeOffset.UtcNow, stopwatchFrequency = Stopwatch.Frequency,
            processId = Environment.ProcessId, processStartFileTimeUtc = _diagnosticProcessStart,
            reason, fromTimestamp, throughTimestamp,
            predictor = _livePredictor is { } predictor ? new { predictor.Name,
                assembly = predictor.GetType().Assembly.GetName().Name,
                version = predictor.GetType().Assembly.GetName().Version?.ToString(), predictor.CanArm, predictor.Status, predictor.Action } : null,
            settings = _activeSettings, lastAction = _runtime.LastVisionAction, lastAttempt = _runtime.LastVisionAttempt, streamTelemetry = _runtime.VisionStreamTelemetry, outputStatus = _runtime.Latest?.OutputStatus,
            captureTimeBasis = status.CapturePipeline?.CaptureTimeBasis,
            timingScope = "CaptureTicks marks local source receipt before image copies. Window frames may also have a WGC compositor timestamp. Output handoff is measured locally.",
            gcScope = "Collection counts during a frame correlate with GC activity; they are not measured pause durations. Allocation bytes cover the vision worker thread only.",
            sampleCount = samples.Length, p50Ms = Percentile(.5), p95Ms = Percentile(.95), p99Ms = Percentile(.99),
            maximumMs = samples.LastOrDefault(), status, output = _runtime.VisionStatus, frames = metrics,
            modelManifestHash = modelHash, modelEvents, performance = Performance
        };
        return report;
    }

    internal void StartTraining(string directory, IVisionCaptureProfile profile, string sourceTitle, VisionSettings? captureOverride = null)
    {
        lock (_gate)
        {
            if (_stopping) throw new InvalidOperationException("Live view is stopping. Record a training clip after it has stopped.");
            if (_diagnosticRecorder?.Snapshot is { IsFinalized: false })
                throw new InvalidOperationException("Finish saving the diagnostic recording before recording a training clip.");
            if (!_status.Running || _activeSettings is null) throw new InvalidOperationException("Start live view before recording training data.");
            if (captureOverride is null && _model is null && _activeSettings.TrainingCapture.EvidenceMode == VisionEvidenceMode.Automatic)
                captureOverride = profile.PrepareCalibrationCapture(_activeSettings, _status.CaptureWidth, _status.CaptureHeight);
            var recordingSettings = captureOverride ?? _activeSettings;
            if (captureOverride is not null && (_model is not null || recordingSettings.AnimationProfile != _activeSettings.AnimationProfile
                || recordingSettings.CameraView != _activeSettings.CameraView
                || recordingSettings.TrainingCapture.EvidenceMode != VisionEvidenceMode.SceneFirst))
                throw new InvalidOperationException("Calibration capture requires a capture-only session with matching source/profile geometry.");
            if (_runtime.ScriptsEnabled || _runtime.Recording.IsRecording)
                throw new InvalidOperationException("Turn off macro scripts and finish macro recording before capturing manual gameplay training data.");
            if (_recorder?.IsRecording == true) throw new InvalidOperationException("A training take is already recording.");
            if (_activeSettings.AnimationProfile != profile.AnimationProfile)
                throw new InvalidOperationException("Restart observation using the selected game add-on profile before recording.");
            if (_activeSettings.CameraView != profile.CameraView)
                throw new InvalidOperationException("Restart observation using the selected camera view before recording.");
            profile.ValidateCapture(recordingSettings.TrainingCapture);
            if (recordingSettings.TrainingCapture.EvidenceMode is VisionEvidenceMode.Anchored or VisionEvidenceMode.Automatic && Tracking is not { Valid: true })
                throw new InvalidOperationException(Tracking?.Message ?? "Start preview and acquire the configured capture anchors before recording.");
            if (_status.CaptureWidth != recordingSettings.TrainingCapture.SourceWidth ||
                _status.CaptureHeight != recordingSettings.TrainingCapture.SourceHeight)
                throw new InvalidOperationException("Wait for a fresh live preview and confirm training capture setup for the current window size.");
            _runtime.SetVisionTrainingRecording(true);
            _trainingInhibited = true;
            _status = _status with { CanArm = false };
            _recorder?.Dispose();
            try
            {
                var trace = new VisionTrainingTrace();
                _runtime.SetVisionTrainingTrace(trace);
                _recorder = new VisionTrainingRecorder(directory, profile, recordingSettings, sourceTitle,
                    controllerTrace: trace, detachControllerTrace: () => _runtime.SetVisionTrainingTrace(null),
                    capturePipelineAtStart: _status.CapturePipeline);
            }
            catch
            {
                _runtime.SetVisionTrainingTrace(null);
                _runtime.SetVisionTrainingRecording(false);
                _trainingInhibited = false;
                throw;
            }
        }
    }

    internal void StopTraining()
    {
        if (_runtime.UsesNativeEngine) { _ = RequestNativeFinishAsync(true); return; }
        lock (_gate) _recorder?.Stop(complete: true);
    }

    /// <summary>Starts recording as soon as frames arrive and any previous recording has been saved.</summary>
    internal async Task StartDiagnosticRecordingAsync(string parent, object context, CancellationToken cancellation)
    {
        await WaitForCaptureReadyAsync(cancellation).ConfigureAwait(false);
        if (DiagnosticSnapshot is { IsRecording: false, IsFinalized: false })
            await FinishDiagnosticRecordingAsync(cancellation).ConfigureAwait(false);
        if (_runtime.UsesNativeEngine)
            await StartNativeRecordingAsync(parent, null, "", context, null, cancellation).ConfigureAwait(false);
        else await Task.Run(() => StartDiagnosticRecording(parent, context), cancellation).ConfigureAwait(false);
    }

    internal void StartDiagnosticRecording(string parent, object context)
    {
        var status = Status;
        // Driver setup can take longer than the entire pre-roll. Keep the capture lock
        // free while warming up, then recheck the session before accepting input.
        ICompressedVideoSource? source;
        lock (_gate) source = UsesShotClips ? _compressedSource : null;
        var encoder = source == null && status.Running && status.CaptureWidth > 0 && UsesShotClips
            ? _createDiagnosticEncoder(status.CaptureWidth, status.CaptureHeight) : null;
        try { BeginRecording(parent, context, status, encoder, source); }
        catch { encoder?.Dispose(); throw; }
    }

    private void BeginRecording(string parent, object context, VisionSessionStatus status, DiagnosticVideoPipeline? encoder, ICompressedVideoSource? source)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stopping || !_status.Running || _status.CaptureWidth <= 0 || _activeSettings is null)
                throw new InvalidOperationException("Start the preview and wait for gameplay before recording diagnostics.");
            if (UsesShotClips != (encoder != null || source != null) || (source != null && source != _compressedSource) || _status.CaptureWidth != status.CaptureWidth || _status.CaptureHeight != status.CaptureHeight)
                throw new InvalidOperationException("The capture changed while preparing diagnostics. Start recording again.");
            if (_diagnosticRecorder?.Snapshot is { IsFinalized: false })
                throw new InvalidOperationException("A diagnostic recording is already recording or saving.");
            if (_recorder?.Snapshot is { HasTake: true, IsFinalized: false })
                throw new InvalidOperationException("Finish the training clip before recording diagnostics.");
            _diagnosticRecorder?.Dispose();
            var recordingContext = new
            {
                selection = context, settings = _activeSettings, captureTimeBasis = _status.CapturePipeline?.CaptureTimeBasis,
                appVersion = System.Reflection.Assembly.GetEntryAssembly()?.GetCustomAttributes(false)
                    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion,
                predictor = _livePredictor is { } predictor ? new { predictor.Name,
                    assembly = predictor.GetType().Assembly.GetName().Name,
                    version = predictor.GetType().Assembly.GetName().Version?.ToString(), predictor.Action } : null
            };
            bool exactGpu = source != null && Environment.GetEnvironmentVariable("ACCESSRELAY_EXACT_GPU_CLIPS") == "1";
            _diagnosticRecorder = encoder != null || source != null
                ? new ShotClipRecording(parent, recordingContext, _runtime.VisionDiagnostics, encoder, exactGpu ? null : source, exactGpu)
                : new VisionDiagnosticRecorder(parent, recordingContext);
        }
    }
    internal void RecordDiagnosticFeedback(VisionActionReceipt receipt, long captured, object entry)
    {
        lock (_gate)
            if (_diagnosticRecorder is ShotClipRecording { AcceptingFrames: true } clips)
                clips.Feedback(receipt, captured, entry);
    }
    internal void StopDiagnosticRecording()
    {
        if (_runtime.UsesNativeEngine) { _ = RequestNativeFinishAsync(false); return; }
        lock (_gate) _diagnosticRecorder?.Stop();
    }

    internal Task FinishDiagnosticRecordingAsync(CancellationToken cancellation)
    {
        if (_runtime.UsesNativeEngine) return FinishNativeRecordingAsync(false, cancellation);
        DiagnosticRecording? recorder;
        lock (_gate) { recorder = _diagnosticRecorder; recorder?.Stop(); }
        // Waiting for the capture worker alone does not drain the image writer.
        // Keep its exact recording until it has finalized before restarting capture.
        return recorder?.Completion.WaitAsync(cancellation) ?? Task.CompletedTask;
    }

    internal static CapturedCropFrame? SliceCrop(CapturedVisionFrame frame, VisionCrop crop)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return null;
        int x0 = Math.Clamp((int)Math.Floor(crop.Left * frame.Width), 0, frame.Width - 1);
        int y0 = Math.Clamp((int)Math.Floor(crop.Top * frame.Height), 0, frame.Height - 1);
        int x1 = Math.Clamp((int)Math.Ceiling((crop.Left + crop.Width) * frame.Width), x0 + 1, frame.Width);
        int y1 = Math.Clamp((int)Math.Ceiling((crop.Top + crop.Height) * frame.Height), y0 + 1, frame.Height);
        int cw = x1 - x0, ch = y1 - y0, cStride = cw * 4;
        byte[] pixels = new byte[checked(cStride * ch)];
        if (frame.Surface is D3D12ClassifiedSurface d12)
        {
            d12.CopyCrop(x0, y0, cw, ch, pixels);
            return new(pixels, cw, ch, cStride, frame.CaptureTicks);
        }
        if (frame.Surface is D3D11ClassifiedSurface gpu)
        {
            gpu.CopyCrop(x0, y0, cw, ch, pixels);
            return new(pixels, cw, ch, cStride, frame.CaptureTicks);
        }
        var src = frame.Pixels.Span;
        for (int y = 0; y < ch; y++)
            src.Slice((y0 + y) * frame.Stride + x0 * 4, cStride).CopyTo(pixels.AsSpan(y * cStride, cStride));
        return new(pixels, cw, ch, cStride, frame.CaptureTicks);
    }

    public void Dispose()
    {
        Thread? worker;
        lock (_gate) { if (_disposed) return; _disposed = true; worker = _worker; }
        Stop();
        // The worker owns model/capture disposal and must finish before the controller runtime is disposed.
        if (worker is not null && worker != Thread.CurrentThread) worker.Join();
        _nativeLoop?.GetAwaiter().GetResult();
        _recorder?.Dispose();
        _diagnosticRecorder?.Dispose();
        lock (_gate) { _stop?.Dispose(); _stop = null; }
    }
}
