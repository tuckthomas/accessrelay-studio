using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.RemotePlay;

internal sealed record XboxTransportStats(long Timestamp, double? RttMs, double? JitterMs, double? DecodeMs,
    double? DecodedFps, int Width, int Height, double? JitterBufferMs, long? PacketsLost, long? FramesDropped, double? PacketLossPercent, string? RttSource)
{
    public JitterCounters? JitterCounters { get; init; }
    public VideoFrameGap[] Gaps { get; init; } = [];
    public VideoFrameGap? VideoGap { get; init; }
    public ulong? DecodedAudioBuffers { get; init; }
    public long? VoicePacketsSent { get; init; }
    public ulong? RenderedFrames { get; init; }
    public ulong? RenderDroppedFrames { get; init; }
    public double? VideoMbps { get; init; }
    public string? VideoCodec { get; init; }
    public double? MaxDecodeGapMs { get; init; }
    public long? RecentLost { get; init; }
    public long? RecentLate { get; init; }
    public long? RecentRepaired { get; init; }
    public int RecoveryRequests { get; init; }
    public string? VideoDecoder { get; init; }
    public string? ColorConversion { get; init; }
    public string? VideoMemory { get; init; }
    public ControllerHandoffStats? ControllerWrites { get; init; }
    // Both peers copy the latest bounded sample under their own lock, then sort after releasing it.
    internal static ControllerHandoffStats? Handoff(long accepted, long rejected, double[] timings)
    {
        if (timings.Length == 0) return null;
        Array.Sort(timings);
        double Rank(double p) => timings[(int)Math.Ceiling(timings.Length * p) - 1];
        return new(accepted, rejected, timings.Length, Rank(.5), Rank(.95)) { P99Ms = Rank(.99) };
    }
    public StreamPathSample? Path { get; init; }
    public long ControllerStateChanges { get; init; }
    internal DirectStreamMetrics Reading => new(Timestamp, RttMs, RttSource, JitterMs, DecodeMs, DecodedFps,
        PacketLossPercent, JitterBufferMs, PacketsLost, FramesDropped, Width, Height) {
            ControllerWrites = ControllerWrites, VideoDecoder = VideoDecoder, Path = Path,
            RecentLost = RecentLost, RecentLate = RecentLate, RecentRepaired = RecentRepaired,
            MaxDecodeGapMs = MaxDecodeGapMs, VideoGap = VideoGap, RecoveryRequests = RecoveryRequests
        };
}

internal sealed class XboxStatsCollector
{
    internal XboxFrameClock Clock { get; } = new();
    // Estimate the part of a 60 Hz frame the one-slot decoder used to wait
    // after completing its work. Use matched presentation timestamps and
    // the median decode time, independent of the wall-clock UI sample rate.
    private readonly double[] _immediateMs = new double[60];
    private int _window, _immediate;
    private long _firstPts;
    private double _recoveredMs;
    internal double RecoveredVideoDelayMs { get { lock (_gate) return _recoveredMs; } }

    private void ObserveRecovery(long pts, bool immediate, double elapsedMs)
    {
        if (_window++ == 0) _firstPts = pts;
        if (immediate) _immediateMs[_immediate++] = elapsedMs;
        if (_window < _immediateMs.Length) return;
        double cadence = (pts - (double)_firstPts) / 1_000_000 / (_window - 1);
        // Keep a stable estimate through occasional gaps. Never infer a saving
        // merely from a header change or apply a one-frame shift on a slow decoder.
        if (_immediate >= _window * .80 && cadence is >= 16 and <= 17.5)
        {
            if (_recoveredMs == 0)
            {
                Array.Sort(_immediateMs, 0, _immediate);
                _recoveredMs = Math.Max(0, Math.Round(1000d / 60 - _immediateMs[_immediate / 2], 1));
            }
        }
        else if (_immediate < _window / 2) _recoveredMs = 0;
        _window = _immediate = 0;
    }

    internal readonly record struct VideoInterval(double Fps, double? MaxGapMs, double? LossPercent, long? Lost, double? Mbps,
        long SameInput, long NextInput, long LaterInput, long Unmatched, double? NextGapMs, double? AfterNextMs)
    {
        internal long? Packets { get; init; }
        internal bool CounterReset { get; init; }
        // Late packets arrived after the buffer gave up on them. Repaired ones were resent in time.
        internal long? Late { get; init; }
        internal long? Repaired { get; init; }
        internal string Buffering => $"later inputs at output 0={SameInput}, 1={NextInput}, 2+={LaterInput}, unmatched={Unmatched}" +
            (NextInput > 0 ? FormattableString.Invariant($", mean time to next input {NextGapMs:0.000} ms, mean output after next input {AfterNextMs:0.000} ms") : "");
    }

    private readonly object _gate = new();
    private readonly Dictionary<long,(long At, long Ordinal)> _decoderInput = [];
    private readonly Dictionary<long,long> _decoderOutput = [];
    private readonly (long Pts, long Qpc)[] _recentDecoded = new (long, long)[32];
    private int _recentDecodedIndex;
    private long _inputOrdinal, _lastInputAt, _sameInput, _nextInput, _laterInput, _nextGapTicks, _afterNextTicks;
    internal long? DecoderTimestamp(nint buffer)
    {
        long pts = PresentationTimestamp(buffer);
        lock (_gate) return _decoderOutput.Remove(pts, out long timestamp) ? timestamp : null;
    }
    internal long PeekDecodedQpc(long pts)
    {
        if (pts == -1) return 0;
        lock (_gate)
        {
            for (int i = 0; i < _recentDecoded.Length; i++)
                if (_recentDecoded[i].Pts == pts) return _recentDecoded[i].Qpc;
            return 0;
        }
    }
    private long _last = Stopwatch.GetTimestamp(), _decoded, _paired;
    private double _decodeMs;
    private long _secondGap;
    private readonly List<VideoFrameGap> _gaps = [];
    private long _previousInputAt, _previousInputOrdinal, _previousPts;
    private long _inputsAtLastOutput;
    private bool _inputBoundaryKnown = true;
    private OutputThreadSample _previousOutputThread;
    private int _recoveryRequests;
    internal void RequestedRecovery() => Interlocked.Increment(ref _recoveryRequests);
    private VideoFrameGap? _freeze;
    private VideoFrameGap? _intervalFreeze;

    internal static double GapMs(VideoFrameGap gap) =>
        Stopwatch.GetElapsedTime(gap.StartedTimestamp, gap.RecoveredTimestamp!.Value).TotalMilliseconds;

    internal static string DescribeGap(VideoFrameGap gap)
    {
        static string Ms(double? ms) => ms?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        static string Count(long? n) => n?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        return $"Decode gap {Ms(GapMs(gap))} ms, ticks {gap.StartedTimestamp}-{gap.RecoveredTimestamp}, " +
            $"decoder input interval {Ms(gap.DecoderInputIntervalMs)} ms, source interval {Ms(gap.SourceIntervalMs)} ms, " +
            $"recovered frame decode {Ms(gap.DecodeMs)} ms" +
            (gap.DecoderProbes is { } probes ?
                $", decoder inputs since output={Count(probes.InputsSinceOutput)}, last={Count(probes.LastInputTicks)}, " +
                $"matched={Count(probes.MatchedInputTicks)}, later inputs at output={Count(probes.LaterInputsAtOutput)}" : "") +
            (gap.OutputThread is { } worker ?
                $", output callback threads={worker.PreviousThreadId}/{worker.ThreadId}, ticks={worker.StartTicks}-{worker.EndTicks}, CPU={Ms(worker.CpuMs)} ms" : "") +
            (gap.TimerDispatch is { } timer ?
                $", longest managed timer interval ({timer.PeriodMs} ms period) ticks={timer.PreviousTicks}-{timer.CallbackTicks?.ToString() ?? "open"}, pending work={timer.PendingWorkItems}" : "") +
            (gap.VisionFenceWaits is { } waits ?
                ", process vision fence waits=" + (waits.Length == 0 ? "none observed" : string.Join(", ", waits.Select(w =>
                    $"{w.Operation} x{w.WaitCount} overlapping {Ms(w.TotalOverlapMs)} ms, longest ticks={w.LongestStartTicks}-{w.LongestEndTicks?.ToString() ?? "open"}, thread={w.ThreadId}"))) : "") +
            (gap.Ingress is { } input ?
                $", jitter input packets={input.Packets}, prior={input.PreviousTicks}, first={input.FirstTicks}, last={input.LastTicks}, " +
                $"longest managed handoff ticks={input.SlowestNativeTicks}-{input.SlowestManagedTicks}" : "") +
            (gap.Suspensions is { Length: > 0 } pauses ?
                ", runtime suspensions=" + string.Join("/", pauses.Select(p => $"{p.StartTicks}-{p.EndTicks}")) : "");
    }

    // Surface a freeze on the first decoded picture, before the 1 Hz stats poll.
    internal DirectStreamMetrics? WithFreeze(DirectStreamMetrics? reading)
    {
        var gap = Volatile.Read(ref _freeze);
        return gap?.RecoveredTimestamp is long at && reading != null && at > reading.CaptureTimestamp
            ? reading with { CaptureTimestamp = at, MaxDecodeGapMs = GapMs(gap), VideoGap = gap } : reading;
    }

    internal (double? Max, VideoFrameGap[] Gaps, VideoFrameGap? VideoGap) ReadGaps(long now)
    {
        lock (_gate)
        {
            long pending = _lastDecodedAt > 0 ? now - _lastDecodedAt : 0;
            _secondGap = Math.Max(_secondGap, pending);
            // The peak is for diagnostics. Use the most recent interruption for
            // overlap checks, even when an earlier gap in this poll was longer.
            var latest = pending * 1000d / Stopwatch.Frequency >= VideoFrameGap.ThresholdMs
                ? new VideoFrameGap(_lastDecodedAt, null) { DecoderProbes = ProbeWindow(now, default) } : _intervalFreeze;
            _intervalFreeze = null;
            double? gap = _secondGap > 0 ? _secondGap * 1000d / Stopwatch.Frequency : null;
            _secondGap = 0;
            // Associate the asynchronously delivered runtime events at poll time.
            var gaps = _gaps.ToArray();
            for (int i = 0; i < gaps.Length; i++)
            {
                if (GapMs(gaps[i]) < VideoFrameGap.ThresholdMs) continue;
                bool current = ReferenceEquals(latest, gaps[i]);
                gaps[i] = Clock.Evidence(gaps[i], now);
                if (current) latest = gaps[i];
            }
            if (latest is { RecoveredTimestamp: null }) latest = Clock.Evidence(latest, now);
            _gaps.Clear();
            return (gap, gaps, latest);
        }
    }
    private int _width, _height;
    private string? _streamId;
    private double? _bufferSeconds, _bufferCount;

    private double? _received, _lost, _bytes, _late, _repaired, _intervalLate, _intervalRepaired;
    private long _lastDecodedAt, _maxGap, _intervalFrames, _intervalStart = Stopwatch.GetTimestamp();
    private double _intervalPackets, _intervalLost, _intervalBytes, _byteSeconds;
    private bool _intervalReset;
    private long _byteTime;
    internal long LastDecodedAt => Volatile.Read(ref _lastDecodedAt);
    private IPAddress? _probeAddress;
    private Task<double?>? _probe;
    private double? _probeMs;
    private long _probeTime;

    // Keep at most one echo request in flight. Only the numeric, selected LAN host candidate is eligible.
    private double? LanRtt(IPAddress? address)
    {
        if (!Equals(address, _probeAddress))
        {
            _probeMs = null;
            if (_probe is { IsCompleted: false }) return null;
            _probeAddress = address; _probe = null;
        }
        if (address is null) return null;
        if (_probe?.IsCompletedSuccessfully == true)
        {
            _probeMs = _probe.Result; _probeTime = Stopwatch.GetTimestamp(); _probe = null;
        }
        if (_probe is null) _probe = Echo(address);
        return Stopwatch.GetElapsedTime(_probeTime).TotalSeconds <= 3 ? _probeMs : null;
    }

    private static async Task<double?> Echo(IPAddress address)
    {
        try
        {
            using var ping = new Ping();
            var response = await ping.SendPingAsync(address, 800).ConfigureAwait(false);
            return response.Status == IPStatus.Success ? response.RoundtripTime : null;
        }
        catch (Exception e) when (e is PingException or PlatformNotSupportedException or System.Net.Sockets.SocketException or UnauthorizedAccessException) { return null; }
    }

    internal static IPAddress? LanAddress(string value)
    {
        if (!IPAddress.TryParse(value, out var ip)) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        byte[] bytes = ip.GetAddressBytes();
        return IPAddress.IsLoopback(ip) || (bytes.Length == 4 ? bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31
            || bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 169 && bytes[1] == 254
            : (bytes[0] & 0xfe) == 0xfc || ip.IsIPv6LinkLocal) ? ip : null;
    }

    // Public GstBuffer ABI: GstMiniObject, pool pointer, then presentation timestamp.
    [StructLayout(LayoutKind.Sequential)]
    private struct BufferPrefix
    {
        private MiniObject miniObject;
        private nint pool;
        public ulong Pts;
    }
    private static readonly int PtsOffset = checked((int)Marshal.OffsetOf<BufferPrefix>(nameof(BufferPrefix.Pts)));
    internal static long PresentationTimestamp(nint buffer) => Marshal.ReadInt64(buffer, PtsOffset);
    internal static void StampBuffer(nint buffer, long ns) => Marshal.WriteInt64(buffer, PtsOffset, ns);

    internal void Frame(nint buffer, bool decoded, bool reserved = false) =>
        FrameAt(PresentationTimestamp(buffer), decoded, Stopwatch.GetTimestamp(), reserved);

    private DecoderProbeWindow ProbeWindow(long through, (long At, long Ordinal) matched)
    {
        // Native timestamps may reach this collector out of order. Do not count
        // callbacks after the output boundary as waiting for this picture.
        bool ordered = _lastInputAt <= through;
        return new(ordered && _inputBoundaryKnown ? _inputOrdinal - _inputsAtLastOutput : null,
            ordered && _lastInputAt > 0 ? _lastInputAt : null, matched.Ordinal > 0 ? matched.At : null,
            matched.Ordinal > 0 && ordered && _lastInputAt >= matched.At ? _inputOrdinal - matched.Ordinal : null);
    }

    internal void ResetNativeTimeline()
    {
        lock (_gate)
        {
            _decoderInput.Clear();
            _decoderOutput.Clear();
            _previousInputOrdinal = _lastDecodedAt = _lastInputAt = 0;
            _inputBoundaryKnown = false;
            _intervalFreeze = null;
            Volatile.Write(ref _freeze, null);
            Clock.ResetNative();
        }
    }

    internal void FrameAt(long pts, bool decoded, long now, bool reserved = false, bool native = false)
    {
        // A delayed statistics reader is not the thread that decoded the frame.
        OutputThreadSample worker = decoded && !native ? OutputThreadSample.Capture() : default;
        lock (_gate)
        {
            (long At, long Ordinal) input = default;
            bool paired = decoded && pts != -1 && _decoderInput.Remove(pts, out input)
                && input.Ordinal > 0 && now >= input.At;
            if (decoded)
            {
                if (!reserved) { _window = _immediate = 0; _recoveredMs = 0; }
                Clock.Stages.Video(pts, now);
                _decoded++;
                _intervalFrames++;
                if (_lastDecodedAt != 0)
                {
                    long gap = now - _lastDecodedAt;
                    _secondGap = Math.Max(_secondGap, gap);
                    _maxGap = Math.Max(_maxGap, gap);
                    double ms = gap * 1000d / Stopwatch.Frequency;
                    if (ms > 50)
                    {
                        // Only consecutive, uniquely matched inputs can establish a
                        // pre-decoder interval. Missing or reordered PTS stay unknown.
                        bool adjacent = paired && _previousInputOrdinal > 0 && input.Ordinal == _previousInputOrdinal + 1
                            && input.At >= _previousInputAt;
                        var interval = new VideoFrameGap(_lastDecodedAt, now)
                        {
                            DecoderInputIntervalMs = adjacent ? Stopwatch.GetElapsedTime(_previousInputAt, input.At).TotalMilliseconds : null,
                            SourceIntervalMs = adjacent && pts > _previousPts ? (pts - _previousPts) / 1e6 : null,
                            DecodeMs = paired ? Stopwatch.GetElapsedTime(input.At, now).TotalMilliseconds : null,
                            DecoderProbes = ProbeWindow(now, paired ? input : default),
                            OutputThread = worker.Since(_previousOutputThread)
                        };
                        if (ms >= VideoFrameGap.ThresholdMs)
                        {
                            // Publish the same local evidence on the first frame back and in
                            // the poll. Runtime events can arrive later and are joined at poll.
                            interval = Clock.LocalEvidence(interval, now);
                            _intervalFreeze = interval;
                            Volatile.Write(ref _freeze, interval);
                        }
                        if (_gaps.Count < 128) _gaps.Add(interval);
                    }
                }
                _previousInputAt = input.At;
                _previousOutputThread = worker;
                _inputsAtLastOutput = _inputOrdinal;
                _inputBoundaryKnown = _lastInputAt <= now;
                _previousInputOrdinal = paired ? input.Ordinal : 0;
                _previousPts = pts;
                Volatile.Write(ref _lastDecodedAt, now);
            }
            else
            {
                if (now < _lastDecodedAt || now < _lastInputAt) _inputBoundaryKnown = false;
                _lastInputAt = now;
                _inputOrdinal++;
            }
            if (pts == -1) return;
            if (decoded)
            {
                if (_decoderOutput.Count >= 128) _decoderOutput.Clear();
                _decoderOutput[pts] = now;
                _recentDecoded[_recentDecodedIndex++ % _recentDecoded.Length] = (pts, now);
                if (paired)
                {
                    _paired++;
                    double elapsedMs = Stopwatch.GetElapsedTime(input.At, now).TotalMilliseconds;
                    _decodeMs += elapsedMs;
                    Clock.Decoded(pts, input.At, now);
                    if (reserved) ObserveRecovery(pts, _inputOrdinal == input.Ordinal, elapsedMs);
                    // Input order and PTS pairing are independent. Keep these counters
                    // across one-second UI samples, including pairs spanning a boundary.
                    if (_inputOrdinal == input.Ordinal) _sameInput++;
                    else if (_inputOrdinal == input.Ordinal + 1 && _lastInputAt >= input.At && _lastInputAt <= now)
                    {
                        _nextInput++;
                        _nextGapTicks += _lastInputAt - input.At;
                        _afterNextTicks += now - _lastInputAt;
                    }
                    else if (_lastInputAt <= now) _laterInput++;
                }
            }
            else
            {
                if (_decoderInput.Count >= 128) _decoderInput.Clear();
                // A repeated outstanding timestamp cannot identify either picture.
                if (!_decoderInput.TryAdd(pts, (now, _inputOrdinal))) _decoderInput[pts] = default;
            }
        }
    }
    internal void Dimensions(int w, int h) { _width = w; _height = h; }

    // Use the same byte deltas for the current player reading and the longer log
    // interval. A new stream or a reset counter has no rate until its next sample.
    internal double? SampleVideoBytes(bool sameStream, double? bytes, long now)
    {
        double? mbps = null;
        if (sameStream && bytes >= _bytes && now > _byteTime)
        {
            double delta = bytes.Value - _bytes.Value;
            double seconds = Stopwatch.GetElapsedTime(_byteTime, now).TotalSeconds;
            _intervalBytes += delta;
            _byteSeconds += seconds;
            mbps = delta * 8 / seconds / 1e6;
        }
        _bytes = bytes;
        _byteTime = now;
        return mbps;
    }

    internal void SampleRecovery(bool sameStream, double? late, double? repaired)
    {
        if (sameStream && (late < _late || repaired < _repaired)) _intervalReset = true;
        if (sameStream && late >= _late) _intervalLate = (_intervalLate ?? 0) + late.Value - _late.Value;
        if (sameStream && repaired >= _repaired) _intervalRepaired = (_intervalRepaired ?? 0) + repaired.Value - _repaired.Value;
        _late = late;
        _repaired = repaired;
    }

    // The UI samples once a second. The log needs all ten seconds, including dry spells.
    internal VideoInterval TakeVideoInterval()
    {
        lock (_gate)
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastDecodedAt != 0) _maxGap = Math.Max(_maxGap, now - _lastDecodedAt);
            var result = new VideoInterval(_intervalFrames / Stopwatch.GetElapsedTime(_intervalStart, now).TotalSeconds,
                _maxGap > 0 ? _maxGap * 1000d / Stopwatch.Frequency : null,
                _intervalPackets > 0 ? 100 * _intervalLost / _intervalPackets : null,
                _intervalPackets > 0 ? (long)_intervalLost : null,
                _byteSeconds > 0 ? _intervalBytes * 8 / _byteSeconds / 1e6 : null,
                _sameInput, _nextInput, _laterInput, _intervalFrames - _sameInput - _nextInput - _laterInput,
                _nextInput > 0 ? _nextGapTicks * 1000d / Stopwatch.Frequency / _nextInput : null,
                _nextInput > 0 ? _afterNextTicks * 1000d / Stopwatch.Frequency / _nextInput : null)
            {
                Packets = _intervalPackets > 0 ? (long)_intervalPackets : null,
                CounterReset = _intervalReset,
                Late = (long?)_intervalLate, Repaired = (long?)_intervalRepaired
            };
            _sameInput = _nextInput = _laterInput = _nextGapTicks = _afterNextTicks = 0;
            _intervalStart = now;
            _intervalFrames = _maxGap = 0;
            _intervalPackets = _intervalLost = _intervalBytes = _byteSeconds = 0;
            _intervalReset = false;
            _intervalLate = _intervalRepaired = null;
            return result;
        }
    }

    // The codec report comes from the pad caps. The inbound kind can describe
    // the other transceiver on a bundled transport, just as during pad linking.
    internal static bool IsVideo(string mime, string kind) =>
        mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
        (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) && kind == "video");

    internal XboxTransportStats Sample(nint reply)
    {
        var reports = new Dictionary<string,nint>(StringComparer.Ordinal);
        if (reply != 0)
            for (uint i = 0; i < gst_structure_n_fields(reply); i++)
            {
                string field = Text(gst_structure_nth_field_name(reply, i));
                var value = gst_structure_get_value(reply, field);
                if (value == 0 || g_type_check_value_holds(value, gst_structure_get_type()) == 0) continue;
                var report = g_value_get_boxed(value);
                if (report != 0) reports[field] = report;
            }
        long? recentLost = null, recentLate = null, recentRepaired = null;
        double? rtt = null, jitter = null, bufferMs = null;
        long? lost = null, dropped = null, voicePackets = null;
        double? lossPercent = null, videoMbps = null;
        IPAddress? peer = null;
        foreach (var (key, report) in reports)
        {
            string type = Text(gst_structure_get_name(report));
            if (type == "transport")
            {
                string selected = Text(gst_structure_get_string(report, "selected-candidate-pair-id"));
                if (reports.TryGetValue(selected, out var pair))
                {
                    rtt = Number(pair, "current-round-trip-time") * 1000;
                    string remote = Text(gst_structure_get_string(pair, "remote-candidate-id"));
                    if (reports.TryGetValue(remote, out var candidate) && Text(gst_structure_get_string(candidate, "candidate-type")) == "host")
                        peer = LanAddress(Text(gst_structure_get_string(candidate, "address")));
                }
            }
            // Voice is the only media that Studio sends.
            if (type == "outbound-rtp") voicePackets = Math.Max(voicePackets ?? 0, (long)(Number(report, "packets-sent") ?? 0));
            if (type != "inbound-rtp") continue;
            string codecId = Text(gst_structure_get_string(report, "codec-id"));
            string mime = reports.TryGetValue(codecId, out var codec) ? Text(gst_structure_get_string(codec, "mime-type")) : "";
            if (!IsVideo(mime, Text(gst_structure_get_string(report, "kind"))) ||
                mime.Equals("video/rtx", StringComparison.OrdinalIgnoreCase)) continue;
            jitter = Number(report, "jitter") * 1000;
            lost = (long?)Number(report, "packets-lost"); dropped = (long?)Number(report, "frames-dropped");
            var seconds = Number(report, "jitter-buffer-delay"); var count = Number(report, "jitter-buffer-emitted-count");
            if (_streamId == key && seconds >= _bufferSeconds && count > _bufferCount)
                bufferMs = 1000 * (seconds - _bufferSeconds) / (count - _bufferCount);
            var received = Number(report, "packets-received");
            if (_streamId != null && (_streamId != key || received < _received || lost < _lost)) _intervalReset = true;
            if (_streamId == key && received >= _received && lost >= _lost)
            {
                double missing = lost.Value - _lost.Value;
                recentLost = (long)missing;
                double total = received.Value - _received.Value + missing;
                if (total > 0) lossPercent = 100 * missing / total;
                _intervalPackets += total;
                _intervalLost += missing;
            }
            var late = Number(report, "packets-discarded");
            var repaired = Number(report, "packets-repaired");
            if (_streamId == key && late >= _late) recentLate = (long?)(late - _late);
            if (_streamId == key && repaired >= _repaired) recentRepaired = (long?)(repaired - _repaired);
            SampleRecovery(_streamId == key, late, repaired);
            videoMbps = SampleVideoBytes(_streamId == key, Number(report, "bytes-received"), Stopwatch.GetTimestamp());
            _received = received; _lost = lost;
            _streamId = key; _bufferSeconds = seconds; _bufferCount = count;
        }
        string? rttSource = rtt.HasValue ? "ICE selected pair" : null;
        if (rtt is null && LanRtt(peer) is double echo) { rtt = echo; rttSource = "ICMP to selected LAN peer"; }
        lock (_gate)
        {
            long now = Stopwatch.GetTimestamp();
            var result = new XboxTransportStats(now, rtt, jitter, _paired > 0 ? _decodeMs / _paired : null,
                _decoded / Stopwatch.GetElapsedTime(_last, now).TotalSeconds, _width, _height, bufferMs, lost, dropped, lossPercent, rttSource);
            _last = now; _paired = _decoded = 0; _decodeMs = 0;
            var gaps = ReadGaps(now);
            return result with { Path = Clock.TakeSample(), VideoMbps = videoMbps, VoicePacketsSent = voicePackets,
                RecentLost = recentLost, RecentLate = recentLate, RecentRepaired = recentRepaired,
                MaxDecodeGapMs = gaps.Max, Gaps = gaps.Gaps, VideoGap = gaps.VideoGap,
                RecoveryRequests = Interlocked.Exchange(ref _recoveryRequests, 0) };
        }
    }

    private static double? Number(nint report, string field)
    {
        if (gst_structure_get_double(report, field, out double value) != 0) return double.IsFinite(value) && value >= 0 ? value : null;
        if (gst_structure_get_int64(report, field, out long integer) != 0) return Math.Max(integer, 0);
        if (gst_structure_get_uint64(report, field, out ulong big) != 0) return big;
        if (gst_structure_get_uint(report, field, out uint number) != 0) return number;
        return gst_structure_get_int(report, field, out int signed) != 0 && signed >= 0 ? signed : null;
    }
}
