using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

internal static class XboxTextureChecks
{
    internal static void Run()
    {
        Initialize();
        _ = XboxObservationConversion.Select(true, null, out bool forced, out var cpu);
        if (forced || cpu != XboxObservationConversion.CpuCaps) throw new Exception("CPU override failed.");
        string route = XboxObservationConversion.Select(false, Console.WriteLine, out bool gpu, out var caps);
        bool nv12Route = caps == XboxObservationConversion.Nv12TextureCaps;
        if (!gpu || (!nv12Route && caps != XboxObservationConversion.TextureCaps))
            throw new Exception("GPU texture route unavailable.");
        const int w = 2560, h = 1440;
        var filters = new VisionColorRules(120, 25, 100, 40, 148, 22, 115, 85, 65, 0, 60);
        nint pipe = XboxColorConversionBenchmark.Parse($"videotestsrc pattern=smpte num-buffers=4 ! " +
            $"video/x-raw,format=NV12,width={w},height={h},framerate=60/1,colorimetry=bt709 ! d3d12upload ! " +
            $"video/x-raw(memory:D3D12Memory),format=NV12 ! {route} ! {caps} ! appsink name=test sync=false");
        nint sink = gst_bin_get_by_name(pipe, "test");
        var track = new Track();
        using var capture = new DecodedStreamCapture(track, filters);
        using var pool = new LatestFrameBuffer();
        byte[]? refBgra = nv12Route ? new byte[checked(w * h * 4)] : null;
        try
        {
            if (gst_element_set_state(pipe, 4) == 0) throw new Exception("Texture pipeline failed.");
            long previous = 0;
            for (int n = 0; n < 4; n++)
            {
                var sample = gst_app_sink_try_pull_sample(sink, 5_000_000_000);
                if (sample == 0) throw new Exception("GPU frame missing.");
                try
                {
                    var buffer = gst_sample_get_buffer(sample);
                    if (!track.Texture!(buffer, w, h, null) || !capture.TryAcquireLatest(out var frame) || frame == null)
                        throw new Exception("The direct stream did not publish a GPU frame.");
                    using var held = frame;
                    if (capture.Status.ContentChangedTicks == previous) throw new Exception("Frozen content was reported on a changing test card.");
                    previous = capture.Status.ContentChangedTicks;
                    if (nv12Route)
                    {
                        if (!GStreamerPeer.ConvertNv12BufferToBgra(buffer, w, h, refBgra!))
                            throw new Exception("NV12 reference conversion failed.");
                        unsafe
                        {
                            fixed (byte* p = refBgra)
                                pool.PublishMapped((nint)p, (uint)(w * 4), w, h, Stopwatch.GetTimestamp(), n + 1, 1);
                        }
                    }
                    else
                    {
                        XboxColorConversionBenchmark.Publish(pool, buffer, Stopwatch.GetTimestamp(), n + 1, w, h);
                    }
                    if (!pool.TryAcquireLatest(out var reference) || reference == null) throw new Exception("No comparison frame.");
                    using (reference) Compare(reference, held.Surface!, nv12Route);
                    if (n == 3)
                    {
                        if (track.Texture(buffer, w / 2, h, null) || track.Texture(buffer, w, h, null))
                            throw new Exception("An unsupported layout did not switch to CPU publication.");
                        if (nv12Route)
                        {
                            unsafe
                            {
                                fixed (byte* p = refBgra)
                                    track.Cpu!(new((nint)p, refBgra!.Length, w * 4, w, h));
                            }
                        }
                        else
                        {
                            nint meta = gst_buffer_get_video_meta(buffer);
                            if (meta == 0 || gst_video_meta_map(meta, 0, out var map, out var data, out var pitch, 1) == 0)
                                throw new Exception("CPU fallback map failed.");
                            try { track.Cpu!(new(data, pitch * h, pitch, w, h)); }
                            finally { gst_video_meta_unmap(meta, 0, ref map); }
                        }
                        if (!capture.TryAcquireLatest(out var cpuFrame) || cpuFrame == null) throw new Exception("Lost CPU fallback frame.");
                        using (cpuFrame)
                            if (cpuFrame.Surface != null || !cpuFrame.Pixels.Span.SequenceEqual(held.Pixels.Span))
                                throw new Exception("CPU fallback changed pixels.");
                    }
                }
                finally { gst_mini_object_unref(sample); }
            }
        }
        finally
        {
            gst_element_set_state(pipe, 1); gst_object_unref(sink); gst_object_unref(pipe);
        }
        Console.WriteLine($"PASS {(nv12Route ? "D3D12 NV12" : "D3D11 BGRA")} full-screen color classes, GPU edge, contrast and fill checks, sparse detail, crop, pose thumbnail, frame reuse, preview and CPU fallback.");
    }

    private sealed class Track : IDecodedVideoTrack, IDisposable
    {
        internal TryPublishTexture? Texture;
        internal Action<DecodedBgraFrame>? Cpu;
        public IDisposable Subscribe(Action<DecodedBgraFrame> onFrame, Action onEnded) => throw new Exception("Expected texture subscription.");
        public IDisposable SubscribeTextures(Action<DecodedBgraFrame> onFrame, Action onEnded, TryPublishTexture onTexture)
        {
            Cpu = onFrame; Texture = onTexture;
            return this;
        }
        public void Dispose() { Cpu = null; Texture = null; }
    }

    private static void Compare(CapturedVisionFrame frame, ICapturedFrameSurface surface, bool expectD3D12)
    {
        var d12 = surface as D3D12ClassifiedSurface;
        var d11 = surface as D3D11ClassifiedSurface;
        if (expectD3D12 ? d12 is null : d11 is null)
            throw new Exception($"Expected {(expectD3D12 ? "D3D12ClassifiedSurface" : "D3D11ClassifiedSurface")} but got {surface.GetType().Name}.");
        var bandFrame = (IVisionBandFrame)surface;
        ReadOnlySpan<uint> Mask() => d12 is not null ? d12.Mask : d11!.Mask;
        void QueueRegion(int l, int t, int r, int b) { if (d12 is not null) d12.QueueRegion(l, t, r, b); else d11!.QueueRegion(l, t, r, b); }
        uint ReadPixel(int idx) => d12 is not null ? d12.ReadPixel(idx) : d11!.ReadPixel(idx);
        void CopyCrop(int l, int t, int cw, int ch, Span<byte> dst) { if (d12 is not null) d12.CopyCrop(l, t, cw, ch, dst); else d11!.CopyCrop(l, t, cw, ch, dst); }
        void CopyThumbnail(VisionCrop c, int tw, int th, byte[] dst) { if (d12 is not null) d12.CopyThumbnail(c, tw, th, dst); else d11!.CopyThumbnail(c, tw, th, dst); }

        if (surface.CpuReadbackBytes != 0) throw new Exception("Unexpected full readback.");
        Span<VisionBandResult> scores = stackalloc VisionBandResult[2];
        VisionBand[] lines = [new(10,10,200,0,0,10), new(500,10,200,0,0,10)];
        if (!bandFrame.TryMeasureBands(lines, [.1f,.2f,.3f,.4f,.5f], new(.4f, 0, 255, 255, 20, 3, true),
            new(.3f,.6f,20,100,1,50,50,1,0,0), new(0,1,.1f,.2f,140,25,2,.8f,1), scores))
            throw new Exception("GPU band batch unavailable.");
        if (scores[0].Support != 5 || scores[0].BrightRows != 201 || scores[0].LastBrightRow != 200 ||
            scores[0].MaximumContrast < 5 || scores[1].Support != 0 || scores[1].BrightRows != 0 ||
            surface.CpuReadbackBytes != 0)
            throw new Exception($"Band score mismatch: {scores[0]} / {scores[1]}");
        // A uniform stripe has no contrasting border. At x=550 the two
        // exterior samples lie on the neighboring white and cyan stripes.
        VisionBand[] edges = [new(100,10,200,0,0,40), new(550,10,200,0,0,300)];
        if (!bandFrame.TryMeasureBands(edges, [.1f,.4f,.7f], new(.1f,0,255,255,255,2,
            Border: new(.8f,1,10,30,.44f,.055f,5,9,32,9,23)), null, null, scores) ||
            scores[0].Support != 0 || scores[1].Support != 3 || surface.CpuReadbackBytes != 0)
            throw new Exception($"GPU border check failed: {scores[0]} / {scores[1]}");
        // Half-pixel ties need the original double precision coordinate.
        if (!bandFrame.TryMeasureBands([new(100,10,200,0,0,10)], [.5f], new(.45f,0,1,0,0,1),
            null, null, scores) || scores[0].Support != 1) throw new Exception("Lost a rounding-boundary sample.");
        if (bandFrame.TryMeasureBands([new(0,0,double.NaN,0,0,10)], [.5f], new(0,0,255,255,255,1),
            null, null, scores)) throw new Exception("Invalid geometry should request the CPU fallback.");
        // Per-side edge check: uniform stripe fails; stripe straddling contrasting neighbors passes;
        // invalid parameters fall back to CPU; zero extra readback.
        if (!bandFrame.TryMeasureBandEdges(edges, .48f, .72f, 12f, 16f, null, scores) ||
            scores[0].Support != 0 || scores[0].ContrastUnits != 201 ||
            scores[1].Support != 201 || scores[1].ContrastUnits != 201 ||
            surface.CpuReadbackBytes != 0)
            throw new Exception($"GPU band edge check failed: {scores[0]} / {scores[1]}");
        if (!bandFrame.TryMeasureBandEdges([new(100.5,10,12,0,0,10)], .5f, .72f, 12f, 16f, null, scores) ||
            scores[0].Support != 13 || scores[0].ContrastUnits != 13)
            throw new Exception($"Lost a rounding-boundary band edge sample: {scores[0]}");
        if (bandFrame.TryMeasureBandEdges([new(0,0,10,0,0,10)], float.NaN, .72f, 12f, 16f, null, scores))
            throw new Exception("Invalid band edge parameters should request the CPU fallback.");
        var p = frame.Pixels.Span;
        var mask = Mask();
        for (int i = 0; i < p.Length; i += 4)
        {
            int r = p[i+2], g = p[i+1], b = p[i], hi = Math.Max(r,Math.Max(g,b)), lo = Math.Min(r,Math.Min(g,b));
            int bits = (int)((mask[i / 32] >> (i % 32)) & 15);
            bool color = hi >= 100 && hi - lo >= 40 && hi == g && Math.Abs(60d * (b - r) / (hi - lo)) <= 25;
            if ((bits & 8) == 0 && color != ((bits & 1) != 0) ||
                (lo >= 148 && hi-lo < 22) != ((bits & 2) != 0) ||
                (r >= 115 && r-b >= 85 && g-b >= 65 && r-g is >= 0 and <= 60) != ((bits & 4) != 0))
                throw new Exception($"Color mismatch at pixel {i / 4}.");
        }
        QueueRegion(-1, -10, 60, 40);
        QueueRegion(15, 5, 64, 64);
        QueueRegion(frame.Width-2, frame.Height-2, frame.Width+10, frame.Height+10);
        foreach (int i in new[] { 0, p.Length - 4, frame.Stride * 281 + 512 })
            if (ReadPixel(i / 4) != BitConverter.ToUInt32(p.Slice(i, 4))) throw new Exception("Region differed from full readback.");
        if (surface.CpuReadbackBytes != (64 * 64 * 2 + 64 * 32) * 4) throw new Exception("Unexpected tile overlap or edge clipping.");
        byte[] crop = new byte[43 * 23 * 4];
        CopyCrop(117, 121, 43, 23, crop);
        for (int row = 0; row < 23; row++)
            if (!crop.AsSpan(row * 43 * 4, 43 * 4).SequenceEqual(p.Slice((121 + row) * frame.Stride + 117 * 4, 43 * 4)))
                throw new Exception("The non-aligned crop changed pixels.");
        var region = new VisionCrop(.125, .25, .65, .5);
        var cpu = new byte[VisionPoseWorker.Size * VisionPoseWorker.Size * 4];
        var thumbnail = new byte[cpu.Length];
        var (w, h) = VisionPoseWorker.Prepare(frame, region, cpu);
        long before = surface.CpuReadbackBytes;
        CopyThumbnail(region, w, h, thumbnail);
        if (w != 416 || h != 180 || surface.CpuReadbackBytes != before + w * h * 4 ||
            !thumbnail.AsSpan(0, w * h * 4).SequenceEqual(cpu.AsSpan(0, w * h * 4)))
            throw new Exception("GPU pose input differed from CPU sampling or downloaded excess data.");
        // The hand pass follows the body pass on the same GPU surface.
        const int patchWidth = 1024, patchHeight = 576;
        var patch = new byte[patchWidth * patchHeight * 4];
        CopyThumbnail(new(0, 0, 1, 1), patchWidth, patchHeight, patch);
        for (int y = 0; y < patchHeight; y += 13)
        for (int x = 0; x < patchWidth; x += 17)
        {
            int row = (int)((y + .5) * frame.Height / patchHeight);
            int col = (int)((x + .5) * frame.Width / patchWidth);
            if (!patch.AsSpan((y * patchWidth + x) * 4, 4).SequenceEqual(p.Slice(row * frame.Stride + col * 4, 4)))
                throw new Exception("GPU hand patch differed from the source.");
        }
        if (!surface.ReadPixels().AsSpan().SequenceEqual(p)) throw new Exception("Preview differed from full readback.");
        if (surface.CpuReadbackBytes != p.Length + w * h * 4 + patch.Length) throw new Exception("Repeated readback of the same pixels.");
    }
}
