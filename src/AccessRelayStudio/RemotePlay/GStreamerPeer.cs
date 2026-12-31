using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using AccessRelayStudio.Output;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.RemotePlay;

internal sealed partial class GStreamerPeer : IXboxMediaPeer
{
    public XboxMediaBackend Backend => XboxMediaBackend.GStreamer;
    private XboxTitleInfo? _title;
    public XboxTitleInfo? Title => Volatile.Read(ref _title);
    public event Action<XboxTitleInfo>? TitleChanged;
    private readonly object _gate = new();
    private readonly object _inputGate = new();
    private readonly object _voiceGate = new();
    private readonly ManualResetEventSlim _observing = new(false);
    private readonly MessageHandler _messageHandler;
    private nint _pipeline, _peer, _sink, _bus, _control, _input, _message, _chat;
    private nuint _handler, _beforeHandler, _afterHandler, _padHandler;
    private nint _videoPad, _audioPad;
    private readonly MessageHandler _padAdded;
    private string? _linkFailure;
    private readonly ElementHandler _elementAdded;
    private nuint _elementHandler;
    private string? _decoderName;
    private nint _before, _after, _decodedPad, _observationValve, _decodedAudio, _volume;
    private readonly XboxStatsCollector _stats = new();
    private readonly XboxVideoPreferences _video;
    private readonly QueueHandler _inputDrained;
    private nuint _drainHandler;
    public void RecordVisionTiming(long decoded, long decision, double readbackMs) =>
        _stats.Clock.Stages.Vision(decoded, decision, readbackMs);
    public StreamFrameTiming? TimingAt(long receipt) => _stats.Clock.TimingAt(receipt);
    private readonly MessageHandler _beforeDecode, _afterDecode;
    private readonly MessageHandler? _audioTiming;
    private nuint _audioHandler, _captionHandler;
    private nint _captionValve, _captionSink;
    private static readonly SampleHandler CaptionSample = ReadCaptionSample;
    private int _ack;
    private long _acceptedWrites, _rejectedWrites;
    private readonly double[] _writeMs = new double[256];
    private bool _disposed;
    private Action<DecodedBgraFrame>? _frame;
    private TryPublishTexture? _texture;
    private bool? _classified;
    private IStreamRecorder? _recorder, _diagnostics;
    ICompressedVideoSource IDecodedVideoTrack.Compressed => this;
    public void AttachDiagnostics(IStreamRecorder recorder)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_diagnostics is { IsFinished: false }) throw new InvalidOperationException("Shot recording is active.");
            Volatile.Write(ref _diagnostics, recorder);
        }
    }
    public void DetachDiagnostics(IStreamRecorder recorder) => Interlocked.CompareExchange(ref _diagnostics, null, recorder);
    private Action? _ended;
    private XboxStreamControllerOutput? _writer;
    private OutputLease? _output;
    private bool _guideDown;
    private bool _handshakeSent, _authorized;
    private long _lastKeyframeRequest;
    private int _recoveryRequests;
    private readonly Action<string>? _trace;
    private readonly BusSyncHandler? _windowHandler;
    private nint _renderer;
    private nint _rendererSinkPad;
    private uint _presentProbe;
    private BufferProbe? _onPresentBuffer;
    private readonly XboxPresentationStats.DxgiPresentTracker _presentTracker = new();
    private nint _displayQueue;
    private readonly QueueHandler? _onOverrun;
    private nuint _overrunHandler;
    private long _displayOverruns;
    // Borrowed from the sink. The desktop must finish attaching it before this peer is disposed.
    public nint SwapChain { get; }
    private readonly bool _gpuColorRoute;
    private nint _colorRoutes;
    private int _lastPeerState = -1;
    private byte[]? _nv12FallbackBgra;

    // decodebin chooses the installed decoder. These bounded queues keep presentation
    // and CPU analysis independent; local console audio uses the default audio sink.
    // No implementations are compiled into the shipping runtime.
    static partial void ConfigureTestAudio(ref string decoder, ref string sink);
    static partial void CheckTestAudio(nint buffer);
    static partial void ConfigureTestIce(nint peer);
    public void UseLoopbackOnly() => BindLoopback(_peer);

    internal static bool SupportsComposition()
    {
        if (!OperatingSystem.IsWindows()) return false;
        Initialize();
        var factory = gst_element_factory_find("d3d12swapchainsink");
        if (factory == 0) return false;
        gst_object_unref(factory);
        return true;
    }

    internal static bool LowLatencyPresentationEnabled =>
        Environment.GetEnvironmentVariable("ACCESSRELAY_LOW_LATENCY_PRESENT") != "0";

    internal static string PlaybackPipeline(bool present, string conversion, string caps, bool compose, bool reserveSlot,
        XboxVideoPreferences video, bool? lowLatency = null)
    {
        bool lowLat = lowLatency ?? LowLatencyPresentationEnabled;
        string syncMode = compose && lowLat ? "false" : "true";
        int queueBuffers = compose && lowLat ? 1 : video.DisplayFrames;
        string screen = compose
            ? $"d3d12swapchainsink name=videoDisplay sync={syncMode} qos=false max-lateness=-1 processing-deadline=0 enable-last-sample=false"
            : present ? "autovideosink sync=true" : "fakesink sync=false";
        string audio = present ? "autoaudiosink" : "fakesink";
        string opus = "opusdec";
        ConfigureTestAudio(ref opus, ref audio);
        return $"webrtcbin name=peer bundle-policy=max-bundle latency={(int)video.StreamBuffer} " +
            // Loss recovery needs complete pictures at the depayloader, before the parser.
            "rtph264depay name=videoInput request-keyframe=true wait-for-keyframe=true ! video/x-h264,alignment=au ! " +
            GStreamerH264Headers.Parser(reserveSlot || Environment.GetEnvironmentVariable("ACCESSRELAY_STREAM_EXPERIMENTS") != "0") +
            "identity name=beforedecode ! decodebin name=videoDecode ! identity name=afterdecode ! tee name=video " +
            "video. ! queue leaky=downstream max-size-buffers=1 ! valve name=observation drop=true drop-mode=forward-sticky-events ! " +
            $"{conversion} ! {caps} ! appsink name=frames max-buffers=1 drop=true sync=false async=false " +
            // Pace only the display. The queue holds what the stream buffer needs without backing up capture.
            $"video. ! queue name=displayQueue leaky=downstream max-size-buffers={queueBuffers} max-size-bytes=0 max-size-time=0 ! videoconvert ! {screen} " +
            $"rtpopusdepay name=audioInput ! {opus} ! " + AudioPlaybackPipeline(audio) + VoicePipeline;
    }

    internal static string AudioPlaybackPipeline(string audio) =>
        "identity name=decodedAudio signal-handoffs=false ! tee name=audioTee " +
        "audioTee. ! valve name=captionValve drop=true drop-mode=forward-sticky-events ! " +
        "queue leaky=downstream max-size-buffers=4 max-size-time=0 max-size-bytes=0 ! audioconvert ! audioresample ! " +
        "audio/x-raw,format=S16LE,rate=16000,channels=1 ! appsink name=captionSink emit-signals=true " +
        "drop=true max-buffers=3 sync=false async=false wait-on-eos=false enable-last-sample=false " +
        $"audioTee. ! audioconvert ! audioresample ! volume name=playerVolume ! {audio} name=speakers sync=false";

    private void UpdateCaptionTap()
    {
        lock (_gate)
            if (!_disposed && _captionValve != 0)
                gst_util_set_object_arg(_captionValve, "drop", CaptionAudioSession.WantsXbox ? "false" : "true");
    }

    // Runs on the dedicated leaky branch. The sample is borrowed only until TryWrite copies it.
    internal static unsafe int ReadCaptionSample(nint sink, nint state)
    {
        long ticks = Stopwatch.GetTimestamp();
        nint sample = gst_app_sink_try_pull_sample(sink, 0);
        if (sample == 0) return 0;
        try
        {
            nint buffer = gst_sample_get_buffer(sample);
            if (buffer != 0 && gst_buffer_map(buffer, out var map, 1) != 0)
            {
                try
                {
                    if (map.Data != 0 && map.Size is > 0 and <= 4096 && map.Size % 2 == 0)
                        CaptionAudioSession.OfferXbox(new ReadOnlySpan<short>((void*)map.Data, (int)map.Size / 2), ticks);
                }
                finally { gst_buffer_unmap(buffer, ref map); }
            }
        }
        catch (Exception) { /* Never unwind across a native streaming callback. */ }
        finally { gst_mini_object_unref(sample); }
        return 0; // GST_FLOW_OK. Captions must never end the player.
    }

    internal GStreamerPeer(bool present = true, Action<string>? trace = null) : this(present, trace, 0) { }

    // On a bundled transport a newly exposed video pad can report the audio
    // transceiver. The negotiated pad's own RTP caps describe its actual data.
    internal static int TrackKind(string? media, int fallback) =>
        media switch { "audio" => 1, "video" => 2, null or "" => fallback, _ => 0 };

    private int IncomingKind(nint pad)
    {
        string? media = null;
        var caps = gst_pad_get_current_caps(pad);
        if (caps != 0)
        {
            try
            {
                var info = gst_caps_get_structure(caps, 0);
                if (info != 0) media = Text(gst_structure_get_string(info, "media"));
                if (media == "video" && gst_structure_get_int(info, "payload", out int payload) != 0 && payload is >= 0 and <= 127)
                    _stats.Clock.Payload = payload;
            }
            finally { gst_mini_object_unref(caps); }
        }
        int fallback = 0;
        if (string.IsNullOrEmpty(media))
        {
            GetPointer(pad, "transceiver", out var transceiver, 0);
            if (transceiver != 0)
                try { Get(transceiver, "kind", out fallback, 0); }
                finally { gst_object_unref(transceiver); }
        }
        return TrackKind(media, fallback);
    }

    internal GStreamerPeer(bool present, Action<string>? trace, nint playbackWindow, bool forceCpu = false,
        GStreamerTiming? timing = null, bool compose = false, XboxVideoPreferences? video = null)
    {
        _trace = trace;
        Initialize();
        _stats.Clock.StartIngress();
        _video = video ?? new();
        bool reserveSlot = SingleSlotDecoderWorkaround && _video.Decoder != XboxVideoDecoder.Software;
        timing?.Mark("initialized");
        _inputDrained = (_, _) => _stats.Clock.Drained(Stopwatch.GetTimestamp());
        _padAdded = (_, pad, _) =>
        {
            if (gst_pad_get_direction(pad) != 1) return;
            int kind = IncomingKind(pad);
            nint sink = kind == 1 ? _audioPad : kind == 2 ? _videoPad : 0;
            int result = sink == 0 ? 1 : gst_pad_link(pad, sink);
            if (result != 0)
                Interlocked.CompareExchange(ref _linkFailure, $"kind {kind}, result {result}", null);
        };
        _elementAdded = (_, _, element, _) =>
        {
            var factory = gst_element_get_factory(element);
            if (factory == 0) return;
            string kind = Text(gst_element_factory_get_metadata(factory, "klass"));
            bool decoder = kind.Contains("Decoder/Video", StringComparison.Ordinal) || kind.Contains("Decoder/Image", StringComparison.Ordinal);
            var name = gst_object_get_name(factory);
            try
            {
                string plugin = Text(name);
                if (plugin == "rtpjitterbuffer") _stats.Clock.Attach(element);
                else if (decoder)
                {
                    Volatile.Write(ref _decoderName, plugin);
                    gst_util_set_object_arg(element, "discard-corrupted-frames", "true");
                }
                else if (plugin is "d3d12videosink" or "d3d11videosink")
                {
                    // Let the bounded display queue shed stale frames. A late display must
                    // not tell the shared decoder to skip pictures needed for observation.
                    gst_util_set_object_arg(element, "qos", "false");
                    gst_util_set_object_arg(element, "max-lateness", "-1");
                    gst_util_set_object_arg(element, "processing-deadline", "0");
                }
                else if (plugin is "wasapi2sink" or "wasapisink")
                {
                    // Windows picks its own small buffer in low-latency mode and ignores buffer-time.
                    bool smooth = _video.AudioBuffer == XboxAudioBuffer.Smooth;
                    gst_util_set_object_arg(element, "low-latency", smooth ? "false" : "true");
                    gst_util_set_object_arg(element, "buffer-time", smooth ? "60000" : "20000");
                    gst_util_set_object_arg(element, "latency-time", smooth ? "10000" : "5000");
                }
            }
            finally { g_free(name); }
        };
        _beforeDecode = (_, buffer, _) =>
        {
            long arrived = Stopwatch.GetTimestamp();
            _stats.FrameAt(XboxStatsCollector.PresentationTimestamp(buffer), false, arrived);
            // Copy the picture before the local decoder setting below edits its header.
            Volatile.Read(ref _recorder)?.Offer(buffer, arrived, _before);
            Volatile.Read(ref _diagnostics)?.Offer(buffer, arrived, _before);
            _headers.Observe(_before, buffer, reserveSlot && IsDirectXDecoder(Volatile.Read(ref _decoderName)));
        };
        _afterDecode = (_, buffer, _) => { _stats.Frame(buffer, true, _headers.Reserved); timing?.Video(buffer); };
        _messageHandler = (_, text, _) =>
        {
            try
            {
                string message = Text(text);
                if (message.Length > 16384) return;
                using var json = JsonDocument.Parse(message);
                if (XboxTitleInfo.IsTitleMessage(json.RootElement))
                {
                    var title = XboxTitleInfo.Read(json.RootElement);
                    if (title is null) _trace?.Invoke("Xbox titleinfo ignored: invalid ID or focus.");
                    else if (Interlocked.Exchange(ref _title, title) != title)
                    {
                        _trace?.Invoke($"Xbox title ID={title.Id} hex=0x{title.Id:X8} focused={title.Focused}");
                        try { TitleChanged?.Invoke(title); }
                        catch { /* Never unwind managed subscribers into GLib. */ }
                    }
                }
                if (json.RootElement.TryGetProperty("type", out var type) && type.GetString() == "HandshakeAck") Volatile.Write(ref _ack, 1);
            }
            catch (JsonException) { }
            catch (InvalidOperationException) { }
        };
        try
        {
            string conversion = XboxObservationConversion.Select(forceCpu, trace, out _gpuColorRoute, out var caps);
            timing?.Mark("conversion");
            _pipeline = gst_parse_launch(PlaybackPipeline(present, conversion, caps, compose, reserveSlot, _video), out var error);
            timing?.Mark("parsed");
            if (error != 0 || _pipeline == 0) throw Error(error, "GStreamer requires WebRTC, NICE, H.264, Opus, playback and app plugins. Install its complete x64 runtime.");
            ConfigureDecoderPreference(_pipeline, _video.Decoder);
            _elementHandler = ConnectElement(_pipeline, "deep-element-added", _elementAdded, 0, 0, 0);
            _peer = gst_bin_get_by_name(_pipeline, "peer"); _sink = gst_bin_get_by_name(_pipeline, "frames"); _bus = gst_element_get_bus(_pipeline);
            ConfigureTestIce(_peer);
            if (present)
            {
                _displayQueue = gst_bin_get_by_name(_pipeline, "displayQueue");
                if (_displayQueue == 0) throw new InvalidOperationException("The Xbox display queue is unavailable.");
                _onOverrun = (_, _) => Interlocked.Increment(ref _displayOverruns);
                _overrunHandler = ConnectQueue(_displayQueue, "overrun", _onOverrun, 0, 0, 0);
            }
            if (compose)
            {
                _renderer = gst_bin_get_by_name(_pipeline, "videoDisplay");
                if (_renderer == 0) throw new InvalidOperationException("The Xbox composition sink is unavailable.");
                // Zero in both dimensions enables automatic sizing to the negotiated video.
                // Keep the buffers at source resolution even while the window is being dragged.
                ResizeSwapChain(_renderer, "resize", 0, 0);
                GetPointer(_renderer, "swapchain", out var chain, 0);
                if (chain == 0) throw new InvalidOperationException("Windows could not create the Xbox video surface.");
                SwapChain = chain;
                _rendererSinkPad = gst_element_get_static_pad(_renderer, "sink");
                if (_rendererSinkPad != 0)
                {
                    _onPresentBuffer = (_, info, _) =>
                    {
                        nint buffer = gst_pad_probe_info_get_buffer(info);
                        if (buffer != 0 && SwapChain != 0)
                        {
                            long decodedQpc = _stats.PeekDecodedQpc(XboxStatsCollector.PresentationTimestamp(buffer));
                            _presentTracker.OnDisplayBuffer(SwapChain, decodedQpc, _stats.Clock.Stages);
                        }
                        return 1; // GST_PAD_PROBE_OK
                    };
                    _presentProbe = gst_pad_add_probe(_rendererSinkPad, 16u /* GST_PAD_PROBE_TYPE_BUFFER */, _onPresentBuffer, 0, 0);
                }
            }
            else if (playbackWindow != 0)
            {
                _windowHandler = (_, message, _) =>
                {
                    if (gst_is_video_overlay_prepare_window_handle_message(message) == 0) return 1; // GST_BUS_PASS
                    nint renderer = MessageSource(message);
                    gst_video_overlay_set_window_handle(renderer, (nuint)playbackWindow);
                    if (Interlocked.CompareExchange(ref _renderer, gst_object_ref(renderer), 0) != 0) gst_object_unref(renderer);
                    gst_mini_object_unref(message);
                    return 0; // GST_BUS_DROP
                };
                gst_bus_set_sync_handler(_bus, _windowHandler, 0, 0);
            }
            _videoPad = SinkPad("videoInput"); _audioPad = SinkPad("audioInput");
            _padHandler = g_signal_connect_data(_peer, "pad-added", _padAdded, 0, 0, 0);
            _before = gst_bin_get_by_name(_pipeline, "beforedecode"); _after = gst_bin_get_by_name(_pipeline, "afterdecode");
            _decodedPad = gst_element_get_static_pad(_after, "src"); _observationValve = gst_bin_get_by_name(_pipeline, "observation");
            _colorRoutes = gst_bin_get_by_name(_pipeline, "colorRoutes");
            _decodedAudio = gst_bin_get_by_name(_pipeline, "decodedAudio");
            _volume = gst_bin_get_by_name(_pipeline, "playerVolume");
            _captionValve = gst_bin_get_by_name(_pipeline, "captionValve");
            _captionSink = gst_bin_get_by_name(_pipeline, "captionSink");
            _captionHandler = ConnectSample(_captionSink, "new-sample", CaptionSample, 0, 0, 0);
            CaptionAudioSession.XboxChanged += UpdateCaptionTap;
            UpdateCaptionTap();
            {
                _audioTiming = (_, buffer, _) =>
                {
                    _stats.Clock.Stages.Audio(XboxStatsCollector.PresentationTimestamp(buffer));
                    if (timing != null) { timing.Audio(buffer); CheckTestAudio(buffer); }
                };
                _audioHandler = g_signal_connect_data(_decodedAudio, "handoff", _audioTiming, 0, 0, 0);
                gst_util_set_object_arg(_decodedAudio, "signal-handoffs", "true");
            }
            _beforeHandler = g_signal_connect_data(_before, "handoff", _beforeDecode, 0, 0, 0);
            _afterHandler = g_signal_connect_data(_after, "handoff", _afterDecode, 0, 0, 0);
            if (gst_element_set_state(_pipeline, 2) == 0) throw new InvalidOperationException("GStreamer could not initialize its media devices.");
            timing?.Mark("devices");
            // WebRTC Opus uses a two-channel RTP mapping even when the source plays mono (RFC 7587).
            // The voice branch already opened this track, in both directions. It stays silent until Voice sends speech.
            PrepareVoice();
            // Keep the original payload mapping and offer the Main@5.1 stream observed
            // on Series consoles on the same transceiver. Neither forces a bitrate.
            AddTrack(H264Format(96, "42e02a") + ";" + H264Format(98, "4d0033"), requestRetransmission: true);
            _control = AddChannel("control", "controlV1");
            _input = AddChannel("input", "1.0");
            _drainHandler = ConnectQueue(_input, "on-buffered-amount-low", _inputDrained, 0, 0, 0);
            _message = AddChannel("message", "messageV1");
            try { _chat = AddChannel("chat", "chatV1"); }
            catch (InvalidOperationException) { _trace?.Invoke("Voice: chat data channel unavailable. Continuing Remote Play."); }
            _handler = g_signal_connect_data(_message, "on-message-string", _messageHandler, 0, 0, 0);
            if (gst_element_set_state(_pipeline, 4) == 0) throw new InvalidOperationException("The WebRTC pipeline could not start.");
        }
        catch { Dispose(); throw; }
    }

    private nint SinkPad(string name)
    {
        var element = gst_bin_get_by_name(_pipeline, name);
        try { return gst_element_get_static_pad(element, "sink"); }
        finally { gst_object_unref(element); }
    }

    private static string H264Format(int payload, string profile) =>
        $"application/x-rtp,media=video,encoding-name=H264,clock-rate=90000,payload={payload}," +
        $"packetization-mode=(string)1,profile-level-id=(string){profile},level-asymmetry-allowed=(string)1";

    private void AddTrack(string format, bool requestRetransmission = false)
    {
        var caps = gst_caps_from_string(format);
        try
        {
            Transceiver(_peer, "add-transceiver", 3, caps, out var transceiver);
            if (transceiver == 0) throw new InvalidOperationException("Could not negotiate an Xbox media track.");
            try
            {
                if (requestRetransmission) gst_util_set_object_arg(transceiver, "do-nack", "true");
            }
            finally { gst_object_unref(transceiver); }
        }
        finally { gst_mini_object_unref(caps); }
    }
    private nint AddChannel(string label, string protocol)
    {
        var options = gst_structure_from_string($"application/data-channel,ordered=(boolean)true,protocol=(string){protocol}", 0);
        try
        {
            Channel(_peer, "create-data-channel", label, options, out var channel);
            return channel != 0 ? channel : throw new InvalidOperationException("Could not open the Xbox " + label + " channel.");
        }
        finally { gst_structure_free(options); }
    }
    public string CreateOffer(CancellationToken ct) => WithPromise("create-offer", 0, reply =>
    {
        var value = gst_structure_get_value(reply, "offer");
        if (value == 0) throw new InvalidOperationException("The Xbox SDP offer is missing.");
        nint description = g_value_get_boxed(value);
        string sdp = DescriptionText(description);
        WithPromise("set-local-description", description, _ => true, ct);
        return sdp;
    }, ct);

    internal static string DescriptionText(nint description)
    {
        var text = gst_sdp_message_as_text(Marshal.ReadIntPtr(description, IntPtr.Size));
        try { return Text(text); } finally { g_free(text); }
    }

    public void AcceptAnswer(string answer, CancellationToken ct)
        {
        SetDescription(_peer, "set-remote-description", 3, answer, ct);
        _trace?.Invoke("Negotiated video feedback: " + XboxFeedback.Describe(answer));
    }

    internal static void SetDescription(nint peer, string signal, int type, string answer, CancellationToken ct)
    {
        if (gst_sdp_message_new_from_text(answer, out var sdp) != 0) throw new InvalidDataException("Xbox returned invalid SDP.");
        var description = gst_webrtc_session_description_new(type, sdp);
        try { WithPromise(peer, signal, description, _ => true, ct); }
        finally { gst_webrtc_session_description_free(description); }
    }

    internal T WithPromise<T>(string signal, nint argument, Func<nint,T> read, CancellationToken ct)
        => WithPromise(_peer, signal, argument, read, ct);

    internal static T WithPromise<T>(nint peer, string signal, nint argument, Func<nint,T> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var promise = gst_promise_new();
        try
        {
            Promise(peer, signal, argument, promise);
            using var registration = deadline.Token.Register(() => gst_promise_interrupt(promise));
            if (gst_promise_wait(promise) != 2) { deadline.Token.ThrowIfCancellationRequested(); throw new InvalidOperationException("WebRTC could not finish " + signal + "."); }
            var reply = gst_promise_get_reply(promise);
            if (reply != 0 && gst_structure_get_value(reply, "error") is var error and not 0)
            {
                // GError: domain, code, then the message pointer.
                nint detail = g_value_get_boxed(error);
                throw new InvalidOperationException($"WebRTC rejected {signal}: {(detail == 0 ? "" : Text(Marshal.ReadIntPtr(detail, 8)))}");
            }
            return read(reply);
        }
        finally { gst_mini_object_unref(promise); }
    }

    public Task<XboxIce[]> LocalIceAsync(CancellationToken ct) => LocalIceAsync(_peer, ct);
    internal static async Task<XboxIce[]> LocalIceAsync(nint peer, CancellationToken ct)
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        NotifyHandler onState = (obj, _, _) =>
        {
            Get(obj, "ice-gathering-state", out int s, 0);
            if (s == 2) complete.TrySetResult();
        };
        nuint notifyId = ConnectNotify(peer, "notify::ice-gathering-state", onState, 0, 0, 0);
        try
        {
            Get(peer, "ice-gathering-state", out int state, 0);
            if (state != 2)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                try { await complete.Task.WaitAsync(deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* Use gathered candidates so far. */ }
            }
        }
        finally
        {
            if (notifyId != 0) g_signal_handler_disconnect(peer, notifyId);
            GC.KeepAlive(onState);
        }
        GetPointer(peer, "local-description", out var desc, 0);
        if (desc == 0) throw new InvalidOperationException("Local ICE description is unavailable.");
        string offer;
        try { offer = DescriptionText(desc); } finally { gst_webrtc_session_description_free(desc); }
        List<XboxIce> candidates = [];
        int index = -1;
        foreach (string section in offer.Split("\nm=", StringSplitOptions.None))
        {
            var lines = section.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries);
            string? mid = lines.FirstOrDefault(l => l.StartsWith("a=mid:", StringComparison.Ordinal))?[6..];
            if (index >= 0) foreach (string line in lines.Where(l => l.StartsWith("a=candidate:", StringComparison.Ordinal)))
                candidates.Add(new(line[2..], index, mid));
            index++;
        }
        if (candidates.Count == 0) throw new InvalidOperationException("WebRTC could not gather any local ICE candidates.");
        return candidates.ToArray();
    }

    public void AddRemoteIce(IEnumerable<XboxIce> candidates)
    {
        foreach (var candidate in candidates)
        {
            string line = candidate.Candidate.Trim();
            if (line.StartsWith("a=", StringComparison.Ordinal)) line = line[2..];
            if ((line.Length == 0 || line.StartsWith("candidate:", StringComparison.Ordinal)) && candidate.SdpMLineIndex is >= 0 and < 32)
                Candidate(_peer, "add-ice-candidate", (uint)candidate.SdpMLineIndex, line);
        }
    }

    private static bool Open(nint channel)
    {
        if (channel == 0) return false;
        Get(channel, "ready-state", out int state, 0); return state == 2;
    }

    private static void Send<T>(nint channel, T message, JsonTypeInfo<T> type)
    {
        if (!Open(channel) || gst_webrtc_data_channel_send_string_full(channel, JsonSerializer.Serialize(message, type), 0) == 0)
            throw new IOException("The Xbox control channel could not accept a message.");
    }

    public bool AdvanceHandshake()
    {
        if (!CheckTransport()) return false;
        if (!_handshakeSent && Open(_message))
        {
            Send(_message, new Handshake("Handshake", "messageV1", Guid.NewGuid().ToString(), "0"), GStreamerMessages.Default.Handshake);
            _handshakeSent = true;
            _trace?.Invoke("Xbox message handshake sent.");
        }
        if (!_authorized && Volatile.Read(ref _ack) != 0 && Open(_control) && Open(_input))
        {
            Send(_control, new Authorization("authorizationRequest", "4BDB3609-C1F1-4195-9B37-FEFF45DA8B8E"), GStreamerMessages.Default.Authorization);
            SendGamepad(false);
            var json = GStreamerMessages.Default;
            Config("/streaming/systemUi/configuration", JsonSerializer.Serialize(new SystemUiConfig([0, 2, 0], []), json.SystemUiConfig));
            Config("/streaming/characteristics/orientationchanged", JsonSerializer.Serialize(new OrientationConfig(0), json.OrientationConfig));
            Config("/streaming/characteristics/touchinputenabledchanged", JsonSerializer.Serialize(new TouchConfig(false), json.TouchConfig));
            Config("/streaming/characteristics/clientdevicecapabilities", "{}");
            Config("/streaming/characteristics/dimensionschanged", JsonSerializer.Serialize(
                _video.Display, json.DimensionsConfig));
            // Older consoles may keep their automatic selection. A preference
            // must not prevent the input and video channels from starting.
            try
            {
                if (_video.Video is { } preference)
                {
                    Send(_control, preference, json.VideoPreference);
                    if (_video.Update is { } update) Send(_control, update, json.ResolutionUpdate);
                    _trace?.Invoke("Sent Xbox video preferences.");
                }
            }
            catch (IOException)
            {
                _trace?.Invoke("Video preference unavailable. Continuing with the console's selection.");
            }
            _writer = new XboxStreamControllerOutput(this);
            if (!_writer.IsAvailable) throw new IOException("The Xbox input channel rejected setup.");
            RequestKeyframe();
            _authorized = true;
        }
        return _authorized;
    }
    private void Config(string target, string content) => Send(_message,
        new StreamConfig("Message", target, Guid.NewGuid().ToString(), "", content), GStreamerMessages.Default.StreamConfig);
    private void SendGamepad(bool added) => Send(_control,
        new GamepadChange("gamepadChanged", 0, added), GStreamerMessages.Default.GamepadChange);

    private void RequestKeyframe()
    {
        _lastKeyframeRequest = Stopwatch.GetTimestamp();
        Send(_control, new Keyframe("videoKeyframeRequested", true), GStreamerMessages.Default.Keyframe);
    }

    // RTP can request a clean picture immediately. If the decoder is still silent,
    // use Xbox's control channel as a fallback, at most twice per interruption.
    private void RecoverVideo()
    {
        long last = _stats.LastDecodedAt;
        if (last > _lastKeyframeRequest) _recoveryRequests = 0;
        if (_recoveryRequests >= 2 || Stopwatch.GetElapsedTime(_lastKeyframeRequest).TotalSeconds < 1 ||
            !RecoveryDue(last)) return;
        _recoveryRequests++;
        try
        {
            RequestKeyframe();
            _stats.RequestedRecovery();
            _trace?.Invoke("Requested a fresh Xbox keyframe after a video gap.");
        }
        catch (IOException) { /* A failed recovery request must not end a working session. */ }
    }

    // A recording can only begin on a complete picture. The console otherwise sends one rarely.
    private void RequestRecordingStart()
    {
        // A user-started game recording takes priority over periodic clip requests.
        if (Volatile.Read(ref _recorder)?.TakeKeyframeRequest() != true &&
            (Stopwatch.GetElapsedTime(_lastKeyframeRequest).TotalSeconds < 1 ||
             Volatile.Read(ref _diagnostics)?.TakeKeyframeRequest() != true)) return;
        try { RequestKeyframe(); }
        catch (IOException) { /* The recorder asks again. */ }
    }

    /// <summary>Saves the received video as it arrives. The recorder ends itself when this session does.</summary>
    public void Record(IStreamRecorder recorder)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_recorder is { IsFinished: false }) throw new InvalidOperationException("A game recording is already running.");
            Volatile.Write(ref _recorder, recorder);
        }
    }
    public void StopRecording(IStreamRecorder recorder) => Interlocked.CompareExchange(ref _recorder, null, recorder);

    private nint ReadPlaybackError()
    {
        const uint latency = 1u << 19; // GST_MESSAGE_LATENCY
        bool changed = false;
        nint message;
        while ((message = gst_bus_timed_pop_filtered(_bus, 0, 3u | latency)) != 0)
        {
            if (MessageType(message) != latency) return message; // EOS or ERROR, owned by caller
            gst_mini_object_unref(message);
            changed = true;
        }
        // A live decoder or sink can change latency after the initial negotiation.
        if (changed) gst_bin_recalculate_latency(_pipeline);
        return 0;
    }

    public bool CheckTransport()
    {
        if (Volatile.Read(ref _linkFailure) is { } failure) throw new IOException($"Could not route the negotiated Xbox media track ({failure}).");
        var error = ReadPlaybackError();
        if (error != 0)
        {
            string reason = "Xbox audio/video playback ended.";
            string category = "media";
            try
            {
                var details = gst_message_get_structure(error);
                var value = details == 0 ? 0 : gst_structure_get_value(details, "gerror");
                var nativeError = value == 0 ? 0 : g_value_get_boxed(value);
                if (nativeError != 0)
                {
                    // GError has two 32-bit fields followed by the message pointer. Only fixed categories reach the log.
                    var message = Text(Marshal.ReadIntPtr(nativeError, 8));
                    reason = message.Contains("window", StringComparison.OrdinalIgnoreCase) && message.Contains("clos", StringComparison.OrdinalIgnoreCase)
                        ? "The Xbox playback window closed." : $"Xbox media playback failed ({Text(g_quark_to_string((uint)Marshal.ReadInt32(nativeError)))} {Marshal.ReadInt32(nativeError, 4)}).";
                    nint source = MessageSource(error);
                    nint factory = source != 0 && g_type_check_instance_is_a(source, gst_element_get_type()) != 0 ? gst_element_get_factory(source) : 0;
                    if (factory != 0)
                    {
                        nint name = gst_object_get_name(factory);
                        try
                        {
                            string element = Text(name);
                            _trace?.Invoke($"Media error from {element}.");
                            if (element == "sctpenc")
                            {
                                // Never copy the native debug field. It can contain addresses.
                                string debug = Text(gst_structure_get_string(details, "debug"));
                                category = XboxPlaybackFault.ChannelCategory(debug);
                                _trace?.Invoke($"Xbox data channel {category}. {TransportDescription()}");
                            }
                        }
                        finally { g_free(name); }
                    }
                }
            }
            finally { gst_mini_object_unref(error); }
            _trace?.Invoke(reason);
            throw new XboxPlaybackFault(category, reason);
        }
        Get(_peer, "connection-state", out int state, 0);
        if (state != _lastPeerState)
        {
            _lastPeerState = state;
            _trace?.Invoke(TransportDescription());
        }
        // While opening a session, ICE can still find a working pair after a provisional disconnect.
        // Once input is authorized, end a lost transport promptly so Studio disarms and releases it.
        if (state == 3 && !_authorized) return false;
        if (state >= 3) throw new XboxPlaybackFault("connectionLost",
            $"Xbox {(_authorized ? "Remote Play stopped" : "could not start Remote Play")}. {TransportDescription()}");
        if (_authorized) { RecoverVideo(); RequestRecordingStart(); }
        return true;
    }

    public string TransportDescription()
    {
        Get(_peer, "connection-state", out int peer, 0);
        Get(_peer, "ice-connection-state", out int ice, 0);
        GetPointer(_peer, "sctp-transport", out var sctp, 0);
        int dtls = -1;
        if (sctp != 0)
        {
            try
            {
                GetPointer(sctp, "transport", out var transport, 0);
                if (transport != 0)
                    try { Get(transport, "state", out dtls, 0); } finally { gst_object_unref(transport); }
            }
            finally { gst_object_unref(sctp); }
        }
        string peerState = peer switch { 0 => "new", 1 => "connecting", 2 => "connected", 3 => "disconnected", 4 => "failed", 5 => "closed", _ => "unknown" };
        string iceState = ice switch { 0 => "new", 1 => "checking", 2 => "connected", 3 => "completed", 4 => "failed", 5 => "disconnected", 6 => "closed", _ => "unknown" };
        string dtlsState = dtls switch { 0 => "new", 1 => "closed", 2 => "failed", 3 => "connecting", 4 => "connected", _ => "unavailable" };
        return $"WebRTC {peerState}, ICE {iceState}, DTLS {dtlsState}.";
    }

    public bool IsConnected { get { Get(_peer, "connection-state", out int state, 0); return state == 2; } }

    internal bool ChatChannelOpen => Open(_chat);
    internal string ChatChannelStateDescription()
    {
        if (_chat == 0) return "unavailable";
        Get(_chat, "ready-state", out int state, 0);
        return state switch { 0 => "new", 1 => "connecting", 2 => "open", 3 => "closing", 4 => "closed", _ => "unknown" };
    }
    public string ChannelStatesDescription() =>
        $"channels control={(Open(_control) ? "open" : "closed")}, input={(Open(_input) ? "open" : "closed")}, message={(Open(_message) ? "open" : "closed")}, chat={ChatChannelStateDescription()}";

    public bool SetPlaybackVolume(int percent, bool muted)
    {
        lock (_gate)
        {
            if (_disposed || _volume == 0 || percent is < 0 or > 100) return false;
            gst_util_set_object_arg(_volume, "volume", (percent / 100d).ToString(System.Globalization.CultureInfo.InvariantCulture));
            gst_util_set_object_arg(_volume, "mute", muted ? "true" : "false");
            Get(_volume, "mute", out int value, 0);
            return (value != 0) == muted;
        }
    }

    // The on-screen Guide shares the negotiated writer and packet counter.
    // Never leave a controller attached after a mouse-only press. Keep the
    // physical lease neutral while the button is held, including on shutdown.
    public async Task<bool> PressGuideAsync()
    {
        lock (_gate)
        {
            if (_disposed || _guideDown || !_authorized || _writer == null) return false;
            if (_output == null ? !_writer.PrepareAttachment() : !_writer.IsAvailable) return false;
            if (_output is null) SendGamepad(true);
            _guideDown = true;
            bool pressed = false;
            try
            {
                pressed = _writer.TryWrite(new ControllerState { Buttons = 0x0400 });
                if (!pressed) return false;
            }
            finally { if (!pressed) ReleaseGuide(); }
        }
        await Task.Delay(100).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed) return false;
            ReleaseGuide();
            return _writer.IsAvailable;
        }
    }

    private void ReleaseGuide()
    {
        if (!_guideDown) return;
        _guideDown = false;
        _writer?.Neutralize();
        if (_output == null && Open(_control))
            try { SendGamepad(false); } catch (IOException) { }
    }

    public IControllerOutput AttachController()
    {
        lock (_gate)
        {
            if (_disposed || !_authorized || _output is not null || _writer?.PrepareAttachment() != true) throw new InvalidOperationException("The Xbox controller channel is unavailable.");
            if (!_guideDown) SendGamepad(true);
            return _output = new OutputLease(this);
        }
    }
    public bool HasControllerOutput { get { lock (_gate) return _output is not null && _writer?.IsAvailable == true; } }
    private sealed class OutputLease(GStreamerPeer owner) : IXboxStreamOutput, ISampledStreamOutput
    {
        public bool TryWriteSampled(ControllerState state, long sample)
        {
            lock (owner._gate)
            {
                if (owner._output != this) return false;
                if (owner._guideDown) return true;
                if (!owner._writer!.TryWrite(state)) return false;
                owner._stats.Clock.Stages.Input(sample);
                return true;
            }
        }
        public bool UsesVirtualDevice => false;
        public string Status => IsAvailable ? "Direct Xbox controller connected." : "Direct Xbox controller disconnected.";
        public bool IsAvailable { get { lock (owner._gate) return owner._output == this && owner._writer?.IsAvailable == true; } }
        public bool TryWrite(ControllerState state) { lock (owner._gate) return owner._output == this && (owner._guideDown || owner._writer!.TryWrite(state)); }
        public void Neutralize() { lock (owner._gate) { if (owner._output == this) owner._writer?.Neutralize(); } }
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (owner._output != this) return;
                owner._output = null;
                if (owner._guideDown) return;
                owner._writer?.Neutralize();
                if (!owner._disposed && Open(owner._control))
                    try { owner.SendGamepad(false); } catch (IOException) { }
            }
        }
    }
    bool IXboxInputChannel.IsOpen
    {
        get { lock (_inputGate) return !_disposed && Open(_input); }
    }
    bool IXboxInputChannel.TrySend(ReadOnlySpan<byte> report)
    {
        long start = Stopwatch.GetTimestamp();
        bool accepted = false;
        try
        {
            lock (_inputGate)
            {
                if (_disposed || !Open(_input) || report.IsEmpty) return false;
                GetSize(_input, "buffered-amount", out ulong pending, 0);
                if (pending > 4096) return false;
                var bytes = g_bytes_new(in MemoryMarshal.GetReference(report), (nuint)report.Length);
                try
                {
                    if (pending == 0) _stats.Clock.Sending(Stopwatch.GetTimestamp());
                    return accepted = gst_webrtc_data_channel_send_data_full(_input, bytes, 0) != 0;
                }
                finally { g_bytes_unref(bytes); }
            }
        }
        finally
        {
            lock (_writeMs)
            {
                if (accepted) _writeMs[_acceptedWrites++ % _writeMs.Length] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                else _rejectedWrites++;
            }
        }
    }

    private DirectStreamMetrics? _latest;
    public DirectStreamMetrics? LatestTelemetry => _experiments
        ? _stats.WithFreeze(Volatile.Read(ref _latest)) : Volatile.Read(ref _latest);
    public XboxStatsCollector.VideoInterval TakeVideoInterval() => _stats.TakeVideoInterval();
    private readonly GStreamerH264Headers _headers = new();
    public string DecoderSequence => _headers.Description +
        FormattableString.Invariant($", recovered video delay {_stats.RecoveredVideoDelayMs:0.0} ms");
    public long TakeDisplayOverruns() => Interlocked.Exchange(ref _displayOverruns, 0);
    public XboxTransportStats ReadStats(CancellationToken ct)
    {
        if (SwapChain != 0) _presentTracker.Poll(SwapChain, _stats.Clock.Stages);
        string? videoMemory = null;
        var caps = gst_pad_get_current_caps(_decodedPad);
        if (caps != 0)
        {
            try
            {
                var format = gst_caps_get_structure(caps, 0);
                if (gst_structure_get_int(format, "width", out int width) != 0 && gst_structure_get_int(format, "height", out int height) != 0)
                    _stats.Dimensions(width, height);
                var features = gst_caps_get_features(caps, 0);
                videoMemory = gst_caps_features_contains(features, "memory:D3D12Memory") != 0 ? "D3D12" :
                    gst_caps_features_contains(features, "memory:D3D11Memory") != 0 ? "D3D11" :
                    gst_caps_features_contains(features, "memory:SystemMemory") != 0 ? "system" : "other";
            }
            finally { gst_mini_object_unref(caps); }
        }
        string? conversion = "CPU";
        if (_colorRoutes != 0)
        {
            Get(_colorRoutes, "current-path", out int path, 0);
            conversion = path < 0 ? null : _gpuColorRoute && path == 0 ? "D3D12 GPU" : "CPU";
        }
        var stats = WithPromise("get-stats", 0, _stats.Sample, ct) with { JitterCounters = _stats.Clock.VideoJitter(), VideoDecoder = Volatile.Read(ref _decoderName),
            VideoCodec = _headers.VideoCodec, VideoMemory = videoMemory, ColorConversion = conversion,
            ControllerStateChanges = _writer?.StateChanges ?? 0 };
        int? advised = _advisor.Observe(stats.JitterCounters, stats.JitterMs, stats.RttMs, stats.PacketLossPercent, (int)_video.StreamBuffer);
        foreach (var gap in stats.Gaps)
        {
            string evidence = stats.RecentLost > 0 || stats.RecentLate > 0 ? "loss/late observed" :
                stats.RecentLost == 0 && stats.RecentLate == 0 ? "no loss/late observed" : "unknown";
            _trace?.Invoke($"{XboxStatsCollector.DescribeGap(gap)}, same-sample RTP: {evidence}, repaired={stats.RecentRepaired}, recovery requests={stats.RecoveryRequests}, suggested buffer ms={advised}.");
        }
        var (rendered, dropped) = Presentation();
        if (rendered.HasValue) stats = stats with { RenderedFrames = rendered, RenderDroppedFrames = dropped };
        GetPointer(_decodedAudio, "stats", out nint audio, 0);
        if (audio != 0)
        {
            try { if (gst_structure_get_uint64(audio, "num-buffers", out ulong buffers) != 0) stats = stats with { DecodedAudioBuffers = buffers }; }
            finally { gst_structure_free(audio); }
        }
        long accepted, rejected;
        double[] timings;
        lock (_writeMs)
        {
            accepted = _acceptedWrites; rejected = _rejectedWrites;
            timings = _writeMs[..(int)Math.Min(_writeMs.Length, accepted)];
        }
        if (timings.Length != 0)
            stats = stats with { ControllerWrites = XboxTransportStats.Handoff(accepted, rejected, timings) };
        Volatile.Write(ref _latest, stats.Reading with { RecoveredVideoDelayMs = _stats.RecoveredVideoDelayMs });
        return stats;
    }

    public (int Width, int Height) CompositionSize(bool waitForFrame = false)
    {
        // The sink resizes on its first rendered buffer, after decoder caps are known.
        if (SwapChain == 0 || waitForFrame && (_stats.LastDecodedAt == 0 || Presentation().Rendered is not > 0)) return default;
        Get(_renderer, "swapchain-width", out int width, 0);
        Get(_renderer, "swapchain-height", out int height, 0);
        return (width, height);
    }

    public (ulong? Rendered, ulong? Dropped) Presentation()
    {
        nint renderer = Volatile.Read(ref _renderer);
        if (renderer == 0) return default;
        GetPointer(renderer, "stats", out var presentation, 0);
        if (presentation == 0) return default;
        try
        {
            if (gst_structure_get_uint64(presentation, "rendered", out var rendered) != 0 &&
                gst_structure_get_uint64(presentation, "dropped", out var dropped) != 0) return (rendered, dropped);
            return default;
        }
        finally { gst_structure_free(presentation); }
    }

    public bool WaitForObservation(CancellationToken ct)
    {
        try
        {
            _observing.Wait(ct);
            return !Volatile.Read(ref _disposed);
        }
        catch (OperationCanceledException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    public void PullFrame(ulong timeoutNs = 10_000_000)
    {
        var sample = gst_app_sink_try_pull_sample(_sink, timeoutNs);
        if (sample == 0) return;
        try
        {
            var caps = gst_caps_get_structure(gst_sample_get_caps(sample), 0);
            if (gst_structure_get_int(caps, "width", out int w) == 0 || gst_structure_get_int(caps, "height", out int h) == 0 ||
                w is <= 0 or > 3840 || h is <= 0 or > 2160) throw new IOException("The Xbox decoder returned unsupported video dimensions.");
            _stats.Dimensions(w, h);
            var buffer = gst_sample_get_buffer(sample);
            Action<DecodedBgraFrame>? callback;
            TryPublishTexture? texture;
            lock (_gate) { callback = _frame; texture = _texture; }
            if (callback is null) return;
            long? receipt = _stats.DecoderTimestamp(buffer);
            long rawPts = XboxStatsCollector.PresentationTimestamp(buffer);
            long? sourcePtsNs = rawPts >= 0 ? rawPts : null;
            if (texture is not null)
            {
                var features = gst_caps_get_features(gst_sample_get_caps(sample), 0);
                bool classified = (gst_caps_features_contains(features, "memory:D3D12Memory") != 0 ||
                    gst_caps_features_contains(features, "memory:D3D11Memory") != 0) &&
                    texture(buffer, w, h, receipt);
                if (classified != _classified)
                {
                    _classified = classified;
                    _trace?.Invoke(classified ? "Vision using GPU color classification and region readback."
                        : "Vision using full-frame CPU analysis.");
                }
                if (classified) return;
            }
            nint fmtPtr = gst_structure_get_string(caps, "format");
            if (fmtPtr != 0 && string.Equals(Text(fmtPtr), "NV12", StringComparison.Ordinal))
            {
                PublishNv12Fallback(buffer, w, h, receipt, sourcePtsNs, callback);
                return;
            }
            nint meta = gst_buffer_get_video_meta(buffer), pixels;
            Map map;
            int stride;
            if (meta != 0)
            {
                if (gst_video_meta_map(meta, 0, out map, out pixels, out stride, 1) == 0) return;
            }
            else
            {
                if (gst_buffer_map(buffer, out map, 1) == 0) return;
                pixels = map.Data; stride = checked(w * 4);
            }
            try
            {
                long offset = pixels - map.Data;
                long length = checked((long)map.Size - offset);
                if (offset < 0 || stride < w * 4 || length < (long)(h - 1) * stride + w * 4 || length > int.MaxValue
                    || meta == 0 && length != (long)stride * h) throw new IOException("The decoder returned an unsupported BGRA row layout.");
                callback(new(pixels, (int)length, stride, w, h, receipt, sourcePtsNs));
            }
            finally
            {
                if (meta != 0) gst_video_meta_unmap(meta, 0, ref map);
                else gst_buffer_unmap(buffer, ref map);
            }
        }
        finally { gst_mini_object_unref(sample); }
    }

    internal static unsafe bool ConvertNv12BufferToBgra(nint buffer, int w, int h, byte[] destination)
    {
        if ((w & 1) != 0 || (h & 1) != 0) throw new IOException("The decoder returned unsupported NV12 dimensions.");
        int dstLength = checked(w * h * 4);
        int dstStride = checked(w * 4);
        if (destination.Length < dstLength) throw new ArgumentException("Destination BGRA buffer is too small.", nameof(destination));

        nint meta = gst_buffer_get_video_meta(buffer);
        if (meta != 0)
        {
            if (gst_video_meta_map(meta, 0, out Map yMap, out nint yPtr, out int yStride, 1) == 0) return false;
            try
            {
                if (gst_video_meta_map(meta, 1, out Map uvMap, out nint uvPtr, out int uvStride, 1) == 0) return false;
                try
                {
                    long yOffset = yPtr - yMap.Data, yLen = checked((long)yMap.Size - yOffset);
                    long uvOffset = uvPtr - uvMap.Data, uvLen = checked((long)uvMap.Size - uvOffset);
                    if (yOffset < 0 || yStride < w || yLen < (long)(h - 1) * yStride + w ||
                        uvOffset < 0 || uvStride < w || uvLen < (long)(h / 2 - 1) * uvStride + w)
                        throw new IOException("The decoder returned an unsupported NV12 plane layout.");
                    ConvertNv12Planes((byte*)yPtr, yStride, (byte*)uvPtr, uvStride, w, h, dstStride, destination);
                    return true;
                }
                finally { gst_video_meta_unmap(meta, 1, ref uvMap); }
            }
            finally { gst_video_meta_unmap(meta, 0, ref yMap); }
        }
        else
        {
            if (gst_buffer_map(buffer, out Map map, 1) == 0) return false;
            try
            {
                long required = (long)w * h * 3 / 2;
                if ((long)map.Size < required)
                    throw new IOException("The decoder returned an unsupported NV12 buffer size.");
                byte* yPtr = (byte*)map.Data;
                byte* uvPtr = yPtr + (long)w * h;
                ConvertNv12Planes(yPtr, w, uvPtr, w, w, h, dstStride, destination);
                return true;
            }
            finally { gst_buffer_unmap(buffer, ref map); }
        }
    }

    private static unsafe void ConvertNv12Planes(byte* yPlane, int yStride, byte* uvPlane, int uvStride,
        int w, int h, int dstStride, byte[] destination)
    {
        fixed (byte* dst = destination)
        {
            for (int row = 0; row < h; row++)
            {
                byte* yRow = yPlane + (long)row * yStride;
                byte* uvRow = uvPlane + (long)(row >> 1) * uvStride;
                byte* outRow = dst + (long)row * dstStride;
                for (int col = 0; col < w; col += 2)
                {
                    int d = uvRow[col] - 128;
                    int e = uvRow[col + 1] - 128;
                    int rOff = 117489 * e + 32768;
                    int gOff = -13975 * d - 34925 * e + 32768;
                    int bOff = 138438 * d + 32768;

                    int c0 = (yRow[col] - 16) * 76309;
                    outRow[0] = (byte)Math.Clamp((c0 + bOff) >> 16, 0, 255);
                    outRow[1] = (byte)Math.Clamp((c0 + gOff) >> 16, 0, 255);
                    outRow[2] = (byte)Math.Clamp((c0 + rOff) >> 16, 0, 255);
                    outRow[3] = 255;

                    int c1 = (yRow[col + 1] - 16) * 76309;
                    outRow[4] = (byte)Math.Clamp((c1 + bOff) >> 16, 0, 255);
                    outRow[5] = (byte)Math.Clamp((c1 + gOff) >> 16, 0, 255);
                    outRow[6] = (byte)Math.Clamp((c1 + rOff) >> 16, 0, 255);
                    outRow[7] = 255;
                    outRow += 8;
                }
            }
        }
    }

    private unsafe void PublishNv12Fallback(nint buffer, int w, int h, long? receipt, long? sourcePtsNs, Action<DecodedBgraFrame> callback)
    {
        int dstLength = checked(w * h * 4);
        int dstStride = checked(w * 4);
        if (_nv12FallbackBgra is null || _nv12FallbackBgra.Length != dstLength)
            _nv12FallbackBgra = GC.AllocateUninitializedArray<byte>(dstLength);
        if (!ConvertNv12BufferToBgra(buffer, w, h, _nv12FallbackBgra)) return;
        fixed (byte* dst = _nv12FallbackBgra)
            callback(new((nint)dst, dstLength, dstStride, w, h, receipt, sourcePtsNs));
    }

    public IDisposable Subscribe(Action<DecodedBgraFrame> frame, Action ended)
        => SubscribeCore(frame, ended, null);

    public IDisposable SubscribeTextures(Action<DecodedBgraFrame> frame, Action ended, TryPublishTexture onTexture)
        => SubscribeCore(frame, ended, onTexture);

    private IDisposable SubscribeCore(Action<DecodedBgraFrame> frame, Action ended, TryPublishTexture? texture)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_frame is not null) throw new InvalidOperationException("An Xbox observation is already active.");
            _frame = frame; _ended = ended; _texture = texture; _classified = null;
            gst_util_set_object_arg(_observationValve, "drop", "false");
            _observing.Set();
            return new Subscription(this, frame);
        }
    }
    private sealed class Subscription(GStreamerPeer owner, Action<DecodedBgraFrame> frame) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate) if (owner._frame == frame)
            {
                gst_util_set_object_arg(owner._observationValve, "drop", "true");
                owner._frame = null; owner._ended = null; owner._texture = null;
                if (!owner._disposed) owner._observing.Reset();
            }
        }
    }

    // The media/session worker calls this after its last native operation. Controller
    // leases are revoked under the same lock used for synchronous channel writes.
    public void Dispose()
    {
        Action? ended;
        lock (_gate)
        {
            if (_disposed) return;
            ReleaseGuide();
            _output?.Dispose();
            lock (_inputGate) lock (_voiceGate) _disposed = true;
            _observing.Set();
            ended = _ended; _frame = null; _ended = null; _texture = null;
        }
        ended?.Invoke();
        Interlocked.Exchange(ref _diagnostics, null)?.SourceEnded("The Xbox connection ended.");
        Interlocked.Exchange(ref _recorder, null)?.SourceEnded("The Xbox connection ended.");
        if (_pipeline != 0) gst_element_set_state(_pipeline, 1);
        if (_windowHandler is not null && _bus != 0) gst_bus_set_sync_handler(_bus, null, 0, 0);
        if (_elementHandler != 0) g_signal_handler_disconnect(_pipeline, _elementHandler);
        if (_drainHandler != 0) g_signal_handler_disconnect(_input, _drainHandler);
        _stats.Clock.Dispose();
        if (_padHandler != 0) g_signal_handler_disconnect(_peer, _padHandler);
        if (_beforeHandler != 0) g_signal_handler_disconnect(_before, _beforeHandler);
        if (_afterHandler != 0) g_signal_handler_disconnect(_after, _afterHandler);
        CaptionAudioSession.XboxChanged -= UpdateCaptionTap;
        if (_captionHandler != 0) g_signal_handler_disconnect(_captionSink, _captionHandler);
        if (_audioHandler != 0) g_signal_handler_disconnect(_decodedAudio, _audioHandler);
        if (_presentProbe != 0 && _rendererSinkPad != 0) gst_pad_remove_probe(_rendererSinkPad, _presentProbe);
        if (_overrunHandler != 0) g_signal_handler_disconnect(_displayQueue, _overrunHandler);
        if (_handler != 0) g_signal_handler_disconnect(_message, _handler);
        foreach (var obj in new[] { _rendererSinkPad, _renderer, _displayQueue, _colorRoutes, _videoPad, _audioPad, _before, _after, _decodedPad, _observationValve, _decodedAudio, _captionValve, _captionSink, _volume, _voice, _bus, _control, _input, _message, _chat, _sink, _peer, _pipeline })
            if (obj != 0) gst_object_unref(obj);
        _nv12FallbackBgra = null;
        _observing.Dispose();
    }
}
