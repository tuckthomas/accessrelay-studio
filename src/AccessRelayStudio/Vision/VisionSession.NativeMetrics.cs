using System.Diagnostics;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.Vision;

internal sealed partial class VisionSession
{
    private long _sampleLoss, _rejectedSamples;
    private readonly object _metricReader = new();
    private readonly FrameSample[] _nativeBatch = new FrameSample[256];
    private VisionSnapshot _lastVision;

    private void ResetNativePerformanceLocked(NativeCapture capture, VisionSnapshot state, string? manifestHash)
    {
        var settings = capture.Settings;
        _modelHash = manifestHash;
        bool temporal = (state.Modes & 4) != 0;
        string provider = temporal ? settings.ExecutionProviderName :
            (state.Modes & 1) != 0 ? "NativeVisionProvider" : "Capture only";
        // Only the temporal path can bind the GPU RGB tensor. A configured
        // preference by itself does not establish the backend that ran.
        string preprocessing = temporal && (state.Modes & (1u << 13)) != 0
            ? "d3d11-cuda-rgb-v2-experimental" : "cpu-rgb-v2";
        _performance.Reset(new(provider, manifestHash, settings.AnimationProfile, settings.CameraView, settings.Crop,
            (int)state.Width, (int)state.Height, VisionPerformanceBuffer.Fingerprint(settings), _lockMeasurementToken,
            preprocessing, NativeEngine: true));
    }

    // History and the desktop observer must consume each batch in order. The
    // engine only tries its queue lock, so neither reader can stall a frame.
    private bool DrainNativeMetrics(RustEngineSession? owner = null, bool oneBatch = false)
    {
        lock (_metricReader)
        {
            try
            {
                NativeCapture capture;
                lock (_gate)
                {
                    owner ??= _captureOwner;
                    if (owner is null || _nativeCapture is null) return !_stopping;
                    capture = _nativeCapture;
                }
                var state = owner.ReadVision();
                if (state.SourceEpoch == 0 || state.Capture == 0) return true;
                // Never chase a producer indefinitely during cleanup or history export.
                for (int remaining = 2048; remaining > 0; remaining -= _nativeBatch.Length)
                {
                    int count = owner.ReadMetrics(_nativeBatch, out ulong lost);
                    StoreNativeMetrics(capture, owner, state, count, lost);
                    if (count < _nativeBatch.Length || oneBatch) return true;
                }
                return false;
            }
            catch (Exception error) when (!oneBatch)
            {
                Trace.TraceWarning("Native metrics unavailable ({0}).", error.GetType().Name);
                return false;
            }
        }
    }

    private static long CaptureLoss(VisionSnapshot state) => checked((long)(state.CaptureDrops + state.Superseded));

    private void StoreNativeMetrics(NativeCapture capture, RustEngineSession owner, VisionSnapshot state, int count, ulong lost)
    {
        static double? Time(long ticks) => ticks < 0 ? null : ticks * 1000d / Stopwatch.Frequency;
        lock (_gate)
        {
            if (!ReferenceEquals(capture, _nativeCapture)) return;
            if (state.SourceEpoch != _lastVision.SourceEpoch)
            {
                _metricCount = _metricIndex = 0;
                ResetNativePerformanceLocked(capture, state, owner.AnalysisManifestHash);
                _performanceReleaseBaseline = _runtime.VisionStatus.AutomatedReleases;
                _performanceMissBaseline = _runtime.VisionStatus.MissedDeadlines;
                _performanceDropBaseline = CaptureLoss(state);
            }
            _lastVision = state;
            _performanceReplacedFrames = Math.Max(0, CaptureLoss(state) - _performanceDropBaseline);
            for (int i = 0; i < count; i++)
            {
                ref readonly var item = ref _nativeBatch[i];
                if (item.Epoch != state.SourceEpoch)
                {
                    // Ignore retained samples from the previous source. A frame
                    // arriving ahead of its metadata is missing from the new run.
                    if (item.Epoch > state.SourceEpoch) _rejectedSamples++;
                    continue;
                }
                if (item.Capture < 1 || item.Started < item.Capture || item.Completed < item.Started)
                {
                    _rejectedSamples++;
                    continue;
                }
                bool fresh = (item.Disposition & 2) != 0;
                bool decision = fresh && (item.Flags & (2 | 4 | 8 | 16)) != 0;
                double? confidence = fresh && (item.Flags & 5) == 1 && double.IsFinite(item.Confidence) ? item.Confidence : null;
                // These workers have no managed allocations. GC overlap for the
                // entire process is unknown until the ETW trace has been joined.
                if (!_performance.Record(new(item.Sequence, item.Capture, item.Started, item.Completed, decision, Time(item.Prepared),
                    Time(item.Inference), 0, 0, 0, 0, (item.Disposition & 1) != 0, item.ReadbackUs / 1000d,
                    SignalConfidence: confidence)))
                {
                    _rejectedSamples++;
                    continue;
                }
                _nativeSamples[_metricIndex] = new(item.Sequence, item.Capture, item.Started, item.Completed,
                    item.Compositor > 0 ? item.Compositor : null, item.Token, item.Flags, confidence,
                    (item.Disposition & 4) != 0, (item.Disposition & 8) != 0, fresh,
                    item.DecoderOutput > 0 ? new StreamFrameTicks(item.DecoderInput, item.DecoderOutput,
                        item.Submitted, item.ShownDecode, item.Shown) : null);
                _metricIndex = (_metricIndex + 1) % _nativeSamples.Length;
                _metricCount = Math.Min(_nativeSamples.Length, _metricCount + 1);
            }
            _sampleLoss = checked((long)lost + _rejectedSamples);
        }
    }

    private readonly record struct NativeFrame(long Sequence, long CaptureTicks, long StartedTicks, long CompletedTicks,
        long? CompositorTicks, long Token, uint Flags, double? Confidence, bool PredictionSubmitted,
        bool PredictionQueued, bool SourceFresh, StreamFrameTicks? Stream);
    private readonly record struct StreamFrameTicks(long DecoderInput, long DecoderOutput, long Submitted,
        long ShownDecode, long Shown);
    private readonly NativeFrame[] _nativeSamples = new NativeFrame[2048];

    private object NativeReport(string reason, long fromTimestamp, long throughTimestamp)
    {
        NativeFrame[] frames;
        VisionSnapshot stats;
        long lost;
        VisionSessionStatus status;
        string? manifestHash;
        RustEngineSession? owner;
        lock (_gate)
        {
            int n = _nativeSamples.Length;
            var selected = new List<NativeFrame>(_metricCount);
            for (int i = 0; i < _metricCount; i++)
            {
                var sample = _nativeSamples[(_metricIndex + n - _metricCount + i) % n];
                if (sample.CaptureTicks >= fromTimestamp && sample.CaptureTicks <= throughTimestamp) selected.Add(sample);
            }
            frames = selected.ToArray();
            stats = _lastVision;
            lost = _sampleLoss;
            status = _status;
            manifestHash = _modelHash;
            owner = _captureOwner;
        }
        // Controller counters span captures on this generation. An export
        // racing a replacement must not attribute the new owner's losses to it.
        var controller = _runtime.NativeStatus;
        var engineCounters = owner != null && owner == _runtime.NativeEngine &&
            controller.Generation == owner.Generation && controller.Sequence > 0
            ? new
            {
                controller.Generation, controller.Epoch, controller.Sequence, controller.At,
                controller.InputLost, controller.PublishLost, controller.CommandsLost,
                controller.EventsLost, controller.CuesLost, historyLost = owner.LostHistory
            }
            : null;
        var processing = frames.Select(s => Stopwatch.GetElapsedTime(s.StartedTicks, s.CompletedTicks).TotalMilliseconds).Order().ToArray();
        double? P(double q) => processing.Length == 0 ? null : processing[(int)Math.Ceiling(processing.Length * q) - 1];
        return new
        {
            version = 5, engine = "rust", reason, fromTimestamp, throughTimestamp,
            exportedAtUtc = DateTimeOffset.UtcNow, stopwatchFrequency = Stopwatch.Frequency,
            settings = _activeSettings, status, output = _runtime.VisionStatus, frames, streamTelemetry = _runtime.VisionStreamTelemetry, lastAttempt = _runtime.LastVisionAttempt,
            lastAction = _runtime.LastVisionAction, captureTimeBasis = status.CapturePipeline?.CaptureTimeBasis,
            modelManifestHash = manifestHash, sourceEpoch = stats.SourceEpoch, processId = Environment.ProcessId,
            processStartFileTimeUtc = _diagnosticProcessStart,
            gcScope = "Process GC pauses require ETW correlation. Managed allocation and collection counters are unavailable on native workers.",
            sampleCount = frames.Length, p50Ms = P(.5), p95Ms = P(.95), p99Ms = P(.99), maximumMs = P(1),
            counters = new { stats.Observed, stats.Modes, stats.Backend, stats.Decisions, stats.Expired, stats.Dropped, stats.CaptureDrops, stats.Superseded, stats.Gaps,
                stats.HistoryGaps, stats.PoseCount, stats.ObjectCount, stats.WorkerFailures, stats.PoseUs, stats.ObjectUs,
                stats.CallsUs, stats.MaxCallUs, lostSamples = lost, engineCounters },
            performance = Performance
        };
    }
}
