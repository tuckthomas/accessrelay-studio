using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Audio;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

internal static class CaptionAudioChecks
{
    internal static void Run()
    {
        var ring = CaptionAudioSession.CreateRing<int>();
        for (int n = 0; n < 4096; n++) Require(ring.Writer.TryWrite(n), "stalled consumer blocked producer");
        Require(ring.Reader.TryRead(out int oldest) && oldest == 4032, "ring did not drop the oldest packet");

        var events = new List<CaptionAudioChunk>();
        var echo = new CaptionAudioReference();
        var remote = new CaptionAudioSegmenter((_, _) => true, events.Add, echo, false);
        var local = new CaptionAudioSegmenter((_, _) => true, events.Add, null, false);
        long t = Stopwatch.Frequency, step = t / 10;
        short[] silence = new short[1600];
        var random = new Random(27);
        short[] speech = Enumerable.Range(0, 1600).Select(_ => (short)random.Next(-8000, 8000)).ToArray();
        remote.Append(silence, t += step);
        remote.Append(silence, t += step);
        for (int i = 0; i < 5; i++) remote.Append(speech, t += step);
        Require(events is [{ IsFinal: false, IsSelf: false, VoicedMs: 500 }] && events[0].Pcm.Length == 11200, "interim / 200 ms pre-roll");
        for (int i = 0; i < 4; i++) remote.Append(silence, t += step);
        Require(events.Count == 2 && events[1].IsFinal && events[1].Id == events[0].Id &&
            events[1].EndCaptureTicks == t - 4 * step, "400 ms hangover / speech-end timestamp");
        echo.Add(speech, t);
        Require(echo.Matches(speech, t + step) && !echo.Matches(silence, t + step), "self-speech correlation");
        remote.Append(speech, t += step);
        remote.CheckGap(t + 5 * step);
        Require(events[^1] is { IsSelf: true, IsFinal: true }, "tag matched inbound echo");
        var omit = new CaptionAudioSegmenter((_, _) => true, events.Add, echo, true);
        omit.Append(speech, t);
        omit.CheckGap(t + 5 * step);
        Require(events.Count == 3, "duplicate outbound caption");
        for (int i = 0; i < 90; i++) local.Append(speech, t += step);
        Require(events[^1] is { IsSelf: true, IsFinal: true, VoicedMs: 9000 } && events[^1].Id != events[0].Id, "max duration / distinct IDs");

        Initialize();
        double normal = ReadTone("1", "false"), muted = ReadTone("1", "true"), zero = ReadTone("0", "false");
        Require(normal > 10000 && Math.Abs(normal - muted) < 5 && Math.Abs(normal - zero) < 5, "GStreamer pre-volume mono");
        Console.WriteLine($"PASS caption audio, ring, utterances and self correlation. GStreamer RMS normal {normal:F1}, muted {muted:F1}, zero {zero:F1}.");
    }

    private static double ReadTone(string volume, string mute)
    {
        nint pipeline = gst_parse_launch(
            "audiotestsrc is-live=true wave=sine freq=500 volume=0.5 samplesperbuffer=960 ! " +
            "audio/x-raw,format=S16LE,rate=48000,channels=2 ! " + GStreamerPeer.AudioPlaybackPipeline("fakesink"), out nint error);
        if (error != 0 || pipeline == 0) throw Error(error, "Caption fixture could not start.");
        nint sink = gst_bin_get_by_name(pipeline, "captionSink"), valve = gst_bin_get_by_name(pipeline, "captionValve"),
            level = gst_bin_get_by_name(pipeline, "playerVolume");
        try
        {
            gst_util_set_object_arg(level, "volume", volume);
            gst_util_set_object_arg(level, "mute", mute);
            gst_util_set_object_arg(valve, "drop", "false");
            Require(gst_element_set_state(pipeline, 4) != 0, "fixture playback");
            double sum = 0;
            for (int i = 0; i < 4; i++)
            {
                nint sample = gst_app_sink_try_pull_sample(sink, 1_000_000_000);
                Require(sample != 0, "timed out reading PCM");
                try
                {
                    var caps = gst_caps_get_structure(gst_sample_get_caps(sample), 0);
                    Require(gst_structure_get_int(caps, "rate", out int rate) != 0 && rate == 16000 &&
                        gst_structure_get_int(caps, "channels", out int channels) != 0 && channels == 1, "PCM caps");
                    if (i == 0) continue; // audioresample startup delay
                    nint buffer = gst_sample_get_buffer(sample);
                    byte[] bytes = new byte[640];
                    Require(gst_buffer_extract(buffer, 0, ref bytes[0], 640) == 640, "20 ms PCM");
                    foreach (short v in MemoryMarshal.Cast<byte, short>(bytes)) sum += (double)v * v;
                }
                finally { gst_mini_object_unref(sample); }
            }
            return Math.Sqrt(sum / 960);
        }
        finally
        {
            gst_element_set_state(pipeline, 1);
            foreach (nint item in new[] { sink, valve, level, pipeline }) if (item != 0) gst_object_unref(item);
        }
    }

    private static void Require(bool success, string message)
    {
        if (!success) throw new InvalidDataException("Caption audio check failed, " + message);
    }
}
