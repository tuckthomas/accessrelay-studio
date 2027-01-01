using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AccessRelayStudio;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

// Exercise RustMediaPeer's bridge subscribers. Experimental's engine-owned capture,
// recording, captions and controller routes require separate integration checks.
internal sealed class XboxRustLoopbackChecks
{
    private static readonly XboxVideoPreferences Video = new(XboxVideoResolution.P720, Decoder: XboxVideoDecoder.Software);
    private const int ExpectedControl = 2 | 256 | 512 | 1024;
    private readonly object _gate = new();
    private readonly List<(nint Object, nuint Id, MessageHandler Callback)> _handlers = [];
    private bool _closing;
    private Exception? _failure;
    private int _handshake, _control, _header, _reports;
    private nint _voicePad;
    private int _captionSamples;
    private long _captionEnd;

    internal static Task RunAsync() => new XboxRustLoopbackChecks().RunBridgeAsync();

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private async Task RunBridgeAsync()
    {
        Check(!StudioRuntime.Experimental && !RustEngineAudio.Enabled,
            "The Rust bridge check requires the verification host's managed subscribers.");
        Check((RustMediaEngineNative.CheckAbi().Capabilities & RustMediaEngineNative.CapD3D12Available) != 0,
            "This check requires a headless D3D12 device for Rust frame publication.");
        Initialize();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        using var client = new RustMediaPeer(present: false, trace: null, playbackWindow: 0, compose: false,
            video: Video, loopbackOnly: true);
        Check(client.Backend == XboxMediaBackend.Rust && client.SwapChain == 0 && client.SetPlaybackVolume(0, true),
            "Expected a headless Rust peer with playback disabled.");
        Check(!client.SendVoice(new float[480], 60), "Chat accepted audio before negotiation.");
        var offer = client.CreateOffer(ct);
        ValidateDescription(offer);
        var localIce = RequireLocalUdp(await client.LocalIceAsync(ct));

        // Both sources are synthetic. The receiver for the return track is an in-memory appsink.
        var pipeline = LocalPlaybackMedia.Pipeline(false).Replace("wave=silence",
            "wave=sine freq=440 volume=0.25 samplesperbuffer=480 ! audio/x-raw,format=S16LE,rate=48000,channels=1",
            StringComparison.Ordinal) +
            " rtpopusdepay name=voiceInput ! opusdec ! audioconvert ! audio/x-raw,format=S16LE,rate=48000,channels=1 ! " +
            "appsink name=voiceHeard sync=false async=false max-buffers=500 drop=true";
        nint server = gst_parse_launch(pipeline, out var error);
        nint remote = 0, heard = 0, input = 0, audioPad = 0, transceiver = 0;
        CaptionTap caption = OnCaption;
        bool tapped = false;
        try
        {
            if (server == 0 || error != 0) throw Error(error, "Unable to construct the local H.264 and Opus fixture.");
            remote = gst_bin_get_by_name(server, "remote");
            heard = gst_bin_get_by_name(server, "voiceHeard");
            input = gst_bin_get_by_name(server, "voiceInput");
            Check(remote != 0 && heard != 0 && input != 0, "Missing local WebRTC or voice element.");
            BindLoopback(remote);
            _voicePad = gst_element_get_static_pad(input, "sink");
            audioPad = gst_element_get_static_pad(remote, "sink_0");
            Check(_voicePad != 0 && audioPad != 0, "Missing local audio pads.");
            GetPointer(audioPad, "transceiver", out transceiver, 0);
            Check(transceiver != 0, "Missing local audio transceiver.");
            Connect(remote, "pad-added", (_, pad, _) =>
            {
                if (gst_pad_get_direction(pad) == 1)
                    Check(gst_pad_link(pad, _voicePad) == 0, "The returned voice track did not link.");
            });
            Connect(remote, "on-data-channel", OnChannel);
            SetCaptionTap(client, Marshal.GetFunctionPointerForDelegate(caption));
            tapped = true;

            var recording = new Encoded();
            var diagnostics = new Encoded();
            client.Record(recording);
            client.AttachDiagnostics(diagnostics);
            gst_util_set_object_arg(transceiver, "direction", "2"); // sendonly
            Check(gst_element_set_state(server, 2) != 0, "The loopback sender was not ready.");
            var rustIdentity = IdentityIn(offer);
            var senderIdentity = Negotiate(client, remote, transceiver, offer, "sendonly", ct, server: server);
            foreach (var item in localIce) Candidate(remote, "add-ice-candidate", (uint)item.SdpMLineIndex, item.Candidate);
            client.AddRemoteIce(RequireLocalUdp(await GStreamerPeer.LocalIceAsync(remote, ct)));

            await WaitAsync(client, () => client.AdvanceHandshake() && client.IsConnected &&
                Volatile.Read(ref _handshake) == 1 && (Volatile.Read(ref _control) & ExpectedControl) == ExpectedControl &&
                Volatile.Read(ref _header) == 1, "Xbox channels, authorization, preferences and input header", ct, remote);
            VerifySession(remote, transceiver, senderIdentity, rustIdentity);
            Console.WriteLine("PASS Rust bridge authenticated WebRTC on loopback, Xbox channels and requested video preferences.");
            await CheckControllerAsync(client, ct);
            await CheckFramesAsync(client, ct);
            await WaitAsync(client, () => recording.Frames >= 3 && diagnostics.Frames >= 3 &&
                Volatile.Read(ref _captionSamples) >= 3200, "Annex B subscribers and non-silent 16 kHz captions", ct);
            var before = client.ReadStats(ct);
            Check(before.ControllerWrites is { Accepted: 4, Rejected: 0, Samples: 3 } && before.ControllerStateChanges == 3,
                "Rust telemetry did not match the input header and three ordered controller reports.");
            Check(before.VideoDecoder == "rust-sw-mft" && before.DecodedAudioBuffers > 0 &&
                before.VoicePacketsSent == 0 && !client.SendVoice(new float[480], 60),
                "Expected software H.264, decoded Opus and a closed return track.");
            client.StopRecording(recording);
            var received = diagnostics.Frames;
            await WaitAsync(client, () => diagnostics.Frames > received, "continued shot diagnostics", ct);
            int stopped = recording.Frames;
            Console.WriteLine("PASS Rust bridge controller reports, 320x180 texture lease and pixels, both encoded taps and caption PCM.");

            gst_util_set_object_arg(transceiver, "direction", "4"); // sendrecv
            var voice = client.CreateVoiceOffer(ct);
            ValidateDescription(voice);
            Check(IdentityIn(voice) == rustIdentity, "The Rust chat offer changed its identity.");
            Negotiate(client, remote, transceiver, voice, "sendrecv", ct, senderIdentity);
            VerifySession(remote, transceiver, senderIdentity, rustIdentity);
            client.AllowVoice(true);
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var started = Stopwatch.GetTimestamp();
            try { await XboxVoiceLoopbackChecks.SpeakAsync(client, heard, 600, ct); }
            finally
            {
                client.AllowVoice(false);
                var elapsed = Stopwatch.GetElapsedTime(started);
                var used = process.TotalProcessorTime - cpu;
                Console.WriteLine($"Rust str0m transmitted {client.ReadStats(ct).VoicePacketsSent} of 150 requested voice packets. " +
                    $"Verifier process CPU {used.TotalMilliseconds:F0} ms in {elapsed.TotalMilliseconds:F0} ms.");
            }
            Check(!client.SendVoice(new float[480], 60), "The chat sender kept accepting audio after stop.");
            int captions = Volatile.Read(ref _captionSamples);
            int encoded = diagnostics.Frames;
            await WaitAsync(client, () => diagnostics.Frames > encoded && Volatile.Read(ref _captionSamples) > captions,
                "fresh video and caption audio after chat", ct);
            var after = client.ReadStats(ct);
            Check(after.VoicePacketsSent == 150, "Expected all 150 voice packets to leave the Rust sender.");
            Check(after.DecodedAudioBuffers > before.DecodedAudioBuffers &&
                recording.Frames == stopped && Volatile.Read(ref _reports) == 3, "Media or writer continuity failed.");
            int ended = 0;
            using var subscription = client.Subscribe(_ => { }, () => ended++);
            using var lease = client.AttachController();
            Check(lease.IsAvailable, "The Rust writer could not be reacquired.");
            SetCaptionTap(client, 0);
            tapped = false;
            client.Dispose();
            client.Dispose();
            Check(ended == 1 && diagnostics.Ended == 1 && diagnostics.Frames > encoded &&
                recording.Ended == 0 && recording.Frames == stopped && !lease.TryWrite(default) &&
                !lease.IsAvailable, "Closing the Rust peer did not retire its subscribers and writer exactly once.");
            CheckCallbacks();
            Console.WriteLine($"PASS Rust bridge voice renegotiation, {after.VoicePacketsSent} packets, continued media and teardown.");
        }
        finally
        {
            try { if (tapped) SetCaptionTap(client, 0); }
            finally
            {
                client.Dispose(); // joins the media workers before the caption delegate can be released
                Disconnect();
                if (server != 0) gst_element_set_state(server, 1);
                foreach (var item in new[] { transceiver, audioPad, _voicePad, input, heard, remote, server })
                    if (item != 0) gst_object_unref(item);
                GC.KeepAlive(caption);
                GC.KeepAlive(this);
            }
        }
    }

    private static XboxIce[] RequireLocalUdp(XboxIce[] candidates)
    {
        foreach (var ice in LocalPlaybackMedia.RequireLoopback(candidates))
        {
            var fields = ice.Candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Check(fields[2].Equals("udp", StringComparison.OrdinalIgnoreCase) &&
                ushort.TryParse(fields[5], out var port) && port != 0, "Expected a loopback UDP host candidate.");
        }
        return candidates;
    }

    private static void ValidateDescription(string sdp)
    {
        Check(sdp.Contains("m=application ", StringComparison.Ordinal) &&
            sdp.Contains("a=rtpmap:111 opus/48000/2", StringComparison.OrdinalIgnoreCase) &&
            sdp.Contains("a=rtpmap:96 H264/90000", StringComparison.OrdinalIgnoreCase),
            "The loopback description lost data channels, Opus or H.264.");
        foreach (string line in sdp.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase))
                RequireLocalUdp([new(line[2..], 0, null)]);
            if (line.StartsWith("c=", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("a=rtcp:", StringComparison.OrdinalIgnoreCase) && line.Contains(" IN "))
                Check(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1] is "0.0.0.0" or "::" or "127.0.0.1",
                    "Refusing a non-loopback media address.");
        }
    }

    private static string IdentityIn(string description)
    {
        string[] values = description.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("a=fingerprint:", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Check(values.Length == 1 && values[0].StartsWith("a=fingerprint:sha-256 ", StringComparison.OrdinalIgnoreCase),
            "Expected one SHA-256 identity for the bundled local peer.");
        return values[0];
    }

    private static string Fingerprint(X509Certificate2 cert) =>
        "a=fingerprint:sha-256 " + BitConverter.ToString(cert.GetCertHash(HashAlgorithmName.SHA256)).Replace('-', ':');

    // str0m-wincrypto authenticates ECDSA peers. Install the local sender's ephemeral
    // P-256 certificate as GStreamer creates its DTLS element, before it enters READY.
    private static string SetInitialOffer(nint remote, string offer, CancellationToken ct)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
        string pem = certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem() + "\n";
        Exception? failure = null;
        ElementHandler created = (_, _, element, _) =>
        {
            try
            {
                var factory = gst_element_get_factory(element);
                if (factory == 0) return;
                var name = gst_object_get_name(factory);
                try
                {
                    if (Text(name) == "dtlssrtpdec") gst_util_set_object_arg(element, "pem", pem);
                }
                finally { g_free(name); }
            }
            catch (Exception e) { Interlocked.CompareExchange(ref failure, e, null); }
        };
        var id = ConnectElement(remote, "deep-element-added", created, 0, 0, 0);
        Check(id != 0, "Unable to configure the local sender.");
        try { GStreamerPeer.SetDescription(remote, "set-remote-description", 1, offer, ct); }
        finally
        {
            g_signal_handler_disconnect(remote, id);
            GC.KeepAlive(created);
        }
        if (Volatile.Read(ref failure) is { } error) throw new InvalidOperationException("Unable to configure DTLS.", error);
        return Fingerprint(certificate);
    }

    private static void VerifyIdentity(nint transceiver, string expected, string? rust = null)
    {
        GetPointer(transceiver, "sender", out var sender, 0);
        Check(sender != 0, "No RTP sender on the audio transceiver.");
        nint transport = 0;
        try
        {
            GetPointer(sender, "transport", out transport, 0);
            Check(transport != 0, "No bundled DTLS transport before answer creation.");
            void Verify(string property, string value)
            {
                GetPointer(transport, property, out var applied, 0);
                try
                {
                    Check(applied != 0, $"No DTLS {property}.");
                    using var actual = X509Certificate2.CreateFromPem(Text(applied));
                    Check(Fingerprint(actual).Equals(value, StringComparison.OrdinalIgnoreCase), $"Unexpected DTLS {property}.");
                }
                finally { g_free(applied); }
            }
            Verify("certificate", expected);
            if (rust != null) Verify("remote-certificate", rust);
        }
        finally
        {
            if (transport != 0) gst_object_unref(transport);
            gst_object_unref(sender);
        }
    }

    private static void VerifySession(nint remote, nint transceiver, string sender, string rust)
    {
        VerifyIdentity(transceiver, sender, rust);
        GetPointer(remote, "local-description", out var description, 0);
        Check(description != 0, "Missing active sender description.");
        try
        {
            Check(IdentityIn(GStreamerPeer.DescriptionText(description)) == sender,
                "The active sender description did not match the configured certificate.");
        }
        finally { gst_webrtc_session_description_free(description); }
    }

    private static uint SenderSsrc(nint remote, string padName, CancellationToken ct)
    {
        var pad = gst_element_get_static_pad(remote, padName);
        Check(pad != 0, "Missing RTP sender pad.");
        try
        {
            long started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3))
            {
                ct.ThrowIfCancellationRequested();
                var caps = gst_pad_get_current_caps(pad);
                if (caps != 0)
                {
                    try
                    {
                        if (gst_structure_get_uint(gst_caps_get_structure(caps, 0), "ssrc", out var ssrc) != 0 && ssrc != 0)
                            return ssrc;
                    }
                    finally { gst_mini_object_unref(caps); }
                }
                ct.WaitHandle.WaitOne(10);
            }
            throw new TimeoutException($"Missing RTP sender caps on {padName}.");
        }
        finally { gst_object_unref(pad); }
    }

    private static string Negotiate(RustMediaPeer client, nint remote, nint transceiver, string offer, string direction,
        CancellationToken ct, string? sender = null, nint server = 0)
    {
        Check(XboxVoiceRoute.AudioDirection(offer) == "sendrecv", "Expected a bidirectional Rust audio offer.");
        if (sender == null) sender = SetInitialOffer(remote, offer, ct);
        else GStreamerPeer.SetDescription(remote, "set-remote-description", 1, offer, ct);
        VerifyIdentity(transceiver, sender);
        if (server != 0) Check(gst_element_set_state(server, 4) != 0, "The loopback sender did not start.");
        // Wait for both RTP payloaders to announce their SSRCs before bundling the tracks.
        uint audio = SenderSsrc(remote, "sink_0", ct), video = SenderSsrc(remote, "sink_1", ct);
        var answer = GStreamerPeer.WithPromise(remote, "create-answer", 0, reply =>
        {
            var value = reply == 0 ? 0 : gst_structure_get_value(reply, "answer");
            var description = value == 0 ? 0 : g_value_get_boxed(value);
            Check(description != 0, "Missing answer from the local sender.");
            return GStreamerPeer.DescriptionText(description);
        }, ct);
        // GStreamer's draft answer can derive a different fingerprint from a combined PEM.
        // Advertise only the SHA-256 of this sender's actual certificate DER to both peers.
        answer = answer.Replace(IdentityIn(answer), sender, StringComparison.Ordinal);
        ValidateDescription(answer);
        Check(audio != video && answer.Contains($"a=ssrc:{audio} ") && answer.Contains($"a=ssrc:{video} "),
            "The local sender did not advertise both RTP tracks.");
        Check(IdentityIn(answer) == sender, "The sender's advertised identity is inconsistent.");
        Check(XboxVoiceRoute.AudioDirection(answer) == direction, $"Expected a {direction} answer.");
        GStreamerPeer.SetDescription(remote, "set-local-description", 3, answer, ct);
        client.AcceptAnswer(answer, ct);
        return sender;
    }

    private void CheckCallbacks()
    {
        if (Volatile.Read(ref _failure) is { } failure) throw new InvalidOperationException("Loopback callback failed.", failure);
    }

    private async Task WaitAsync(RustMediaPeer client, Func<bool> ready, string stage, CancellationToken ct, nint remote = 0)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            CheckCallbacks();
            client.CheckTransport();
            if (ready()) return;
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(10))
            {
                string sender = "";
                if (remote != 0)
                {
                    Get(remote, "connection-state", out int peer, 0);
                    Get(remote, "ice-connection-state", out int ice, 0);
                    sender = $" Sender peer {peer}, ICE {ice}.";
                }
                throw new TimeoutException($"Timed out waiting for {stage}. {client.TransportDescription()} " +
                    $"{client.ChannelStatesDescription()} Handshake {_handshake}, control {_control}, header {_header}, " +
                    $"reports {_reports}, caption samples {_captionSamples}." + sender);
            }
            await Task.Delay(10, ct);
        }
    }

    private void Connect(nint obj, string signal, MessageHandler action)
    {
        // Serialize registration with disconnect. Exceptions must never leave a reverse P/Invoke.
        MessageHandler handler = (channel, value, state) =>
        {
            lock (_gate)
            {
                if (_closing) return;
                try { action(channel, value, state); }
                catch (Exception error) { Interlocked.CompareExchange(ref _failure, error, null); }
            }
        };
        lock (_gate)
        {
            nuint id = g_signal_connect_data(obj, signal, handler, 0, 0, 0);
            Check(id != 0, $"Unable to subscribe to {signal}.");
            _handlers.Add((gst_object_ref(obj), id, handler));
        }
    }

    private void Disconnect()
    {
        lock (_gate) _closing = true;
        foreach (var (obj, id, _) in _handlers)
        {
            g_signal_handler_disconnect(obj, id);
            gst_object_unref(obj);
        }
    }

    private void OnChannel(nint source, nint channel, nint state)
    {
        GetPointer(channel, "label", out var label, 0);
        try
        {
            switch (Text(label))
            {
                case "message":
                    Connect(channel, "on-message-string", (sender, body, _) =>
                    {
                        var hello = JsonSerializer.Deserialize(Text(body), GStreamerMessages.Default.Handshake);
                        Check(hello is { Type: "Handshake", Version: "messageV1", Id: "0", Cv: "" } &&
                            Interlocked.Increment(ref _handshake) == 1, "Invalid or duplicate Rust handshake.");
                        Check(gst_webrtc_data_channel_send_string_full(sender, """{"type":"HandshakeAck"}""", 0) != 0,
                            "Could not acknowledge the Rust handshake.");
                    });
                    break;
                case "control":
                    Connect(channel, "on-message-string", (_, body, _) =>
                    {
                        string payload = Text(body);
                        var config = JsonSerializer.Deserialize(payload, GStreamerMessages.Default.StreamConfig);
                        if (config?.Type == "Config")
                        {
                            Check(config.Target == "/streaming/characteristics/dimensionschanged" && config.Cv == "" &&
                                Guid.TryParse(config.Id, out _) && config.Content ==
                                JsonSerializer.Serialize(Video.Display, GStreamerMessages.Default.DimensionsConfig),
                                "The Rust dimensions configuration was invalid.");
                            Interlocked.Or(ref _control, 256);
                        }
                        else
                        {
                            int bit = LocalPlaybackMedia.ValidateMessage(payload, Video);
                            Check(bit != 2048, "The Rust video preference did not match the requested size.");
                            Interlocked.Or(ref _control, bit);
                        }
                    });
                    break;
                case "input":
                    Connect(channel, "on-message-data", (_, bytes, _) => OnInput(bytes));
                    break;
                default: throw new InvalidDataException("Unknown Rust channel.");
            }
        }
        finally { g_free(label); }
    }

    private unsafe void OnInput(nint bytes)
    {
        var ptr = g_bytes_get_data(bytes, out nuint length);
        Check(ptr != 0 && length is 15 or 38, "Malformed Rust input datagram.");
        var report = new ReadOnlySpan<byte>((void*)ptr, (int)length);
        var type = BinaryPrimitives.ReadUInt16LittleEndian(report);
        var sequence = BinaryPrimitives.ReadUInt32LittleEndian(report[2..]);
        Check(report[14] == 1, "Unexpected controller count.");
        if (report.Length == 15)
        {
            Check(type == 8 && sequence == 0 && Interlocked.Increment(ref _header) == 1, "Invalid input header.");
            return;
        }
        int index = _reports;
        ReadOnlySpan<short> expected = [-32767, short.MaxValue, 0];
        Check(_header == 1 && type == 2 && index < expected.Length && sequence == index + 1 &&
            BinaryPrimitives.ReadInt16LittleEndian(report[24..]) == expected[index] &&
            !report[15..24].ContainsAnyExcept((byte)0) && !report[26..30].ContainsAnyExcept((byte)0),
            "Expected ordered down, up and neutral with all other controls released.");
        Volatile.Write(ref _reports, index + 1);
    }

    private async Task CheckControllerAsync(RustMediaPeer client, CancellationToken ct)
    {
        using var writer = client.AttachController();
        Check(!writer.UsesVirtualDevice && writer.IsAvailable && client.HasControllerOutput &&
            writer.TryWrite(new ControllerState { RightY = short.MinValue }) &&
            writer.TryWrite(new ControllerState { RightY = short.MaxValue }) && writer.TryWrite(default),
            "The Rust writer refused the synthetic reports.");
        await WaitAsync(client, () => Volatile.Read(ref _reports) == 3, "ordered reports and neutral", ct);
        writer.Dispose();
        Check(!client.HasControllerOutput && !writer.TryWrite(default), "A retired writer remained active.");
    }

    private async Task CheckFramesAsync(RustMediaPeer client, CancellationToken ct)
    {
        nint last = 0;
        int textures = 0, readbacks = 0;
        using var observation = client.SubscribeTextures(frame =>
        {
            Check(frame.Width == 320 && frame.Height == 180 && frame.Pixels != 0 && frame.ByteLength >= 320 * 180 * 4 &&
                frame.RowPitch == 320 * 4 && frame.DecoderReceiptTicks > 0, "Invalid BGRA observation.");
            int first = Marshal.ReadInt32(frame.Pixels) & 0xffffff;
            Check(Enumerable.Range(1, 319).Any(x => (Marshal.ReadInt32(frame.Pixels, x * 4) & 0xffffff) != first),
                "Expected colored bars in the decoded picture.");
            readbacks++;
        }, () => throw new InvalidOperationException("The peer closed during observation."), (token, width, height, at) =>
        {
            Check(width == 320 && height == 180 && at > 0 &&
                client.TryReadRustFrame(token, out var resource, out var fence, out var value, out var pts) &&
                resource == token && token != 0 && fence != 0 && value > 0 && pts >= 0, "Invalid Rust D3D12 frame lease.");
            last = token;
            return ++textures == 1; // Accept the first GPU frame, then exercise the BGRA fallback.
        });
        await WaitAsync(client, () =>
        {
            client.PullFrame();
            Check(!client.TryReadRustFrame(last, out _, out _, out _, out _), "The Rust texture escaped its callback.");
            return readbacks == 1 && textures == 2;
        }, "GPU publication and BGRA readback", ct);
    }

    // The normal caption subscriber starts speech recognition. Install only its native PCM tap here.
    // This runner exclusively owns the peer and unhooks the tap before destroying its handle.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handle")]
    private static extern ref nint Handle(RustMediaPeer client);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CaptionTap(nint pcm, nuint length, long end);

    private static void SetCaptionTap(RustMediaPeer client, nint callback)
    {
        var handle = Handle(client);
        Check(handle != 0 && RustMediaEngineNative.ar_media_session_set_caption_tap(handle, callback) ==
            RustMediaEngineNative.Ok, "Could not update the caption subscription.");
        GC.KeepAlive(client);
    }

    private unsafe void OnCaption(nint pcm, nuint length, long end)
    {
        if (pcm == 0 || length is 0 or > 960 || end <= _captionEnd)
        {
            Interlocked.CompareExchange(ref _failure, new InvalidDataException("Invalid caption PCM or timestamp."), null);
            return;
        }
        _captionEnd = end;
        var samples = new ReadOnlySpan<short>((void*)pcm, (int)length);
        if (samples.ContainsAnyExceptInRange((short)-500, (short)500))
            Interlocked.Add(ref _captionSamples, samples.Length);
    }

    private sealed class Encoded : IStreamRecorder
    {
        private int _frames, _ended, _invalid;
        public int Frames
        {
            get
            {
                Check(Volatile.Read(ref _invalid) == 0, "Invalid H.264 Annex B callback.");
                return Volatile.Read(ref _frames);
            }
        }
        public int Ended => Volatile.Read(ref _ended);
        public bool IsFinished => Ended != 0;
        public void SourceEnded(string reason) => Interlocked.Increment(ref _ended);
        public bool TakeKeyframeRequest() => false;
        public void Offer(nint buffer, long ticks, nint element) => Volatile.Write(ref _invalid, 1);

        public void OfferBytes(ReadOnlySpan<byte> annexB, long ptsNs, long arrivalTicks, bool isKeyFrame, string? caps)
        {
            bool idr = false;
            for (int i = 3; i < annexB.Length; i++)
            {
                if (annexB[i - 3] == 0 && annexB[i - 2] == 0 && annexB[i - 1] == 1 && (annexB[i] & 31) == 5)
                {
                    idr = true;
                    break;
                }
            }
            if (idr != isKeyFrame || arrivalTicks <= 0 || ptsNs < 0 || IsFinished ||
                isKeyFrame && caps?.Contains("stream-format=byte-stream", StringComparison.Ordinal) != true)
                Volatile.Write(ref _invalid, 1);
            if (idr) Interlocked.Increment(ref _frames);
        }
    }
}
