using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using AccessRelayStudio.Output;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static class XboxMediaBackendSelection
{
    internal static XboxMediaBackend? Override { get; set; }

    internal static XboxMediaBackend Selected
    {
        get
        {
            if (AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool experimental) && experimental)
                return XboxMediaBackend.Rust;
            if (Override is { } explicitChoice) return explicitChoice;
            string? env = Environment.GetEnvironmentVariable("ACCESSRELAY_MEDIA_BACKEND");
            return string.Equals(env, "rust", StringComparison.OrdinalIgnoreCase)
                ? XboxMediaBackend.Rust
                : XboxMediaBackend.GStreamer;
        }
    }

    internal static IXboxMediaBackendFactory CreateFactory(XboxMediaBackend? backend = null) =>
        (backend ?? Selected) switch
        {
            XboxMediaBackend.Rust => new RustMediaBackendFactory(),
            _ => new GStreamerMediaBackendFactory()
        };
}

internal sealed class RustMediaBackendFactory : IXboxMediaBackendFactory
{
    private static int _warmed;
    public XboxMediaBackend Backend => XboxMediaBackend.Rust;
    public void CheckInstallation()
    {
        var info = RustMediaEngineNative.CheckAbi();
        if ((info.Capabilities & CapD3D12Available) != 0 && Interlocked.Exchange(ref _warmed, 1) == 0)
            _ = ar_media_warmup(2560, 1440);
    }
    public bool SupportsComposition() => (RustMediaEngineNative.CheckAbi().Capabilities & CapD3D12Available) != 0;
    public IXboxMediaPeer Create(bool present, Action<string>? trace, nint playbackWindow, bool forceCpu,
        GStreamerTiming? timing, bool compose, XboxVideoPreferences video) =>
        new RustMediaPeer(present, trace, playbackWindow, compose, video);
}

/// <summary>Managed `IXboxMediaPeer` wrapper over `AccessRelay.MediaEngine.dll`.</summary>
internal sealed class RustMediaPeer : IXboxMediaPeer, IRustDecodedVideoTrack
{
    private static long _nextGeneration;
    private readonly object _gate = new();
    private readonly Action<string>? _trace;
    private readonly XboxVideoPreferences _video;
    private readonly ulong _generation;
    private readonly OnChannelMessageFn _onChannelMessage;
    private readonly OnCompressedVideoFn _onCompressedVideo;
    private readonly OnTraceFn _onTrace;
    private nint _handle;
    private nint _swapChain;
    private bool _disposed;
    private bool _handshakeSent, _authorized;
    private int _ack;
    private XboxTitleInfo? _title;
    private ulong _lease;
    private bool WriterReady => !_disposed && _handle != 0 && _lease != 0 && ar_media_controller_current(_handle, _lease) == Ok;
    private ulong _engine;
    private bool AcquireWriter() => !StudioRuntime.Experimental && (WriterReady ||
        (_engine == 0 && _handle != 0 && !_disposed && ar_media_controller_attach(_handle, out _lease) == Ok));
    private void ReleaseWriter()
    {
        if (_handle != 0 && _lease != 0) _ = ar_media_controller_detach(_handle, _lease);
        _lease = 0;
    }
    private bool WritePad(ControllerState pad, long sampledAt)
    {
        if (_disposed || _handle == 0 || _lease == 0) return false;
        long start = Stopwatch.GetTimestamp();
        if (ar_media_controller_write(_handle, _lease, new Pad(pad), sampledAt > 0 ? sampledAt : start) != Ok)
            return false;
        _sendMs[_sends++ % _sendMs.Length] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return true;
    }
    private OutputLease? _output;
    private bool _guideDown;
    private readonly XboxStatsCollector _stats = new();
    private IStreamRecorder? _recorder, _diagnostics;
    private ulong _recordingToken, _lastTiming, _recordingLost, _lastEpoch;
    private readonly NativeTiming[] _timings = new NativeTiming[240];
    private static readonly nuint TimingSize = (nuint)Marshal.SizeOf<NativeTiming>();
    private readonly ManualResetEventSlim _observing = new(false);
    private readonly object _pullGate = new();
    private long _subscriptionStart, _recordingStart, _diagnosticStart;
    private DirectStreamMetrics? _latest;
    private Action<DecodedBgraFrame>? _frame;
    private TryPublishTexture? _onTexture;
    private Action? _ended;
    private VideoFrame _activeFrame;
    private int _hasActiveFrame;
    private bool _spsPatched;
    private int _actualWidth, _actualHeight;
    private uint _prevDecoded;
    private long _prevStatsTicks;
    private string? _decoderSeqCache;
    private long _decoderSeqReadAt;

    public XboxMediaBackend Backend => XboxMediaBackend.Rust;
    public nint SwapChain => _swapChain;
    public XboxTitleInfo? Title => Volatile.Read(ref _title);
    public event Action<XboxTitleInfo>? TitleChanged;
    public string DecoderSequence
    {
        get
        {
            long now = Stopwatch.GetTimestamp();
            if (_decoderSeqCache is not null && Stopwatch.GetElapsedTime(_decoderSeqReadAt, now).TotalSeconds < 1.0)
                return _decoderSeqCache;
            byte[] buf = new byte[512];
            lock (_gate)
            {
                if (_disposed || _handle == 0) return _decoderSeqCache ?? "SPS unavailable";
                if (ar_media_session_get_decoder_sequence(_handle, ref buf[0], (nuint)buf.Length, out nuint len) == Ok && len > 0)
                {
                    _decoderSeqCache = Encoding.UTF8.GetString(buf, 0, (int)Math.Min(len, (nuint)buf.Length));
                    _decoderSeqReadAt = now;
                }
            }
            return _decoderSeqCache ?? "SPS unavailable";
        }
    }
    public ICompressedVideoSource Compressed => this;
    public DirectStreamMetrics? LatestTelemetry => _stats.WithFreeze(Volatile.Read(ref _latest));

    internal RustMediaPeer(bool present, Action<string>? trace, nint playbackWindow, bool compose,
        XboxVideoPreferences? video = null, bool loopbackOnly = false)
    {
        _ = CheckAbi();
        _trace = trace;
        _video = video ?? new();
        _generation = (ulong)Interlocked.Increment(ref _nextGeneration);
        var (w, h) = _video.DisplaySize;
        _actualWidth = w;
        _actualHeight = h;

        _onChannelMessage = HandleChannelMessage;
        _onCompressedVideo = HandleCompressedVideo;
        _onTrace = HandleTrace;

        var cfg = new SessionConfig
        {
            StructSize = (uint)Marshal.SizeOf<SessionConfig>(),
            AbiVersion = AbiVersion,
            Generation = _generation,
            StreamBufferMs = (uint)_video.StreamBuffer,
            AudioBufferMode = (uint)_video.AudioBuffer,
            DecoderPreference = (uint)_video.Decoder,
            Compose = compose ? (byte)1 : (byte)0,
            Present = present ? (byte)1 : (byte)0,
            LowLatencyPresent = GStreamerPeer.LowLatencyPresentationEnabled ? (byte)1 : (byte)0,
            LoopbackOnly = loopbackOnly ? (byte)1 : (byte)0,
            Width = (uint)w,
            Height = (uint)h,
            Hwnd = (ulong)playbackWindow
        };
        var cbs = new SessionCallbacks
        {
            StructSize = (uint)Marshal.SizeOf<SessionCallbacks>(),
            OnChannelMessage = StudioRuntime.Experimental ? 0 : Marshal.GetFunctionPointerForDelegate(_onChannelMessage),
            OnCompressedVideo = StudioRuntime.Experimental ? 0 : Marshal.GetFunctionPointerForDelegate(_onCompressedVideo),
            OnTrace = StudioRuntime.Experimental ? 0 : Marshal.GetFunctionPointerForDelegate(_onTrace)
        };
        ThrowIfFailed(ar_media_session_create(in cfg, in cbs, out _handle), "ar_media_session_create");
        if (!RustEngineAudio.Enabled)
        {
            CaptionAudioSession.XboxChanged += UpdateCaptionTap;
            if (CaptionAudioSession.WantsXbox) UpdateCaptionTap();
        }
        if (compose && ar_media_session_get_swapchain(_handle, out nint sc) == Ok)
            _swapChain = sc;
    }

    private bool _audioAttached;

    internal unsafe MediaAudioStatus AudioRoute(uint mode = 0)
    {
        lock (_gate)
        {
            if (_disposed || _handle == 0 || (mode != 1 && !_audioAttached)) return default;
            try
            {
                int result = ar_audio_route_v1(_handle, _generation, mode, out var status, (nuint)sizeof(MediaAudioStatus));
                if (mode == 1) _audioAttached = result == Ok;
                if (mode == 2) _audioAttached = false;
                if (result == Ok) return status;
                if (mode == 1) _trace?.Invoke("The Xbox voice route could not be attached to the media session.");
            }
            catch (EntryPointNotFoundException)
            {
                _audioAttached = false;
                _trace?.Invoke("The installed media engine does not support Experimental voice routing.");
            }
            return default;
        }
    }

    private unsafe void UpdateCaptionTap()
    {
        lock (_gate)
        {
            if (_disposed || _handle == 0) return;
            delegate* unmanaged[Cdecl]<short*, nuint, long, void> callback = &OnCaptionAudio;
            if (ar_media_session_set_caption_tap(_handle, CaptionAudioSession.WantsXbox ? (nint)callback : 0) != Ok)
                _trace?.Invoke("The Xbox caption audio tap could not be updated.");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe void OnCaptionAudio(short* samples, nuint count, long ticks)
    {
        try
        {
            if (samples != null && count is > 0 and <= 960)
                CaptionAudioSession.OfferXbox(new ReadOnlySpan<short>(samples, (int)count), ticks);
        }
        catch (Exception) { /* Never unwind managed exceptions into Rust. */ }
    }

    private void HandleChannelMessage(nint ctx, ulong gen, uint kind, nint data, nuint len)
    {
        if (gen != _generation || kind != ChannelMessage || data == 0 || len == 0 || len > 16384) return;
        try
        {
            string message = Marshal.PtrToStringUTF8(data, (int)len);
            using var json = JsonDocument.Parse(message);
            if (XboxTitleInfo.IsTitleMessage(json.RootElement))
            {
                var title = XboxTitleInfo.Read(json.RootElement);
                if (title is not null && Interlocked.Exchange(ref _title, title) != title)
                    TitleChanged?.Invoke(title);
            }
            if (json.RootElement.TryGetProperty("type", out var type) && type.GetString() == "HandshakeAck")
                Volatile.Write(ref _ack, 1);
        }
        catch (Exception) { /* Never unwind managed exceptions into Rust. */ }
    }

    private void HandleCompressedVideo(nint ctx, ulong gen, ulong recording, long ptsNs, long qpcTicks, uint flags, nint data, nuint len)
    {
        if (gen != _generation || data == 0 || len == 0 || len > 8 * 1024 * 1024) return;
        try
        {
            bool isKey = (flags & 1u) != 0;
            long arrival = qpcTicks > 0 ? qpcTicks : Stopwatch.GetTimestamp();
            IStreamRecorder? rec, diag;
            lock (_gate)
            {
                if (_disposed || _recordingToken != recording) return;
                rec = arrival >= _recordingStart ? _recorder : null;
                diag = arrival >= _diagnosticStart ? _diagnostics : null;
            }
            if (rec is null && diag is null) return;
            int cw = Volatile.Read(ref _actualWidth);
            int ch = Volatile.Read(ref _actualHeight);
            string? caps = isKey
                ? $"video/x-h264,stream-format=byte-stream,alignment=au,width={cw},height={ch},framerate=60/1"
                : null;
            unsafe
            {
                var span = new ReadOnlySpan<byte>((void*)data, (int)len);
                rec?.OfferBytes(span, ptsNs, arrival, isKey, caps);
                diag?.OfferBytes(span, ptsNs, arrival, isKey, caps);
            }
            if ((rec?.TakeKeyframeRequest() == true) || (diag?.TakeKeyframeRequest() == true))
            {
                lock (_gate)
                    if (!_disposed && _handle != 0 && recording == _recordingToken)
                        _ = ar_media_session_request_keyframe(_handle);
            }
        }
        catch (Exception) { /* Never unwind managed exceptions into Rust. */ }
    }

    private void HandleTrace(nint ctx, ulong gen, nint data, nuint len)
    {
        if (gen != _generation || data == 0 || len == 0 || len > 4096) return;
        try { _trace?.Invoke(Marshal.PtrToStringUTF8(data, (int)len)); }
        catch (Exception) { /* Never unwind managed exceptions into Rust. */ }
    }

    private Telemetry ReadNativeTelemetry()
    {
        var t = new Telemetry { StructSize = (uint)Marshal.SizeOf<Telemetry>() };
        lock (_gate)
        {
            if (_disposed || _handle == 0) return t;
            _ = ar_media_session_telemetry(_handle, ref t);
        }
        return t;
    }

    public bool IsConnected => ReadNativeTelemetry().PeerState == 2;
    public bool HasControllerOutput
    {
        get
        {
            lock (_gate) return _engine == 0 ? _output is not null && WriterReady :
                !_disposed && EngineView(out var s) && s.Live && s.RouteReady;
        }
    }

    private bool EngineView(out EngineSnapshot snapshot)
    {
        EngineEvent unused = default;
        return ar_engine_read_v1(_engine, out snapshot, 0, ref unused, 0, out _) == Ok && !snapshot.Failed;
    }

    internal bool AvailableToEngine { get { lock (_gate) return !_disposed && _authorized && _handle != 0; } }

    internal void ReserveEngine(ulong engine)
    {
        lock (_gate)
        {
            if (!AvailableToEngine || _engine != 0 || _output is not null || _guideDown || engine == 0)
                throw new InvalidOperationException("The controller channel is unavailable.");
            ReleaseWriter();
            _engine = engine;
        }
    }
    public bool IsOpen => (ReadNativeTelemetry().ChannelOpenMask & ChannelInput) != 0;

    public (int Width, int Height) CompositionSize(bool waitForFrame = false) =>
        _swapChain == 0 ? default : (Volatile.Read(ref _actualWidth), Volatile.Read(ref _actualHeight));

    internal bool ResizeComposition(int width, int height)
    {
        if (width <= 0 || height <= 0) return false;
        lock (_gate)
        {
            if (_disposed || _handle == 0) return false;
            if (ar_media_session_resize_swapchain(_handle, (uint)width, (uint)height) != Ok)
                return false;
            Volatile.Write(ref _actualWidth, width);
            Volatile.Write(ref _actualHeight, height);
            return true;
        }
    }

    public string CreateOffer(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] buf = new byte[32_768];
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _handle == 0, this);
            ThrowIfFailed(ar_media_session_get_offer(_handle, ref buf[0], (nuint)buf.Length, out nuint len),
                "ar_media_session_get_offer");
            return Encoding.UTF8.GetString(buf, 0, (int)len);
        }
    }

    public void AcceptAnswer(string answer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] utf8 = Encoding.UTF8.GetBytes(answer);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _handle == 0, this);
            ThrowIfFailed(ar_media_session_accept_answer(_handle, in MemoryMarshal.GetReference(utf8.AsSpan()), (nuint)utf8.Length),
                "ar_media_session_accept_answer");
        }
    }

    public Task<XboxIce[]> LocalIceAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] buf = new byte[4096];
        string text;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _handle == 0, this);
            ThrowIfFailed(ar_media_session_get_local_candidates(_handle, ref buf[0], (nuint)buf.Length, out nuint len),
                "ar_media_session_get_local_candidates");
            text = Encoding.UTF8.GetString(buf, 0, (int)len);
        }
        var items = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => new XboxIce(line, 0, "0"))
            .ToArray();
        return Task.FromResult(items);
    }

    public void AddRemoteIce(IEnumerable<XboxIce> candidates)
    {
        var list = candidates as IReadOnlyList<XboxIce> ?? candidates.ToArray();
        string lines = string.Join("\r\n", list.Select(c => c.Candidate));
        // Forward inferred/configured unicast UDP host endpoints so Rust ICE fallback matches XboxIceCandidates.
        var endpoints = new List<string>();
        foreach (var item in list)
        {
            if (string.IsNullOrEmpty(item.Candidate)) continue;
            var parts = item.Candidate.Trim().TrimStart('a', '=').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 6 && parts[2].Equals("UDP", StringComparison.OrdinalIgnoreCase) &&
                System.Net.IPAddress.TryParse(parts[4], out var ip) &&
                !System.Net.IPAddress.IsLoopback(ip) &&
                ushort.TryParse(parts[5], out ushort port) && port > 0)
            {
                endpoints.Add(ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                    ? $"[{ip}]:{port}" : $"{ip}:{port}");
            }
        }
        string cfgCsv = string.Join(",", endpoints.Distinct(StringComparer.Ordinal));
        byte[] utf8 = Encoding.UTF8.GetBytes(lines);
        byte[] cfgUtf8 = Encoding.UTF8.GetBytes(cfgCsv);
        byte empty = 0;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _handle == 0, this);
            ThrowIfFailed(ar_media_session_add_remote_ice(_handle,
                in (utf8.Length > 0 ? ref utf8[0] : ref empty), (nuint)utf8.Length,
                in (cfgUtf8.Length > 0 ? ref cfgUtf8[0] : ref empty), (nuint)cfgUtf8.Length),
                "ar_media_session_add_remote_ice");
        }
    }

    private ulong _lastMessage;
    private void ReadChannelState()
    {
        if (!StudioRuntime.Experimental) return;
        ulong value;
        lock (_gate)
        {
            if (_disposed || _handle == 0) return;
            ThrowIfFailed(ar_media_session_channel_v1(_handle, _generation, out value), nameof(ar_media_session_channel_v1));
            if (_lastMessage == value) return;
            _lastMessage = value;
        }
        if ((value & 1) != 0) Volatile.Write(ref _ack, 1);
        if ((value & 2) == 0) return;
        var title = new XboxTitleInfo((uint)(value >> 32), (value & 4) != 0);
        if (Interlocked.Exchange(ref _title, title) == title) return;
        try { TitleChanged?.Invoke(title); }
        catch (Exception e) { Trace.TraceWarning("Title notification failed. {0}", e.GetType().Name); }
    }

    public bool AdvanceHandshake()
    {
        ReadChannelState();
        if (_authorized) return true;
        var tel = ReadNativeTelemetry();
        if (tel.PeerState >= 3) throw new XboxPlaybackFault("connectionLost", "The Xbox transport closed during channel setup.");
        if ((tel.ChannelOpenMask & MessageOpen) == 0 || (tel.ChannelOpenMask & ChannelControl) == 0 || (tel.ChannelOpenMask & ChannelInput) == 0)
            return false;
        if (!_handshakeSent)
        {
            SendText(ChannelMessage, "{\"type\":\"Handshake\",\"version\":\"messageV1\",\"id\":\"0\",\"cv\":\"\"}");
            _handshakeSent = true;
            return false;
        }
        if (Volatile.Read(ref _ack) == 0) return false;
        var json = GStreamerMessages.Default;
        SendText(ChannelControl, JsonSerializer.Serialize(new Authorization("authorizationRequest", "4BDB3609-C1F1-4195-9B37-FEFF45DA8B8E"), json.Authorization));
        SendText(ChannelControl, JsonSerializer.Serialize(new StreamConfig("Config", "/streaming/characteristics/dimensionschanged",
            Guid.NewGuid().ToString(), "", JsonSerializer.Serialize(_video.Display, json.DimensionsConfig)), json.StreamConfig));
        if (_video.Video is { } video)
            SendText(ChannelControl, JsonSerializer.Serialize(video, json.VideoPreference));
        if (_video.Update is { } update)
            SendText(ChannelControl, JsonSerializer.Serialize(update, json.ResolutionUpdate));
        lock (_gate)
        {
            // Experimental announces the input protocol without taking a
            // managed lease. The same native writer also owns idle Guide.
            bool ready = StudioRuntime.Experimental
                ? !_disposed && _handle != 0 && ar_media_controller_idle_v1(_handle, 0) == Ok
                : AcquireWriter();
            if (!ready) throw new XboxPlaybackFault("connectionLost", "The controller channel could not be acquired.");
            _authorized = true;
        }
        return true;
    }

    private void SendText(uint channelKind, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        lock (_gate)
        {
            if (_disposed || _handle == 0) return;
            ThrowIfFailed(ar_media_session_send_channel_text(_handle, channelKind, in utf8[0], (nuint)utf8.Length),
                "ar_media_session_send_channel_text");
        }
    }

    // Native telemetry exposes the last and maximum send duration only. Keep the same
    // fixed local timing window as the GStreamer backend, without retaining input.
    private readonly double[] _sendMs = new double[256];
    private long _sends;

    public bool TrySend(ReadOnlySpan<byte> report)
    {
        lock (_gate)
        {
            if (StudioRuntime.Experimental || _disposed || _handle == 0 || report.IsEmpty) return false;
            long start = Stopwatch.GetTimestamp();
            bool accepted = ar_media_session_send_controller(_handle, in MemoryMarshal.GetReference(report), (nuint)report.Length) == Ok;
            if (accepted) _sendMs[_sends++ % _sendMs.Length] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return accepted;
        }
    }

    public bool CheckTransport()
    {
        ReadChannelState();
        uint state = ReadNativeTelemetry().PeerState;
        if (state == 4) throw new XboxPlaybackFault("connectionLost", "Rust MediaEngine transport failed.");
        if (state == 6) throw new XboxPlaybackFault("channelTransport", "An Xbox data channel closed.");
        if (state == 7) throw new XboxPlaybackFault("mediaStalled", "No Xbox video frames are arriving.");
        if (state >= 3 && _authorized) throw new XboxPlaybackFault("connectionLost", "Rust MediaEngine transport closed.");
        return true;
    }

    public void UseLoopbackOnly() { }
    public bool WaitForObservation(CancellationToken ct)
    {
        _observing.Wait(ct);
        return !ct.IsCancellationRequested && !Volatile.Read(ref _disposed);
    }
    public bool TryReadRustFrame(nint token, out nint resource, out nint fence, out ulong fenceValue, out long ptsNs)
    {
        if (Volatile.Read(ref _hasActiveFrame) != 0 && _activeFrame.D3D12Resource == token && token != 0)
        {
            resource = _activeFrame.D3D12Resource;
            fence = _activeFrame.D3D12Fence;
            fenceValue = _activeFrame.FenceValue;
            ptsNs = _activeFrame.PtsNs;
            return true;
        }
        resource = 0;
        fence = 0;
        fenceValue = 0;
        ptsNs = -1;
        return false;
    }

    public void PullFrame(ulong timeoutNs = 10_000_000)
    {
        uint timeoutMs = (uint)Math.Clamp(timeoutNs / 1_000_000, 1, 500);
        var frame = new VideoFrame { StructSize = (uint)Marshal.SizeOf<VideoFrame>() };
        nint lease;
        // Keep destruction out of a pending pull without holding the command gate while waiting.
        lock (_pullGate)
        {
            nint handle;
            lock (_gate) { if (_disposed || _handle == 0 || _frame is null) return; handle = _handle; }
            if (ar_media_session_pull_frame(handle, timeoutMs, ref frame, out lease) != Ok) return;
        }
        try
        {
            if (frame.D3D12Resource == 0 || frame.Width == 0 || frame.Height == 0) return;
            Action<DecodedBgraFrame>? callback;
            TryPublishTexture? onTexture;
            lock (_gate)
            {
                if (_disposed || frame.DecodedQpc < _subscriptionStart) return;
                callback = _frame;
                onTexture = _onTexture;
            }
            if (callback is null && onTexture is null) return;
            long now = Stopwatch.GetTimestamp();
            long decodedQpc = frame.DecodedQpc > 0 ? frame.DecodedQpc : now;
            Volatile.Write(ref _actualWidth, (int)frame.Width);
            Volatile.Write(ref _actualHeight, (int)frame.Height);
            long? receipt = decodedQpc;
            if (onTexture is not null)
            {
                _activeFrame = frame;
                Volatile.Write(ref _hasActiveFrame, 1);
                try
                {
                    if (onTexture(frame.D3D12Resource, (int)frame.Width, (int)frame.Height, receipt))
                        return;
                }
                finally
                {
                    Volatile.Write(ref _hasActiveFrame, 0);
                    _activeFrame = default;
                }
            }
            if (callback is null) return;
            ICapturedFrameSurface? surf = null;
            try
            {
                _ = D3D12ClassifiedSurface.ScanResource(ref surf, frame.D3D12Resource, frame.D3D12Fence,
                    frame.FenceValue, (int)frame.Width, (int)frame.Height,
                    new(120, 25, 100, 40, 148, 22, 115, 85, 65, 0, 60));
                byte[] bgra = surf!.ReadPixels();
                unsafe
                {
                    fixed (byte* p = bgra)
                        callback(new((nint)p, bgra.Length, (int)frame.Width * 4, (int)frame.Width, (int)frame.Height,
                            receipt, frame.PtsNs));
                }
            }
            finally { (surf as IDisposable)?.Dispose(); }
        }
        finally
        {
            if (frame.D3D12Resource != 0) Marshal.Release(frame.D3D12Resource);
            if (frame.D3D12Fence != 0) Marshal.Release(frame.D3D12Fence);
            ar_media_release_picture(lease);
        }
    }

    private void ReadTimings(Telemetry snapshot)
    {
        // One bounded transfer per statistics interval, independent of preview subscriptions.
        nuint count;
        lock (_gate)
        {
            if (_disposed || _handle == 0 || ar_media_session_timings(_handle, _lastTiming, 0,
                ref _timings[0], (nuint)_timings.Length, TimingSize, out count) != Ok || count > (nuint)_timings.Length) return;
        }
        if (snapshot.RecordingLost > _recordingLost)
        {
            _trace?.Invoke($"Recording queue dropped {snapshot.RecordingLost - _recordingLost} pictures. Resuming at a keyframe.");
            _recordingLost = snapshot.RecordingLost;
        }
        if (snapshot.Width > 0 && snapshot.Height > 0)
        {
            Volatile.Write(ref _actualWidth, (int)snapshot.Width);
            Volatile.Write(ref _actualHeight, (int)snapshot.Height);
            _stats.Dimensions((int)snapshot.Width, (int)snapshot.Height);
        }
        for (int i = 0; i < (int)count; i++)
        {
            var row = _timings[i];
            if (row.Sequence <= _lastTiming || row.Output <= 0) continue;
            if (row.Sequence != _lastTiming + 1 || _lastEpoch != row.Epoch)
            {
                if (row.Sequence > _lastTiming + 1)
                    _trace?.Invoke($"Skipped {row.Sequence - _lastTiming - 1} timing samples.");
                _stats.ResetNativeTimeline();
            }
            _lastTiming = row.Sequence;
            _lastEpoch = row.Epoch;
            if (row.Input > 0 && row.Input <= row.Output)
            {
                _stats.Clock.NativeDeparture(row.PtsNs, row.First, row.Marker, row.Exit);
                _stats.FrameAt(row.PtsNs, false, row.Input, snapshot.SpsPatched != 0);
            }
            _stats.FrameAt(row.PtsNs, true, row.Output, snapshot.SpsPatched != 0, native: true);
            if (row.ShownDecode > 0 && row.Shown >= row.ShownDecode)
                _stats.Clock.Stages.Presented(row.ShownDecode, row.Shown);
        }
    }

    public XboxTransportStats ReadStats(CancellationToken ct)
    {
        var t = ReadNativeTelemetry();
        ReadTimings(t);
        double[] timings;
        lock (_gate) timings = _sendMs[..(int)Math.Min(_sendMs.Length, _sends)];
        Volatile.Write(ref _spsPatched, t.SpsPatched != 0);
        long now = t.TimestampQpc > 0 ? t.TimestampQpc : Stopwatch.GetTimestamp();
        var gaps = _stats.ReadGaps(now);
        double? rttMs = (t.TimingFlags & 3) != 0 ? t.RttUs / 1000.0 : null;
        double? jitterMs = (t.TimingFlags & 4) != 0 ? t.JitterUs / 1000.0 : null;
        double? decodeMs = (t.TimingFlags & 8) != 0 ? t.LastDecodeUs / 1000.0 : null;
        double? videoMbps = _stats.SampleVideoBytes(sameStream: true, t.VideoBytesRx > 0 ? t.VideoBytesRx : null, now);
        double? decodedFps = null;
        if (_prevStatsTicks > 0 && now > _prevStatsTicks)
            decodedFps = unchecked(t.DecodedFrames - _prevDecoded) / Stopwatch.GetElapsedTime(_prevStatsTicks, now).TotalSeconds;
        _prevDecoded = t.DecodedFrames;
        _prevStatsTicks = now;
        string rttSource = (t.TimingFlags & 3) switch
        {
            1 => "Rust str0m video RTCP", 2 => "Rust str0m peer", 3 => "Rust str0m ICE", _ => "Rust MediaEngine"
        };
        string decoderName = t.DecodeTier switch
        {
            1 => "rust-d3d12video",
            2 => "rust-dxva-mft",
            3 => "rust-sw-mft",
            _ => $"rust-tier-{t.DecodeTier}"
        };
        var stats = new XboxTransportStats(
            now, rttMs, jitterMs, decodeMs, decodedFps, (int)t.Width, (int)t.Height,
            t.JitterBudgetMs > 0 ? t.JitterBudgetMs : null,
            (long)t.PacketsLost, (long)t.DroppedFrames, null, rttSource)
        {
            DecodedAudioBuffers = t.AudioPackets,
            VoicePacketsSent = (long)t.VoicePacketsSent,
            RenderedFrames = t.RenderedFrames,
            RenderDroppedFrames = t.DroppedFrames,
            VideoMbps = videoMbps,
            RecentLate = (long)t.PacketsLate,
            MaxDecodeGapMs = gaps.Max,
            Gaps = gaps.Gaps,
            VideoGap = gaps.VideoGap,
            Path = _stats.Clock.TakeSample(),
            VideoDecoder = decoderName,
            ColorConversion = "D3D12 GPU",
            VideoMemory = "D3D12",
            ControllerWrites = XboxTransportStats.Handoff((long)t.AcceptedWrites, (long)t.RejectedWrites, timings),
            ControllerStateChanges = (long)t.StateChanges
        };
        foreach (var gap in stats.Gaps) _trace?.Invoke(XboxStatsCollector.DescribeGap(gap));
        Volatile.Write(ref _latest, stats.Reading);
        return stats;
    }

    public XboxStatsCollector.VideoInterval TakeVideoInterval() => _stats.TakeVideoInterval();
    public long TakeDisplayOverruns() => 0;
    public (ulong? Rendered, ulong? Dropped) Presentation()
    {
        var t = ReadNativeTelemetry();
        return (t.RenderedFrames, t.DroppedFrames);
    }

    public string TransportDescription()
    {
        var t = ReadNativeTelemetry();
        return $"Rust str0m state={t.PeerState}, packets={t.VideoPackets}, aus={t.VideoAccessUnits}, nacks={t.Nacks}, plis={t.Plis}.";
    }

    public string ChannelStatesDescription()
    {
        uint mask = ReadNativeTelemetry().ChannelOpenMask;
        return $"channels control={((mask & ChannelControl) != 0 ? "open" : "closed")}, input={((mask & ChannelInput) != 0 ? "open" : "closed")}, message={((mask & MessageOpen) != 0 ? "open" : "closed")}";
    }

    public bool SetPlaybackVolume(int percent, bool muted)
    {
        lock (_gate)
        {
            if (_disposed || _handle == 0 || percent is < 0 or > 100) return false;
            return ar_media_session_set_volume(_handle, percent, muted ? (byte)1 : (byte)0) == Ok;
        }
    }

    public async Task<bool> PressGuideAsync()
    {
        lock (_gate)
        {
            if (_engine != 0)
                return !_disposed && EngineView(out var snapshot) && snapshot.Live && snapshot.RouteReady &&
                    ar_engine_command_v1(_engine, snapshot.Generation, snapshot.Epoch, (uint)EngineCommand.Guide, 0) == Ok;
            if (StudioRuntime.Experimental)
                return !_disposed && _authorized && _handle != 0 && ar_media_controller_idle_v1(_handle, 1) == Ok;
            if (_disposed || _guideDown || !_authorized || !AcquireWriter()) return false;
            _guideDown = true;
            if (!WritePad(new ControllerState { Buttons = 0x0400 }, 0)) { _guideDown = false; return false; }
        }
        await Task.Delay(100).ConfigureAwait(false);
        lock (_gate)
        {
            _guideDown = false;
            bool released = WritePad(default, 0);
            if (_output is null) ReleaseWriter();
            return released;
        }
    }

    internal ulong OpenEngine(EngineOptions options, VisionStrokeVariation? variation, byte[] scripts)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _handle == 0, this);
            if (_engine != 0 || !_authorized || _guideDown || _output is not null)
                throw new InvalidOperationException("Detach the current output before starting a native controller session.");
            bool transfer = options.Route == (uint)EngineRoute.Remote;
            if (transfer) ReleaseWriter();
            try
            {
                ulong id = OpenRuntime(_handle, options, variation, scripts);
                if (transfer) _engine = id;
                return id;
            }
            catch
            {
                if (transfer) AcquireWriter();
                throw;
            }
        }
    }

    internal void EngineClosed(ulong id)
    {
        lock (_gate)
        {
            if (_engine == id) _engine = 0;
        }
    }

    public IControllerOutput AttachController()
    {
        lock (_gate)
        {
            if (_disposed || !_authorized || _output is not null || !AcquireWriter())
                throw new InvalidOperationException("The Rust controller channel is unavailable.");
            return _output = new OutputLease(this);
        }
    }

    private sealed class OutputLease(RustMediaPeer owner) : IXboxStreamOutput, ISampledStreamOutput
    {
        public bool UsesVirtualDevice => false;
        public string Status => IsAvailable ? "Direct Xbox controller connected." : "Direct Xbox controller disconnected.";
        public bool IsAvailable { get { lock (owner._gate) return owner._output == this && owner.WriterReady; } }
        public bool TryWrite(ControllerState state) => TryWriteSampled(state, 0);
        public bool TryWriteSampled(ControllerState state, long sample)
        {
            lock (owner._gate) return owner._output == this && (owner._guideDown || owner.WritePad(state, sample));
        }
        public void Neutralize() { lock (owner._gate) { if (owner._output == this) owner.WritePad(default, 0); } }
        public void Dispose() { lock (owner._gate) { if (owner._output == this) { owner._output = null; owner.ReleaseWriter(); } } }
    }

    public string CreateVoiceOffer(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] buf = new byte[32_768];
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _handle == 0, this);
            ThrowIfFailed(ar_media_session_create_voice_offer(_handle, ref buf[0], (nuint)buf.Length, out nuint len),
                "ar_media_session_create_voice_offer");
            return Encoding.UTF8.GetString(buf, 0, (int)len);
        }
    }

    public void AllowVoice(bool accepted)
    {
        lock (_gate)
        {
            if (_disposed || _handle == 0) return;
            _ = ar_media_session_allow_voice(_handle, accepted ? (byte)1 : (byte)0);
        }
    }
    public bool SendVoice(ReadOnlySpan<float> samples, int leadMilliseconds)
    {
        lock (_gate)
        {
            if (_disposed || _handle == 0 || samples.IsEmpty || RustEngineAudio.Enabled) return false;
            bool sent = ar_media_session_send_voice_pcm(_handle, in MemoryMarshal.GetReference(samples), (nuint)samples.Length, leadMilliseconds) == Ok;
            if (sent) CaptionAudioSession.OfferOutbound(samples);
            return sent;
        }
    }

    private void ChangeRecorder(IStreamRecorder recorder, bool diagnostics, bool attach)
    {
        if (StudioRuntime.Experimental)
        {
            if (attach) throw new InvalidOperationException("Use the native recording session in Experimental.");
            return;
        }
        lock (_gate)
        {
            if (_disposed || _handle == 0) return;
            ref var destination = ref (diagnostics ? ref _diagnostics : ref _recorder);
            if (attach ? ReferenceEquals(destination, recorder) : !ReferenceEquals(destination, recorder)) return;
            bool wasEmpty = _recorder is null && _diagnostics is null;
            if (attach)
            {
                if (diagnostics) _diagnosticStart = Stopwatch.GetTimestamp();
                else _recordingStart = Stopwatch.GetTimestamp();
                if (wasEmpty && ++_recordingToken == 0) ++_recordingToken;
                // Adding shot diagnostics must not interrupt an existing whole-game stream.
                ThrowIfFailed(ar_media_session_recording(_handle, _recordingToken), "ar_media_session_recording");
            }
            destination = attach ? recorder : null;
            if (_recorder is null && _diagnostics is null)
                ThrowIfFailed(ar_media_session_recording(_handle, 0), "ar_media_session_recording");
        }
    }

    public void Record(IStreamRecorder recorder) => ChangeRecorder(recorder, false, true);
    public void StopRecording(IStreamRecorder recorder) => ChangeRecorder(recorder, false, false);
    public void AttachDiagnostics(IStreamRecorder recorder) => ChangeRecorder(recorder, true, true);
    public void DetachDiagnostics(IStreamRecorder recorder) => ChangeRecorder(recorder, true, false);
    public void RecordVisionTiming(long decoded, long decision, double readbackMs) =>
        _stats.Clock.Stages.Vision(decoded, decision, readbackMs);
    public StreamFrameTiming? TimingAt(long receipt)
    {
        if (receipt <= 0) return null;
        NativeTiming t = default;
        lock (_gate)
        {
            if (_disposed || _handle == 0 || ar_media_session_timings(_handle, 0, receipt,
                ref t, 1, TimingSize, out nuint n) != Ok || n != 1 || t.Output != receipt || t.Input <= 0)
                return null;
        }
        return new StreamFrameTiming(t.Marker > 0 ? t.Marker : null, t.Exit > 0 ? t.Exit : null, t.Input, t.Output)
            { FirstPacketTicks = t.First > 0 ? t.First : null };
    }

    public IDisposable Subscribe(Action<DecodedBgraFrame> frame, Action ended) => SubscribeCore(frame, ended, null);
    public IDisposable SubscribeTextures(Action<DecodedBgraFrame> frame, Action ended, TryPublishTexture onTexture) => SubscribeCore(frame, ended, onTexture);
    private IDisposable SubscribeCore(Action<DecodedBgraFrame> frame, Action ended, TryPublishTexture? onTexture)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (StudioRuntime.Experimental) throw new InvalidOperationException("Use the native capture subscription in Experimental.");
            if (_frame is not null) throw new InvalidOperationException("An Xbox observation is already active.");
            _subscriptionStart = Stopwatch.GetTimestamp();
            _frame = frame;
            _onTexture = onTexture;
            _ended = ended;
            _observing.Set();
            return new Subscription(this, frame);
        }
    }
    private sealed class Subscription(RustMediaPeer owner, Action<DecodedBgraFrame> frame) : IDisposable
    {
        public void Dispose() { lock (owner._gate) if (owner._frame == frame) { owner._frame = null; owner._onTexture = null; owner._ended = null; owner._observing.Reset(); } }
    }

    public void Dispose()
    {
        nint handle, swapChain;
        Action? ended;
        lock (_gate)
        {
            if (_disposed) return;
            _output?.Dispose();
            if (_engine != 0) _ = ar_engine_stop_v1(_engine);
            ReleaseWriter();
            _disposed = true;
            _observing.Set();
            ended = _ended; _frame = null; _onTexture = null; _ended = null;
            handle = _handle; _handle = 0;
            swapChain = _swapChain; _swapChain = 0;
        }
        if (!RustEngineAudio.Enabled) CaptionAudioSession.XboxChanged -= UpdateCaptionTap;
        if (handle != 0)
        {
            _ = ar_media_session_stop(handle);
            lock (_pullGate) _ = ar_media_session_destroy(handle);
        }
        if (swapChain != 0) Marshal.Release(swapChain);
        GC.KeepAlive(this);
        ended?.Invoke();
        Interlocked.Exchange(ref _diagnostics, null)?.SourceEnded("The Xbox connection ended.");
        Interlocked.Exchange(ref _recorder, null)?.SourceEnded("The Xbox connection ended.");
    }
}
