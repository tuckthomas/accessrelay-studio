using System.Collections.Concurrent;
using AccessRelayStudio.Core;
using System.Diagnostics;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.GStreamerNative;
using static XboxColorConversionBenchmark;

// Same live, clock-paced access units for all adapters. No network, window, audio or input devices.
internal static class XboxDecoderBenchmark
{
    private const int Width = 2560, Height = 1440, Count = 240, Warmup = 60;
    private sealed record Trial(string Decoder, string Memory, string Conversion, bool Rtp = false, bool ReserveSlot = false)
    {
        internal bool Classified => Conversion == XboxObservationConversion.Texture;
        internal string Label => Rtp ? Decoder + (ReserveSlot ? " spare slot" : " original") : Classified ? Decoder + " GPU mask" : Decoder;
        internal readonly List<double> Decode = [], Ready = [];
        internal int Received;
        internal bool CompressedFixture;
    }

    internal static void Run(bool buffering = false)
    {
        Initialize();
        var samples = new List<nint>();
        try
        {
            Encode(samples, buffering);
            const string d12 = "D3D12Memory";
            Trial[] trials = buffering ? [
                new("decodebin", d12, XboxObservationConversion.Texture, Rtp: true),
                new("decodebin", d12, XboxObservationConversion.Texture, Rtp: true, ReserveSlot: true)
            ] : [
                new("decodebin", d12, XboxObservationConversion.Gpu),
                new("d3d12h264dec", d12, XboxObservationConversion.Gpu),
                new("nvh264dec max-display-delay=0", d12, XboxObservationConversion.Gpu),
                new("d3d11h264dec", "D3D11Memory", "d3d11download ! videoconvert"),
                new("decodebin", d12, XboxObservationConversion.Texture)
            ];
            const int rounds = 3;
            for (int round = 0; round < rounds; round++)
                for (int i = 0; i < trials.Length; i++)
                    Replay(trials[(i + round) % trials.Length], samples);
            foreach (var trial in trials)
            {
                Console.WriteLine($"{trial.Label} ({trial.Memory}): {trial.Received}/{rounds * Count} delivered, " +
                    $"decode {Distribution(trial.Decode)}, input to published {Distribution(trial.Ready)}");
            }
        }
        finally { foreach (var sample in samples) gst_mini_object_unref(sample); }
    }

    private sealed class Tap : ICompressedVideoSource
    {
        internal IStreamRecorder? Recorder;
        public void AttachDiagnostics(IStreamRecorder recorder) => Recorder = recorder;
        public void DetachDiagnostics(IStreamRecorder recorder) => Recorder = null;
    }

    internal static void RecordingOverhead(bool exactGpu = false)
    {
        Initialize();
        var samples = new List<nint>();
        var dir = Directory.CreateTempSubdirectory("ars-clips-");
        try
        {
            Encode(samples, false);
            Trial off = new("decodebin", "D3D12Memory", XboxObservationConversion.Texture);
            Trial on = new("decodebin", "D3D12Memory", XboxObservationConversion.Texture);
            Console.WriteLine(exactGpu ? "Testing exact D3D11 clips." : "Testing pre-decode H.264 clips.");
            off.CompressedFixture = on.CompressedFixture = true;
            for (int pass = 0; pass < 4; pass++)
            {
                if (pass % 2 == 0) Replay(off, samples);
                Replay(on, samples, dir.FullName, exactGpu);
                if (pass % 2 == 1) Replay(off, samples);
            }
            foreach (var trial in new[] { off, on })
                Console.WriteLine($"1440p60 recording {(trial == on ? "ON" : "OFF")} input-to-mask {Distribution(trial.Ready)}, " +
                    $"timed skipped {4 * (Count - Warmup) - trial.Ready.Count}/{4 * (Count - Warmup)}");
        }
        finally
        {
            foreach (var sample in samples) gst_mini_object_unref(sample);
            dir.Delete(true);
        }
    }

    private static string Distribution(List<double> times)
    {
        var sorted = times.Order().ToArray();
        double P(double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1];
        return $"n={sorted.Length} p50/p95/p99 {P(.5):F2}/{P(.95):F2}/{P(.99):F2} ms";
    }

    private static void Encode(List<nint> samples, bool buffering)
    {
        string encoder = buffering
            ? "x264enc bitrate=27000 speed-preset=veryfast tune=zerolatency bframes=0 ref=1 key-int-max=60 cabac=true " +
              "option-string=level=5.1:scenecut=0 ! video/x-h264,profile=main"
            : "nvh264enc bitrate=27000 bframes=0 gop-size=60 zerolatency=true";
        nint pipeline = Parse($"videotestsrc pattern=smpte num-buffers={Count} ! " +
            $"video/x-raw,format=NV12,width={Width},height={Height},framerate=60/1,colorimetry=bt709 ! " +
            encoder + " ! h264parse ! " +
            "video/x-h264,stream-format=byte-stream,alignment=au ! identity single-segment=true ! appsink name=fixture sync=false");
        nint sink = gst_bin_get_by_name(pipeline, "fixture");
        try
        {
            if (gst_element_set_state(pipeline, 4) == 0) throw new IOException("NVENC fixture failed to start.");
            while (gst_app_sink_try_pull_sample(sink, 10_000_000_000) is var sample && sample != 0)
                samples.Add(sample);
            if (samples.Count != Count || gst_app_sink_is_eos(sink) == 0) throw new IOException($"Incomplete fixture: {samples.Count} frames.");
            Console.WriteLine($"Encoded {Count} shared H.264 frames at {Width}x{Height}/60. Warmup {Warmup} frames per pass.");
        }
        finally { gst_element_set_state(pipeline, 1); gst_object_unref(sink); gst_object_unref(pipeline); }
    }

    private static void Replay(Trial trial, List<nint> samples, string? recording = null, bool exactGpu = false)
    {
        var tap = new Tap();
        var events = new VisionDiagnosticEvents();
        using var clips = recording == null ? null : new ShotClipRecording(recording, new { fixture = true }, events, null, exactGpu ? null : tap, exactGpu);
        var times = new ConcurrentDictionary<long, (long Start, long End)>();
        int input = 0;
        var observation = new GStreamerH264Headers();
        var ordering = new XboxStatsCollector();
        MessageHandler before = (element, b, _) =>
        {
            long start = Stopwatch.GetTimestamp();
            tap.Recorder?.Offer(b, start, element);
            ordering.Frame(b, false);
            observation.Observe(element, b, trial.ReserveSlot);
            long pts = XboxStatsCollector.PresentationTimestamp(b);
            if (++input > Warmup) times[pts] = (start, 0);
        };
        MessageHandler after = (_, b, _) =>
        {
            ordering.Frame(b, true, observation.Reserved);
            long pts = XboxStatsCollector.PresentationTimestamp(b);
            if (times.TryGetValue(pts, out var pair)) times[pts] = (pair.Start, Stopwatch.GetTimestamp());
        };
        var decoder = trial.Decoder == "decodebin" ? trial.Decoder : trial.Decoder + " discard-corrupted-frames=true";
        string factory = trial.Decoder;
        ElementHandler added = (_, _, element, _) =>
        {
            nint kind = gst_element_get_factory(element);
            if (kind == 0 || !Text(gst_element_factory_get_metadata(kind, "klass")).Contains("Decoder/Video")) return;
            gst_util_set_object_arg(element, "discard-corrupted-frames", "true");
            nint name = gst_object_get_name(kind);
            try { factory = "decodebin/" + Text(name); }
            finally { g_free(name); }
        };
        string caps = trial.Classified ? XboxObservationConversion.TextureCaps : XboxObservationConversion.CpuCaps;
        string transport = trial.Rtp
            ? "rtph264pay ! rtph264depay request-keyframe=true wait-for-keyframe=true ! video/x-h264,alignment=au ! " : "";
        nint pipeline = Parse("appsrc name=source format=time is-live=true ! clocksync sync-to-first=true ! " +
            transport + GStreamerH264Headers.Parser(trial.Rtp || trial.CompressedFixture) + $"identity name=before ! {decoder} ! " +
            $"video/x-raw(memory:{trial.Memory}),format=NV12 ! identity name=after ! tee name=video " +
            "video. ! queue leaky=downstream max-size-buffers=2 max-size-bytes=0 max-size-time=0 ! fakesink sync=false async=false " +
            $"video. ! queue leaky=downstream max-size-buffers=1 ! {trial.Conversion} ! {caps} ! " +
            "appsink name=frames max-buffers=1 drop=true sync=false async=false");
        nint src = gst_bin_get_by_name(pipeline, "source"), sink = gst_bin_get_by_name(pipeline, "frames");
        nint first = gst_bin_get_by_name(pipeline, "before"), last = gst_bin_get_by_name(pipeline, "after");
        using var pool = new LatestFrameBuffer();
        long began = Stopwatch.GetTimestamp(), previous = -1;
        int received = 0, startCount = trial.Ready.Count;
        try
        {
            if (ConnectElement(pipeline, "deep-element-added", added, 0, 0, 0) == 0 ||
                g_signal_connect_data(first, "handoff", before, 0, 0, 0) == 0 ||
                g_signal_connect_data(last, "handoff", after, 0, 0, 0) == 0 || gst_element_set_state(pipeline, 4) == 0)
                throw new IOException("Could not start decoder measurement.");
            foreach (var s in samples)
                if (gst_app_src_push_sample(src, s) != 0) throw new IOException("Decoder input refused a sample.");
            if (gst_app_src_end_of_stream(src) != 0) throw new IOException("Decoder refused EOS.");
            while (gst_app_sink_try_pull_sample(sink, 5_000_000_000) is var sample && sample != 0)
            {
                try
                {
                    nint buffer = gst_sample_get_buffer(sample);
                    long pts = XboxStatsCollector.PresentationTimestamp(buffer);
                    if (pts <= previous) throw new IOException("Non-monotonic or missing decoder timestamp.");
                    previous = pts;
                    bool timed = times.TryGetValue(pts, out var pair);
                    if (trial.Classified)
                        pool.PublishMapped(buffer, 0, Width, Height, pair.End, ++received, 1, scan: Scan, sourcePtsNs: pts);
                    else Publish(pool, buffer, pair.End, ++received, Width, Height);
                    if (!pool.TryAcquireLatest(out var frame) || frame is null) throw new IOException("Frame publication failed.");
                    using (frame)
                    {
                        if (received == 90) events.Press(1, new(frame.CaptureTicks, 0, 0, 0, 0));
                        clips?.Capture(frame, Stopwatch.GetTimestamp(), 0, null, null, null, default, null, true, false, false, null);
                        if (frame.OptionalReadbackBytes != 0) throw new IOException("Synchronous diagnostic GPU readback.");
                        if (timed && pair.End > pair.Start) trial.Ready.Add(Stopwatch.GetElapsedTime(pair.Start).TotalMilliseconds);
                    }
                }
                finally { gst_mini_object_unref(sample); }
            }
            if (clips != null)
            {
                clips.Stop();
                clips.Completion.GetAwaiter().GetResult();
                if (clips.Snapshot is not { Failed: false, SavedClips: 1, StoredFrames: > 120, DroppedFrames: 0 })
                    throw new IOException($"Clip timing or mux failed: {clips.Snapshot}");
                using var report = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(clips.DirectoryPath, "shot-00001.json")));
                if (report.RootElement.GetProperty("frames").EnumerateArray().Any(f => f.GetProperty("copyMs").GetDouble() != 0))
                    throw new IOException("Synchronous shot copies detected.");
            }
            int decoded = times.Values.Count(p => p.End > p.Start);
            if (gst_app_sink_is_eos(sink) == 0 || decoded != Count - Warmup || trial.Ready.Count == startCount ||
                Stopwatch.GetElapsedTime(began).TotalSeconds < 3.8)
                throw new IOException($"{trial.Decoder}: bad cadence or incomplete PTS pairs ({decoded} timed, {received} frames).");
            foreach (var pair in times.Values) trial.Decode.Add(Stopwatch.GetElapsedTime(pair.Start, pair.End).TotalMilliseconds);
            trial.Received += received;
            var interval = ordering.TakeVideoInterval();
            Console.WriteLine($"{observation.Description}, {interval.Buffering}, recovered {ordering.RecoveredVideoDelayMs:F1} ms");
            if (trial.Rtp && (!observation.Description.Contains("max_num_reorder_frames=0, max_dec_frame_buffering=1") ||
                observation.Reserved != trial.ReserveSlot || interval.Unmatched != 0))
                throw new IOException("The offline stream did not exercise the requested buffer layout.");
            Console.WriteLine($"{factory} {trial.Label}: {received}/{Count} in {Stopwatch.GetElapsedTime(began).TotalSeconds:F2}s");
        }
        finally
        {
            gst_element_set_state(pipeline, 1);
            foreach (var item in new[] { first, last, src, sink, pipeline }) gst_object_unref(item);
            GC.KeepAlive(before); GC.KeepAlive(after); GC.KeepAlive(added);
        }
    }

    private static ulong Scan(ref ICapturedFrameSurface? surface, nint buffer, int width, int height) =>
        D3D11ClassifiedSurface.Scan(ref surface, buffer, width, height, new(120, 25, 100, 40, 148, 22, 115, 85, 65, 0, 60));
}
