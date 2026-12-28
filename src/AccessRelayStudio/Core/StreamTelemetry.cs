using System.Globalization;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Core;

public sealed record StreamTelemetrySettings
{
    public bool Enabled { get; init; } = true;
    public VisionCrop Region { get; init; } = new(.45, 0, .55, .22);
    public void Validate() => Region.Validate();
}

public sealed record StreamTelemetryReading(long CaptureTimestamp, double PingMs, double JitterMs,
    double DecodeMs, double Fps, double? PacketLossPercent, string Source, string RawText);

public sealed record StreamTelemetryAssessment(string State, string Message, bool CanAdapt,
    double AdditionalUncertaintyMs, StreamTelemetryReading? Latest, int Samples)
{
    public DirectStreamMetrics? Direct { get; init; }
    public VideoFrameGap? VideoGap { get; init; }
    // Feedback needs a clean history. A live forecast only needs a safe
    // current attempt, plus the arbiter's own frame and prediction checks.
    public string? ExecutionBlockReason { get; init; }
}

/// <summary>Label-bound parsing; unavailable values never become zero. Ping/latency is the displayed value; its label is not proof of end-to-end delay.</summary>
internal static class StreamTelemetryParser
{
    internal static StreamTelemetryReading? Parse(string text, long capturedAt, string source = "Xbox overlay / Windows OCR")
    {
        if (text.Length > 8192 || capturedAt <= 0) return null;
        double? Value(string label, bool percent = false)
        {
            string number = @"(?<n>\d{1,4}(?:[.,]\d{1,3})?)";
            string unit = percent ? @"[ \t]*%" : @"[ \t]*(?:ms\b)?";
            var matches = Regex.Matches(text, @"\b(?:" + label + @")[ \t]*[:=]?[ \t]*" + number + unit,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(30));
            // Prefer labelled values. A second pattern supports "60 FPS" and "2 ms Jitter".
            if (matches.Count == 0)
                matches = Regex.Matches(text, number + unit + @"[ \t]*(?:" + label + @")\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(30));
            var values = matches.Select(m => double.Parse(m.Groups["n"].Value.Replace(',', '.'), CultureInfo.InvariantCulture)).Distinct().ToArray();
            return values.Length == 1 ? values[0] : null;
        }
        double? ping = Value("PING|LATENCY|RTT"), jitter = Value("JITTER"), decode = Value("DECODE(?: TIME)?"), fps = Value("FPS");
        double? loss = Value("PACKET LOSS|PACKETS LOST|LOSS", percent: true);
        if (ping is not (>= 0 and <= 2000) || jitter is not (>= 0 and <= 1000)
            || decode is not (>= 0 and <= 1000) || fps is not (>= 1 and <= 240) || loss is < 0 or > 100) return null;
        return new(capturedAt, ping.Value, jitter.Value, decode.Value, fps.Value, loss, source, text);
    }
}

/// <summary>Bounded per-session history. Runtime owns serialization. Telemetry gates learning;
/// RTT is never substituted for video/input delay. PingTracker applies only a lasting change from the usual level.</summary>
internal sealed class StreamTelemetryWindow(long frequency)
{
    private sealed record Sample(long Timestamp, double? Rtt, string? RttSource, double? Jitter, double? Decode, double? Fps,
        double? Loss, StreamTelemetryReading? Overlay, DirectStreamMetrics? Direct);

    private readonly List<Sample> _readings = [];
    internal void Reset() => _readings.Clear();

    internal void Add(StreamTelemetryReading r) => Add(new Sample(r.CaptureTimestamp, r.PingMs, r.Source, r.JitterMs,
        r.DecodeMs, r.Fps, r.PacketLossPercent, r, null));
    internal void Add(DirectStreamMetrics r) => Add(new Sample(r.CaptureTimestamp, r.RttMs, r.RttSource, r.JitterMs,
        r.DecodeMs, r.Fps, r.PacketLossPercent, null, r));

    private void Add(Sample sample)
    {
        static bool Valid(double? value, double maximum) => value is null || double.IsFinite(value.Value) && value >= 0 && value <= maximum;
        if (sample.Timestamp <= 0 || _readings.Count > 0 && sample.Timestamp <= _readings[^1].Timestamp
            || !Valid(sample.Rtt, 2000) || !Valid(sample.Jitter, 1000) || !Valid(sample.Decode, 1000)
            || !Valid(sample.Fps, 240) || sample.Overlay is not null && sample.Fps < 1 || !Valid(sample.Loss, 100)) return;
        _readings.Add(sample);
        if (_readings.Count > 64) _readings.RemoveAt(0);
    }

    internal StreamTelemetryAssessment Assess(long from, long now, double budgetMs, bool enabled, StreamPing? settledPing = null)
    {
        if (!enabled) return new("disabled", "Stream statistics monitoring is off.", true, 0, null, 0);
        var history = _readings.Where(r => r.Timestamp <= now).ToArray();
        var recent = history.Where(r => now - r.Timestamp <= frequency * 3).ToArray();
        if (recent.Length == 0) return new("unavailable", "Waiting for fresh stream statistics. Automatic tuning is paused.", false, 0, null, 0);

        var latest = recent[^1];
        long learningStart = from - frequency * 2;
        var samples = history.Where(r => r.Timestamp >= learningStart).ToArray();
        if (samples.Length == 0) samples = recent;
        // The immediate recovery and the next periodic summary describe the
        // same gap. Its end, never the poll time, determines shot overlap.
        var videoGap = samples.LastOrDefault(r => r.Direct?.VideoGap != null)?.Direct?.VideoGap;
        if (videoGap?.RecoveredTimestamp < learningStart) videoGap = null;
        static double? Median(IEnumerable<double?> values)
        {
            var a = values.OfType<double>().Order().ToArray();
            return a.Length == 0 ? null : a[a.Length / 2];
        }
        var baseline = history.TakeLast(20).ToArray();
        double? decode = Median(baseline.Select(r => r.Decode)), nominalFps = Median(baseline.Select(r => r.Fps));
        var rttBaseline = history.Where(r => r.Rtt.HasValue && r.RttSource is not null).TakeLast(20)
            .GroupBy(r => r.RttSource!).ToDictionary(g => g.Key, g => Median(g.Select(r => r.Rtt))!.Value);
        // A settled new ping is compensated, so it stops counting as variation before the median catches up.
        double RttVariation(Sample r)
        {
            if (r.Rtt is not double rtt || r.RttSource is not string source || !rttBaseline.TryGetValue(source, out double median)) return 0;
            double variation = Math.Abs(rtt - median);
            return settledPing?.Source == source ? Math.Min(variation, Math.Abs(rtt - settledPing.Ms)) : variation;
        }
        double Variation(Sample r) => r.Jitter.GetValueOrDefault() +
            (r.Decode.HasValue && decode.HasValue ? Math.Abs(r.Decode.Value - decode.Value) : 0) + RttVariation(r);
        // Native decoder timing includes buffered frames. Steady one-frame latency at 60 Hz
        // is about 17 ms even when the next frame arrives on time. Variation above still counts.
        double DecodeLimit(Sample r) => r.Direct is not null && nominalFps is > 0
            ? Math.Max(budgetMs, 2000 / nominalFps.Value) : Math.Max(12, budgetMs);
        bool unstable = false, unsafeNow = false, recoveryRequested = false;
        Sample? lossSample = null;
        int lossIntervals = 0;
        bool unconfirmedGap = false;
        double uncertainty = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            var r = samples[i];
            // Until the first in-attempt measurement, use the most recent
            // observation. Older spikes must not inflate a fresh forecast.
            bool current = r.Timestamp >= from || i == samples.Length - 1;
            double variation = Variation(r);
            if (current) uncertainty = Math.Max(uncertainty, variation);
            bool overBudget = variation > budgetMs || r.Loss >= 1 || r.Decode > DecodeLimit(r)
                || r.Fps < Math.Max(25, nominalFps.GetValueOrDefault() * .8)
                || i > 0 && r.Timestamp - samples[i - 1].Timestamp > frequency * 3;
            unstable |= overBudget;
            unsafeNow |= current && overBudget;
            if (r.Direct is { MaxDecodeGapMs: >= VideoFrameGap.ThresholdMs, VideoGap: null })
            {
                unstable = true;
                unconfirmedGap |= current;
            }
            // A clean poll supersedes pre-press packet counters. Keep every poll
            // during the attempt, even if the most recent interval is clean.
            if (!current) continue;
            recoveryRequested |= r.Direct?.RecoveryRequests > 0;
            if (r.Loss > 0 || r.Direct is { } d && d.RecentLost > d.RecentRepaired.GetValueOrDefault())
            {
                lossIntervals++;
                if (lossSample is null || r.Loss.GetValueOrDefault() > lossSample.Loss.GetValueOrDefault())
                    lossSample = r;
            }
        }
        // An incomplete sample cannot clear an observed timing failure.
        if (unstable && (latest.Jitter is null || latest.Decode is null || latest.Fps is null)) unsafeNow = true;
        string? block = unsafeNow ? "Stream conditions exceeded the timing budget for this attempt." : null;
        if (videoGap is { RecoveredTimestamp: null })
            block = $"No new video frame has arrived for at least {VideoFrameGap.ThresholdMs} ms.";
        else if (videoGap?.RecoveredTimestamp > from)
            block = $"Video paused for at least {VideoFrameGap.ThresholdMs} ms during this attempt.";
        else if (unconfirmedGap)
            block = "A video interruption was reported without a verified recovery time.";
        StreamTelemetryAssessment Result(string state, string message, bool adapt) =>
            new(state, message, adapt, Math.Min(1000, uncertainty), latest.Overlay, samples.Length)
            { Direct = latest.Direct, VideoGap = videoGap, ExecutionBlockReason = block };

        if (block != null) return Result("unstable", block + " Automatic tuning is paused.", false);
        if (videoGap != null)
            return Result("degraded", "Timing adjustment skipped. Video recovered before this attempt.", false);
        if (unstable) return Result("degraded", "Timing adjustment skipped because of recent stream instability.", false);
        if (samples.Any(r => !r.Jitter.HasValue || !r.Decode.HasValue || !r.Fps.HasValue))
            return Result("unavailable", "Waiting for jitter, decoder time and frame rate. Automatic tuning is paused.", false);
        if (recoveryRequested)
            return Result("degraded", "Timing adjustment skipped. Studio requested a new keyframe after a video gap.", false);
        if (lossSample is { } loss)
        {
            // A single lost packet on an otherwise steady direct stream can
            // leave the video cadence intact. Require measured decoder gaps
            // within three frame periods. Never infer that from a rounded rate.
            bool isolated = lossIntervals == 1 && loss.Loss is > 0 and < .1 &&
                loss.Direct is { RecentLost: 1, Fps: >= 50, MaxDecodeGapMs: > 0 } stream &&
                stream.MaxDecodeGapMs <= 3000 / stream.Fps;
            if (!isolated)
            {
                string detail = loss.Loss switch
                {
                    > 0 and < .01 => "Packet loss was below 0.01%",
                    > 0 => FormattableString.Invariant($"Packet loss reached {loss.Loss:F2}%"),
                    _ => "The stream reported unrepaired packets"
                };
                return Result("degraded", $"Timing adjustment skipped. {detail} in the sampled interval.", false);
            }
        }
        return recent.Length < 2 ? Result("warmingUp", "Confirming stream statistics before automatic tuning.", false)
            : Result("stable", "Stream statistics are stable.", true);
    }
}
