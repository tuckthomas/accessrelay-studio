using System.Diagnostics;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.RemotePlay;

internal sealed record JitterCounters(ulong Lost, ulong Late, ulong Requests, ulong Success, ulong RttNs)
{
    internal static JitterCounters? Read(nint element)
    {
        if (element == 0) return null;
        GetPointer(element, "stats", out var stats, 0);
        if (stats == 0) return null;
        try
        {
            if (gst_structure_get_uint64(stats, "num-lost", out var lost) == 0 ||
                gst_structure_get_uint64(stats, "num-late", out var late) == 0 ||
                gst_structure_get_uint64(stats, "rtx-count", out var sent) == 0 ||
                gst_structure_get_uint64(stats, "rtx-success-count", out var received) == 0 ||
                gst_structure_get_uint64(stats, "rtx-rtt", out var rtt) == 0) return null;
            return new(lost, late, sent, received, rtt);
        }
        finally { gst_structure_free(stats); }
    }
    public override string ToString() => $"rtpjitterbuffer cumulative num-lost={Lost} num-late={Late} rtx-count={Requests} rtx-success-count={Success} rtx-rtt={RttNs}ns";
}

internal static class XboxFeedback
{
    // Whitelist negotiated capabilities only. Do not log any remote SDP text or identifiers.
    internal static string Describe(string sdp)
    {
        string[] lines = sdp.ToLowerInvariant().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .SkipWhile(l => !l.StartsWith("m=video ")).ToArray();
        if (lines.Length == 0 || lines[0].StartsWith("m=video 0 ")) return "no active video";
        var attrs = lines.Skip(1).TakeWhile(l => !l.StartsWith("m=")).ToHashSet();
        List<string> result = [];
        var pts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(3)
            .Select(p => int.TryParse(p, out int pt) && pt is >= 0 and <= 127 ? pt : -1).Where(p => p >= 0).ToArray();
        foreach (var pt in pts.Where(p => attrs.Contains($"a=rtpmap:{p} h264/90000")))
        {
            bool Has(string fb) => attrs.Contains($"a=rtcp-fb:{pt} {fb}") || attrs.Contains($"a=rtcp-fb:* {fb}");
            bool rtx = pts.Any(r => attrs.Contains($"a=rtpmap:{r} rtx/90000") &&
                attrs.Any(l => l.StartsWith($"a=fmtp:{r} ") && l[(l.IndexOf(' ') + 1)..]
                    .Split(';', StringSplitOptions.TrimEntries).Contains($"apt={pt}")));
            result.Add($"PT{pt} nack={Has("nack")} pli={Has("nack pli")} fir={Has("ccm fir")} twcc={Has("transport-cc")} rtx={rtx}");
        }
        return string.Join(", ", result) + $" FID={attrs.Any(l => l.StartsWith("a=ssrc-group:fid "))}";
    }
}

// Shadow recommendation until the receiver demonstrates working retransmission.
// Never grow a LAN buffer solely on loss that the sender cannot repair.
internal sealed class BufferAdvisor
{
    private int _clean;
    private JitterCounters? _previous;
    private bool _verified;
    internal int? Observe(JitterCounters? current, double? jitter, double? rtt, double? loss, int configured)
    {
        var prior = _previous;
        _previous = current;
        if (current == null || prior == null || current.Success < prior.Success || current.Lost < prior.Lost)
        { _verified = false; _clean = 0; return null; }
        _verified |= current.Success > prior.Success;
        if (!_verified || jitter == null || rtt == null || loss == null) return null;
        double budget = rtt.Value + 3 * jitter.Value + 4;
        if (current.Lost > prior.Lost || loss > 0) budget = Math.Max(budget, configured + 1);
        int proposed = budget <= 15 ? 15 : budget <= 25 ? 25 : budget <= 40 ? 40 : 60;
        if (proposed >= configured) _clean = 0;
        else if (++_clean < 15) return configured;
        return proposed;
    }
}

internal sealed partial class GStreamerPeer
{
    private readonly BufferAdvisor _advisor = new();
    private readonly bool _experiments = Environment.GetEnvironmentVariable("ACCESSRELAY_STREAM_EXPERIMENTS") == "1";
    private JitterCounters? _recoveryBase;
    private long _lastProbe, _probeFrame;
    internal static bool ConfirmedGap(double ageMs, JitterCounters? prior, JitterCounters? current) =>
        ageMs >= 50 && prior != null && current != null && current.Lost > prior.Lost &&
        current.Success == prior.Success && current.Requests >= prior.Requests;

    private bool RecoveryDue(long last)
    {
        if (last == 0) return true;
        double age = Stopwatch.GetElapsedTime(last).TotalMilliseconds;
        if (age >= 200) return true;
        if (!_experiments) return false;
        if (age < 50 && Stopwatch.GetElapsedTime(_lastProbe).TotalMilliseconds < 40) return false;
        if (_probeFrame == last && Stopwatch.GetElapsedTime(_lastProbe).TotalMilliseconds < 15) return false;
        _lastProbe = Stopwatch.GetTimestamp();
        _probeFrame = last;
        var counts = _stats.Clock.VideoJitter();
        if (age < 50) { _recoveryBase = counts; return false; }
        return ConfirmedGap(age, _recoveryBase, counts) && last == _stats.LastDecodedAt;
    }
}
