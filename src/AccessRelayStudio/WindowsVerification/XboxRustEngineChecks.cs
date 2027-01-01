using System.Runtime.InteropServices;
using AccessRelayStudio;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;

internal static class XboxRustEngineChecks
{
    private static readonly VisionColorRules Rules = new(120, 25, 100, 40, 148, 22, 115, 85, 65, 0, 60);

    internal static async Task RunAsync()
    {
        var abi = RustMediaEngineNative.CheckAbi();
        if (abi.QpcFrequency <= 0) throw new InvalidOperationException("Rust MediaEngine returned invalid QPC frequency.");
        Console.WriteLine($"PASS Rust MediaEngine ABI v{abi.AbiVersion}: qpc={abi.QpcFrequency}, caps=0x{abi.Capabilities:X}, tier={abi.DetectedDecodeTier}.");

        var previousBackend = XboxMediaBackendSelection.Override;
        XboxMediaBackendSelection.Override = XboxMediaBackend.Rust;
        try
        {
            var rustFactory = XboxMediaBackendSelection.CreateFactory();
            if (rustFactory.Backend != XboxMediaBackend.Rust) throw new InvalidOperationException("Backend toggle did not select Rust.");
            rustFactory.CheckInstallation();
        }
        finally { XboxMediaBackendSelection.Override = previousBackend; }

        bool experimental = StudioRuntime.Experimental;
        var selected = XboxMediaBackendSelection.CreateFactory().Backend;
        bool preferRust = experimental || (previousBackend.HasValue ? previousBackend == XboxMediaBackend.Rust :
            string.Equals(Environment.GetEnvironmentVariable("ACCESSRELAY_MEDIA_BACKEND"), "rust", StringComparison.OrdinalIgnoreCase));
        if (selected != (preferRust ? XboxMediaBackend.Rust : XboxMediaBackend.GStreamer))
            throw new InvalidOperationException("The installed channel did not honor its media selection.");
        try
        {
            AppContext.SetSwitch("AccessRelayStudio.Experimental", true);
            XboxMediaBackendSelection.Override = XboxMediaBackend.GStreamer;
            if (XboxMediaBackendSelection.CreateFactory().Backend != XboxMediaBackend.Rust)
                throw new InvalidOperationException("Experimental allowed a managed backend override.");
        }
        finally
        {
            XboxMediaBackendSelection.Override = previousBackend;
            AppContext.SetSwitch("AccessRelayStudio.Experimental", experimental);
        }

        for (int i = 0; i < 20; i++)
        {
            using var peer = new RustMediaPeer(present: false, trace: null, playbackWindow: 0, compose: false, loopbackOnly: true);
            string offer = peer.CreateOffer(CancellationToken.None);
            if (!offer.Contains("v=0", StringComparison.Ordinal))
                throw new InvalidOperationException($"Rust peer iteration {i} returned invalid SDP offer.");
            var ice = await peer.LocalIceAsync(CancellationToken.None);
            if (ice.Length == 0 || !ice[0].Candidate.Contains("127.0.0.1", StringComparison.Ordinal))
                throw new InvalidOperationException($"Rust peer iteration {i} did not return loopback ICE candidate.");
            var stats = peer.ReadStats(CancellationToken.None);
            if (stats.RttSource != "Rust MediaEngine")
                throw new InvalidOperationException($"Rust peer iteration {i} returned unexpected stats source.");
            if (!peer.SetPlaybackVolume(50, true))
                throw new InvalidOperationException($"Rust peer iteration {i} failed SetPlaybackVolume.");
            if (i == 0)
            {
                if (XboxVoiceRoute.AudioDirection(offer) != "sendrecv")
                    throw new InvalidOperationException("The first Rust offer did not request bidirectional audio.");
                bool rejected = false;
                try { _ = peer.CreateVoiceOffer(CancellationToken.None); }
                catch (InvalidOperationException error) when (error.Message.StartsWith(
                    $"ar_media_session_create_voice_offer failed ({RustMediaEngineNative.ErrTransport})", StringComparison.Ordinal))
                {
                    rejected = true;
                }
                if (!rejected || peer.SendVoice(new float[960], 20) ||
                    peer.CreateOffer(CancellationToken.None) != offer)
                    throw new InvalidOperationException("Chat accepted an early send or replaced the unanswered game offer.");
                _ = peer.TakeVideoInterval();
                _ = peer.DecoderSequence;
            }
        }
        Console.WriteLine("PASS Rust MediaEngine C# interop: channel selection, early voice rejection, telemetry, and 20 create/offer/ICE/stats/dispose cycles.");

        // Verify CompressedShotRing.OfferBytes works directly on raw Annex B H.264 bytes.
        string fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "bars-320x180.h264");
        byte[] annexB = File.ReadAllBytes(fixturePath);
        using var ring = new CompressedShotRing();
        ring.OfferBytes(annexB, 16_666_600, System.Diagnostics.Stopwatch.GetTimestamp(), isKeyFrame: true,
            "video/x-h264,stream-format=byte-stream,alignment=au,width=320,height=180,framerate=60/1");
        ring.SourceEnded("check done");
        Console.WriteLine("PASS CompressedShotRing.OfferBytes verified.");

        // Auto can fall back. Report its actual tier and require exact matches for forced modes.
        VerifyDecodeToVision(annexB, mode: 0, label: "automatic decode");
        VerifyDecodeToVision(annexB, mode: 1, label: "Tier 2 DXVA MFT");
        VerifyDecodeToVision(annexB, mode: 2, label: "Tier 3 SW MFT fallback");

        // Dynamic swap-chain resize on composed RustMediaPeer
        using (var composed = new RustMediaPeer(present: false, trace: null, playbackWindow: 0, compose: true, loopbackOnly: true))
        {
            if (composed.SwapChain == 0)
                throw new InvalidOperationException("Composed RustMediaPeer returned null SwapChain.");
            foreach (var (w, h) in new[] { (1920, 1080), (2560, 1440), (1280, 720) })
            {
                if (!composed.ResizeComposition(w, h))
                    throw new InvalidOperationException($"RustMediaPeer.ResizeComposition({w}, {h}) failed.");
                if (composed.CompositionSize() != (w, h))
                    throw new InvalidOperationException($"RustMediaPeer.CompositionSize() expected ({w}, {h}), got {composed.CompositionSize()}.");
            }
        }
        Console.WriteLine("PASS RustMediaPeer dynamic ResizeComposition (1920x1080 -> 2560x1440 -> 1280x720).");

        // Dynamic resolution switch inside a single StandaloneDecoder (320x180 -> 2560x1440)
        VerifyDynamicDecoderSwitch(annexB);
    }

    private static unsafe void VerifyDynamicDecoderSwitch(byte[] lowResAnnexB)
    {
        byte[]? hiResAnnexB = TryEncodeSingleIdr(2560, 1440);
        if (hiResAnnexB is null)
        {
            Console.WriteLine("SKIP StandaloneDecoder 320x180 -> 2560x1440 switch: GStreamer NVENC unavailable.");
            return;
        }
        RustMediaEngineNative.ThrowIfFailed(
            RustMediaEngineNative.ar_media_decoder_create_ex(0, 320, 180, 0, 0, out nint decoder),
            "ar_media_decoder_create_ex(switch)");
        try
        {
            var f1 = new RustMediaEngineNative.VideoFrame { StructSize = (uint)Marshal.SizeOf<RustMediaEngineNative.VideoFrame>() };
            int rc1;
            fixed (byte* p1 = lowResAnnexB)
                rc1 = RustMediaEngineNative.ar_media_decoder_submit(decoder, (nint)p1, (nuint)lowResAnnexB.Length, 16_666_600, 1, 1, ref f1);
            if (rc1 != RustMediaEngineNative.Ok)
            {
                fixed (byte* p1 = lowResAnnexB)
                    rc1 = RustMediaEngineNative.ar_media_decoder_submit(decoder, 0, 0, 0, 0, 0, ref f1);
            }
            RustMediaEngineNative.ThrowIfFailed(rc1, "StandaloneDecoder 320x180 decode");
            try
            {
                if (f1.Width != 320 || f1.Height != 180)
                    throw new InvalidOperationException($"Expected initial 320x180 frame, got {f1.Width}x{f1.Height}.");
            }
            finally
            {
                if (f1.D3D12Resource != 0) Marshal.Release(f1.D3D12Resource);
                if (f1.D3D12Fence != 0) Marshal.Release(f1.D3D12Fence);
            }

            var f2 = new RustMediaEngineNative.VideoFrame { StructSize = (uint)Marshal.SizeOf<RustMediaEngineNative.VideoFrame>() };
            int rc2;
            fixed (byte* p2 = hiResAnnexB)
                rc2 = RustMediaEngineNative.ar_media_decoder_submit(decoder, (nint)p2, (nuint)hiResAnnexB.Length, 33_333_200, 1, 1, ref f2);
            if (rc2 != RustMediaEngineNative.Ok)
                rc2 = RustMediaEngineNative.ar_media_decoder_submit(decoder, 0, 0, 0, 0, 0, ref f2);
            RustMediaEngineNative.ThrowIfFailed(rc2, "StandaloneDecoder 2560x1440 switch decode");
            try
            {
                if (f2.Width != 2560 || f2.Height != 1440)
                    throw new InvalidOperationException($"Expected switched 2560x1440 frame, got {f2.Width}x{f2.Height}.");
            }
            finally
            {
                if (f2.D3D12Resource != 0) Marshal.Release(f2.D3D12Resource);
                if (f2.D3D12Fence != 0) Marshal.Release(f2.D3D12Fence);
            }
            Console.WriteLine("PASS Rust StandaloneDecoder dynamic resolution switch (320x180 -> 2560x1440).");
        }
        finally
        {
            _ = RustMediaEngineNative.ar_media_decoder_destroy(decoder);
        }
    }

    private static byte[]? TryEncodeSingleIdr(int width, int height)
    {
        try
        {
            GStreamerNative.Initialize();
            nint enc = XboxColorConversionBenchmark.Parse(
                $"videotestsrc pattern=smpte num-buffers=2 ! video/x-raw,format=NV12,width={width},height={height},framerate=60/1,colorimetry=bt709 ! " +
                "nvh264enc bitrate=27000 bframes=0 gop-size=60 zerolatency=true ! h264parse ! " +
                "video/x-h264,stream-format=byte-stream,alignment=au ! appsink name=fixture sync=false");
            nint sink = GStreamerNative.gst_bin_get_by_name(enc, "fixture");
            try
            {
                if (GStreamerNative.gst_element_set_state(enc, 4) == 0) return null;
                nint sample = GStreamerNative.gst_app_sink_try_pull_sample(sink, 5_000_000_000);
                if (sample == 0) return null;
                try
                {
                    nint buffer = GStreamerNative.gst_sample_get_buffer(sample);
                    if (GStreamerNative.gst_buffer_map(buffer, out var map, 1) == 0) return null;
                    try
                    {
                        byte[] bytes = new byte[(int)map.Size];
                        Marshal.Copy(map.Data, bytes, 0, bytes.Length);
                        return bytes;
                    }
                    finally { GStreamerNative.gst_buffer_unmap(buffer, ref map); }
                }
                finally { GStreamerNative.gst_mini_object_unref(sample); }
            }
            finally
            {
                GStreamerNative.gst_element_set_state(enc, 1);
                GStreamerNative.gst_object_unref(sink);
                GStreamerNative.gst_object_unref(enc);
            }
        }
        catch { return null; }
    }

    private static void VerifyDecodeToVision(byte[] annexB, uint mode, string label)
    {
        var frame = new RustMediaEngineNative.VideoFrame
        {
            StructSize = (uint)Marshal.SizeOf<RustMediaEngineNative.VideoFrame>()
        };
        RustMediaEngineNative.ThrowIfFailed(
            RustMediaEngineNative.ar_media_decode_annex_b_test_tier(
                in MemoryMarshal.GetReference(annexB.AsSpan()), (nuint)annexB.Length,
                mode, ref frame),
            $"ar_media_decode_annex_b_test_tier({label})");
        ICapturedFrameSurface? surface = null;
        try
        {
            if (frame.Width != 320 || frame.Height != 180 || frame.D3D12Resource == 0 || frame.D3D12Fence == 0)
                throw new InvalidOperationException($"Unexpected Rust decoded frame metadata ({label}): {frame.Width}x{frame.Height}.");

            if (frame.DecodeTier is < 1 or > 3 || (mode != 0 && frame.DecodeTier != mode + 1))
                throw new InvalidOperationException($"Rust {label} selected unexpected tier {frame.DecodeTier}.");

            ulong hash = D3D12ClassifiedSurface.ScanResource(
                ref surface, frame.D3D12Resource, frame.D3D12Fence, frame.FenceValue,
                (int)frame.Width, (int)frame.Height, Rules);
            if (hash == 0 || hash == 0xD3F7EC18A0F85725UL)
                throw new InvalidOperationException($"Rust {label} frame produced blank/zero Vision hash 0x{hash:X16}.");

            var d12 = (D3D12ClassifiedSurface)surface!;
            uint px = d12.ReadPixel(90 * 320 + 160);
            if ((px & 0x00FFFFFFu) == 0)
                throw new InvalidOperationException($"Rust {label} frame sampled black center pixel.");

            Span<VisionBandResult> scores = stackalloc VisionBandResult[1];
            bool bandsOk = d12.TryMeasureBands([new(16, 10, 100, 0, 0, 8)], [.5f],
                new(.4f, 0, 255, 255, 255, 1, true), null, null, scores);
            if (!bandsOk) throw new InvalidOperationException($"Rust {label} D3D12 band analysis failed.");

            Console.WriteLine($"PASS Rust {label} H.264 -> D3D12 NV12 -> C# Vision: {frame.Width}x{frame.Height} tier={frame.DecodeTier} fence={frame.FenceValue} hash=0x{hash:X16} px=0x{px:X8}.");
        }
        finally
        {
            (surface as IDisposable)?.Dispose();
            if (frame.D3D12Resource != 0) Marshal.Release(frame.D3D12Resource);
            if (frame.D3D12Fence != 0) Marshal.Release(frame.D3D12Fence);
        }
    }
}
