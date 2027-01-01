using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

// Sends synthetic speech to a second local peer that opens chat audio late, as a console does. No microphone or speaker is used.
internal static class XboxVoiceLoopbackChecks
{
    private const int Rate = 48_000, SendOnly = 2, SendReceive = 4;

    internal static async Task Run(bool answersBothWaysFirst)
    {
        CheckAnswers();
        CheckNormalizeVoiceOffer();
        for (int attempt = 1; ; attempt++)
        {
            try { await ConnectAsync(answersBothWaysFirst); return; }
            catch (TimeoutException) when (attempt < 4)
            {
                // GStreamer 1.26 can stall as the sending peer when its media starts before DTLS. It also happens
                // with a receive-only offer. A console is not a GStreamer peer.
                Console.WriteLine("The test sender stalled before Voice started. Connecting again.");
            }
        }
    }

    private static async Task ConnectAsync(bool answersBothWaysFirst)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var ct = timeout.Token;
        using var client = new GStreamerPeer(present: false, null, 0, forceCpu: true);
        client.UseLoopbackOnly();
        var server = gst_parse_launch(LocalPlaybackMedia.Pipeline(false) +
            " rtpopusdepay name=voiceInput ! opusdec ! audioconvert ! audio/x-raw,format=S16LE,rate=48000,channels=1 ! " +
            "appsink name=voiceHeard sync=false async=false max-buffers=500", out var error);
        if (server == 0 || error != 0) throw Error(error, "Install the full GStreamer audio plugins.");
        nint remote = gst_bin_get_by_name(server, "remote"), heard = gst_bin_get_by_name(server, "voiceHeard"),
            input = gst_bin_get_by_name(server, "voiceInput");
        nint voicePad = gst_element_get_static_pad(input, "sink"), audioPad = gst_element_get_static_pad(remote, "sink_0");
        GetPointer(audioPad, "transceiver", out var transceiver, 0);
        MessageHandler linkVoice = (_, pad, _) => { if (gst_pad_get_direction(pad) == 1) gst_pad_link(pad, voicePad); };
        g_signal_connect_data(remote, "pad-added", linkVoice, 0, 0, 0);
        try
        {
            BindLoopback(remote);
            gst_util_set_object_arg(transceiver, "direction", (answersBothWaysFirst ? SendReceive : SendOnly).ToString());
            gst_element_set_state(server, 4);

            string initialOffer = client.CreateOffer(ct);
            Check(XboxVoiceRoute.AudioDirection(initialOffer) == "recvonly", "The initial offer must be recvonly before chat starts.");
            Check(initialOffer.Contains("a=fmtp:111 minptime=10;useinbandfec=1", StringComparison.OrdinalIgnoreCase),
                "The initial offer is missing Opus minptime/inbandfec fmtp.");
            var initialAudio = AudioSection(initialOffer);
            Check(!initialAudio.Any(line => line.StartsWith("a=ssrc:", StringComparison.Ordinal)),
                "The initial recvonly offer must not advertise an audio sender SSRC.");
            string first = Negotiate(client, remote, initialOffer, ct, expectedDirection: "recvonly");
            Check(XboxVoiceRoute.AudioDirection(first) == "sendonly", "The first answer to a recvonly offer must be sendonly.");
            foreach (var candidate in LocalPlaybackMedia.RequireLoopback(await client.LocalIceAsync(ct)))
                Candidate(remote, "add-ice-candidate", (uint)candidate.SdpMLineIndex, candidate.Candidate);
            client.AddRemoteIce(XboxIceCandidates.ForPeer(LocalPlaybackMedia.RequireLoopback(await GStreamerPeer.LocalIceAsync(remote, ct)), []));
            var before = await PlayAsync(client, null, ct);
            Check(!client.SendVoice(new float[480], 60), "Voice was sent before the console opened chat audio.");
            Check(before.VoicePacketsSent is null or 0, "Voice packets were sent before Voice started: " + before);

            // Voice starts while the game is already playing.
            gst_util_set_object_arg(transceiver, "direction", SendReceive.ToString());
            string offer = XboxRemoteConnection.CreateChatOffer(client, answersBothWaysFirst, ct)
                ?? throw new InvalidOperationException("The initial audio direction must not bypass Xbox chat activation.");
            Check(offer.Contains("a=fmtp:111 minptime=10;useinbandfec=1", StringComparison.OrdinalIgnoreCase),
                "The voice offer is missing Opus minptime/inbandfec fmtp.");
            Check(!offer.Contains("a=bundle-only", StringComparison.Ordinal),
                "The voice renegotiation offer must not include a=bundle-only.");
            Check(MediaPort(offer, "video") is not (null or "0") && MediaPort(offer, "application") is not (null or "0"),
                "The voice renegotiation offer must use non-zero ports for bundled video and application sections.");
            var sender = AudioSender(offer);
            var voiceAudio = AudioSection(offer);
            Check(voiceAudio.Contains($"a=msid:{sender.Stream} {sender.Track}", StringComparer.Ordinal),
                "The voice offer is missing a matching media-level a=msid attribute.");
            Check(XboxVoiceRoute.Accepts(XboxVoiceRoute.AudioDirection(Negotiate(client, remote, offer, ct))), "The voice offer was refused.");
            Check(client.ChatChannelOpen, "The chat data channel did not open.");
            client.AllowVoice(true);
            Console.WriteLine("PASS renegotiated chat audio on a running session.");

            await SpeakAsync(client, heard, 600, ct);
            await Task.Delay(1500, ct); // A muted or stopped voice leaves a gap in the stream.
            Drain(heard);
            await SpeakAsync(client, heard, 1000, ct);
            var caps = gst_pad_get_current_caps(voicePad);
            Check(caps != 0, "Missing received voice caps.");
            try
            {
                Check(gst_structure_get_uint(gst_caps_get_structure(caps, 0), "ssrc", out var received) != 0
                    && received == sender.Ssrc, "Received audio did not match the advertised sender.");
            }
            finally { gst_mini_object_unref(caps); }
            Console.WriteLine("PASS the other peer decoded the advertised voice track, including after a pause.");

            var after = await PlayAsync(client, before, ct);
            Check(after.VoicePacketsSent > 50, "The sent voice packets were not counted: " + after);
            Console.WriteLine($"PASS game video and audio continued, {after.VoicePacketsSent} voice packets sent.");
        }
        finally
        {
            client.Dispose();
            gst_element_set_state(server, 1);
            foreach (var item in new[] { transceiver, audioPad, voicePad, input, heard, remote, server }) gst_object_unref(item);
            GC.KeepAlive(linkVoice);
        }
    }

    private static string[] AudioSection(string sdp) =>
        sdp.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .SkipWhile(line => !line.StartsWith("m=audio ", StringComparison.Ordinal))
            .Skip(1).TakeWhile(line => !line.StartsWith("m=", StringComparison.Ordinal)).ToArray();

    private static string? MediaPort(string sdp, string kind)
    {
        string? line = sdp.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(l => l.StartsWith($"m={kind} ", StringComparison.Ordinal));
        return line?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
    }

    private static (uint Ssrc, string Stream, string Track) AudioSender(string offer)
    {
        var line = AudioSection(offer).FirstOrDefault(line => line.StartsWith("a=ssrc:", StringComparison.Ordinal) && line.Contains(" msid:", StringComparison.Ordinal));
        if (line is null || !uint.TryParse(line[7..line.IndexOf(' ')], out uint ssrc) || ssrc == 0)
            throw new InvalidOperationException("No voice sender was advertised before audio started.");
        var msidParts = line.Split(" msid:")[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (msidParts.Length < 2)
            throw new InvalidOperationException("Voice sender msid is missing stream or track ID.");
        return (ssrc, msidParts[0], msidParts[1]);
    }

    private static string Negotiate(GStreamerPeer client, nint remote, string offer, CancellationToken ct, string expectedDirection = "sendrecv")
    {
        Check(XboxVoiceRoute.AudioDirection(offer) == expectedDirection, $"Expected audio direction {expectedDirection}.");
        Check(offer.Contains("a=rtpmap:111 OPUS/48000/2\r\n", StringComparison.OrdinalIgnoreCase) &&
            offer.Contains("a=rtpmap:96 H264/90000") && offer.Contains("a=rtpmap:98 H264/90000"), "The offer lost an audio or video format.");
        GStreamerPeer.SetDescription(remote, "set-remote-description", 1, offer, ct);
        string answer = GStreamerPeer.WithPromise(remote, "create-answer", 0, reply =>
            GStreamerPeer.DescriptionText(g_value_get_boxed(gst_structure_get_value(reply, "answer"))), ct);
        GStreamerPeer.SetDescription(remote, "set-local-description", 3, answer, ct);
        client.AcceptAnswer(answer, ct);
        return answer;
    }

    // Require new game audio and video, so a stalled stream cannot pass on its earlier totals.
    private static async Task<XboxTransportStats> PlayAsync(GStreamerPeer client, XboxTransportStats? earlier, CancellationToken ct)
    {
        for (int i = 0; ; i++)
        {
            await Task.Delay(500, ct);
            client.CheckTransport();
            var stats = client.ReadStats(ct);
            if (earlier is null && i > 10) throw new TimeoutException("The test sender sent no media.");
            if (i > 0 && stats.DecodedFps is > 0 && stats.DecodedAudioBuffers > (earlier?.DecodedAudioBuffers ?? 0)) return stats;
        }
    }

    internal static async Task SpeakAsync(IXboxMediaPeer client, nint heard, int frequency, CancellationToken ct)
    {
        List<short> received = [];
        var block = new float[Rate / 100];
        long started = Stopwatch.GetTimestamp();
        // Deliver bursts of 40 ms, which is coarser than most microphones.
        for (int sent = 0; sent < 3 * Rate;)
        {
            for (int part = 0; part < 4; part++, sent += block.Length)
            {
                for (int i = 0; i < block.Length; i++) block[i] = .5f * MathF.Sin(MathF.Tau * frequency * ((sent + i) % Rate) / Rate);
                Check(client.SendVoice(block, 60), "The player did not take the voice.");
            }
            var due = TimeSpan.FromSeconds((double)sent / Rate) - Stopwatch.GetElapsedTime(started);
            if (due > TimeSpan.Zero) await Task.Delay(due, ct);
            Pull(heard, received);
        }
        await Task.Delay(500, ct);
        Pull(heard, received);
        // Skip the start of the stream, then require a continuous tone.
        int first = received.FindIndex(sample => Math.Abs((int)sample) > 2000);
        Check(first >= 0, "The other peer heard no voice.");
        var tone = CollectionsMarshal.AsSpan(received)[(first + Rate / 4)..];
        int windows = 0, matching = 0;
        for (int offset = 0; offset + 960 <= tone.Length && windows < 100; offset += 960, windows++)
            if (Share(tone.Slice(offset, 960), frequency) > .9) matching++;
        Console.WriteLine($"{frequency} Hz: {matching} of {windows} 20 ms windows matched ({received.Count} samples, onset {first}).");
        Check(windows == 100 && matching >= 95, "The received voice was incomplete or distorted.");
    }

    // The part of the energy at one frequency.
    private static double Share(ReadOnlySpan<short> samples, double frequency)
    {
        double real = 0, imaginary = 0, energy = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            var (sin, cos) = Math.SinCos(Math.Tau * frequency * i / Rate);
            real += samples[i] * cos; imaginary += samples[i] * sin; energy += (double)samples[i] * samples[i];
        }
        return energy < 1 ? 0 : 2 * (real * real + imaginary * imaginary) / (samples.Length * energy);
    }

    private static void Drain(nint heard) => Pull(heard, []);

    private static void Pull(nint heard, List<short> samples)
    {
        nint sample;
        while ((sample = gst_app_sink_try_pull_sample(heard, 0)) != 0)
        {
            try
            {
                var buffer = gst_sample_get_buffer(sample);
                var bytes = new byte[(int)gst_buffer_get_size(buffer)];
                if (bytes.Length == 0) continue;
                gst_buffer_extract(buffer, 0, ref bytes[0], (nuint)bytes.Length);
                samples.AddRange(MemoryMarshal.Cast<byte, short>(bytes));
            }
            finally { gst_mini_object_unref(sample); }
        }
    }

    private static void CheckAnswers()
    {
        const string video = "m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=sendonly\r\n";
        foreach (var (audio, direction, accepted) in new[]
        {
            ("m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=sendrecv\r\n", "sendrecv", true),
            ("m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=recvonly\r\n", "recvonly", true),
            ("m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=sendonly\r\n", "sendonly", false),
            ("m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=inactive\r\n", "inactive", false),
            ("m=audio 9 UDP/TLS/RTP/SAVPF 111\r\n", "sendrecv", true), // RFC 8866 default
            ("m=audio 0 UDP/TLS/RTP/SAVPF 111\r\na=sendrecv\r\n", "rejected", false),
            ("", "rejected", false)
        })
            Check(XboxVoiceRoute.AudioDirection("v=0\r\n" + audio + video) == direction && XboxVoiceRoute.Accepts(direction) == accepted,
                "Wrong reading of the console's audio direction: " + direction);
        Check(new XboxVoiceRoute(() => null).State == XboxVoiceState.NoPlayer, "A closed player must not look connected.");
    }

    private static void CheckNormalizeVoiceOffer()
    {
        const string bundled =
            "v=0\r\n" +
            "a=group:BUNDLE audio0 video1 application2\r\n" +
            "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\n" +
            "a=sendrecv\r\n" +
            "a=ssrc:42 msid:stream-1 track-1\r\n" +
            "a=mid:audio0\r\n" +
            "m=video 0 UDP/TLS/RTP/SAVPF 96 98\r\n" +
            "a=bundle-only\r\n" +
            "a=mid:video1\r\n" +
            "m=application 0 UDP/DTLS/SCTP webrtc-datachannel\r\n" +
            "a=bundle-only\r\n" +
            "a=mid:application2\r\n" +
            "m=video 0 UDP/TLS/RTP/SAVPF 99\r\n" +
            "a=mid:unbundled\r\n";

        string normalized = GStreamerPeer.NormalizeVoiceOffer(bundled);
        Check(!normalized.Contains("a=bundle-only", StringComparison.Ordinal), "NormalizeVoiceOffer did not strip a=bundle-only.");
        Check(normalized.Contains("m=video 9 UDP/TLS/RTP/SAVPF 96 98\r\n", StringComparison.Ordinal), "NormalizeVoiceOffer did not restore bundled video port.");
        Check(normalized.Contains("m=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n", StringComparison.Ordinal), "NormalizeVoiceOffer did not restore bundled application port.");
        Check(normalized.Contains("m=video 0 UDP/TLS/RTP/SAVPF 99\r\n", StringComparison.Ordinal), "NormalizeVoiceOffer must preserve genuinely rejected m-lines without a=bundle-only.");
        Check(normalized.Contains("a=sendrecv\r\na=msid:stream-1 track-1\r\n", StringComparison.Ordinal), "NormalizeVoiceOffer did not insert media-level a=msid.");

        string second = GStreamerPeer.NormalizeVoiceOffer(normalized);
        int msidCount = second.Split("\r\n").Count(l => l == "a=msid:stream-1 track-1");
        Check(msidCount == 1, "NormalizeVoiceOffer duplicated an existing media-level a=msid.");
        Console.WriteLine("PASS NormalizeVoiceOffer bundle-only and media-level msid checks.");
    }

    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
}
