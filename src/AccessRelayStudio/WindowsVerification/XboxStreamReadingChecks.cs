using System.Diagnostics;
using AccessRelayStudio.RemotePlay;

internal static class XboxStreamReadingChecks
{
    internal static void Run()
    {
        var stats = new XboxStatsCollector();
        long second = Stopwatch.Frequency;
        if (stats.SampleVideoBytes(false, 100, 0) != null ||
            stats.SampleVideoBytes(true, 3_000_100, second) != 24 ||
            stats.SampleVideoBytes(true, 10_000_100, 3 * second) != 28 ||
            stats.SampleVideoBytes(true, 10_000_100, 4 * second) != 0 ||
            stats.TakeVideoInterval().Mbps != 20)
            throw new Exception("The live bitrate must preserve the time-weighted log interval including idle samples.");

        if (stats.SampleVideoBytes(true, 13_000_100, 5 * second) != 24 ||
            stats.SampleVideoBytes(true, 0, 6 * second) != null ||
            stats.SampleVideoBytes(false, 9_000_000, 7 * second) != null ||
            stats.SampleVideoBytes(true, null, 8 * second) != null ||
            stats.SampleVideoBytes(true, 11_000_000, 9 * second) != null ||
            stats.TakeVideoInterval().Mbps != 24)
            throw new Exception("Invalid byte deltas leaked into the next bitrate reading.");

        var gaps = new XboxStatsCollector();
        long now = Stopwatch.GetTimestamp();
        gaps.FrameAt(123, true, now - second / 8);
        gaps.FrameAt(124, true, now);
        Check(gaps.WithFreeze(new(now - second, null, null, 0, 4, 60, 0, 0, 0, 0, 1920, 1080)) is
            { MaxDecodeGapMs: 125, CaptureTimestamp: var at } && at == now, "Freeze notification missed the first recovered frame.");
        Check(gaps.ReadGaps(now) is { Max: 125, Gaps: [125] } && gaps.ReadGaps(now).Max == null &&
            gaps.TakeVideoInterval().MaxGapMs >= 125, "Second and ten-second gap windows interfered.");
        string feedback = XboxFeedback.Describe("m=video 9 UDP/TLS/RTP/SAVPF 98 99\r\na=rtpmap:98 H264/90000\r\na=rtcp-fb:98 nack pli\r\na=rtpmap:99 rtx/90000\r\na=fmtp:99 apt=98\r\na=ssrc-group:FID 7 9\r\nm=audio 9 RTP/AVP 111\r\na=rtcp-fb:* nack");
        Check(feedback.Contains("nack=False pli=True") && feedback.Contains("rtx=True FID=True"), "PLI was mistaken for NACK or RTX binding lost.");
        var previous = new JitterCounters(1, 0, 1, 0, 0);
        var missing = previous with { Lost = 2 };
        Check(!GStreamerPeer.ConfirmedGap(49, previous, missing) && GStreamerPeer.ConfirmedGap(50, previous, missing)
            && !GStreamerPeer.ConfirmedGap(135, previous, previous)
            && !GStreamerPeer.ConfirmedGap(135, previous, missing with { Success = 1 })
            && !GStreamerPeer.ConfirmedGap(80, previous, null), "Early keyframe fallback needs confirmed unrepaired loss.");
        var stages = new StreamStages();
        stages.Video(25_000_000, now);
        stages.Audio(20_000_000);
        stages.Assembly(now - second / 1000, now);
        stages.Vision(now, now + second / 100, 2);
        stages.Presented(now, now + second / 50);
        stages.Presented(now + second / 50, now + second / 25);
        Check(stages.Take() is { FirstPacketToAuMs: 1, DecodeToDecisionMs: 10, VideoMinusAudioPtsMs: 5,
            GpuReadbackMs: 2, DecodeToPresentMs: 20, PresentIntervalP95Ms: 20, PresentIntervalP99Ms: 20 } &&
            stages.Take() is { DecodeToPresentMs: null, PresentIntervalP95Ms: null }, "Unexpected local stage units or reset.");
        var advisor = new BufferAdvisor();
        Check(advisor.Observe(new(1,0,1,0,0), 1, 4, 1, 25) == null &&
            advisor.Observe(new(2,0,2,0,0), 1, 4, 1, 25) == null &&
            advisor.Observe(new(3,0,3,1,0), 1, 4, 1, 25) == 40, "Buffer growth lacked evidence of repair.");
        CheckRecovery();
        CheckSessionSummary();
        CheckVideoChoices();

        byte[] bytes = Convert.FromHexString("000000010910000000016742C033DA00A002D6C05A808080A0000003002000000F11E306540000000168CE3C80");
        byte[] avc = [1, 66, 192, 51, 255, 225, 0, 27, ..bytes[10..37]];
        var baseline = GStreamerH264Headers.ParseSequence(bytes, false, out _);
        if (baseline?.VideoCodec != "H.264 Constrained Baseline Profile 5.1" ||
            GStreamerH264Headers.ParseSequence(avc, true, out _) != baseline ||
            GStreamerH264Headers.ParseSequence(bytes[..17], false, out _) != null)
            throw new Exception("The codec label requires a complete AVC or Annex B sequence header.");
        bytes[11] = 77;
        bytes[12] = 0x40;
        if (GStreamerH264Headers.ParseSequence(bytes, false, out _)?.VideoCodec != "H.264 Main Profile 5.1")
            throw new Exception("The received Main profile was not identified.");
        bytes[12] = 0x80;
        if (GStreamerH264Headers.ParseSequence(bytes, false, out _)?.VideoCodec != baseline.VideoCodec)
            throw new Exception("The profile constraint flags were ignored.");
        Console.WriteLine("PASS live Xbox bitrate, interval accounting, late and resent packets, session summaries, shared video choices and received H.264 profile.");
    }

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }

    private static void CheckRecovery()
    {
        var stats = new XboxStatsCollector();
        stats.SampleRecovery(false, 5, 9);
        Check(stats.TakeVideoInterval() is { Late: null, Repaired: null }, "A new stream's running total was reported as an interval.");
        stats.SampleRecovery(true, 7, 9);
        stats.SampleRecovery(true, 8, 12);
        Check(stats.TakeVideoInterval() is { Late: 3, Repaired: 3 }, "Late or resent packets were miscounted.");
        stats.SampleRecovery(true, 8, 12);
        Check(stats.TakeVideoInterval() is { Late: 0, Repaired: 0 }, "A clean interval must be a measured zero.");
        stats.SampleRecovery(true, 0, null);
        Check(stats.TakeVideoInterval() is { Late: null, Repaired: null }, "A reset or missing counter became a measurement.");
    }

    private static void CheckSessionSummary()
    {
        var video = new XboxVideoPreferences(StreamBuffer: XboxStreamBuffer.High);
        var session = new XboxStreamSession(video, DateTimeOffset.UnixEpoch);
        session.Add(new(10, 1, 9000, 1, 1, 1, 1, 1, 1, 1, 50));
        Check(session.Summary(false) is null, "Connection startup was reported as playback.");
        for (int i = 1; i <= 20; i++) session.Add(new(10, 40 + i, i, null, 1, 2, 100, 2, i == 20 ? null : 1, 3, 1));
        var result = session.Summary(true)!;
        Check(result is { Live: true, MeasuredSeconds: 200, Packets: 2000, LostPackets: 40, LatePackets: 19, RepairedPackets: 60, DisplayOverruns: 20, RttMs: null }
            && result.Video == video, "Session totals are wrong.");
        Check(result.LongestGapMs == new XboxMetricSummary(20, 10.5, 19, 20), "A high-is-worse summary is wrong.");
        Check(result.Fps == new XboxMetricSummary(20, 50.5, 42, 41), "A low frame rate must be the worst one.");
    }

    private static void CheckVideoChoices()
    {
        Check(XboxVideoChoice.All.Select(choice => choice.Id).Distinct().Count() == typeof(XboxVideoPreferences).GetConstructors().Max(item => item.GetParameters().Length),
            "A video setting is missing from the shared choices.");
        foreach (var choice in XboxVideoChoice.All)
        {
            var saved = new XboxVideoPreferences();
            Check(choice.Options.Select(option => option.Set(saved)).Distinct().Count() == choice.Options.Length, "Two choices do the same thing.");
            foreach (var option in choice.Options)
            {
                var next = XboxVideoChoice.With(saved, new Dictionary<string, string> { [choice.Id] = option.Value })!;
                Check(next.Valid && choice.Selected(next) == option && XboxVideoChoice.All.Where(other => other != choice).All(other => other.Selected(next) == other.Selected(saved)),
                    $"{choice.Id} {option.Value} is invalid or changed another setting.");
                Check(XboxVideoChoice.Matches(next, new Dictionary<string, string> { [choice.Id] = option.Value }), "A saved choice did not match itself.");
            }
        }
        var current = new XboxVideoPreferences();
        Check(XboxVideoChoice.With(current, new Dictionary<string, string> { ["streamBuffer"] = "400ms" }) is null
            && XboxVideoChoice.With(current, new Dictionary<string, string> { ["other"] = "25ms" }) is null
            && !XboxVideoChoice.Matches(current, new Dictionary<string, string> { ["other"] = "25ms" })
            && !XboxVideoChoice.Matches(current, new Dictionary<string, string> { ["streamBuffer"] = "40ms" }), "An unknown or outdated choice was accepted.");
    }
}
