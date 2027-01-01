using System.Reflection;
using System.Runtime.InteropServices;

namespace AccessRelayStudio.RemotePlay;

/// <summary>Versioned C ABI binding to the experimental Rust `AccessRelay.MediaEngine.dll`.</summary>
internal static partial class RustMediaEngineNative
{
    private const string Library = "relay:mediaengine";
    internal const uint AbiVersion = 9;

    internal const int Ok = 0;
    internal const int ErrInvalidArg = -1;
    internal const int ErrAbiMismatch = -2;
    internal const int ErrState = -3;
    internal const int ErrQueueFull = -4;
    internal const int ErrNotReady = -5;
    internal const int ErrNotImplemented = -6;
    internal const int ErrTransport = -7;
    internal const int ErrGpu = -8;
    internal const int ErrPanic = -99;

    internal const uint ChannelControl = 1;
    internal const uint ChannelInput = 2;
    internal const uint ChannelMessage = 3;
    internal const uint MessageOpen = 1u << 2;

    internal const uint CapD3D12Available = 1u << 0;
    internal const uint CapD3D12VideoDecode = 1u << 1;
    internal const uint CapWarpAvailable = 1u << 2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct AbiInfo
    {
        public uint AbiVersion;
        public uint StructSizeConfig;
        public uint StructSizeCallbacks;
        public uint StructSizeTelemetry;
        public uint StructSizeFrame;
        public long QpcFrequency;
        public uint Capabilities;
        public uint DetectedDecodeTier;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VideoFrame
    {
        public uint StructSize;
        public uint Width;
        public uint Height;
        public uint DecodeTier;
        public long PtsNs;
        public long DecodedQpc;
        public ulong FenceValue;
        public nint D3D12Resource; // AddRef'd ID3D12Resource* (caller must Release)
        public nint D3D12Fence;    // AddRef'd ID3D12Fence* (caller must Release)
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SessionConfig
    {
        public uint StructSize;
        public uint AbiVersion;
        public ulong Generation;
        public uint StreamBufferMs;
        public uint AudioBufferMode;
        public uint DecoderPreference;
        public byte Compose;
        public byte Present;
        public byte LowLatencyPresent;
        public byte LoopbackOnly;
        public uint Width;
        public uint Height;
        public ulong Hwnd;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void OnChannelMessageFn(nint ctx, ulong generation, uint channelKind, nint data, nuint len);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void OnCompressedVideoFn(nint ctx, ulong generation, ulong recording, long ptsNs, long qpcTicks, uint flags, nint data, nuint len);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void OnTraceFn(nint ctx, ulong generation, nint data, nuint len);

    [StructLayout(LayoutKind.Sequential)]
    internal struct SessionCallbacks
    {
        public uint StructSize;
        public uint Reserved;
        public nint Ctx;
        public nint OnChannelMessage;
        public nint OnCompressedVideo;
        public nint OnTrace;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Telemetry
    {
        public uint StructSize;
        public uint PeerState;
        public ulong Generation;
        public long TimestampQpc;
        public long QpcFrequency;
        public uint Width;
        public uint Height;
        public uint DecodeTier;
        public uint ChannelOpenMask;
        public uint TimingFlags;
        public ulong VideoPackets;
        public ulong VideoAccessUnits;
        public ulong AudioPackets;
        public ulong AcceptedWrites;
        public ulong RejectedWrites;
        public ulong Nacks;
        public ulong Plis;
        public ulong TwccPackets;
        public ulong LastSendNs;
        public ulong MaxSendNs;
        public uint PresentCount;
        public uint DecodedFrames;
        public long SyncQpcTime;
        public ulong RenderedFrames;
        public ulong DroppedFrames;
        public ulong VoiceFramesQueued;
        public int VolumePercent;
        public byte Muted;
        public byte VoiceEnabled;
        public ushort Pad2;
        public ulong VoicePacketsSent;
        public uint JitterBudgetMs;
        public byte SpsPatched;
        public byte Pad3a;
        public byte Pad3b;
        public byte Pad3c;
        public ulong PacketsLost;
        public ulong PacketsLate;
        public ulong LastDecodeUs;
        public ulong RttUs;
        public ulong JitterUs;
        public ulong VideoBytesRx;
        public ulong RecordingLost;
        public ulong StaleObservations;
        public ulong StateChanges;
        public ulong StaleReports;
        public ulong ControllerHandoffs;
        public ulong MaxHandoffUs;
    }

    private static readonly object ResolverGate = new();
    private static bool _resolverRegistered;
    internal static void EnsureResolver()
    {
        lock (ResolverGate)
        {
            if (_resolverRegistered) return;
            GStreamerNative.RegisterExtraResolver(Resolve);
            _resolverRegistered = true;
        }
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library) return 0;
        if (TryFindLibrary() is { } path && NativeLibrary.TryLoad(path, out nint handle))
            return handle;
        if (Experimental)
            throw new DllNotFoundException("The installed Experimental media engine is missing or could not load. Republish Experimental.");
        return 0;
    }

    private static bool Experimental =>
        AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool enabled) && enabled;

    internal static string? TryFindLibrary()
    {
        string baseDir = AppContext.BaseDirectory;
        if (Experimental)
        {
            // Never probe another channel or a checkout for a replacement engine.
            var installed = new FileInfo(Path.Combine(baseDir, "AccessRelay.MediaEngine.dll"));
            return installed.Exists && (installed.Attributes & FileAttributes.ReparsePoint) == 0
                ? installed.FullName : null;
        }
        string[] candidates =
        [
            Path.Combine(baseDir, "AccessRelay.MediaEngine.dll"),
            Path.Combine(baseDir, "RemotePlay", "MediaEngine", "AccessRelay.MediaEngine.dll"),
            Path.Combine(baseDir, "access_relay_media_engine.dll"),
            ..FindDevCandidates(baseDir)
        ];
        foreach (string c in candidates)
            if (File.Exists(c)) return c;
        return null;
    }

    private static IEnumerable<string> FindDevCandidates(string start)
    {
        var dir = new DirectoryInfo(start);
        for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            string rel = Path.Combine(dir.FullName, "src", "AccessRelayStudio", "RemotePlay", "MediaEngine");
            yield return Path.Combine(rel, "AccessRelay.MediaEngine.dll");
            yield return Path.Combine(rel, "target", "release", "access_relay_media_engine.dll");
            yield return Path.Combine(rel, "target", "debug", "access_relay_media_engine.dll");
        }
    }

    internal static AbiInfo CheckAbi()
    {
        EnsureResolver();
        int rc = ar_media_abi_info(out var info);
        if (rc != Ok) throw new InvalidOperationException($"Rust MediaEngine ABI probe failed ({rc}): {LastError()}");
        uint cfgSize = (uint)Marshal.SizeOf<SessionConfig>();
        uint cbSize = (uint)Marshal.SizeOf<SessionCallbacks>();
        uint telSize = (uint)Marshal.SizeOf<Telemetry>();
        uint frameSize = (uint)Marshal.SizeOf<VideoFrame>();
        if (Marshal.SizeOf<FrameSample>() != 136 || Marshal.SizeOf<ControllerStep>() != 56 ||
            Marshal.SizeOf<ObjectTiming>() != 32 || Marshal.SizeOf<ObjectMetrics>() != 176)
            throw new InvalidOperationException("Unexpected Rust frame, controller or detector metric layout.");
        if (info.AbiVersion != AbiVersion ||
            info.StructSizeConfig != cfgSize ||
            info.StructSizeCallbacks != cbSize ||
            info.StructSizeTelemetry != telSize ||
            info.StructSizeFrame != frameSize)
        {
            throw new InvalidOperationException(
                $"Rust MediaEngine ABI mismatch: got v{info.AbiVersion} ({info.StructSizeConfig}/{info.StructSizeCallbacks}/{info.StructSizeTelemetry}/{info.StructSizeFrame}), " +
                $"expected v{AbiVersion} ({cfgSize}/{cbSize}/{telSize}/{frameSize}).");
        }
        return info;
    }

    internal static string LastError()
    {
        Span<byte> buf = stackalloc byte[512];
        nuint len = ar_media_last_error(ref MemoryMarshal.GetReference(buf), (nuint)buf.Length);
        return System.Text.Encoding.UTF8.GetString(buf[..(int)Math.Min(len, (nuint)buf.Length)]);
    }

    internal static void ThrowIfFailed(int rc, string operation)
    {
        if (rc != Ok) throw new InvalidOperationException($"{operation} failed ({rc}): {LastError()}");
    }

    [LibraryImport(Library)] internal static partial nint ar_media_ingress_probe();
    [LibraryImport(Library)] internal static partial int ar_media_abi_info(out AbiInfo outInfo);
    [LibraryImport(Library)] internal static partial nuint ar_media_last_error(ref byte buf, nuint cap);
    [LibraryImport(Library)] internal static partial int ar_media_session_create(in SessionConfig config, in SessionCallbacks callbacks, out nint outHandle);
    [LibraryImport(Library)] internal static partial int ar_media_session_get_offer(nint handle, ref byte buf, nuint cap, out nuint outLen);
    [LibraryImport(Library)] internal static partial int ar_media_session_get_local_candidates(nint handle, ref byte buf, nuint cap, out nuint outLen);
    [LibraryImport(Library)] internal static partial int ar_media_session_accept_answer(nint handle, in byte sdp, nuint len);
    [LibraryImport(Library)] internal static partial int ar_media_session_add_remote_ice(nint handle, in byte lines, nuint len, in byte configuredCsv, nuint cfgLen);
    [LibraryImport(Library)] internal static partial int ar_media_session_send_channel_text(nint handle, uint channelKind, in byte text, nuint len);
    [StructLayout(LayoutKind.Sequential)]
    internal struct Pad
    {
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LeftX, LeftY, RightX, RightY;
        public Pad(Core.ControllerState value)
        {
            Buttons = value.Buttons;
            LeftTrigger = value.LeftTrigger;
            RightTrigger = value.RightTrigger;
            LeftX = value.LeftX;
            LeftY = value.LeftY;
            RightX = value.RightX;
            RightY = value.RightY;
        }
        public readonly Core.ControllerState Value => new(Buttons, LeftTrigger, RightTrigger, LeftX, LeftY, RightX, RightY);
    }

    [LibraryImport(Library)] internal static partial int ar_media_controller_idle_v1(nint handle, uint action);
    [LibraryImport(Library)] internal static partial int ar_media_controller_attach(nint handle, out ulong id);
    [LibraryImport(Library)] internal static partial int ar_media_controller_detach(nint handle, ulong id);
    [LibraryImport(Library)] internal static partial int ar_media_controller_current(nint handle, ulong id);
    [LibraryImport(Library)] internal static partial int ar_media_controller_write(nint handle, ulong id, Pad pad, long at);
    [LibraryImport(Library)] internal static partial int ar_media_session_send_controller(nint handle, in byte bytes, nuint len);
    [LibraryImport(Library)] internal static partial int ar_media_session_get_swapchain(nint handle, out nint outSwapChain);
    [LibraryImport(Library)] internal static partial int ar_media_session_resize_swapchain(nint handle, uint width, uint height);
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTiming
    {
        public ulong Sequence, Epoch;
        public long PtsNs, First, Marker, Exit, Input, Output, Submitted;
        public uint Submission, ShownCount;
        public long ShownDecode, Shown;
    }

    [LibraryImport(Library)] internal static partial int ar_media_session_recording(nint handle, ulong token);
    [LibraryImport(Library)] internal static partial int ar_media_session_timings(nint handle, ulong after, long ticks,
        ref NativeTiming output, nuint capacity, nuint stride, out nuint written);
    [LibraryImport(Library)] internal static partial int ar_media_session_pull_frame(nint handle, uint timeoutMs, ref VideoFrame outFrame, out nint lease);
    [LibraryImport(Library)] internal static partial void ar_media_release_picture(nint lease);
    [LibraryImport(Library)] internal static partial int ar_media_decode_annex_b_test(in byte annexB, nuint len, byte forceSoftware, ref VideoFrame outFrame);
    [LibraryImport(Library)] internal static partial int ar_media_decode_annex_b_test_tier(in byte annexB, nuint len, uint mode, ref VideoFrame outFrame);
    [LibraryImport(Library)] internal static partial int ar_media_session_set_caption_tap(nint handle, nint callback);
    [LibraryImport(Library)] internal static partial int ar_media_session_allow_voice(nint handle, byte accepted);
    [LibraryImport(Library)] internal static partial int ar_media_session_create_voice_offer(nint handle, ref byte buf, nuint cap, out nuint outLen);
    [LibraryImport(Library)] internal static partial int ar_media_session_request_keyframe(nint handle);
    [LibraryImport(Library)] internal static partial int ar_media_session_get_decoder_sequence(nint handle, ref byte buf, nuint cap, out nuint outLen);
    [LibraryImport(Library)] internal static partial int ar_media_warmup(uint hintWidth, uint hintHeight);
    [LibraryImport(Library)] internal static partial int ar_media_decoder_create(byte forceSoftware, out nint outDecoder);
    [LibraryImport(Library)] internal static partial int ar_media_decoder_create_ex(byte forceSoftware, uint hintWidth, uint hintHeight, ulong hwnd, byte lowLatency, out nint outDecoder);
    [LibraryImport(Library)] internal static partial int ar_media_decoder_present_stats(nint handle, out uint outPresentCount, out uint outRefreshCount, out long outSyncQpc);
    [LibraryImport(Library)] internal static partial int ar_media_decoder_submit(nint decoder, nint annexB, nuint len, long ptsNs, byte idr, byte discontinuity, ref VideoFrame outFrame);
    [LibraryImport(Library)] internal static partial int ar_media_decoder_destroy(nint decoder);
    [LibraryImport(Library)] internal static partial int ar_media_session_set_volume(nint handle, int percent, byte muted);
    [LibraryImport(Library)] internal static partial int ar_media_session_send_voice_pcm(nint handle, in float samples, nuint count, int leadMs);
    [LibraryImport(Library)] internal static partial int ar_media_session_telemetry(nint handle, ref Telemetry outTelemetry);
    [LibraryImport(Library)] internal static partial int ar_media_session_stop(nint handle);
    [LibraryImport(Library)] internal static partial int ar_media_session_destroy(nint handle);
}
