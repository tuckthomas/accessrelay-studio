using System.Diagnostics;

namespace AccessRelayStudio.RemotePlay;

// Only attached for a local benchmark trace. Decode callbacks record numeric
// intervals in fixed storage. They never serialize data or call the dispatcher.
internal sealed class GStreamerTiming
{
    internal readonly record struct Cadence(int Intervals, double? MedianMs, double? P95Ms, double? MaxMs,
        double? FirstMs, int Over50Ms, int Overflow, long? LatestPtsNs);

    private sealed class Samples
    {
        private readonly long[] _durations = new long[256];
        private int _count, _overflow;
        private long _previous, _first;
        private long? _pts;
        internal void Observe(nint buffer)
        {
            long now = Stopwatch.GetTimestamp();
            lock (_durations)
            {
                if (_previous == 0) _first = now;
                else if (_count < _durations.Length) _durations[_count++] = now - _previous;
                else _overflow++;
                _previous = now;
                long pts = XboxStatsCollector.PresentationTimestamp(buffer);
                _pts = pts >= 0 ? pts : null;
            }
        }

        internal Cadence Read(long origin)
        {
            long[] times;
            long first;
            int overflow;
            long? pts;
            lock (_durations)
            {
                times = _durations[.._count];
                first = _first; overflow = _overflow; pts = _pts;
                _count = _overflow = 0;
            }
            Array.Sort(times);
            double? Percentile(double fraction) => times.Length == 0 ? null :
                1000.0 * times[(int)Math.Ceiling(fraction * times.Length) - 1] / Stopwatch.Frequency;
            return new(times.Length, Percentile(.5), Percentile(.95), Percentile(1),
                first == 0 ? null : Stopwatch.GetElapsedTime(origin, first).TotalMilliseconds,
                times.Count(t => t > Stopwatch.Frequency / 20), overflow, pts);
        }
    }

    private readonly Samples _video = new(), _audio = new();
    private readonly long _origin = Stopwatch.GetTimestamp();
    private readonly Dictionary<string, double> _stages = new(StringComparer.Ordinal);
    internal void Video(nint buffer) => _video.Observe(buffer);
    internal void Audio(nint buffer) => _audio.Observe(buffer);
    // The window fallback can repeat setup. Keep the timestamp of the successful path.
    internal void Mark(string name) => _stages[name] = Stopwatch.GetElapsedTime(_origin).TotalMilliseconds;
    internal double? FirstRenderedMs { get; private set; }
    internal void CheckFirstRender(IXboxMediaPeer peer)
    {
        if (FirstRenderedMs == null && peer.Presentation().Rendered is > 0)
            FirstRenderedMs = Stopwatch.GetElapsedTime(_origin).TotalMilliseconds;
    }

    internal object Sample()
    {
        var video = _video.Read(_origin);
        var audio = _audio.Read(_origin);
        var stages = new Dictionary<string, double>(_stages, StringComparer.Ordinal);
        _stages.Clear();
        return new { originTicks = _origin, stages, FirstRenderedMs, video, audio, latestPtsDeltaMs = (video.LatestPtsNs - audio.LatestPtsNs) / 1e6 };
    }
}
