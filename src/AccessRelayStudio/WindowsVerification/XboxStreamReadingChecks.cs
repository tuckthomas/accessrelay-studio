using System.Diagnostics;
using AccessRelayStudio.Desktop;
using AccessRelayStudio.RemotePlay;

internal static class XboxStreamReadingChecks
{
    internal static void Run()
    {
        CheckOverlay();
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
        Check(gaps.ReadGaps(now) is { Max: 125, Gaps: [{ DecoderInputIntervalMs: null }], VideoGap: { } episode }
            && episode.StartedTimestamp == now - second / 8 && episode.RecoveredTimestamp == now
            && gaps.ReadGaps(now) is { Max: null, VideoGap: null } &&
            gaps.TakeVideoInterval().MaxGapMs >= 125, "Second and ten-second gap windows interfered.");
        var paired = new XboxStatsCollector();
        long ms = second / 1000;
        paired.FrameAt(0, false, second);
        paired.FrameAt(0, true, second + 4 * ms);
        Check(paired.ReadGaps(second + 104 * ms).VideoGap is { RecoveredTimestamp: null } open
            && open.StartedTimestamp == second + 4 * ms, "An in-progress gap looked recovered.");
        paired.FrameAt(101_000_000, false, second + 108 * ms);
        paired.FrameAt(101_000_000, true, second + 114 * ms);
        var recovered = paired.WithFreeze(new(second, null, null, 0, 4, 60, 0, 0, 0, 0, 1920, 1080));
        var report = paired.ReadGaps(second + 120 * ms);
        Check(report.VideoGap is { DecoderInputIntervalMs: 108, SourceIntervalMs: 101, DecodeMs: 6 } gap
            && recovered?.VideoGap == gap && gap.StartedTimestamp == second + 4 * ms && gap.RecoveredTimestamp == second + 114 * ms,
            "The same gap must retain its actual times and pre-decoder evidence across polls.");
        paired.FrameAt(118_000_000, false, second + 125 * ms);
        paired.FrameAt(118_000_000, true, second + 260 * ms);
        paired.FrameAt(135_000_000, false, second + 355 * ms);
        paired.FrameAt(135_000_000, true, second + 360 * ms);
        Check(paired.ReadGaps(second + 361 * ms) is { Max: 146, Gaps: [{ DecoderInputIntervalMs: 17, DecodeMs: 135 }, _],
            VideoGap.RecoveredTimestamp: var end } && end == second + 360 * ms,
            "An earlier large gap hid a later stall or a slow decode was misattributed to input.");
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

    private static void CheckOverlay()
    {
        long now = Stopwatch.GetTimestamp();
        var sample = new XboxTransportStats(now, 17, 2, 3, 60, 1920, 1080, 8, 12, 4, 0, "ICE")
            { VideoMbps = 22, VideoCodec = "H.264", VideoDecoder = "d3d12h264dec" };
        var none = new StreamOverlaySettings(RoundTrip: false, Jitter: false, PacketLoss: false,
            Resolution: false, Fps: false, Bitrate: false);
        StreamReading[] Read(StreamOverlaySettings settings) => StreamStatistics.Format(settings, sample, now);
        Check(!none.HasSelection && Read(none).Length == 0 && Read(new(Enabled: false)).Length == 0,
            "Disabled or empty statistics left an overlay.");
        Check(Read(none with { Fps = true }) is [{ Value: "60.0", Unit: "FPS" }],
            "One selection should produce just one reading.");
        var all = new StreamOverlaySettings(PacketsLost: true, JitterBuffer: true, Decode: true,
            FramesDropped: true, Codec: true, Decoder: true);
        var baseline = Read(all);
        Check(baseline.Select(field => field.Value).SequenceEqual(new[] { "17.0", "2.0", "0.00",
            "12", "8.0", "1920×1080", "60.0", "22.0", "3.0", "4", "H.264", "D3D12 hardware" }),
            "Stream readout precision or order changed.");
        Check(StreamStatistics.Format(all, null, now).Length == 0 &&
            StreamStatistics.Format(all, sample, now + Stopwatch.Frequency * 4).Length == 0, "Stale statistics remained visible.");
        var changed = StreamStatistics.Format(all, sample with { RttMs = null, JitterMs = 109.5,
            DecodedFps = 9.86, VideoMbps = 100.23, PacketLossPercent = 0.11, Width = 640, Height = 480,
            FramesDropped = 100234, VideoCodec = null, VideoDecoder = null }, now);
        Check(changed[0].Value == "—" && changed[2].Value == "0.11" && changed[6].Value == "9.9" &&
            changed[7].Value == "100.2", "Missing or fractional values lost precision.");
        Check(baseline.Select(field => field with { Value = "" }).SequenceEqual(
            changed.Select(field => field with { Value = "" })), "New readings changed the column layout.");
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
