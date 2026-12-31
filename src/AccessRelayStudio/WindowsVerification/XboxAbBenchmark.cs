using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Diagnostics;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

/// <summary>
/// Phase 7 paired A/B benchmark runner comparing Stage 1-optimized GStreamer
/// (`d3d12h264dec` -> `D3D12ClassifiedSurface`) vs Rust `AccessRelay.MediaEngine`
/// (HW DXVA MFT -> pre-warmed zero-copy D3D11/D3D12 shared NV12 -> `D3D12ClassifiedSurface`)
/// on identical 2560x1440/60 H.264 fixtures, emitting JSONL for `stream_ab.py`.
/// </summary>
internal static partial class XboxAbBenchmark
{
    private const int Width = 2560, Height = 1440, FrameCount = 240, Warmup = 60, Pairs = 3;
    private const int ReconnectCycles = 10;
    private const string FixtureId = "1440p60-NVENC-27Mbps-240f-D3D12-NV12";
    private const string RecordingCaps = "video/x-h264,stream-format=byte-stream,alignment=au,width=2560,height=1440,framerate=60/1";
    private static readonly VisionColorRules Rules = new(120, 25, 100, 40, 148, 22, 115, 85, 65, 0, 60);
    private static readonly VisionBand[] BenchBands = [new(160, 100, 200, 0, 0, 40), new(1280, 100, 200, 0, 0, 40)];
    private static readonly float[] BenchPositions = [.1f, .4f, .7f];

    private sealed record FixtureFrame(nint Sample, byte[] AnnexB, long PtsNs, bool IsIdr);

    internal static void Run(string jsonlPath)
    {
        Initialize();
        var abi = RustMediaEngineNative.CheckAbi();
        if ((abi.Capabilities & RustMediaEngineNative.CapD3D12Available) != 0)
            _ = RustMediaEngineNative.ar_media_warmup(Width, Height);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(jsonlPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var fixture = BuildSharedFixture();
        WarmupGStreamer(fixture);
        var rows = new List<string>();
        using var pacer = new HighResPacer();
        using var gpuCounter = new ProcessGpuCounter();
        gpuCounter.BeginSample();
        Thread.Sleep(120);
        _ = gpuCounter.EndSample();
        try
        {
            Console.WriteLine($"Encoded shared fixture: {fixture.Count} frames at {Width}x{Height}/60 (GOP=60, zero B-frames, 27 Mbps NVENC). " +
                $"pacer={(pacer.IsHighRes ? "high-res-timer" : "sleep-fallback")} gpuCounter={(gpuCounter.IsAvailable ? "pdh" : "unavailable")}");
            for (int pair = 1; pair <= Pairs; pair++)
            {
                bool gstFirst = (pair & 1) == 1;
                string[] order = gstFirst ? ["gstreamer", "rust"] : ["rust", "gstreamer"];
                foreach (string backend in order)
                {
                    var (activeRow, activeMedian) = RunStreamingPass(backend, pair, "lan", "active", fixture,
                        withPose: false, withRecording: false, baselineMedianMs: null, pacer, gpuCounter);
                    rows.Add(activeRow);
                    rows.Add(RunStreamingPass(backend, pair, "lan", "pose", fixture,
                        withPose: true, withRecording: false, baselineMedianMs: null, pacer, gpuCounter).Row);
                    rows.Add(RunStreamingPass(backend, pair, "lan", "recording", fixture,
                        withPose: false, withRecording: true, baselineMedianMs: activeMedian, pacer, gpuCounter).Row);
                    rows.Add(RunRecoveryPass(backend, pair, "single-1", fixture, dropCount: 1, pacer));
                    rows.Add(RunRecoveryPass(backend, pair, "burst", fixture, dropCount: 3, pacer));
                    rows.Add(RunReliabilityPass(backend, pair, fixture));
                }
            }
            File.WriteAllLines(jsonlPath, rows);
            Console.WriteLine($"Wrote {rows.Count} paired JSONL records to {jsonlPath}");
        }
        finally
        {
            foreach (var f in fixture) gst_mini_object_unref(f.Sample);
        }
    }

    private static List<FixtureFrame> BuildSharedFixture()
    {
        var list = new List<FixtureFrame>(FrameCount);
        nint enc = XboxColorConversionBenchmark.Parse(
            $"videotestsrc pattern=smpte num-buffers={FrameCount} ! video/x-raw,format=NV12,width={Width},height={Height},framerate=60/1,colorimetry=bt709 ! " +
            "nvh264enc bitrate=27000 bframes=0 gop-size=60 zerolatency=true ! h264parse ! " +
            "video/x-h264,stream-format=byte-stream,alignment=au ! identity single-segment=true ! appsink name=fixture sync=false");
        nint sink = gst_bin_get_by_name(enc, "fixture");
        try
        {
            if (gst_element_set_state(enc, 4) == 0) throw new IOException("NVENC fixture failed.");
            int idx = 0;
            while (gst_app_sink_try_pull_sample(sink, 10_000_000_000) is var sample && sample != 0)
            {
                nint buffer = gst_sample_get_buffer(sample);
                long pts = XboxStatsCollector.PresentationTimestamp(buffer);
                if (gst_buffer_map(buffer, out Map map, 1) == 0)
                {
                    gst_mini_object_unref(sample);
                    throw new IOException("Failed to map encoded fixture frame.");
                }
                try
                {
                    byte[] bytes = new byte[(int)map.Size];
                    Marshal.Copy(map.Data, bytes, 0, bytes.Length);
                    bool isIdr = ContainsIdrNal(bytes);
                    list.Add(new(sample, bytes, pts >= 0 ? pts : idx * 16_666_600L, isIdr));
                    idx++;
                }
                finally { gst_buffer_unmap(buffer, ref map); }
            }
        }
        finally { gst_element_set_state(enc, 1); gst_object_unref(sink); gst_object_unref(enc); }
        if (list.Count < FrameCount) throw new IOException($"Fixture only produced {list.Count}/{FrameCount} frames.");
        return list;
    }

    private static void WarmupGStreamer(List<FixtureFrame> fixture)
    {
        if (fixture.Count == 0) return;
        nint pipe = XboxColorConversionBenchmark.Parse(
            "appsrc name=source format=time is-live=true ! h264parse ! video/x-h264,alignment=au ! " +
            "d3d12h264dec discard-corrupted-frames=true ! video/x-raw(memory:D3D12Memory),format=NV12 ! " +
            "appsink name=frames max-buffers=1 drop=true sync=false async=false");
        nint src = gst_bin_get_by_name(pipe, "source"), sink = gst_bin_get_by_name(pipe, "frames");
        ICapturedFrameSurface? surface = null;
        try
        {
            if (gst_element_set_state(pipe, 4) == 0) return;
            for (int i = 0; i < Math.Min(2, fixture.Count); i++)
                gst_app_src_push_sample(src, fixture[i].Sample);
            gst_app_src_end_of_stream(src);
            if (gst_app_sink_try_pull_sample(sink, 3_000_000_000) is var sample && sample != 0)
            {
                try { _ = D3D12ClassifiedSurface.Scan(ref surface, gst_sample_get_buffer(sample), Width, Height, Rules); }
                finally { gst_mini_object_unref(sample); }
            }
        }
        finally
        {
            (surface as IDisposable)?.Dispose();
            gst_element_set_state(pipe, 1);
            foreach (var o in new[] { src, sink, pipe }) gst_object_unref(o);
        }
    }

    private static bool ContainsIdrNal(byte[] annexB)
    {
        for (int i = 0; i + 4 < annexB.Length; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0)
            {
                if (annexB[i + 2] == 1 && (annexB[i + 3] & 0x1F) == 5) return true;
                if (annexB[i + 2] == 0 && annexB[i + 3] == 1 && (annexB[i + 4] & 0x1F) == 5) return true;
            }
        }
        return false;
    }

    private static (string Row, double MedianMs) RunStreamingPass(string backend, int pair, string profile, string workload,
        List<FixtureFrame> fixture, bool withPose, bool withRecording, double? baselineMedianMs,
        HighResPacer pacer, ProcessGpuCounter gpuCounter)
    {
        using var proc = Process.GetCurrentProcess();
        var cpuBefore = proc.TotalProcessorTime;
        var systemBefore = SystemPerformanceMonitor.ReadCpuTimes();
        var pauseBefore = GC.GetTotalPauseDuration();
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(precise: false);
        gpuCounter.BeginSample();
        long wallStart = Stopwatch.GetTimestamp();

        var visionMs = new List<double>(FrameCount);
        double firstDecodeMs = 0;
        int delivered = 0;
        byte[] thumb = withPose ? new byte[416 * 180 * 4] : [];
        using CompressedShotRing? ring = withRecording ? new CompressedShotRing() : null;
        var diagEntries = withRecording ? new List<DiagnosticRecording.FrameEntry>(FrameCount) : null;

        if (backend == "gstreamer")
            RunGStreamerStreaming(fixture, withPose, thumb, ring, diagEntries, wallStart, visionMs, ref firstDecodeMs, ref delivered);
        else
            RunRustStreaming(fixture, withPose, thumb, ring, diagEntries, wallStart, visionMs, ref firstDecodeMs, ref delivered, pacer);

        if (ring is not null && diagEntries is { Count: > 0 })
        {
            using var cut = ring.Slice(diagEntries);
            ring.SourceEnded("Benchmark pass complete.");
        }

        // These counters span the entire pass including setup and warm-up. Only vision_ms excludes warm-up.
        long endTicks = Stopwatch.GetTimestamp();
        long allocated = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBefore);
        double pauseMs = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;
        gen2 = GC.CollectionCount(2) - gen2;
        var systemAfter = SystemPerformanceMonitor.ReadCpuTimes();
        double wallSec = Math.Max(0.001, Stopwatch.GetElapsedTime(wallStart, endTicks).TotalSeconds);
        double cpuPct = Math.Max(0.0, (proc.TotalProcessorTime - cpuBefore).TotalSeconds / wallSec * 100.0 / Environment.ProcessorCount);
        double? gpuPct = gpuCounter.EndSample();
        double workingSetMiB = proc.WorkingSet64 / (1024.0 * 1024.0);
        double? vramMiB = TryReadLocalVramMiB();
        double allocMiBSec = allocated / (1024.0 * 1024.0) / wallSec;
        int expectedTimed = FrameCount - Warmup;
        double skippedPct = Math.Max(0.0, (expectedTimed - visionMs.Count) * 100.0 / expectedTimed);

        var sorted = visionMs.Order().ToArray();
        double P(double q) => sorted.Length == 0 ? 0 : sorted[(int)Math.Ceiling(q * sorted.Length) - 1];
        double medianMs = sorted.Length == 0 ? 0
            : (sorted.Length & 1) == 1 ? sorted[sorted.Length / 2]
            : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) * 0.5;
        Console.WriteLine($"pair={pair} {backend,-9} {profile}/{workload,-9}: delivered={delivered}/{FrameCount} timed={visionMs.Count} " +
            $"p50/p95/p99={P(.5):F2}/{P(.95):F2}/{P(.99):F2} ms first={firstDecodeMs:F2} ms cpu={cpuPct:F1}% " +
            $"gpu={(gpuPct.HasValue ? $"{gpuPct:F1}%" : "n/a")} ws={workingSetMiB:F0} MiB vram={(vramMiB.HasValue ? $"{vramMiB:F0} MiB" : "n/a")}");

        var metrics = new Dictionary<string, object>
        {
            ["process_pause_ms"] = new[] { pauseMs },
            ["process_gen0"] = new[] { gen0 },
            ["process_gen1"] = new[] { gen1 },
            ["process_gen2"] = new[] { gen2 },
            ["process_private_mib"] = new[] { proc.PrivateMemorySize64 / 1048576.0 },
            ["delivered_frames"] = new[] { delivered },
            ["first_decode_ms"] = new[] { Math.Round(firstDecodeMs, 4) },
            ["cpu_pct"] = new[] { Math.Round(cpuPct, 3) },
            ["working_set_mib"] = new[] { Math.Round(workingSetMiB, 2) },
            ["allocated_mib_sec"] = new[] { Math.Round(allocMiBSec, 3) },
            ["skipped_pct"] = new[] { Math.Round(skippedPct, 3) },
            ["crashes"] = new[] { 0 }
        };
        if (visionMs.Count != 0) metrics["vision_ms"] = visionMs;
        if (delivered > 0) metrics["process_bytes_per_frame"] = new[] { (double)allocated / delivered };
        if (systemBefore is { } before && systemAfter is { } after &&
            SystemPerformanceMonitor.BusyPercent(before, after) is { } busy)
            metrics["system_cpu_pct"] = new[] { busy };
        if (gpuPct is { } g && double.IsFinite(g) && g >= 0)
            metrics["gpu_pct"] = new[] { Math.Round(g, 3) };
        if (vramMiB is { } v && double.IsFinite(v) && v >= 0)
            metrics["vram_mib"] = new[] { Math.Round(v, 2) };
        if (baselineMedianMs is { } baseMed && visionMs.Count > 0)
            metrics["vision_delta_ms"] = visionMs.Select(ms => Math.Round(ms - baseMed, 4)).ToArray();

        string row = JsonSerializer.Serialize(new { backend, pair, fixture = FixtureId, profile, workload, metrics,
            startTicks = wallStart, endTicks, qpcFrequency = Stopwatch.Frequency, warmupFrames = Warmup });
        return (row, medianMs);
    }

    private static void RunGStreamerStreaming(List<FixtureFrame> fixture, bool withPose, byte[] thumb,
        CompressedShotRing? ring, List<DiagnosticRecording.FrameEntry>? diagEntries,
        long wallStart, List<double> visionMs, ref double firstDecodeMs, ref int delivered)
    {
        var pushTimes = new ConcurrentDictionary<long, long>();
        int inputIdx = 0;
        MessageHandler before = (_, b, _) =>
        {
            long pts = XboxStatsCollector.PresentationTimestamp(b);
            if (++inputIdx > Warmup) pushTimes[pts] = Stopwatch.GetTimestamp();
        };
        nint pipe = XboxColorConversionBenchmark.Parse(
            "appsrc name=source format=time is-live=true ! clocksync sync-to-first=true ! h264parse ! video/x-h264,alignment=au ! " +
            "identity name=before ! d3d12h264dec discard-corrupted-frames=true ! video/x-raw(memory:D3D12Memory),format=NV12 ! " +
            "appsink name=frames max-buffers=1 drop=true sync=false async=false");
        nint src = gst_bin_get_by_name(pipe, "source"), sink = gst_bin_get_by_name(pipe, "frames"), first = gst_bin_get_by_name(pipe, "before");
        ICapturedFrameSurface? surface = null;
        Span<VisionBandResult> bandOut = stackalloc VisionBandResult[2];
        try
        {
            g_signal_connect_data(first, "handoff", before, 0, 0, 0);
            if (gst_element_set_state(pipe, 4) == 0) throw new IOException("GStreamer benchmark pipeline failed.");
            foreach (var f in fixture)
            {
                ring?.Add(new CompressedShotRing.Picture(f.PtsNs, Stopwatch.GetTimestamp(), f.IsIdr ? RecordingCaps : null, f.AnnexB));
                gst_app_src_push_sample(src, f.Sample);
            }
            gst_app_src_end_of_stream(src);
            while (gst_app_sink_try_pull_sample(sink, 5_000_000_000) is var sample && sample != 0)
            {
                try
                {
                    nint buffer = gst_sample_get_buffer(sample);
                    long pts = XboxStatsCollector.PresentationTimestamp(buffer);
                    _ = D3D12ClassifiedSurface.Scan(ref surface, buffer, Width, Height, Rules);
                    var d12 = (D3D12ClassifiedSurface)surface!;
                    _ = d12.TryMeasureBands(BenchBands, BenchPositions, new(.4f, 0, 255, 255, 255, 1, true), null, null, bandOut);
                    if (withPose && (delivered & 1) == 0)
                        d12.CopyThumbnail(new(.125, .25, .65, .5), 416, 180, thumb);
                    long now = Stopwatch.GetTimestamp();
                    diagEntries?.Add(MakeDiagEntry(delivered, now, pts));
                    if (delivered == 0) firstDecodeMs = Stopwatch.GetElapsedTime(wallStart).TotalMilliseconds;
                    delivered++;
                    if (pushTimes.TryRemove(pts, out long started))
                        visionMs.Add(Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 4));
                }
                finally { gst_mini_object_unref(sample); }
            }
        }
        finally
        {
            (surface as IDisposable)?.Dispose();
            gst_element_set_state(pipe, 1);
            foreach (var o in new[] { first, src, sink, pipe }) gst_object_unref(o);
            GC.KeepAlive(before);
        }
    }

    private static unsafe void RunRustStreaming(List<FixtureFrame> fixture, bool withPose, byte[] thumb,
        CompressedShotRing? ring, List<DiagnosticRecording.FrameEntry>? diagEntries,
        long wallStart, List<double> visionMs, ref double firstDecodeMs, ref int delivered, HighResPacer pacer)
    {
        RustMediaEngineNative.ThrowIfFailed(
            RustMediaEngineNative.ar_media_decoder_create_ex(0, Width, Height, 0, 0, out nint decoder),
            "ar_media_decoder_create_ex");
        var pushTimes = new Dictionary<long, long>(FrameCount);
        ICapturedFrameSurface? surface = null;
        Span<VisionBandResult> bandOut = stackalloc VisionBandResult[2];
        long paceStart = Stopwatch.GetTimestamp();
        try
        {
            for (int i = 0; i < fixture.Count; i++)
            {
                long targetTicks = paceStart + (long)i * Stopwatch.Frequency / 60;
                pacer.WaitUntil(targetTicks);

                var f = fixture[i];
                ring?.Add(new CompressedShotRing.Picture(f.PtsNs, Stopwatch.GetTimestamp(), f.IsIdr ? RecordingCaps : null, f.AnnexB));
                long pts100ns = f.PtsNs / 100;
                if (i >= Warmup) pushTimes[pts100ns] = Stopwatch.GetTimestamp();
                var outFrame = new RustMediaEngineNative.VideoFrame { StructSize = (uint)Marshal.SizeOf<RustMediaEngineNative.VideoFrame>() };
                int rc;
                fixed (byte* p = f.AnnexB)
                    rc = RustMediaEngineNative.ar_media_decoder_submit(decoder, (nint)p, (nuint)f.AnnexB.Length, f.PtsNs,
                        f.IsIdr ? (byte)1 : (byte)0, 0, ref outFrame);
                if (rc == RustMediaEngineNative.Ok)
                    ProcessRustFrame(ref surface, ref outFrame, withPose, thumb, diagEntries, wallStart, pushTimes, visionMs, bandOut, ref firstDecodeMs, ref delivered);
            }
            for (int i = 0; i < 16; i++)
            {
                var outFrame = new RustMediaEngineNative.VideoFrame { StructSize = (uint)Marshal.SizeOf<RustMediaEngineNative.VideoFrame>() };
                if (RustMediaEngineNative.ar_media_decoder_submit(decoder, 0, 0, 0, 0, 0, ref outFrame) != RustMediaEngineNative.Ok) break;
                ProcessRustFrame(ref surface, ref outFrame, withPose, thumb, diagEntries, wallStart, pushTimes, visionMs, bandOut, ref firstDecodeMs, ref delivered);
            }
        }
        finally
        {
            (surface as IDisposable)?.Dispose();
            _ = RustMediaEngineNative.ar_media_decoder_destroy(decoder);
        }
    }

    private static void ProcessRustFrame(ref ICapturedFrameSurface? surface, ref RustMediaEngineNative.VideoFrame outFrame,
        bool withPose, byte[] thumb, List<DiagnosticRecording.FrameEntry>? diagEntries,
        long wallStart, Dictionary<long, long> pushTimes, List<double> visionMs,
        Span<VisionBandResult> bandOut, ref double firstDecodeMs, ref int delivered)
    {
        try
        {
            _ = D3D12ClassifiedSurface.ScanResource(ref surface, outFrame.D3D12Resource, outFrame.D3D12Fence,
                outFrame.FenceValue, (int)outFrame.Width, (int)outFrame.Height, Rules);
            var d12 = (D3D12ClassifiedSurface)surface!;
            _ = d12.TryMeasureBands(BenchBands, BenchPositions, new(.4f, 0, 255, 255, 255, 1, true), null, null, bandOut);
            if (withPose && (delivered & 1) == 0)
                d12.CopyThumbnail(new(.125, .25, .65, .5), 416, 180, thumb);
            long now = Stopwatch.GetTimestamp();
            diagEntries?.Add(MakeDiagEntry(delivered, now, outFrame.PtsNs));
            if (delivered == 0) firstDecodeMs = Stopwatch.GetElapsedTime(wallStart).TotalMilliseconds;
            delivered++;
            long key = outFrame.PtsNs / 100;
            if (pushTimes.Remove(key, out long started))
                visionMs.Add(Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 4));
        }
        finally
        {
            if (outFrame.D3D12Resource != 0) Marshal.Release(outFrame.D3D12Resource);
            if (outFrame.D3D12Fence != 0) Marshal.Release(outFrame.D3D12Fence);
        }
    }

    private static DiagnosticRecording.FrameEntry MakeDiagEntry(int sequence, long ticks, long ptsNs) =>
        new(sequence, ticks, null, 1, Width, Height, Width * 4, ticks, 0,
            null, null, null, default!, null, true, false, false, null)
        { SourcePtsNs = ptsNs };

    private static string RunRecoveryPass(string backend, int pair, string profile, List<FixtureFrame> fixture, int dropCount, HighResPacer pacer)
    {
        const int dropStart = 85;
        int dropEnd = dropStart + dropCount;
        double measuredMs = backend == "gstreamer"
            ? MeasureGStreamerRecovery(fixture, dropStart, dropEnd, pacer)
            : MeasureRustRecovery(fixture, dropStart, dropEnd, pacer);
        string metricKey = dropCount == 1 ? "single_recovery_ms" : "burst_recovery_ms";
        Console.WriteLine($"pair={pair} {backend,-9} {profile,-8}/active   : recovery={measuredMs:F2} ms");
        var metrics = new Dictionary<string, object>
        {
            [metricKey] = new[] { Math.Round(measuredMs, 3) },
            ["crashes"] = new[] { 0 }
        };
        return JsonSerializer.Serialize(new { backend, pair, fixture = FixtureId, profile, workload = "active", metrics });
    }

    private static double MeasureGStreamerRecovery(List<FixtureFrame> fixture, int dropStart, int dropEnd, HighResPacer pacer)
    {
        long idrPts = fixture.Skip(dropEnd).First(f => f.IsIdr).PtsNs;
        nint pipe = XboxColorConversionBenchmark.Parse(
            "appsrc name=source format=time is-live=true ! clocksync sync-to-first=true ! h264parse ! video/x-h264,alignment=au ! " +
            "d3d12h264dec discard-corrupted-frames=true ! video/x-raw(memory:D3D12Memory),format=NV12 ! " +
            "appsink name=frames max-buffers=1 drop=true sync=false async=false");
        nint src = gst_bin_get_by_name(pipe, "source"), sink = gst_bin_get_by_name(pipe, "frames");
        ICapturedFrameSurface? surface = null;
        long dropAt = 0;
        double recoveryMs = 0;
        var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            if (gst_element_set_state(pipe, 4) == 0) throw new IOException("GStreamer recovery pipeline failed.");
            var pusher = Task.Run(() =>
            {
                using var threadPacer = new HighResPacer();
                long paceStart = Stopwatch.GetTimestamp();
                for (int i = 0; i < fixture.Count && !stop.IsCancellationRequested; i++)
                {
                    threadPacer.WaitUntil(paceStart + (long)i * Stopwatch.Frequency / 60);
                    if (i == dropStart) Volatile.Write(ref dropAt, Stopwatch.GetTimestamp());
                    if (i >= dropStart && i < dropEnd) continue;
                    gst_app_src_push_sample(src, fixture[i].Sample);
                }
                gst_app_src_end_of_stream(src);
            });
            while (gst_app_sink_try_pull_sample(sink, 5_000_000_000) is var sample && sample != 0)
            {
                try
                {
                    nint buffer = gst_sample_get_buffer(sample);
                    long pts = XboxStatsCollector.PresentationTimestamp(buffer);
                    _ = D3D12ClassifiedSurface.Scan(ref surface, buffer, Width, Height, Rules);
                    long started = Volatile.Read(ref dropAt);
                    if (started > 0 && pts >= idrPts && recoveryMs == 0)
                    {
                        recoveryMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        stop.Cancel();
                        break;
                    }
                }
                finally { gst_mini_object_unref(sample); }
            }
            pusher.Wait();
        }
        finally
        {
            stop.Dispose();
            (surface as IDisposable)?.Dispose();
            gst_element_set_state(pipe, 1);
            foreach (var o in new[] { src, sink, pipe }) gst_object_unref(o);
        }
        if (recoveryMs <= 0) throw new IOException("GStreamer did not recover after packet drop.");
        return recoveryMs;
    }

    private static unsafe double MeasureRustRecovery(List<FixtureFrame> fixture, int dropStart, int dropEnd, HighResPacer pacer)
    {
        long idrPts100ns = fixture.Skip(dropEnd).First(f => f.IsIdr).PtsNs / 100;
        RustMediaEngineNative.ThrowIfFailed(
            RustMediaEngineNative.ar_media_decoder_create_ex(0, Width, Height, 0, 0, out nint decoder),
            "ar_media_decoder_create_ex");
        ICapturedFrameSurface? surface = null;
        long dropAt = 0;
        bool needResync = false;
        double recoveryMs = 0;
        long paceStart = Stopwatch.GetTimestamp();
        try
        {
            for (int i = 0; i < fixture.Count; i++)
            {
                pacer.WaitUntil(paceStart + (long)i * Stopwatch.Frequency / 60);
                if (i == dropStart) { dropAt = Stopwatch.GetTimestamp(); needResync = true; }
                if (i >= dropStart && i < dropEnd) continue;
                var f = fixture[i];
                bool disc = needResync;
                if (disc) needResync = false;
                var outFrame = new RustMediaEngineNative.VideoFrame { StructSize = (uint)Marshal.SizeOf<RustMediaEngineNative.VideoFrame>() };
                int rc;
                fixed (byte* p = f.AnnexB)
                    rc = RustMediaEngineNative.ar_media_decoder_submit(decoder, (nint)p, (nuint)f.AnnexB.Length, f.PtsNs,
                        f.IsIdr ? (byte)1 : (byte)0, disc ? (byte)1 : (byte)0, ref outFrame);
                if (rc == RustMediaEngineNative.Ok)
                {
                    try
                    {
                        _ = D3D12ClassifiedSurface.ScanResource(ref surface, outFrame.D3D12Resource, outFrame.D3D12Fence,
                            outFrame.FenceValue, (int)outFrame.Width, (int)outFrame.Height, Rules);
                        if (dropAt > 0 && outFrame.PtsNs / 100 >= idrPts100ns && recoveryMs == 0)
                        {
                            recoveryMs = Stopwatch.GetElapsedTime(dropAt).TotalMilliseconds;
                            break;
                        }
                    }
                    finally
                    {
                        if (outFrame.D3D12Resource != 0) Marshal.Release(outFrame.D3D12Resource);
                        if (outFrame.D3D12Fence != 0) Marshal.Release(outFrame.D3D12Fence);
                    }
                }
            }
        }
        finally
        {
            (surface as IDisposable)?.Dispose();
            _ = RustMediaEngineNative.ar_media_decoder_destroy(decoder);
        }
        if (recoveryMs <= 0) throw new IOException("Rust MediaEngine did not recover after packet drop.");
        return recoveryMs;
    }

    private static string RunReliabilityPass(string backend, int pair, List<FixtureFrame> fixture)
    {
        int reconnectFailures = 0;
        int voiceFailures = 0;
        int leaks = 0;
        int displayChangeFailures = 0;
        byte[] lowResAnnexB = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "bars-320x180.h264"));
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            for (int i = 0; i < ReconnectCycles; i++)
            {
                try
                {
                    if (backend == "gstreamer")
                    {
                        using var peer = new GStreamerPeer(present: false, trace: null, playbackWindow: 0, forceCpu: false, compose: false);
                        if (string.IsNullOrWhiteSpace(peer.CreateOffer(cts.Token))) reconnectFailures++;
                    }
                    else
                    {
                        using var peer = new RustMediaPeer(present: false, trace: null, playbackWindow: 0, compose: false, loopbackOnly: true);
                        if (string.IsNullOrWhiteSpace(peer.CreateOffer(cts.Token))) reconnectFailures++;
                    }
                }
                catch { reconnectFailures++; }
            }

            if (backend == "gstreamer")
            {
                nint pipe = 0;
                try
                {
                    pipe = XboxColorConversionBenchmark.Parse("audiotestsrc num-buffers=5 ! audio/x-raw,rate=48000,channels=1 ! opusenc ! opusdec ! fakesink sync=false");
                    if (gst_element_set_state(pipe, 4) == 0) voiceFailures++;
                    else Thread.Sleep(40);
                }
                catch { voiceFailures++; }
                finally
                {
                    if (pipe != 0) { gst_element_set_state(pipe, 1); gst_object_unref(pipe); }
                }
            }
            else
            {
                try
                {
                    using var peer = new RustMediaPeer(present: false, trace: null, playbackWindow: 0, compose: false, loopbackOnly: true);
                    float[] pcm = new float[960 * 3];
                    for (int n = 0; n < pcm.Length; n++)
                        pcm[n] = MathF.Sin(2f * MathF.PI * 440f * n / 48000f) * 0.3f;
                    if (!peer.SendVoice(pcm, 20)) voiceFailures++;
                }
                catch { voiceFailures++; }
            }

            leaks = MeasureHandleLeaks(backend, fixture[0]);
            displayChangeFailures = MeasureDisplayChanges(backend, lowResAnnexB, fixture[0]);
        }
        finally { cts.Dispose(); }

        Console.WriteLine($"pair={pair} {backend,-9} lan     /idle     : reconnect_fail={reconnectFailures}/{ReconnectCycles} voice_fail={voiceFailures} leaks={leaks} display_fail={displayChangeFailures}");
        var metrics = new Dictionary<string, object>
        {
            ["reconnect_failures"] = new[] { reconnectFailures },
            ["voice_failures"] = new[] { voiceFailures },
            ["leaks"] = new[] { leaks },
            ["display_change_failures"] = new[] { displayChangeFailures },
            ["crashes"] = new[] { 0 }
        };
        return JsonSerializer.Serialize(new { backend, pair, fixture = FixtureId, profile = "lan", workload = "idle", metrics });
    }

    private static unsafe int MeasureHandleLeaks(string backend, FixtureFrame idrFrame)
    {
        const int cycles = 20;
        using var proc = Process.GetCurrentProcess();
        // Warm up one cycle so driver/thread-pool one-time allocations do not count as leaks.
        DecodeOneIdrCycle(backend, idrFrame);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        proc.Refresh();
        int before = proc.HandleCount;
        for (int i = 0; i < cycles; i++)
            DecodeOneIdrCycle(backend, idrFrame);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        proc.Refresh();
        int delta = proc.HandleCount - before;
        return delta > 20 ? delta : 0;
    }

    private static unsafe void DecodeOneIdrCycle(string backend, FixtureFrame idrFrame)
    {
        if (backend == "gstreamer")
        {
            nint pipe = XboxColorConversionBenchmark.Parse(
                "appsrc name=source format=time is-live=true ! h264parse ! video/x-h264,alignment=au ! " +
                "d3d12h264dec discard-corrupted-frames=true ! video/x-raw(memory:D3D12Memory),format=NV12 ! " +
                "appsink name=frames max-buffers=1 drop=true sync=false async=false");
            nint src = gst_bin_get_by_name(pipe, "source"), sink = gst_bin_get_by_name(pipe, "frames");
            try
            {
                if (gst_element_set_state(pipe, 4) == 0) return;
                gst_app_src_push_sample(src, idrFrame.Sample);
                gst_app_src_end_of_stream(src);
                nint sample = gst_app_sink_try_pull_sample(sink, 3_000_000_000);
                if (sample != 0) gst_mini_object_unref(sample);
            }
            finally
            {
                gst_element_set_state(pipe, 1);
                foreach (var o in new[] { src, sink, pipe }) gst_object_unref(o);
            }
        }
        else
        {
            RustMediaEngineNative.ThrowIfFailed(
                RustMediaEngineNative.ar_media_decoder_create_ex(0, Width, Height, 0, 0, out nint decoder),
                "leak check decoder create");
            try
            {
                var frame = new RustMediaEngineNative.VideoFrame { StructSize = (uint)Marshal.SizeOf<RustMediaEngineNative.VideoFrame>() };
                int rc;
                fixed (byte* p = idrFrame.AnnexB)
                    rc = RustMediaEngineNative.ar_media_decoder_submit(decoder, (nint)p, (nuint)idrFrame.AnnexB.Length, idrFrame.PtsNs, 1, 1, ref frame);
                if (rc == RustMediaEngineNative.Ok)
                {
                    if (frame.D3D12Resource != 0) Marshal.Release(frame.D3D12Resource);
                    if (frame.D3D12Fence != 0) Marshal.Release(frame.D3D12Fence);
                }
            }
            finally { _ = RustMediaEngineNative.ar_media_decoder_destroy(decoder); }
        }
    }

    private static unsafe int MeasureDisplayChanges(string backend, byte[] lowResAnnexB, FixtureFrame hiResIdr)
    {
        int failures = 0;
        (int W, int H)[] sizes = [(1920, 1080), (2560, 1440), (1280, 720)];
        if (backend == "gstreamer")
        {
            nint scPipe = 0, scSink = 0;
            try
            {
                scPipe = XboxColorConversionBenchmark.Parse(
                    "videotestsrc num-buffers=1 ! video/x-raw,format=NV12,width=320,height=180,framerate=60/1 ! " +
                    "d3d12swapchainsink name=s sync=false qos=false");
                scSink = gst_bin_get_by_name(scPipe, "s");
                if (gst_element_set_state(scPipe, 4) == 0) { failures++; }
                else
                {
                    foreach (var (w, h) in sizes)
                    {
                        ResizeSwapChain(scSink, "resize", (uint)w, (uint)h);
                        Get(scSink, "swapchain-width", out int gotW, 0);
                        Get(scSink, "swapchain-height", out int gotH, 0);
                        if (gotW != w || gotH != h) failures++;
                    }
                }
            }
            catch { failures++; }
            finally
            {
                if (scPipe != 0) gst_element_set_state(scPipe, 1);
                if (scSink != 0) gst_object_unref(scSink);
                if (scPipe != 0) gst_object_unref(scPipe);
            }

            // Decode 320x180 and 2560x1440 in sequence through d3d12h264dec
            foreach (var (bytes, expW, expH) in new[] { (lowResAnnexB, 320, 180), (hiResIdr.AnnexB, Width, Height) })
            {
                nint decPipe = 0, src = 0, sink = 0;
                try
                {
                    decPipe = XboxColorConversionBenchmark.Parse(
                        "appsrc name=source format=time is-live=true caps=video/x-h264,stream-format=byte-stream,alignment=au ! " +
                        "h264parse ! video/x-h264,alignment=au ! " +
                        "d3d12h264dec discard-corrupted-frames=true ! video/x-raw(memory:D3D12Memory),format=NV12 ! " +
                        "appsink name=frames max-buffers=1 drop=true sync=false async=false");
                    src = gst_bin_get_by_name(decPipe, "source");
                    sink = gst_bin_get_by_name(decPipe, "frames");
                    if (gst_element_set_state(decPipe, 4) == 0) { failures++; continue; }
                    nint buf = gst_buffer_new_allocate(0, (nuint)bytes.Length, 0);
                    if (gst_buffer_map(buf, out var map, 2) != 0)
                    {
                        Marshal.Copy(bytes, 0, map.Data, bytes.Length);
                        gst_buffer_unmap(buf, ref map);
                    }
                    // gst_app_src_push_buffer takes ownership of buf.
                    _ = gst_app_src_push_buffer(src, buf);
                    gst_app_src_end_of_stream(src);
                    nint outSample = gst_app_sink_try_pull_sample(sink, 3_000_000_000);
                    if (outSample == 0) failures++;
                    else
                    {
                        nint outCaps = gst_sample_get_caps(outSample);
                        nint s = outCaps != 0 ? gst_caps_get_structure(outCaps, 0) : 0;
                        int w = 0, h = 0;
                        if (s != 0) { gst_structure_get_int(s, "width", out w); gst_structure_get_int(s, "height", out h); }
                        if (w != expW || h != expH) failures++;
                        gst_mini_object_unref(outSample);
                    }
                }
                catch { failures++; }
                finally
                {
                    if (decPipe != 0) gst_element_set_state(decPipe, 1);
                    if (src != 0) gst_object_unref(src);
                    if (sink != 0) gst_object_unref(sink);
                    if (decPipe != 0) gst_object_unref(decPipe);
                }
            }
        }
        else
        {
            try
            {
                using var composed = new RustMediaPeer(present: false, trace: null, playbackWindow: 0, compose: true, loopbackOnly: true);
                foreach (var (w, h) in sizes)
                {
                    if (!composed.ResizeComposition(w, h) || composed.CompositionSize() != (w, h))
                        failures++;
                }
            }
            catch { failures++; }

            try
            {
                RustMediaEngineNative.ThrowIfFailed(
                    RustMediaEngineNative.ar_media_decoder_create_ex(0, 320, 180, 0, 0, out nint decoder),
                    "display change decoder create");
                try
                {
                    foreach (var (bytes, pts, expW, expH) in new[] { (lowResAnnexB, 16_666_600L, 320, 180), (hiResIdr.AnnexB, 33_333_200L, Width, Height) })
                    {
                        var frame = new RustMediaEngineNative.VideoFrame { StructSize = (uint)Marshal.SizeOf<RustMediaEngineNative.VideoFrame>() };
                        int rc;
                        fixed (byte* p = bytes)
                            rc = RustMediaEngineNative.ar_media_decoder_submit(decoder, (nint)p, (nuint)bytes.Length, pts, 1, 1, ref frame);
                        if (rc != RustMediaEngineNative.Ok)
                            rc = RustMediaEngineNative.ar_media_decoder_submit(decoder, 0, 0, 0, 0, 0, ref frame);
                        if (rc != RustMediaEngineNative.Ok || frame.Width != (uint)expW || frame.Height != (uint)expH)
                            failures++;
                        if (frame.D3D12Resource != 0) Marshal.Release(frame.D3D12Resource);
                        if (frame.D3D12Fence != 0) Marshal.Release(frame.D3D12Fence);
                    }
                }
                finally { _ = RustMediaEngineNative.ar_media_decoder_destroy(decoder); }
            }
            catch { failures++; }
        }
        return failures;
    }

    private sealed partial class HighResPacer : IDisposable
    {
        private const uint CreateWaitableTimerHighResolution = 0x2;
        private const uint TimerAllAccess = 0x1F0003;
        private nint _timer;
        internal bool IsHighRes { get; }

        internal HighResPacer()
        {
            _timer = CreateWaitableTimerExW(0, 0, CreateWaitableTimerHighResolution, TimerAllAccess);
            IsHighRes = _timer != 0;
        }

        internal void WaitUntil(long targetTicks)
        {
            long remaining = targetTicks - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            if (_timer == 0)
            {
                int ms = (int)(remaining * 1000 / Stopwatch.Frequency);
                if (ms > 0) Thread.Sleep(ms);
                return;
            }
            long dueTime100ns = -Math.Max(1L, remaining * 10_000_000L / Stopwatch.Frequency);
            if (SetWaitableTimer(_timer, in dueTime100ns, 0, 0, 0, false))
                _ = WaitForSingleObject(_timer, 100);
        }

        public void Dispose()
        {
            if (_timer != 0) { _ = CloseHandle(_timer); _timer = 0; }
        }

        [LibraryImport("kernel32.dll")]
        private static partial nint CreateWaitableTimerExW(nint lpTimerAttributes, nint lpTimerName, uint dwFlags, uint dwDesiredAccess);
        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetWaitableTimer(nint hTimer, in long lpDueTime, int lPeriod, nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, [MarshalAs(UnmanagedType.Bool)] bool fResume);
        [LibraryImport("kernel32.dll")]
        private static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);
        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(nint hObject);
    }

    private static readonly Guid IidDxgiFactory4 = new("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
    private static readonly Guid IidDxgiAdapter3 = new("645967a4-1392-4310-a798-8053ce3e93fd");

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiQueryVideoMemoryInfo
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Fn(nint factory, uint index, out nint adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceFn(nint obj, in Guid iid, out nint iface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryVideoMemoryInfoFn(nint adapter3, uint nodeIndex, uint memorySegmentGroup, out DxgiQueryVideoMemoryInfo info);

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory2(uint flags, in Guid riid, out nint factory);

    private static double? TryReadLocalVramMiB()
    {
        nint factory = 0, adapter1 = 0, adapter3 = 0;
        try
        {
            if (CreateDXGIFactory2(0, in IidDxgiFactory4, out factory) != 0 || factory == 0) return null;
            var fVt = Marshal.ReadIntPtr(factory);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Fn>(Marshal.ReadIntPtr(fVt, 12 * nint.Size));
            if (enumAdapters1(factory, 0, out adapter1) != 0 || adapter1 == 0) return null;
            var aVt = Marshal.ReadIntPtr(adapter1);
            var qi = Marshal.GetDelegateForFunctionPointer<QueryInterfaceFn>(Marshal.ReadIntPtr(aVt, 0));
            if (qi(adapter1, in IidDxgiAdapter3, out adapter3) != 0 || adapter3 == 0) return null;
            var a3Vt = Marshal.ReadIntPtr(adapter3);
            var queryMem = Marshal.GetDelegateForFunctionPointer<QueryVideoMemoryInfoFn>(Marshal.ReadIntPtr(a3Vt, 14 * nint.Size));
            if (queryMem(adapter3, 0, 0 /* DXGI_MEMORY_SEGMENT_GROUP_LOCAL */, out var info) != 0) return null;
            return info.CurrentUsage / (1024.0 * 1024.0);
        }
        catch { return null; }
        finally
        {
            if (adapter3 != 0) Marshal.Release(adapter3);
            if (adapter1 != 0) Marshal.Release(adapter1);
            if (factory != 0) Marshal.Release(factory);
        }
    }

    private sealed partial class ProcessGpuCounter : IDisposable
    {
        private const uint PdhFmtDouble = 0x00000200;
        private const int PdhMoreData = unchecked((int)0x800007D2);
        private nint _query, _counter;
        internal bool IsAvailable => _query != 0 && _counter != 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct PdhFmtCounterValueItemW
        {
            public nint Name;
            public int CStatus;
            public int Pad;
            public double DoubleValue;
        }

        internal ProcessGpuCounter()
        {
            string path = $"\\GPU Engine(pid_{Environment.ProcessId}_*)\\Utilization Percentage";
            if (PdhOpenQueryW(0, 0, out _query) == 0 && _query != 0)
            {
                if (PdhAddEnglishCounterW(_query, path, 0, out _counter) != 0)
                {
                    _counter = 0;
                    _ = PdhCloseQuery(_query);
                    _query = 0;
                }
            }
        }

        internal void BeginSample()
        {
            if (!IsAvailable) return;
            _ = PdhCollectQueryData(_query);
        }

        internal double? EndSample()
        {
            if (!IsAvailable) return null;
            if (PdhCollectQueryData(_query) != 0) return null;
            uint bufSize = 0, itemCount = 0;
            int rc = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufSize, ref itemCount, 0);
            if (rc != PdhMoreData || bufSize == 0) return null;
            nint buf = Marshal.AllocHGlobal((int)bufSize);
            try
            {
                if (PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufSize, ref itemCount, buf) != 0) return null;
                double sum = 0;
                int valid = 0;
                int stride = Marshal.SizeOf<PdhFmtCounterValueItemW>();
                for (int i = 0; i < (int)itemCount; i++)
                {
                    var item = Marshal.PtrToStructure<PdhFmtCounterValueItemW>(buf + i * stride);
                    if (item.CStatus is 0 or 1 && double.IsFinite(item.DoubleValue) && item.DoubleValue >= 0)
                    {
                        sum += item.DoubleValue;
                        valid++;
                    }
                }
                return valid > 0 ? sum : null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        public void Dispose()
        {
            if (_query != 0) { _ = PdhCloseQuery(_query); _query = 0; _counter = 0; }
        }

        [LibraryImport("pdh.dll")]
        private static partial int PdhOpenQueryW(nint szDataSource, nint dwUserData, out nint phQuery);
        [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath, nint dwUserData, out nint phCounter);
        [LibraryImport("pdh.dll")]
        private static partial int PdhCollectQueryData(nint hQuery);
        [LibraryImport("pdh.dll")]
        private static partial int PdhGetFormattedCounterArrayW(nint hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, nint itemBuffer);
        [LibraryImport("pdh.dll")]
        private static partial int PdhCloseQuery(nint hQuery);
    }
}
