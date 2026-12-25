using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.GStreamerNative;
using static AccessRelayStudio.Vision.D3D12ComputeNative;

internal static class XboxD3D12Nv12Checks
{
    private const int Width = 2560, Height = 1440, BenchFrames = 240, Warmup = 60;
    private static readonly VisionColorRules Rules = new(120, 25, 100, 40, 148, 22, 115, 85, 65, 0, 60);

    internal static void Run(bool benchmarkOnly = false)
    {
        if (benchmarkOnly)
        {
            Initialize();
            BenchmarkNv12VsD3D11();
            return;
        }
        bool debugEnabled = TryEnableDebugLayer(gpuBasedValidation: true);
        Console.WriteLine($"D3D12 Debug Layer + GPU-Based Validation: {(debugEnabled ? "ENABLED" : "UNAVAILABLE")}");

        VerifySynthetic(warp: true, requireZeroMessages: debugEnabled);
        VerifySynthetic(warp: false, requireZeroMessages: debugEnabled);
        VerifyRustTier1UnderDebugLayer(requireZeroMessages: debugEnabled);

        Initialize();
        VerifyGStreamerPipeline();
        VerifyPeerTeardownStress();
    }

    private static void VerifyRustTier1UnderDebugLayer(bool requireZeroMessages)
    {
        var abi = RustMediaEngineNative.CheckAbi();
        if ((abi.Capabilities & RustMediaEngineNative.CapD3D12VideoDecode) == 0)
        {
            Console.WriteLine("SKIP Rust Tier 1 D3D12 Debug Layer check: ID3D12VideoDevice unavailable.");
            return;
        }
        string fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "bars-320x180.h264");
        byte[] annexB = File.ReadAllBytes(fixturePath);
        var frame = new RustMediaEngineNative.VideoFrame
        {
            StructSize = (uint)Marshal.SizeOf<RustMediaEngineNative.VideoFrame>()
        };
        RustMediaEngineNative.ThrowIfFailed(
            RustMediaEngineNative.ar_media_decode_annex_b_test_tier(
                in MemoryMarshal.GetReference(annexB.AsSpan()), (nuint)annexB.Length, 0, ref frame),
            "ar_media_decode_annex_b_test_tier(Debug Layer)");
        ICapturedFrameSurface? surface = null;
        nint dev = 0;
        try
        {
            if (frame.DecodeTier != 1)
                throw new Exception($"Expected Rust Tier 1 ID3D12VideoDecoder, got tier={frame.DecodeTier}.");
            if (frame.Width != 320 || frame.Height != 180 || frame.D3D12Resource == 0 || frame.D3D12Fence == 0)
                throw new Exception($"Unexpected Rust Tier 1 frame metadata: {frame.Width}x{frame.Height}.");

            ForResource(frame.D3D12Resource).GetDevice(frame.D3D12Resource, in IidDevice, out dev);
            ulong hash = D3D12ClassifiedSurface.ScanResource(
                ref surface, frame.D3D12Resource, frame.D3D12Fence, frame.FenceValue,
                (int)frame.Width, (int)frame.Height, Rules);
            var d12 = (D3D12ClassifiedSurface)surface!;
            uint px = d12.ReadPixel(90 * 320 + 160);
            if ((px & 0x00FFFFFFu) == 0)
                throw new Exception($"Rust Tier 1 Debug Layer check returned black center pixel (0x{px:X8}).");

            if (requireZeroMessages && dev != 0)
            {
                var messages = new List<string>();
                DrainInfoQueue(dev, out int errors, out int warnings, messages);
                foreach (var m in messages) Console.WriteLine($"  D3D12[Rust Tier 1] {m}");
                if (errors > 0 || warnings > 0)
                    throw new Exception($"Rust Tier 1 D3D12 Debug Layer reported {errors} errors and {warnings} warnings.");
                Console.WriteLine($"PASS Rust Tier 1 D3D12 Debug Layer: 0 errors, 0 warnings, hash=0x{hash:X16}, px=0x{px:X8}.");
            }
            else
            {
                Console.WriteLine($"PASS Rust Tier 1 D3D12 decode: hash=0x{hash:X16}, px=0x{px:X8}.");
            }
        }
        finally
        {
            (surface as IDisposable)?.Dispose();
            if (dev != 0) Marshal.Release(dev);
            if (frame.D3D12Resource != 0) Marshal.Release(frame.D3D12Resource);
            if (frame.D3D12Fence != 0) Marshal.Release(frame.D3D12Fence);
        }
    }

    private static void VerifyPeerTeardownStress()
    {
        for (int i = 0; i < 10; i++)
        {
            using var peer = new GStreamerPeer(present: false, trace: null, playbackWindow: 0, forceCpu: true);
            string offer = peer.CreateOffer(CancellationToken.None);
            if (!offer.Contains("v=0", StringComparison.Ordinal))
                throw new Exception($"GStreamerPeer teardown stress cycle {i}: invalid offer.");
            using (var capture = new DecodedStreamCapture(peer))
            {
                _ = capture.Status;
            }
        }
        Console.WriteLine("PASS 10 rapid GStreamerPeer open/offer/subscribe/dispose stress cycles.");
    }

    private static (byte[] Y, byte[] Uv) BuildSyntheticNv12(int w, int h)
    {
        var y = new byte[w * h];
        var uv = new byte[(w / 2) * (h / 2) * 2];
        // 8 vertical bars covering white/neutral, yellow, cyan, green, magenta, red, blue, black (BT.709 limited range)
        (byte R, byte G, byte B)[] bars =
        [
            (235, 235, 235), (220, 220, 40), (40, 210, 210), (30, 200, 40),
            (210, 40, 210), (210, 40, 35), (35, 60, 220), (24, 24, 24)
        ];
        for (int row = 0; row < h; row++)
        {
            for (int col = 0; col < w; col++)
            {
                var (r, g, b) = bars[Math.Min(7, col * 8 / w)];
                // Inverse BT.709 limited-range encoding
                y[row * w + col] = (byte)Math.Clamp((int)Math.Round(16 + (0.1825859 * r + 0.6142306 * g + 0.0620071 * b)), 16, 235);
                if ((row & 1) == 0 && (col & 1) == 0)
                {
                    int idx = (row / 2) * w + col;
                    uv[idx] = (byte)Math.Clamp((int)Math.Round(128 + (-0.1006437 * r - 0.3385720 * g + 0.4392157 * b)), 16, 240);
                    uv[idx + 1] = (byte)Math.Clamp((int)Math.Round(128 + (0.4392157 * r - 0.3989422 * g - 0.0402735 * b)), 16, 240);
                }
            }
        }
        return (y, uv);
    }

    private static (byte R, byte G, byte B) ReferenceBt709(byte[] y, byte[] uv, int w, int x, int row)
    {
        float yv = y[row * w + x] - 16f;
        int idx = (row / 2) * w + (x & ~1);
        float u = uv[idx] - 128f, v = uv[idx + 1] - 128f;
        float luma = 1.16438356f * yv;
        byte r = (byte)Math.Clamp((int)MathF.Round(luma + 1.79274107f * v), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(luma - 0.21324861f * u - 0.53290933f * v), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(luma + 2.11240179f * u), 0, 255);
        return (r, g, b);
    }

    private static uint ReferenceMask(byte r, byte g, byte b)
    {
        float hi = MathF.Max(MathF.Max(r, g), b), lo = MathF.Min(MathF.Min(r, g), b), d = hi - lo;
        uint match = (lo >= Rules.NeutralFloor && d < Rules.NeutralChromaLimit) ? 2u : 0u;
        if (r >= Rules.RedFloor && r - b >= Rules.RedMinusBlue && g - b >= Rules.GreenMinusBlue &&
            r - g >= Rules.RedMinusGreenMin && r - g <= Rules.RedMinusGreenMax) match |= 4u;
        if (hi >= Rules.MinimumPeak && d >= Rules.MinimumChroma && d > 0)
        {
            float angle = hi == r ? 60f * (g - b) / d : hi == g ? 120f + 60f * (b - r) / d : 240f + 60f * (r - g) / d;
            float dist = MathF.Abs((angle < 0 ? angle + 360f : angle) - (float)Rules.HueDegrees);
            dist = MathF.Min(dist, 360f - dist);
            match |= MathF.Abs(dist - (float)Rules.ToleranceDegrees) < 0.001f ? 8u : (dist < Rules.ToleranceDegrees ? 1u : 0u);
        }
        return match;
    }

    private static void VerifySynthetic(bool warp, bool requireZeroMessages)
    {
        string label = warp ? "WARP" : "Hardware";
        nint device = CreateDevice(warp);
        nint queue = 0, alloc = 0, cmdList = 0, fence = 0, nv12 = 0, upload = 0;
        try
        {
            var devVt = Marshal.ReadIntPtr(device);
            var qDesc = new CommandQueueDesc { Type = CmdDirect };
            Marshal.ThrowExceptionForHR(Slot<CreateCommandQueueFn>(devVt, 8)(device, in qDesc, in IidCommandQueue, out queue));
            Marshal.ThrowExceptionForHR(Slot<CreateCommandAllocatorFn>(devVt, 9)(device, CmdDirect, in IidCommandAllocator, out alloc));
            Marshal.ThrowExceptionForHR(Slot<CreateCommandListFn>(devVt, 12)(device, 0, CmdDirect, alloc, 0, in IidGraphicsCommandList, out cmdList));
            Marshal.ThrowExceptionForHR(Slot<CreateFenceFn>(devVt, 36)(device, 0, 0, in IidFence, out fence));

            var (y, uv) = BuildSyntheticNv12(Width, Height);
            uint yPitch = (uint)((Width + 255) & ~255);
            ulong yBytes = (ulong)yPitch * Height;
            ulong uvOffset = (yBytes + 511) & ~511UL;
            ulong uvBytes = (ulong)yPitch * (Height / 2);
            upload = CreateBufferResource(device, uvOffset + uvBytes, HeapUpload, StateGenericRead);
            nv12 = CreateTexture2DResource(device, Width, Height, FormatNv12, StateCopyDest);

            var upVt = ForResource(upload);
            Marshal.ThrowExceptionForHR(upVt.Map(upload, 0, 0, out nint ptr));
            try
            {
                for (int row = 0; row < Height; row++)
                    Marshal.Copy(y, row * Width, ptr + row * (int)yPitch, Width);
                for (int row = 0; row < Height / 2; row++)
                    Marshal.Copy(uv, row * Width, ptr + (nint)uvOffset + row * (int)yPitch, Width);
            }
            finally { upVt.Unmap(upload, 0, 0); }

            var cl = ForCmdList(cmdList);
            var dstY = new TextureCopyLocation { Resource = nv12, Type = 0, SubresourceIndex = 0 };
            var srcY = new TextureCopyLocation { Resource = upload, Type = 1, PlacedFootprint = new() { Offset = 0, Footprint = new() { Format = FormatR8Unorm, Width = Width, Height = Height, Depth = 1, RowPitch = yPitch } } };
            cl.CopyTextureRegion(cmdList, in dstY, 0, 0, 0, in srcY, 0);
            var dstUv = new TextureCopyLocation { Resource = nv12, Type = 0, SubresourceIndex = 1 };
            var srcUv = new TextureCopyLocation { Resource = upload, Type = 1, PlacedFootprint = new() { Offset = uvOffset, Footprint = new() { Format = FormatR8G8Unorm, Width = Width / 2, Height = Height / 2, Depth = 1, RowPitch = yPitch } } };
            cl.CopyTextureRegion(cmdList, in dstUv, 0, 0, 0, in srcUv, 0);
            var toCommon = Transition(nv12, StateCopyDest, StateCommon);
            cl.ResourceBarrier(cmdList, 1, in toCommon);
            Marshal.ThrowExceptionForHR(cl.Close(cmdList));

            var q = ForQueue(queue);
            q.ExecuteCommandLists(queue, 1, [cmdList]);
            Marshal.ThrowExceptionForHR(q.Signal(queue, fence, 1));

            using (var classifier = new D3D12ClassifiedSurface(device, Width, Height, Rules))
            {
                ulong hash1 = classifier.ClassifyResource(nv12, fence, 1);
                ulong hash2 = classifier.ClassifyResource(nv12, fence, 1);
                if (hash1 != hash2) throw new Exception($"{label}: unstable fingerprint hash.");
                if (classifier.CpuReadbackBytes != 0) throw new Exception($"{label}: unexpected pixel readback during mask pass.");

                var mask = classifier.Mask;
                int stride = (Width + 7) / 8;
                int mismatches = 0;
                for (int row = 0; row < Height; row += 17)
                {
                    for (int x = 0; x < Width; x += 13)
                    {
                        var (r, g, b) = ReferenceBt709(y, uv, Width, x, row);
                        uint expected = ReferenceMask(r, g, b);
                        uint actual = (mask[row * stride + (x >> 3)] >> (4 * (x & 7))) & 0xFu;
                        if (actual != expected) mismatches++;
                    }
                }
                if (mismatches != 0) throw new Exception($"{label}: {mismatches} NV12 classification mask mismatches.");

                // Test sparse 64x64 tile conversion (does NOT read full frame)
                classifier.QueueRegion(960, 400, 1280, 600);
                uint px = classifier.ReadPixel(500 * Width + 1000);
                var (er, eg, eb) = ReferenceBt709(y, uv, Width, 1000, 500);
                uint expectedPx = (uint)(eb | (eg << 8) | (er << 16) | (0xff << 24));
                if (px != expectedPx) throw new Exception($"{label}: tile BGRA mismatch got=0x{px:X8} expected=0x{expectedPx:X8}.");
                if (classifier.CpuReadbackBytes >= (long)Width * Height * 4)
                    throw new Exception($"{label}: tile readback unexpectedly downloaded full frame ({classifier.CpuReadbackBytes} bytes).");

                // Exercise band analysis, edge scoring, and pose thumbnail under Debug Layer + GBV
                Span<VisionBandResult> bandScores = stackalloc VisionBandResult[2];
                VisionBand[] bandLines = [new(160, 10, 200, 0, 0, 40), new(1600, 10, 200, 0, 0, 40)];
                if (!classifier.TryMeasureBands(bandLines, [.1f, .4f, .7f], new(.4f, 0, 255, 255, 255, 2, true),
                    new(.3f, .6f, 20, 100, 1, 50, 50, 1, 0, 0), new(0, 1, .1f, .2f, 140, 25, 2, .8f, 1), bandScores))
                    throw new Exception($"{label}: D3D12 band analysis failed.");
                if (!classifier.TryMeasureBandEdges(bandLines, .48f, .72f, 12f, 16f, null, bandScores))
                    throw new Exception($"{label}: D3D12 band edge scoring failed.");
                byte[] thumb = new byte[416 * 180 * 4];
                classifier.CopyThumbnail(new(.125, .25, .65, .5), 416, 180, thumb);
                if (!thumb.AsSpan().ContainsAnyExcept((byte)0))
                    throw new Exception($"{label}: D3D12 pose thumbnail was blank.");

                Console.WriteLine($"PASS D3D12 NV12 {label}: mask/bands/thumbnail verified, tile+thumb readback {classifier.CpuReadbackBytes:N0} B (fence wait {classifier.FenceWaitMs:F2} ms, map {classifier.CpuReadbackMs:F2} ms).");
            }

            if (requireZeroMessages)
            {
                var messages = new List<string>();
                DrainInfoQueue(device, out int errors, out int warnings, messages);
                foreach (var m in messages) Console.WriteLine($"  D3D12[{label}] {m}");
                if (errors > 0 || warnings > 0)
                    throw new Exception($"{label}: D3D12 Debug Layer reported {errors} errors and {warnings} warnings.");
                Console.WriteLine($"PASS D3D12 Debug Layer {label}: 0 errors, 0 warnings.");
            }
        }
        finally
        {
            Release(ref nv12);
            Release(ref upload);
            Release(ref fence);
            Release(ref cmdList);
            Release(ref alloc);
            Release(ref queue);
            Release(ref device);
        }
    }

    private static void VerifyGStreamerPipeline()
    {
        nint pipe = XboxColorConversionBenchmark.Parse(
            $"videotestsrc pattern=snow num-buffers=4 ! video/x-raw,format=NV12,width={Width},height={Height},framerate=60/1,colorimetry=bt709 ! " +
            "d3d12upload ! video/x-raw(memory:D3D12Memory),format=NV12 ! appsink name=test sync=false");
        nint sink = gst_bin_get_by_name(pipe, "test");
        ICapturedFrameSurface? surface = null;
        try
        {
            if (gst_element_set_state(pipe, 4) == 0) throw new Exception("GStreamer D3D12 NV12 pipeline failed.");
            ulong prev = 0;
            for (int i = 0; i < 4; i++)
            {
                nint sample = gst_app_sink_try_pull_sample(sink, 5_000_000_000);
                if (sample == 0) throw new Exception("Missing D3D12 NV12 sample.");
                try
                {
                    nint buffer = gst_sample_get_buffer(sample);
                    nint mem = gst_buffer_peek_memory(buffer, 0);
                    nint res = gst_d3d12_memory_get_resource_handle(mem);
                    nint dev = 0;
                    if (res != 0) ForResource(res).GetDevice(res, in IidDevice, out dev);
                    ulong hash = D3D12ClassifiedSurface.Scan(ref surface, buffer, Width, Height, Rules);
                    uint px0 = ((D3D12ClassifiedSurface)surface!).ReadPixel(500 * Width + 500);
                    var msgs = new List<string>();
                    int errs = 0, warns = 0;
                    if (dev != 0) { DrainInfoQueue(dev, out errs, out warns, msgs); Marshal.Release(dev); }
                    if (errs > 0 || (i > 0 && warns > 0))
                    {
                        foreach (var m in msgs) Console.WriteLine($"  D3D12[gst frame {i}] {m}");
                        throw new Exception($"GStreamer D3D12 Debug Layer reported {errs} errors and {warns} warnings on frame {i}.");
                    }
                    if (px0 == 0xFF000000u) throw new Exception($"Blank black snow pixel on frame {i}.");
                    if (hash == prev) throw new Exception($"Unchanging hash 0x{hash:X16} on snow frame {i}.");
                    prev = hash;
                }
                finally { gst_mini_object_unref(sample); }
            }
            var d12 = (D3D12ClassifiedSurface)surface!;
            _ = d12.ReadPixel(100 * Width + 100);
            Console.WriteLine($"PASS GStreamer D3D12 NV12 direct scan: tile readback {d12.CpuReadbackBytes:N0} B, fence wait {d12.FenceWaitMs:F2} ms, map {d12.CpuReadbackMs:F2} ms.");
        }
        finally
        {
            (surface as IDisposable)?.Dispose();
            gst_element_set_state(pipe, 1);
            gst_object_unref(sink);
            gst_object_unref(pipe);
        }
    }

    private static void BenchmarkNv12VsD3D11()
    {
        var samples = new List<nint>();
        try
        {
            nint enc = XboxColorConversionBenchmark.Parse(
                $"videotestsrc pattern=smpte num-buffers={BenchFrames} ! video/x-raw,format=NV12,width={Width},height={Height},framerate=60/1,colorimetry=bt709 ! " +
                "nvh264enc bitrate=27000 bframes=0 gop-size=60 zerolatency=true ! h264parse ! " +
                "video/x-h264,stream-format=byte-stream,alignment=au ! identity single-segment=true ! appsink name=fixture sync=false");
            nint encSink = gst_bin_get_by_name(enc, "fixture");
            try
            {
                if (gst_element_set_state(enc, 4) == 0) throw new IOException("NVENC fixture failed.");
                while (gst_app_sink_try_pull_sample(encSink, 10_000_000_000) is var s && s != 0) samples.Add(s);
            }
            finally { gst_element_set_state(enc, 1); gst_object_unref(encSink); gst_object_unref(enc); }

            for (int round = 0; round < 2; round++)
            {
                RunPass(directNv12: false, samples);
                RunPass(directNv12: true, samples);
            }
        }
        finally { foreach (var s in samples) gst_mini_object_unref(s); }
    }

    private static void RunPass(bool directNv12, List<nint> samples)
    {
        var times = new ConcurrentDictionary<long, (long Start, long End)>();
        int input = 0;
        MessageHandler before = (_, b, _) =>
        {
            long pts = XboxStatsCollector.PresentationTimestamp(b);
            if (++input > Warmup) times[pts] = (Stopwatch.GetTimestamp(), 0);
        };
        MessageHandler after = (_, b, _) =>
        {
            long pts = XboxStatsCollector.PresentationTimestamp(b);
            if (times.TryGetValue(pts, out var p)) times[pts] = (p.Start, Stopwatch.GetTimestamp());
        };
        string conv = directNv12
            ? "identity ! video/x-raw(memory:D3D12Memory),format=NV12"
            : XboxObservationConversion.Texture + " ! " + XboxObservationConversion.TextureCaps;
        nint pipe = XboxColorConversionBenchmark.Parse(
            "appsrc name=source format=time is-live=true ! clocksync sync-to-first=true ! h264parse ! video/x-h264,alignment=au ! " +
            "identity name=before ! d3d12h264dec discard-corrupted-frames=true ! video/x-raw(memory:D3D12Memory),format=NV12 ! " +
            $"identity name=after ! tee name=video " +
            "video. ! queue leaky=downstream max-size-buffers=2 max-size-bytes=0 max-size-time=0 ! fakesink sync=false async=false " +
            $"video. ! queue leaky=downstream max-size-buffers=1 ! {conv} ! appsink name=frames max-buffers=1 drop=true sync=false async=false");
        nint src = gst_bin_get_by_name(pipe, "source"), sink = gst_bin_get_by_name(pipe, "frames");
        nint first = gst_bin_get_by_name(pipe, "before"), last = gst_bin_get_by_name(pipe, "after");
        var ready = new List<double>();
        ICapturedFrameSurface? surface = null;
        int received = 0, fencedCount = 0;
        bool sawNonZeroHash = false;
        try
        {
            g_signal_connect_data(first, "handoff", before, 0, 0, 0);
            g_signal_connect_data(last, "handoff", after, 0, 0, 0);
            if (gst_element_set_state(pipe, 4) == 0) throw new IOException("Benchmark pipeline failed.");
            foreach (var s in samples) gst_app_src_push_sample(src, s);
            gst_app_src_end_of_stream(src);
            while (gst_app_sink_try_pull_sample(sink, 5_000_000_000) is var sample && sample != 0)
            {
                try
                {
                    nint buffer = gst_sample_get_buffer(sample);
                    long pts = XboxStatsCollector.PresentationTimestamp(buffer);
                    ulong hash;
                    if (directNv12)
                    {
                        nint mem = gst_buffer_peek_memory(buffer, 0);
                        if (mem != 0 && gst_d3d12_memory_get_fence(mem, out nint sf, out ulong sv) != 0)
                        {
                            if (sf != 0) Marshal.Release(sf);
                            if (sv > 0) fencedCount++;
                        }
                        hash = D3D12ClassifiedSurface.Scan(ref surface, buffer, Width, Height, Rules);
                    }
                    else
                    {
                        hash = D3D11ClassifiedSurface.Scan(ref surface, buffer, Width, Height, Rules);
                    }
                    if (hash != 0 && hash != 0xD3F7EC18A0F85725UL) sawNonZeroHash = true;
                    received++;
                    if (times.TryGetValue(pts, out var pair) && pair.End > pair.Start)
                        ready.Add(Stopwatch.GetElapsedTime(pair.Start).TotalMilliseconds);
                }
                finally { gst_mini_object_unref(sample); }
            }
            if (!sawNonZeroHash)
                throw new Exception($"{(directNv12 ? "D3D12 NV12 direct" : "D3D12->D3D11 BGRA")} produced only blank/zero hashes.");
            var sorted = ready.Order().ToArray();
            double P(double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1];
            string label = directNv12 ? "D3D12 NV12 direct" : "D3D12->D3D11 BGRA";
            string extra = directNv12 ? $", fenced={fencedCount}/{received}" : "";
            Console.WriteLine($"{label}: {received}/{BenchFrames} delivered, input->mask n={sorted.Length} p50/p95/p99 {P(.5):F2}/{P(.95):F2}/{P(.99):F2} ms{extra}");
        }
        finally
        {
            (surface as IDisposable)?.Dispose();
            gst_element_set_state(pipe, 1);
            foreach (var o in new[] { first, last, src, sink, pipe }) gst_object_unref(o);
            GC.KeepAlive(before);
            GC.KeepAlive(after);
        }
    }
}
