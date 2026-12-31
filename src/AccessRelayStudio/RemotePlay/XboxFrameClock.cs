using System.Buffers.Binary;
using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.RemotePlay;

// Pair the video marker across the jitter buffer by SSRC, RTP timestamp and
// sequence, then follow the presentation timestamp through the decoder.
// No packet payloads, remote addresses or identifiers go into diagnostics.
internal sealed class XboxFrameClock : IDisposable
{
    private readonly record struct Marker(uint Source, uint Time, ushort Sequence);
    internal StreamStages Stages { get; } = new();
    private readonly Dictionary<(uint Source, uint Time), long> _first = [];
    private readonly Dictionary<Marker, long> _arrivals = [];
    private readonly Dictionary<long, (long Arrival, long Exit, long First)> _departures = [];
    private readonly StreamFrameTiming[] _ring = new StreamFrameTiming[240];
    private readonly double[] _decode = new double[180], _buffer = new double[180],
        _pre = new double[180], _total = new double[180], _drain = new double[512];
    private int _frames, _matched, _drains, _position;
    private long _queued;
    private readonly BufferProbe _probe;
    private readonly VideoIngress _ingress = new();
    private RuntimeSuspensions? _suspensions;
    private readonly TimerDispatchHistory _dispatch = new();
    private Timer? _dispatchTimer;
    internal VideoFrameGap LocalEvidence(VideoFrameGap gap, long now)
    {
        long through = gap.RecoveredTimestamp ?? now;
        return gap with
        {
            TimerDispatch = _dispatch.Longest(gap.StartedTimestamp, through, now),
            VisionFenceWaits = VisionFenceHistory.Process.Overlap(gap.StartedTimestamp, through)
        };
    }
    internal VideoFrameGap Evidence(VideoFrameGap gap, long now)
    {
        long through = gap.RecoveredTimestamp ?? now;
        IngressWindow? ingress;
        lock (_gate) ingress = _ingress.Window(gap.StartedTimestamp, through);
        if (gap.VisionFenceWaits is null || gap.TimerDispatch is { CallbackTicks: null } ||
            Array.Exists(gap.VisionFenceWaits, w => w.LongestEndTicks is null))
            gap = LocalEvidence(gap, now);
        return gap with { Ingress = ingress, Suspensions = _suspensions?.Overlap(gap.StartedTimestamp, through) };
    }
    private readonly List<(nint Pad, uint Id)> _pads = [];
    private readonly Dictionary<nint, nint> _elements = [];
    private nint _videoPad;
    internal JitterCounters? VideoJitter()
    {
        lock (_pads) return JitterCounters.Read(_elements.GetValueOrDefault(Volatile.Read(ref _videoPad)));
    }
    private readonly object _gate = new();
    internal volatile int Payload = 96;
    internal XboxFrameClock() => _probe = Probe;

    private nint _nativeIngress;
    internal void StartIngress()
    {
        RustMediaEngineNative.EnsureResolver();
        _nativeIngress = RustMediaEngineNative.ar_media_ingress_probe();
        if (_nativeIngress == 0) throw new InvalidDataException("Native video arrival clock is unavailable.");
    }

    internal void Attach(nint element)
    {
        lock (_pads)
        {
            _suspensions ??= new RuntimeSuspensions();
            _dispatchTimer ??= new Timer(static state => ((TimerDispatchHistory)state!).Tick(Stopwatch.GetTimestamp()),
                _dispatch, 0, TimerDispatchHistory.PeriodMs);
        }
        foreach (var name in new[] { "sink", "src" })
        {
            nint pad = gst_element_get_static_pad(element, name);
            if (pad == 0) continue;
            uint id = name == "sink"
                ? gst_pad_add_ingress_probe(pad, 1u << 4, _nativeIngress, System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_probe), 0)
                : gst_pad_add_probe(pad, 1u << 4, _probe, 1, 0);
            if (id == 0) gst_object_unref(pad);
            else lock (_pads)
            {
                _pads.Add((pad, id));
                if (name == "sink") _elements[pad] = gst_object_ref(element);
            }
        }
    }

    private int Probe(nint pad, nint info, nint timestampOrOutput)
    {
        long entered = Stopwatch.GetTimestamp();
        bool outgoing = timestampOrOutput == 1;
        const int ok = 1; // GST_PAD_PROBE_OK
        nint buffer = gst_pad_probe_info_get_buffer(info);
        Span<byte> header = stackalloc byte[12];
        if (buffer == 0 || gst_buffer_extract(buffer, 0, ref header[0], 12) != 12 ||
            (header[0] >> 6) != 2 || (header[1] & 127) != Payload) return ok;
        if (!outgoing && _videoPad != pad) Volatile.Write(ref _videoPad, pad);
        long at = Stopwatch.GetTimestamp();
        uint source = BinaryPrimitives.ReadUInt32BigEndian(header[8..]), time = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        if (!outgoing)
        {
            lock (_gate)
            {
                _ingress.Add(timestampOrOutput, entered);
                if (_first.Count >= 256) _first.Clear();
                _first.TryAdd((source, time), at);
            }
        }
        if ((header[1] & 128) == 0) return ok;
        MarkerAt(source, time,
            BinaryPrimitives.ReadUInt16BigEndian(header[2..]), at, !outgoing ? null : XboxStatsCollector.PresentationTimestamp(buffer));
        return ok;
    }

    internal void MarkerAt(uint source, uint time, ushort sequence, long now, long? outputPts)
    {
        lock (_gate)
        {
            var key = new Marker(source, time, sequence);
            if (outputPts is not { } pts)
            {
                if (_arrivals.Count >= 256) _arrivals.Clear();
                _arrivals.TryAdd(key, now);
            }
            else if (_arrivals.Remove(key, out long arrival) && pts >= 0 && now >= arrival &&
                     now - arrival < Stopwatch.Frequency)
            {
                if (_departures.Count >= 128) _departures.Clear();
                _first.Remove((source, time), out long first);
                if (!_departures.TryAdd(pts, (arrival, now, first))) _departures[pts] = default;
            }
        }
    }

    internal void NativeDeparture(long pts, long first, long marker, long exit)
    {
        if (marker <= 0 || marker > exit) return;
        lock (_gate)
        {
            if (_departures.Count >= 128) _departures.Clear();
            _departures[pts] = (marker, exit, first);
        }
    }

    internal void ResetNative()
    {
        lock (_gate)
        {
            _departures.Clear();
            Array.Clear(_ring);
            _position = _matched = _frames = 0;
            Stages.ResetSource();
        }
    }

    internal void Decoded(long pts, long input, long output)
    {
        lock (_gate)
        {
            double decode = Ms(input, output);
            _decode[_frames++ % _decode.Length] = decode;
            StreamFrameTiming frame = new(null, null, input, output);
            if (_departures.Remove(pts, out var packet) && packet.Arrival > 0 && packet.Exit <= input &&
                input - packet.Arrival < Stopwatch.Frequency)
            {
                int index = _matched++ % _total.Length;
                _total[index] = Ms(packet.Arrival, output);
                _pre[index] = Ms(packet.Exit, input);
                _buffer[index] = Ms(packet.Arrival, packet.Exit);
                long? first = packet.First > 0 && packet.First <= packet.Arrival &&
                    input - packet.First < Stopwatch.Frequency ? packet.First : null;
                if (first.HasValue) Stages.Assembly(first.Value, input);
                frame = new(packet.Arrival, packet.Exit, input, output) { FirstPacketTicks = first };
            }
            _ring[_position] = frame;
            _position = (_position + 1) % _ring.Length;
        }
    }

    internal StreamFrameTiming? TimingAt(long ticks)
    {
        lock (_gate)
            for (int i = 1; ticks > 0 && i <= _ring.Length; i++)
            {
                var frame = _ring[(_position + _ring.Length - i) % _ring.Length];
                if (frame.DecoderOutputTicks == ticks) return frame;
            }
        return null;
    }

    // Start only on an empty queue. A low-water event ends the local burst.
    // This measures local drainage, never remote controller receipt.
    internal void Sending(long ticks) => Interlocked.Exchange(ref _queued, ticks);
    internal void Drained(long ticks)
    {
        long start = Interlocked.Exchange(ref _queued, 0);
        if (start <= 0 || ticks < start || ticks - start >= Stopwatch.Frequency) return;
        lock (_gate) _drain[_drains++ % _drain.Length] = Ms(start, ticks);
    }

    private static double Ms(long a, long b) => (b - a) * 1000d / Stopwatch.Frequency;
    internal StreamPathSample TakeSample()
    {
        static double? Median(double[] values, int count)
        {
            count = Math.Min(count, values.Length);
            if (count == 0) return null;
            Array.Sort(values, 0, count);
            return values[count / 2];
        }
        lock (_gate)
        {
            bool paired = _matched > 0 && _matched >= .8 * _frames;
            var sample = new StreamPathSample(_frames, paired ? Median(_total, _matched) : null,
                Median(_buffer, _matched), Median(_pre, _matched), Median(_decode, _frames), _drains, Median(_drain, _drains)) { Stages = Stages.Take() };
            _frames = _matched = _drains = 0;
            return sample;
        }
    }

    public void Dispose()
    {
        lock (_pads)
        {
            foreach (var (pad, id) in _pads)
            {
                gst_pad_remove_probe(pad, id);
                gst_object_unref(pad);
            }
            _pads.Clear();
            foreach (var element in _elements.Values) gst_object_unref(element);
            _elements.Clear();
            _suspensions?.Dispose();
            _suspensions = null;
            _dispatchTimer?.Dispose();
            _dispatchTimer = null;
        }
    }
}
