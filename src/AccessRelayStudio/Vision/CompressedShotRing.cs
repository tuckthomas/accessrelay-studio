using System.Buffers;
using System.Diagnostics;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.Vision;

// One producer before decode, one consumer at cut time. Never retain a native
// buffer: the decoder must still be able to edit its private SPS afterwards.
internal sealed class CompressedShotRing : IStreamRecorder, IDisposable
{
    // A packet can belong to the ring and several overlapping disk writes.
    // Length distinguishes the valid payload from the capacity of a rented array.
    internal sealed class Picture(long pts, long arrival, string? caps, byte[] bytes, int rentedLength = 0)
    {
        internal readonly long Pts = pts, Arrival = arrival;
        internal readonly string? Caps = caps;
        internal readonly byte[] Bytes = bytes;
        internal readonly int Length = rentedLength == 0 ? bytes.Length : rentedLength;
        private int _owners = 1;
        internal void Retain() => Interlocked.Increment(ref _owners);
        internal void Release()
        {
            if (Interlocked.Decrement(ref _owners) == 0 && rentedLength > 0)
                ArrayPool<byte>.Shared.Return(Bytes);
        }
    }
    internal sealed class Cut(string? caps, (long CaptureTicks, byte[] Packet, int Length)[] samples,
        HashSet<long> matched, Picture[]? retained = null) : IDisposable
    {
        internal readonly string? Caps = caps;
        internal readonly (long CaptureTicks, byte[] Packet, int Length)[] Samples = samples;
        internal readonly HashSet<long> Matched = matched;
        private Picture[]? _retained = retained;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _retained, null) is { } owned)
                foreach (var picture in owned) picture.Release();
        }
    }
    private const int MaxBytes = 64 * 1024 * 1024;
    private readonly Queue<Picture> _pictures = new();
    private int _size;
    private long _lastKey, _asked;
    private int _ended;
    public bool IsFinished => Volatile.Read(ref _ended) != 0;
    public void SourceEnded(string reason) => Interlocked.Exchange(ref _ended, 1);

    // Xbox can run indefinitely without a fresh IDR. Keep a short decodable
    // lead-in, rate limited independently of press frequency.
    public bool TakeKeyframeRequest()
    {
        long now = Stopwatch.GetTimestamp();
        if (IsFinished || now - Volatile.Read(ref _lastKey) < Stopwatch.Frequency * 2 ||
            now - _asked < Stopwatch.Frequency * 2) return false;
        _asked = now;
        return true;
    }

    public void Offer(nint buffer, long ticks, nint element)
    {
        if (IsFinished) return;
        try
        {
            long pts = XboxStatsCollector.PresentationTimestamp(buffer);
            bool key = (gst_buffer_get_flags(buffer) & (1u << 13)) == 0;
            if (!key && Volatile.Read(ref _lastKey) == 0) return;
            nuint size = gst_buffer_get_size(buffer);
            if (pts < 0 || size is 0 or > 8 * 1024 * 1024) { Reset(); return; }
            string? caps = key ? GameRecorder.CapsOf(element) : null;
            if (key && string.IsNullOrEmpty(caps)) { Reset(); return; }
            var bytes = ArrayPool<byte>.Shared.Rent((int)size);
            try
            {
                if (gst_buffer_extract(buffer, 0, ref bytes[0], size) != size) { Reset(); return; }
                var picture = new Picture(pts, ticks, caps == null ? null : GameRecorder.TimedCaps(caps), bytes, (int)size);
                bytes = null;
                Add(picture);
            }
            finally { if (bytes is not null) ArrayPool<byte>.Shared.Return(bytes); }
        }
        catch (Exception) { Reset(); } // Never unwind through the native handoff.
    }

    public void OfferBytes(ReadOnlySpan<byte> annexB, long ptsNs, long arrivalTicks, bool isKeyFrame, string? caps)
    {
        if (IsFinished) return;
        if (!isKeyFrame && Volatile.Read(ref _lastKey) == 0) return;
        if (ptsNs < 0 || annexB.Length is 0 or > 8 * 1024 * 1024) { Reset(); return; }
        if (isKeyFrame && string.IsNullOrEmpty(caps)) { Reset(); return; }
        string? format = isKeyFrame ? GameRecorder.TimedCaps(caps!) : null;
        var bytes = ArrayPool<byte>.Shared.Rent(annexB.Length);
        annexB.CopyTo(bytes);
        Add(new(ptsNs, arrivalTicks, format, bytes, annexB.Length));
    }

    private void Reset()
    {
        lock (_pictures)
        {
            while (_pictures.TryDequeue(out var picture)) picture.Release();
            _size = 0;
            Volatile.Write(ref _lastKey, 0);
        }
    }

    public void Dispose()
    {
        SourceEnded("closed");
        Reset();
    }

    internal void Add(Picture picture)
    {
        lock (_pictures)
        {
            if (IsFinished) { picture.Release(); return; }
            if (picture.Caps != null) Volatile.Write(ref _lastKey, picture.Arrival);
            _pictures.Enqueue(picture);
            _size += picture.Bytes.Length;
            while (_pictures.TryPeek(out var first) && (_pictures.Count > 600 || _size > MaxBytes ||
                picture.Arrival - first.Arrival > Stopwatch.Frequency * 9 || first.Caps == null))
            {
                var old = _pictures.Dequeue();
                _size -= old.Bytes.Length;
                old.Release();
            }
            if (_pictures.Count == 0) Volatile.Write(ref _lastKey, 0);
        }
    }

    // Match by source PTS, never by index. Include every reference picture
    // since the preceding key even if Vision skipped it. Preserve the review
    // player's local QPC timeline at each matched frame.
    internal Cut Slice(IEnumerable<DiagnosticRecording.FrameEntry> entries)
    {
        Picture[] data;
        lock (_pictures)
        {
            data = _pictures.ToArray();
            foreach (var picture in data) picture.Retain();
        }
        try { return Match(data, entries); }
        finally { foreach (var picture in data) picture.Release(); }
    }

    private static Cut Match(Picture[] data, IEnumerable<DiagnosticRecording.FrameEntry> entries)
    {
        var times = new Dictionary<long, long>();
        foreach (var e in entries)
            if (e.SourcePtsNs is long pts && !times.TryAdd(pts, e.CaptureTicks)) times[pts] = 0;
        int first = -1, end = -1, key = -1;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i].Caps != null && first < 0) key = i;
            if (key < 0 || !times.TryGetValue(data[i].Pts, out long ticks) || ticks <= 0 ||
                Math.Abs(data[i].Arrival - ticks) > Stopwatch.Frequency) continue;
            if (first < 0) first = i;
            end = i;
        }
        if (first < 0) return new(null, [], []);
        long offset = times[data[first].Pts] - data[first].Arrival;
        List<(long, byte[], int)> samples = [];
        HashSet<long> matched = [];
        long previous = 0;
        for (int i = key; i <= end; i++)
        {
            var picture = data[i];
            if ((picture.Caps != null && picture.Caps != data[key].Caps) ||
                (i > key && picture.Pts <= data[i - 1].Pts)) break;
            long tick = picture.Arrival + offset;
            if (times.TryGetValue(picture.Pts, out long exact) && exact > 0 &&
                Math.Abs(picture.Arrival - exact) <= Stopwatch.Frequency)
            {
                tick = exact;
                matched.Add(tick);
                offset = tick - picture.Arrival;
            }
            // Backfill unobserved AUs if a decoder burst compressed the gap.
            if (tick <= previous)
            {
                int j = samples.Count - 1;
                while (j >= 0 && samples[j].Item1 >= tick && !matched.Contains(samples[j].Item1)) j--;
                long left = j < 0 ? tick - (samples.Count + 1) * Stopwatch.Frequency / 60 : samples[j].Item1;
                if (tick - left <= samples.Count - j - 1) return new(null, [], []);
                for (int k = j + 1; k < samples.Count; k++)
                    samples[k] = (left + (tick - left) * (k - j) / (samples.Count - j), samples[k].Item2, samples[k].Item3);
            }
            samples.Add((tick, picture.Bytes, picture.Length));
            previous = tick;
        }
        var owned = data[key..(key + samples.Count)];
        var cut = new Cut(data[key].Caps, samples.ToArray(), matched, owned);
        foreach (var picture in owned) picture.Retain();
        return cut;
    }
}
