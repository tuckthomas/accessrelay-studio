using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.GStreamerNative;
using static XboxColorConversionBenchmark;

// Isolated display experiment. No capture or Vision subscriber is connected
// to the permissive decoders. Compare every candidate against a clean decode
// of the exact same moving-picture bitstream, keyed by media time.
internal static class XboxConcealmentChecks
{
    private const int Lost = 12, Count = 65;
    private static int Index(nint sample) =>
        (int)Math.Round(XboxStatsCollector.PresentationTimestamp(gst_sample_get_buffer(sample)) * 60d / 1e9);

    internal static void Run()
    {
        Initialize();
        var packets = new List<nint>();
        try
        {
            nint sender = Parse($"videotestsrc num-buffers={Count} pattern=ball ! " +
                "video/x-raw,format=I420,width=320,height=192,framerate=60/1 ! " +
                "x264enc threads=1 key-int-max=30 bframes=0 tune=zerolatency option-string=scenecut=0 ! " +
                "rtph264pay pt=96 mtu=120 config-interval=-1 ! identity single-segment=true ! appsink name=rtp sync=false");
            nint sink = gst_bin_get_by_name(sender, "rtp");
            try
            {
                if (gst_element_set_state(sender, 4) == 0) throw new IOException("Cannot start packet fixture.");
                while (gst_app_sink_try_pull_sample(sink, 5_000_000_000) is var sample && sample != 0) packets.Add(sample);
                if (gst_app_sink_is_eos(sink) == 0) throw new IOException("RTP fixture incomplete.");
            }
            finally { gst_element_set_state(sender, 1); gst_object_unref(sink); gst_object_unref(sender); }

            var candidates = packets.Select((p, i) => (i, frame: Index(p))).Where(p => p.frame == Lost).ToArray();
            if (candidates.Length < 3) throw new IOException($"Expected a multi-packet picture, got {candidates.Length}.");
            int drop = candidates[candidates.Length / 2].i;
            var clean = Decode(packets, -1, true, true);
            if (clean.Count != Count) throw new IOException($"Reference decode produced {clean.Count}/{Count} frames.");
            foreach (var wait in new[] { true, false })
            foreach (var discard in new[] { true, false })
            {
                var decoded = Decode(packets, drop, wait, discard);
                var different = decoded.Where(p => !clean[p.Key].AsSpan().SequenceEqual(p.Value)).Select(p => p.Key).ToArray();
                if (different.Any(i => i < Lost || i >= 30) || !decoded.ContainsKey(Count - 1))
                    throw new IOException("Decoder did not match the oracle outside the damaged GOP.");
                if (wait && discard && different.Length != 0)
                    throw new IOException("Strict decoder emitted a damaged frame.");
                int first = decoded.Keys.Where(i => i >= Lost).Min();
                int intact = decoded.Keys.Except(different).Where(i => i >= Lost).Min();
                Console.WriteLine($"wait={wait} discard={discard} output={decoded.Count}/{Count} " +
                    $"first picture +{(first - Lost) * 1000d / 60:F2} ms, first intact +{(intact - Lost) * 1000d / 60:F2} ms " +
                    $"(media time), different pictures={different.Length}");
            }
        }
        finally { foreach (var sample in packets) gst_mini_object_unref(sample); }
    }

    private static Dictionary<int, byte[]> Decode(List<nint> packets, int drop, bool wait, bool discard)
    {
        var frames = new Dictionary<int, byte[]>();
        nint pipeline = Parse("appsrc name=source format=time ! rtpjitterbuffer mode=none latency=15 do-lost=true ! " +
            $"rtph264depay wait-for-keyframe={wait} ! video/x-h264,alignment=au ! h264parse ! " +
            $"d3d12h264dec discard-corrupted-frames={discard} ! video/x-raw(memory:D3D12Memory),format=NV12 ! " +
            "d3d12download ! videoconvert ! video/x-raw,format=BGRA ! appsink name=frames sync=false");
        nint src = gst_bin_get_by_name(pipeline, "source"), sink = gst_bin_get_by_name(pipeline, "frames");
        try
        {
            if (gst_element_set_state(pipeline, 4) == 0) throw new IOException("Cannot start concealment decoder.");
            for (int i = 0; i < packets.Count; i++)
                if (i != drop && gst_app_src_push_sample(src, packets[i]) != 0) throw new IOException("RTP input refused.");
            if (gst_app_src_end_of_stream(src) != 0) throw new IOException("Decoder refused EOS.");
            while (gst_app_sink_try_pull_sample(sink, 5_000_000_000) is var sample && sample != 0)
            {
                try
                {
                    nint b = gst_sample_get_buffer(sample);
                    var pixels = new byte[320 * 192 * 4];
                    if (gst_buffer_get_size(b) != (nuint)pixels.Length ||
                        gst_buffer_extract(b, 0, ref pixels[0], (nuint)pixels.Length) != (nuint)pixels.Length)
                        throw new IOException("Unexpected decoded display layout.");
                    frames.Add(Index(sample), pixels);
                }
                finally { gst_mini_object_unref(sample); }
            }
            if (gst_app_sink_is_eos(sink) == 0) throw new IOException("Concealment decoder timed out.");
            return frames;
        }
        finally
        {
            gst_element_set_state(pipeline, 1);
            gst_object_unref(src); gst_object_unref(sink); gst_object_unref(pipeline);
        }
    }
}
