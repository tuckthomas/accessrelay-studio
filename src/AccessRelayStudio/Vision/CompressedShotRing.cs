using System.Diagnostics;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.Vision;

// One producer before decode, one consumer at cut time. Never retain a native
// buffer: the decoder must still be able to edit its private SPS afterwards.
internal sealed class CompressedShotRing : IStreamRecorder
{
    internal sealed record Picture(long Pts, long Arrival, string? Caps, byte[] Bytes);
    internal sealed record Cut(string? Caps, (long CaptureTicks, byte[] Packet)[] Samples, HashSet<long> Matched);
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
            byte[] bytes = GC.AllocateUninitializedArray<byte>((int)size);
            if (gst_buffer_extract(buffer, 0, ref bytes[0], size) != size) { Reset(); return; }
            Add(new(pts, ticks, caps == null ? null : GameRecorder.TimedCaps(caps), bytes));
        }
        catch (Exception) { Reset(); } // Never unwind through the native handoff.
    }

    public void OfferBytes(ReadOnlySpan<byte> annexB, long ptsNs, long arrivalTicks, bool isKeyFrame, string? caps)
    {
        if (IsFinished) return;
        if (!isKeyFrame && Volatile.Read(ref _lastKey) == 0) return;
        if (ptsNs < 0 || annexB.Length is 0 or > 8 * 1024 * 1024) { Reset(); return; }
        if (isKeyFrame && string.IsNullOrEmpty(caps)) { Reset(); return; }
        Add(new(ptsNs, arrivalTicks, isKeyFrame ? GameRecorder.TimedCaps(caps!) : null, annexB.ToArray()));
    }

    private void Reset()
    {
        lock (_pictures) { _pictures.Clear(); _size = 0; Volatile.Write(ref _lastKey, 0); }
    }

    internal void Add(Picture picture)
    {
        lock (_pictures)
        {
            if (picture.Caps != null) Volatile.Write(ref _lastKey, picture.Arrival);
            _pictures.Enqueue(picture);
            _size += picture.Bytes.Length;
            while (_pictures.TryPeek(out var first) && (_pictures.Count > 600 || _size > MaxBytes ||
                picture.Arrival - first.Arrival > Stopwatch.Frequency * 9 || first.Caps == null))
                _size -= _pictures.Dequeue().Bytes.Length;
            if (_pictures.Count == 0) Volatile.Write(ref _lastKey, 0);
        }
    }

    // Match by source PTS, never by index. Include every reference picture
    // since the preceding key even if Vision skipped it. Preserve the review
    // player's local QPC timeline at each matched frame.
    internal Cut Slice(IEnumerable<DiagnosticRecording.FrameEntry> entries)
    {
        Picture[] data;
        lock (_pictures) data = _pictures.ToArray();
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
        List<(long, byte[])> samples = [];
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
                    samples[k] = (left + (tick - left) * (k - j) / (samples.Count - j), samples[k].Item2);
            }
            samples.Add((tick, picture.Bytes));
            previous = tick;
        }
        return new(data[key].Caps, samples.ToArray(), matched);
    }
}
