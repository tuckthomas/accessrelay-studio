using System.Diagnostics;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.RemotePlay;

internal interface ISampledStreamOutput
{
    bool TryWriteSampled(ControllerState state, long sample);
}

// Every interval is local. Never substitute delivery to a video sink for a DXGI present.
internal sealed class StreamStages
{
    private sealed class Series(int capacity = 180)
    {
        private readonly double[] _values = new double[capacity];
        private int _count;
        internal void Add(double ms)
        {
            if (!double.IsFinite(ms) || ms < 0) return;
            lock (_values) _values[_count++ % capacity] = ms;
        }
        internal (double? Median, double? P95, double? P99) Take()
        {
            double[] samples;
            lock (_values)
            {
                if (_count == 0) return default;
                samples = _values[..Math.Min(_count, capacity)];
                _count = 0;
            }
            Array.Sort(samples);
            double At(double p) => samples[(int)Math.Ceiling(samples.Length * p) - 1];
            return (At(.5), At(.95), At(.99));
        }
    }
    private readonly Series _assembly = new(), _cadence = new(), _decision = new(), _sample = new(1024),
        _readback = new(), _present = new(), _presentIntervals = new();
    private long _lastDecode, _lastPresent, _audioPts = -1, _videoPts = -1;
    private int _collections = GC.CollectionCount(0);
    private TimeSpan _pause = GC.GetTotalPauseDuration();
    internal void ResetSource()
    {
        Interlocked.Exchange(ref _lastDecode, 0);
        Interlocked.Exchange(ref _lastPresent, 0);
        Volatile.Write(ref _audioPts, -1);
        Volatile.Write(ref _videoPts, -1);
    }
    internal void Audio(long pts) => Volatile.Write(ref _audioPts, pts);
    internal void Video(long pts, long at)
    {
        Volatile.Write(ref _videoPts, pts);
        var last = Interlocked.Exchange(ref _lastDecode, at);
        if (last > 0) _cadence.Add(Stopwatch.GetElapsedTime(last, at).TotalMilliseconds);
    }
    internal void Assembly(long first, long complete) => _assembly.Add(Stopwatch.GetElapsedTime(first, complete).TotalMilliseconds);
    internal void Input(long sample) => _sample.Add(Stopwatch.GetElapsedTime(sample).TotalMilliseconds);
    internal void Vision(long decoded, long decided, double readbackMs)
    {
        if (decided > 0) _decision.Add(Stopwatch.GetElapsedTime(decoded, decided).TotalMilliseconds);
        if (readbackMs > 0) _readback.Add(readbackMs);
    }
    // The presentation owner supplies the PTS-correlated QPC timestamp only when available.
    internal void Presented(long decoded, long present)
    {
        if (decoded <= 0 || present < decoded) return;
        _present.Add(Stopwatch.GetElapsedTime(decoded, present).TotalMilliseconds);
        var last = Interlocked.Exchange(ref _lastPresent, present);
        if (last > 0) _presentIntervals.Add(Stopwatch.GetElapsedTime(last, present).TotalMilliseconds);
    }
    internal LocalStageSample Take()
    {
        var cadence = _cadence.Take();
        var presents = _presentIntervals.Take();
        int collections = GC.CollectionCount(0);
        var pause = GC.GetTotalPauseDuration();
        long audio = Volatile.Read(ref _audioPts), video = Volatile.Read(ref _videoPts);
        var result = new LocalStageSample(_assembly.Take().Median, cadence.P95, cadence.P99,
            _decision.Take().Median, _sample.Take().Median, audio >= 0 && video >= 0 ? (video - audio) / 1e6 : null,
            _readback.Take().Median, collections - _collections, (pause - _pause).TotalMilliseconds,
            _present.Take().Median, presents.P95, presents.P99);
        _collections = collections;
        _pause = pause;
        return result;
    }
}
