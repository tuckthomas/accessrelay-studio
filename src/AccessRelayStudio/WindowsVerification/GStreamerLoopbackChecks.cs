using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

internal static class GStreamerLoopbackChecks
{
    // Two independent ICE/DTLS/SRTP peers. The sender generates H.264 video and Opus audio.
    internal static void CheckPlayerReconnect(bool rapid = false)
    {
        // Pump real Windows messages for the D3D renderer. The fixture stays off-screen and silent.
        for (int attempt = 1; attempt <= (rapid ? 10 : 2); attempt++)
        {
            nint window = Native.CreateWindowEx(0x08000080, "STATIC", "Xbox player test", 0x02CF0000,
                -20000, -20000, 640, 400, 0, 0, Native.GetModuleHandle(null), 0);
            if (window == 0) throw new InvalidOperationException("Could not create the verification window.");
            try
            {
                Native.ShowWindow(window, 4); // SW_SHOWNOACTIVATE
                var run = Task.Run(() => Run(window, !rapid && attempt == 2 ? 65 : 1));
                while (!run.IsCompleted)
                {
                    while (Native.PeekMessage(out var message, 0, 0, 0, 1))
                    { Native.TranslateMessage(ref message); Native.DispatchMessage(ref message); }
                    Thread.Sleep(2);
                }
                run.GetAwaiter().GetResult();
            }
            finally { Native.DestroyWindow(window); }
        }
        Console.WriteLine(rapid ? "PASS ten fresh player connections and closes." :
            "PASS closed the first player and rendered a fresh session to the second Windows player for over a minute.");
    }

    // Submit a fixed 100 ms forecast on the next real decoded frame. The fake
    // device cannot send to a controller. Only the synthetic WebRTC peer receives
    // the reports. Keep the capture branch pumping on every wait.
    private static void MeasureSchedule(GStreamerPeer client, StudioRuntime runtime, FakeControllerInput device,
        ConcurrentQueue<short> received, string path, CancellationToken cancellation)
    {
        using var capture = new DecodedStreamCapture(client);
        long sequence = 0, captured = 0;
        double? readback = null;
        void PumpUntil(Func<bool> complete)
        {
            long started = Stopwatch.GetTimestamp();
            while (!complete())
            {
                cancellation.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(started).TotalSeconds > 3)
                    throw new TimeoutException($"Interrupted controller sequence: {runtime.VisionStatus.Message}");
                client.CheckTransport();
                client.PullFrame();
                if (!capture.TryAcquireLatest(out var frame) || frame is null) continue;
                using (frame)
                {
                    sequence = frame.Sequence;
                    captured = frame.CaptureTicks;
                    readback = frame.CaptureReadbackMs;
                }
            }
        }

        PumpUntil(() => sequence >= 10);
        if (capture.Status is not { Width: 1920, Height: 1080 }) throw new Exception("Expected the HD schedule fixture.");
        var events = new List<object>(30);
        long token = runtime.BeginLockMeasurements();
        try
        {
            for (int i = 1; i <= 30; i++)
            {
                PumpUntil(() => !runtime.VisionStatus.ShootHeld && runtime.Latest?.Input.HeldPaddles == PaddleButtons.None);
                received.Clear();
                device.SetState(default, PaddleButtons.LargeRight);
                PumpUntil(() => runtime.VisionStatus.ShotToken != 0 && received.Contains((short)-32767));
                var shot = runtime.VisionStatus;
                long ready = Stopwatch.GetTimestamp();
                PumpUntil(() => captured >= ready);
                long now = Stopwatch.GetTimestamp();
                if (!runtime.SubmitVisionPrediction(new(shot.SessionGeneration, shot.ShotToken, sequence, captured, now, 100, 1, 0, true)))
                    throw new Exception("Schedule fixture forecast rejected: " + runtime.VisionStatus.Message);
                long forecastFrame = sequence;
                double ageMs = Stopwatch.GetElapsedTime(captured, now).TotalMilliseconds;
                double? copyMs = readback;
                PumpUntil(() => runtime.LastVisionAttempt?.ShotToken == shot.ShotToken && received.Contains(short.MaxValue)
                    && received.LastOrDefault() == 0);
                var reports = received.ToArray();
                int down = Array.IndexOf(reports, (short)-32767), up = Array.IndexOf(reports, short.MaxValue);
                if (runtime.LastVisionAction is not { ActualStartedTimestamp: > 0, ActualAnchorTimestamp: > 0,
                        AnchorLatenessMs: not null, Outcome: VisionActionOutcome.Completed } receipt ||
                    receipt.ShotToken != shot.ShotToken || down < 0 || up <= down || Array.IndexOf(reports, (short)0, up) <= up ||
                    runtime.Latest?.Input is not { State.RightX: 0, State.RightY: 0, HeldPaddles: PaddleButtons.LargeRight })
                    throw new Exception("Missing scheduled handoff, received stroke or neutral report.");
                events.Add(new
                {
                    Action = i, Frame = forecastFrame, AgeMs = ageMs, ReadbackMs = copyMs, Reports = reports.Length,
                    StartLatenessMs = Stopwatch.GetElapsedTime(receipt.StartedTimestamp, receipt.ActualStartedTimestamp).TotalMilliseconds,
                    receipt.AnchorLatenessMs, receipt.EligibleForFeedback
                });
                device.SetState(default);
            }
            PumpUntil(() => !runtime.VisionStatus.ShootHeld && received.LastOrDefault() == 0);
        }
        finally { runtime.FinishLockMeasurements(token); }
        var locks = runtime.LockMeasurements(token) ?? throw new Exception("Missing scheduling measurements.");
        var final = runtime.VisionStatus;
        var media = client.ReadStats(cancellation);
        if (final is not { AutomatedReleases: 30, RejectedPredictions: 0, MissedDeadlines: 0, CancelledAttempts: 0 }
            || media.ControllerWrites is not { Accepted: > 90, Rejected: 0, Samples: > 0 } ||
            locks.ReleaseDeadline.TotalSamples == 0 || locks.VisionSubmission.TotalSamples != 30)
            throw new Exception("Incomplete controller timing series.");
        using var report = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        System.Text.Json.JsonSerializer.Serialize(report, new
        {
            media.Width, media.Height, media.ColorConversion, media.VideoDecoder, media.DecodedFps,
            media.ControllerWrites, capture.Status.LatestSequence, capture.Status.DroppedFrames, locks, events,
            final.AutomatedReleases, final.RejectedPredictions, final.MissedDeadlines, final.CancelledAttempts
        });
    }

    // Match the format parameters to the payload in the video section. Never print SDP.
    private static void CheckVideoSdp(string sdp, string? answerPayload = null)
    {
        var lines = sdp.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .SkipWhile(line => !line.StartsWith("m=video ", StringComparison.Ordinal)).ToArray();
        if (lines.Length == 0) throw new Exception("Missing video media section.");
        var payloads = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(3).ToArray();
        var attributes = lines.Skip(1).TakeWhile(line => !line.StartsWith("m=", StringComparison.Ordinal)).ToArray();
        bool H264(string pt) => attributes.Contains($"a=rtpmap:{pt} H264/90000", StringComparer.OrdinalIgnoreCase);
        if (answerPayload != null)
        {
            if (payloads.FirstOrDefault() != answerPayload || !H264(answerPayload))
                throw new Exception($"Local answer did not select H.264 payload {answerPayload}.");
            return;
        }
        if (!attributes.Contains("a=recvonly")) throw new Exception("Video offer must be receive-only.");
        foreach (var (pt, profile) in new[] { ("96", "42e02a"), ("98", "4d0033") })
        {
            string prefix = $"a=fmtp:{pt} ";
            var parameters = attributes.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))
                ?[prefix.Length..].Split(';', StringSplitOptions.TrimEntries);
            if (!payloads.Contains(pt) || !H264(pt) || parameters == null ||
                !parameters.Contains($"profile-level-id={profile}", StringComparer.OrdinalIgnoreCase) ||
                !parameters.Contains("packetization-mode=1"))
                throw new Exception($"Missing H.264 payload {pt} with profile-level-id {profile} and packetization mode 1.");
        }
    }

    // Probe only the synthetic sender, between RTP packetization and the
    // loopback peer. Repeatable IDR bars give us an exact pixel oracle.
    private sealed class Impairment : IDisposable
    {
        private readonly BufferProbe _probe;
        private readonly nint _pad;
        private readonly uint _id;
        private int _armed, _index, _dropped, _delays;
        private long _began;

        internal Impairment(nint server)
        {
            var element = gst_bin_get_by_name(server, "faults");
            _pad = gst_element_get_static_pad(element, "src");
            gst_object_unref(element);
            _probe = (_, _, _) =>
            {
                int mode = Volatile.Read(ref _armed);
                if (mode == 0) return 1;
                int index = Interlocked.Increment(ref _index);
                if (index == 1) Volatile.Write(ref _began, Stopwatch.GetTimestamp());
                if (mode == 3 && index <= 4)
                {
                    Thread.Sleep(index * 5);
                    Interlocked.Increment(ref _delays);
                }
                if (mode < 3 && index <= mode * 2 - 1) { Interlocked.Increment(ref _dropped); return 0; }
                return 1;
            };
            _id = gst_pad_add_probe(_pad, 1u << 4, _probe, 0, 0);
            if (_id == 0) throw new IOException("No RTP impairment probe.");
        }

        internal void Run(GStreamerPeer peer, DecodedStreamCapture capture, byte[] bars, CancellationToken ct)
        {
            for (int mode = 1; mode <= 3; mode++)
            {
                _index = 0; _began = 0;
                Volatile.Write(ref _armed, mode);
                double? recovery = null;
                int verified = 0;
                long start = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(start).TotalSeconds < 1.5)
                {
                    ct.ThrowIfCancellationRequested();
                    peer.CheckTransport(); peer.PullFrame();
                    if (!capture.TryAcquireLatest(out var frame) || frame == null) continue;
                    using (frame)
                    {
                        if (!frame.Pixels.Span.SequenceEqual(bars)) throw new IOException("Damaged frame reached Vision.");
                        long at = Volatile.Read(ref _began);
                        if (at != 0 && frame.CaptureTicks > at && _index > (mode == 3 ? 4 : mode * 2 - 1))
                        { recovery ??= Stopwatch.GetElapsedTime(at, frame.CaptureTicks).TotalMilliseconds; verified++; }
                    }
                }
                Volatile.Write(ref _armed, 0);
                var stats = peer.ReadStats(ct);
                if (verified < 5 || recovery == null || stats.JitterCounters == null) throw new IOException("Missing recovery or jitter counters.");
                Console.WriteLine($"PASS {new[] { "single", "burst", "delay 5-20ms" }[mode-1]} first verified output {recovery:F2}ms, {verified} intact, max decode gap {stats.MaxDecodeGapMs:F2}ms, {stats.JitterCounters}");
            }
            if (_dropped != 4 || _delays != 4) throw new IOException("Fault pattern mismatch.");
        }
        public void Dispose() { gst_pad_remove_probe(_pad, _id); gst_object_unref(_pad); GC.KeepAlive(_probe); }
    }

    internal static async Task Run(nint window = 0, int renderSeconds = 1, bool forceCpu = false,
        string? schedule = null, int watchOnlySeconds = 0, bool main1440p = false, bool preferSoftware = false, string? recordTo = null, bool heavy = false, bool impair = false)
    {
        XboxVideoPreferences video = main1440p
            ? new(XboxVideoResolution.P1440, XboxVideoFrameRate.Fps60, XboxVideoDecoder.Hardware)
            : preferSoftware ? new(XboxVideoResolution.P720, Decoder: XboxVideoDecoder.Software)
            // Cover the longest buffers on the CPU route. Timing comparisons keep the defaults.
            : forceCpu && schedule == null ? new(StreamBuffer: XboxStreamBuffer.Highest, AudioBuffer: XboxAudioBuffer.Smooth) : new();
        using var client = new GStreamerPeer(window != 0, null, window, forceCpu, video: video);
        client.UseLoopbackOnly();
        (int width, int height) = main1440p ? (2560, 1440) : schedule == null ? (320, 180) : (1920, 1080);
        var sender = LocalPlaybackMedia.Pipeline(schedule != null, main1440p: main1440p, heavy: heavy);
        if (impair) sender = sender.Replace("! application/x-rtp,media=video", "! identity name=faults ! application/x-rtp,media=video");
        var server = gst_parse_launch(sender, out var error);
        if (server == 0 || error != 0) throw Error(error, "Install the full GStreamer fixture encoder and audio plugins.");
        using var faults = impair ? new Impairment(server) : null;
        var remote = gst_bin_get_by_name(server, "remote");
        ConcurrentQueue<short> received = new();
        ConcurrentQueue<short> buttons = new();
        int preferences = 0;
        MessageHandler ack = (channel, payload, _) =>
        {
            int bit;
            try { bit = LocalPlaybackMedia.ValidateMessage(Text(payload), video); }
            catch (Exception) { return; }
            Interlocked.Or(ref preferences, bit);
            if (bit == 1)
                gst_webrtc_data_channel_send_string_full(channel, """{"type":"HandshakeAck"}""", 0);
        };
        MessageHandler input = (_, payload, _) =>
        {
            var bytes = g_bytes_get_data(payload, out nuint length);
            if (length == 38)
            {
                received.Enqueue(Marshal.ReadInt16(bytes, 24));
                if (schedule == null) buttons.Enqueue(Marshal.ReadInt16(bytes, 16));
            }
        };
        MessageHandler onChannel = (_, channel, _) =>
        {
            GetPointer(channel, "label", out var label, 0);
            string name = Text(label); g_free(label);
            if (name is "message" or "control") g_signal_connect_data(channel, "on-message-string", ack, 0, 0, 0);
            if (name == "input") g_signal_connect_data(channel, "on-message-data", input, 0, 0, 0);
        };
        g_signal_connect_data(remote, "on-data-channel", onChannel, 0, 0, 0);
        try
        {
            // A clean Windows installation scans all codec DLLs on first use, before negotiation.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45 + renderSeconds + watchOnlySeconds));
            var ct = timeout.Token;
            BindLoopback(remote);
            gst_element_set_state(server, 4);
            string offer = client.CreateOffer(ct);
            if (!offer.Contains("a=rtpmap:111 OPUS/48000/2\r\n", StringComparison.OrdinalIgnoreCase))
                throw new Exception("The WebRTC offer must advertise the RFC 7587 Opus channel count.");
            CheckVideoSdp(offer);
            GStreamerPeer.SetDescription(remote, "set-remote-description", 1, offer, ct);
            string answer = GStreamerPeer.WithPromise(remote, "create-answer", 0, reply =>
                GStreamerPeer.DescriptionText(g_value_get_boxed(gst_structure_get_value(reply, "answer"))), ct);
            CheckVideoSdp(answer, main1440p ? "98" : "96");
            GStreamerPeer.SetDescription(remote, "set-local-description", 3, answer, ct);
            if (impair) Console.WriteLine("Loopback feedback: " + XboxFeedback.Describe(answer));
            client.AcceptAnswer(answer, ct);
            var localIce = LocalPlaybackMedia.RequireLoopback(await client.LocalIceAsync(ct));
            foreach (var candidate in localIce)
                Candidate(remote, "add-ice-candidate", (uint)candidate.SdpMLineIndex, candidate.Candidate);
            var remoteIce = LocalPlaybackMedia.RequireLoopback(await GStreamerPeer.LocalIceAsync(remote, ct));
            Console.WriteLine($"PASS loopback only on both peers ({localIce.Length} and {remoteIce.Length} candidates).");
            var xboxIce = remoteIce.Select(c => c with { Candidate = "a=" + c.Candidate })
                .Append(remoteIce[0] with { Candidate = "a=end-of-candidates" });
            client.AddRemoteIce(XboxIceCandidates.ForPeer(xboxIce, []));
            while (!client.AdvanceHandshake()) await Task.Delay(10, ct);
            int expectedHandshake = LocalPlaybackMedia.HandshakeFor(video);
            for (int i = 0; i < 200 && Volatile.Read(ref preferences) != expectedHandshake; i++)
                await Task.Delay(10, ct);
            if (Volatile.Read(ref preferences) != expectedHandshake)
                throw new Exception($"Unexpected handshake or video preferences: {preferences}.");
            Console.WriteLine($"PASS video preferences {video.Resolution}, {video.FrameRate} and matching display dimensions.");
            XboxTransportStats playback;
            do
            {
                await Task.Delay(100, ct);
                playback = client.ReadStats(ct);
                client.CheckTransport();
            } while (playback.Width == 0 || playback.DecodedAudioBuffers is not > 0 || window != 0 && playback.RenderedFrames is not > 0);
            if (playback.Width != width || playback.Height != height ||
                playback.VideoDecoder?.StartsWith("d3d12h264dec", StringComparison.Ordinal) == true && playback.VideoMemory != "D3D12")
                throw new Exception("Playback-only video lost its dimensions or Direct3D surface: " + playback);
            var inputLog = new GameInputLog();
            var recorder = recordTo is null ? null : new GameRecorder(recordTo, new("Loopback", "copy"), inputLog, 0);
            if (recorder is not null) client.Record(recorder);
            if (watchOnlySeconds > 0)
            {
                // Two home sessions ended around the one-minute mark without
                // controller output. Keep observation off until after that point.
                long began = Stopwatch.GetTimestamp(), previous = began;
                while (Stopwatch.GetElapsedTime(began).TotalSeconds < watchOnlySeconds)
                {
                    ct.ThrowIfCancellationRequested();
                    client.CheckTransport();
                    client.PullFrame();
                    if (Stopwatch.GetElapsedTime(previous).TotalSeconds < 2) continue;
                    var current = client.ReadStats(ct);
                    if (current.DecodedFps is not > 0 || !(current.DecodedAudioBuffers > playback.DecodedAudioBuffers) ||
                        client.HasControllerOutput || !buttons.IsEmpty || current.ControllerStateChanges != 0)
                        throw new Exception("Watch-only playback lost media or submitted controller input.");
                    previous = Stopwatch.GetTimestamp();
                    playback = current;
                }
                Console.WriteLine($"PASS {watchOnlySeconds} seconds of loopback playback with audio and video, no gamepad reports.");
            }
            using var capture = new DecodedStreamCapture(client);
            do { ct.ThrowIfCancellationRequested(); client.PullFrame(); } while (capture.Status.Width == 0);
            if (!capture.TryAcquireLatest(out var first) || first is null) throw new Exception("Decoded H.264 frame missing.");
            using (first)
            {
                if (first.Width != width || first.Height != height || !first.Pixels.Span.Slice(0, width*4).ContainsAnyExcept((byte)0))
                    throw new Exception("Decoded H.264 geometry or pixels are invalid.");
                if (faults != null)
                {
                    var bars = first.Pixels.ToArray();
                    first.Dispose();
                    faults.Run(client, capture, bars, ct);
                    return;
                }
            }
            var captureStats = client.ReadStats(ct);
            if (captureStats.ColorConversion is null || (forceCpu && captureStats.ColorConversion != "CPU"))
                throw new Exception("Live capture did not respect the color conversion setting.");
            Console.WriteLine($"Live Xbox observation used {captureStats.ColorConversion} with {captureStats.VideoMemory} decoder memory.");
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start).TotalSeconds < renderSeconds) { ct.ThrowIfCancellationRequested(); client.CheckTransport(); client.PullFrame(); }
            var telemetry = client.ReadStats(ct);
            // Each read clears the timing pairs. A decoder can already be presenting a live picture
            // before its first matching input/output PTS. Keep pulling, never infer a decode time.
            for (int interval = 0; telemetry.DecodeMs is null && interval < 4; interval++)
            {
                Console.WriteLine("Waiting for a paired decoder timestamp while playback continues.");
                long sampleStart = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(sampleStart).TotalSeconds < 1)
                { ct.ThrowIfCancellationRequested(); client.CheckTransport(); client.PullFrame(); }
                telemetry = client.ReadStats(ct);
            }
            if (window != 0 && !(telemetry.RenderedFrames > playback.RenderedFrames && telemetry.RenderDroppedFrames.HasValue))
                throw new Exception("The Windows player stopped presenting frames while the decoder was running.");
            if (telemetry.DecodedFps is not > 0 || telemetry.DecodeMs is null || telemetry.JitterMs is null || telemetry.PacketLossPercent is null || telemetry.DecodedAudioBuffers is not > 0 || string.IsNullOrEmpty(telemetry.VideoDecoder))
                throw new Exception("Missing measured FPS, decoder timing, video RTP jitter, packet counters or decoded Opus audio: " + telemetry);
            if (main1440p && !client.DecoderSequence.StartsWith("H264 profile=77, level=51,", StringComparison.Ordinal))
                throw new Exception("Expected Main@5.1 in the received H.264 sequence headers. " + client.DecoderSequence);
            if (telemetry.VideoMbps is not > 0 || telemetry.VideoCodec is null || Volatile.Read(ref preferences) != expectedHandshake)
                throw new Exception("Missing live video statistics or unexpected video requests. " + telemetry);
            if (preferSoftware && GStreamerPeer.IsDirectXDecoder(telemetry.VideoDecoder))
                throw new Exception("The software decoder fixture selected DirectX.");
            Console.WriteLine($"PASS {telemetry.VideoCodec}, {telemetry.VideoMbps:0.00} Mbps, {telemetry.VideoDecoder}.");
            Console.WriteLine($"PASS offered H.264 PT96 and PT98, selected PT{(main1440p ? 98 : 96)}, decoded {width}x{height}.");
            capture.Dispose();
            using (var resumed = new DecodedStreamCapture(client))
            {
                do { ct.ThrowIfCancellationRequested(); client.PullFrame(); } while (resumed.Status.Width == 0);
                if (resumed.Status.Width != width) throw new Exception("Restarting observation lost the running Xbox picture.");
            }
            async Task CheckGuideAsync(bool attached)
            {
                buttons.Clear();
                var click = client.PressGuideAsync();
                if (await client.PressGuideAsync() || !await click || client.HasControllerOutput != attached)
                    throw new Exception("Guide duplicated or changed the output lease.");
                while (!buttons.Contains((short)2) || buttons.LastOrDefault() != 0) await Task.Delay(5, ct);
                var keys = buttons.SkipWhile(b => b == 0).ToArray();
                if (keys.Length < 2 || keys[0] != 2 || keys.Skip(1).Any(b => b != 0))
                    throw new Exception("Expected one Guide report followed by neutral.");
                Console.WriteLine($"PASS Guide press and release received, controller attached = {attached}");
            }
            if (schedule == null)
            {
                if (!client.SetPlaybackVolume(50, true) || client.SetPlaybackVolume(101, false) || !client.SetPlaybackVolume(100, false))
                    throw new Exception("Game audio controls failed.");
                await CheckGuideAsync(false);
            }
            using var device = new FakeControllerInput();
            using var runtime = new StudioRuntime(device, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
            if (recorder is not null) runtime.AttachGameInputLog(inputLog);
            runtime.Attach(client.AttachController());
            while (runtime.Latest is not { Input.IsConnected: true, OutputActive: true } || received.IsEmpty) await Task.Delay(5, ct);
            if (schedule == null) await CheckGuideAsync(true);
            runtime.ConfigureVision(VisionSettings.Default with { MaximumFrameAgeMs = 1000, MaximumLatenessMs = 100 },
                new() { Kind = VisionActionKind.RightStickStroke, TriggerPaddle = PaddleButtons.LargeRight, HoldQualificationMs = 70, StrokeDurationMs = 56, AnchorFraction = .85 });
            runtime.BeginVisionSession();
            if (!runtime.SetVisionArmed(true)) throw new Exception("Could not arm simulated paddle output: " + runtime.VisionStatus.Message);
            if (schedule != null)
                MeasureSchedule(client, runtime, device, received, schedule, ct);
            else
            {
                device.SetState(default, PaddleButtons.LargeRight);
                while (runtime.VisionStatus.ShotToken == 0 || !received.Contains((short)-32767)) await Task.Delay(5, ct);
                if (runtime.Latest?.Input is not { State.RightX: 0, State.RightY: 0, HeldPaddles: PaddleButtons.LargeRight })
                    throw new Exception("The downstroke did not originate from P4 alone.");
                var shot = runtime.VisionStatus;
                long now = Stopwatch.GetTimestamp();
                if (!runtime.SubmitVisionPrediction(new(shot.SessionGeneration, shot.ShotToken, 1, now, now, 100, 1, 0, true)))
                    throw new Exception("Paddle forecast rejected.");
                while (runtime.LastVisionAction is null || !received.Contains(short.MaxValue) || received.LastOrDefault() != 0) await Task.Delay(5, ct);
                short[] reports = received.ToArray();
                int down = Array.IndexOf(reports, (short)-32767), up = Array.IndexOf(reports, short.MaxValue);
                if (down < 0 || up <= down || Array.IndexOf(reports, (short)0, up) <= up
                    || runtime.Latest?.Input is not { State.RightX: 0, State.RightY: 0, HeldPaddles: PaddleButtons.LargeRight }) throw new Exception("Peer missed the P4 down/up/neutral sequence.");
            }
            if (recorder is not null)
            {
                runtime.DetachGameInputLog(inputLog);
                client.StopRecording(recorder); recorder.Stop();
                await recorder.Completion.WaitAsync(ct);
                if (recorder.Status is not { Failed: false, MissedFrames: 0, Frames: > 60 }) throw new Exception("Incomplete recording: " + recorder.Status);
                Console.WriteLine("PASS recorded the received stream. " + recorder.Status);
            }
            var afterShot = client.ReadStats(ct);
            if (schedule is null && afterShot.Path is not { Frames: > 0, MarkerToDecodeMs: >= 0,
                BufferResidenceMs: >= 0, BeforeDecodeMs: >= 0, DecodeMs: >= 0, InputDrainMs: >= 0 })
                throw new Exception($"Missing paired frame or queue measurements: {afterShot.Path}");
            if (afterShot.ControllerWrites is not { Accepted: > 3, Rejected: 0, Samples: > 3 })
                throw new Exception("Native controller handoff counters missed the shot.");
            runtime.StopOutput(stopScripts: true);
            if (client.HasControllerOutput) throw new Exception("Stopped controller still marked as routed to Xbox.");
            runtime.Attach(client.AttachController());
            if (!client.HasControllerOutput || runtime.VisionStatus.Armed) throw new Exception("Reattaching manual controller output changed the assistance state.");
            Console.WriteLine($"PASS native WebRTC peers exchanged ICE, DTLS, Xbox channels, H.264 {first.Width}x{first.Height}, decoded Opus and P4 down/up/neutral. Stats: {afterShot}");
        }
        finally
        {
            gst_element_set_state(server, 1); gst_object_unref(remote); gst_object_unref(server);
            GC.KeepAlive(onChannel); GC.KeepAlive(ack); GC.KeepAlive(input);
        }
    }
}
