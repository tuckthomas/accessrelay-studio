using System.Diagnostics;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.Vision;

internal sealed partial class VisionSession
{
    private long _sampleLoss;
    private VisionSnapshot _lastVision;
    private void DrainNativeMetrics(RustEngineSession owner, FrameSample[] batch)
    {
        try
        {
            var state = owner.ReadVision();
            // At most one full native ring. Cleanup must never chase a live producer.
            for (int remaining = 2048; remaining > 0; remaining -= batch.Length)
                if (ReadNativeMetrics(owner, batch, state) < batch.Length) break;
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Final native metrics unavailable ({0}).", error.GetType().Name);
        }
    }

    private int ReadNativeMetrics(RustEngineSession owner, FrameSample[] batch, VisionSnapshot state)
    {
        int count = owner.ReadMetrics(batch, out ulong lost);
        static double? Time(long ticks) => ticks < 0 ? null : ticks * 1000d / Stopwatch.Frequency;
        lock (_gate)
        {
            _sampleLoss = checked((long)lost);
            _lastVision = state;
            for (int i = 0; i < count; i++)
            {
                ref readonly var item = ref batch[i];
                if (item.Epoch != state.SourceEpoch || item.Capture < 1 || item.Started < item.Capture ||
                    item.Completed < item.Started) continue;
                bool fresh = (item.Disposition & 2) != 0;
                bool decision = fresh && (item.Flags & (2 | 4 | 8 | 16)) != 0;
                double? confidence = fresh && (item.Flags & 5) == 1 && double.IsFinite(item.Confidence) ? item.Confidence : null;
                // These workers have no managed allocations. GC overlap for the
                // entire process is unknown until the ETW trace has been joined.
                _performance.Record(new(item.Sequence, item.Capture, item.Started, item.Completed, decision, Time(item.Prepared),
                    Time(item.Inference), 0, 0, 0, 0, (item.Disposition & 1) != 0, item.ReadbackUs / 1000d,
                    SignalConfidence: confidence));
                _nativeSamples[_metricIndex] = new(item.Sequence, item.Capture, item.Started, item.Completed,
                    item.Compositor > 0 ? item.Compositor : null, item.Token, item.Flags, confidence,
                    (item.Disposition & 4) != 0, (item.Disposition & 8) != 0, fresh);
                _metricIndex = (_metricIndex + 1) % _nativeSamples.Length;
                _metricCount = Math.Min(_nativeSamples.Length, _metricCount + 1);
            }
        }
        return count;
    }

    private readonly record struct NativeFrame(long Sequence, long CaptureTicks, long StartedTicks, long CompletedTicks,
        long? CompositorTicks, long Token, uint Flags, double? Confidence, bool PredictionSubmitted,
        bool PredictionQueued, bool SourceFresh);
    private readonly NativeFrame[] _nativeSamples = new NativeFrame[2048];

    private object NativeReport(string reason, long fromTimestamp, long throughTimestamp)
    {
        NativeFrame[] frames;
        VisionSnapshot stats;
        long lost;
        VisionSessionStatus status;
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
        }
        var processing = frames.Select(s => Stopwatch.GetElapsedTime(s.StartedTicks, s.CompletedTicks).TotalMilliseconds).Order().ToArray();
        double? P(double q) => processing.Length == 0 ? null : processing[(int)Math.Ceiling(processing.Length * q) - 1];
        return new
        {
            version = 5, engine = "rust", reason, fromTimestamp, throughTimestamp,
            exportedAtUtc = DateTimeOffset.UtcNow, stopwatchFrequency = Stopwatch.Frequency,
            settings = _activeSettings, status, output = _runtime.VisionStatus, frames, streamTelemetry = _runtime.VisionStreamTelemetry, lastAttempt = _runtime.LastVisionAttempt,
            lastAction = _runtime.LastVisionAction, captureTimeBasis = status.CapturePipeline?.CaptureTimeBasis,
            gcScope = "Process GC pauses require ETW correlation. The native worker has no managed allocations.",
            sampleCount = frames.Length, p50Ms = P(.5), p95Ms = P(.95), p99Ms = P(.99), maximumMs = P(1),
            counters = new { stats.Observed, stats.Modes, stats.Backend, stats.Decisions, stats.Expired, stats.Dropped, stats.Gaps,
                stats.HistoryGaps, stats.PoseCount, stats.ObjectCount, stats.WorkerFailures, stats.PoseUs, stats.ObjectUs,
                stats.CallsUs, stats.MaxCallUs, lostSamples = lost },
            performance = Performance
        };
    }
}
