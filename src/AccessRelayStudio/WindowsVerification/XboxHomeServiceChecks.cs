using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessRelayStudio.RemotePlay;

internal static class XboxHomeServiceChecks
{
    private sealed class Store : IXboxRefreshStore
    {
        private string? _token;
        public string? Read() => _token;
        public void Save(string token) => _token = token;
        public void Clear() => _token = null;
    }
    private sealed class ServiceHandler(Func<HttpRequestMessage, string, HttpResponseMessage> serve, Task? allocation = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (allocation is not null && request.RequestUri!.AbsolutePath.EndsWith("/play"))
                await allocation.WaitAsync(ct);
            return serve(request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
        }
    }
    private static HttpResponseMessage Reply(object? body = null, HttpStatusCode code = HttpStatusCode.OK)
        => new(code) { Content = body is null ? new ByteArrayContent([]) : JsonContent.Create(body) };
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static XboxHomeService TestService(HttpClient http) =>
        new(http, new Uri("https://example.test"), "test", _ => Task.FromResult(""), (_, _) => Task.FromResult("test"));

    private static bool Timed(string line, string label)
    {
        string prefix = label + " in ";
        return line.StartsWith(prefix, StringComparison.Ordinal) && line.EndsWith(" ms.", StringComparison.Ordinal)
            && line.Length > prefix.Length + 4 && line[prefix.Length..^4].All(char.IsAsciiDigit);
    }

    private static async Task CheckUnclaimedAsync()
    {
        foreach (bool pending in new[] { false, true })
        {
            int releases = 0;
            var allocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var http = new HttpClient(new ServiceHandler((request, _) =>
            {
                string path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/play")) return Reply(new { sessionId = "unclaimed" });
                if (!pending && path.EndsWith("/state")) return Reply(new { state = "Provisioned" });
                Check(request.Method == HttpMethod.Delete && path == "/v5/sessions/home/unclaimed",
                    "Unexpected request while releasing a session after local startup failed.");
                releases++;
                return Reply();
            }, allocation.Task));
            var service = TestService(http);
            using var provisioning = new CancellationTokenSource();
            if (!pending) allocation.SetResult();
            var opening = service.OpenAsync("home", provisioning.Token);
            if (!pending) await opening;
            var cleanup = XboxHomeSession.ReleaseUnclaimedAsync(opening, provisioning);
            Check(provisioning.IsCancellationRequested, "Local failure did not stop provisioning.");
            if (pending)
            {
                // The play request must finish so OpenAsync can release the newly allocated ID.
                Check(!cleanup.IsCompleted && releases == 0, "Cleanup abandoned a pending allocation.");
                allocation.SetResult();
            }
            await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
            Check((pending ? opening.IsCanceled : opening.IsCompletedSuccessfully) && releases == 1,
                "An unclaimed allocation was leaked or released twice.");
            await XboxHomeSession.ReleaseUnclaimedAsync(opening, provisioning);
            Check(releases == 1, "Repeated cleanup released an unclaimed allocation twice.");
        }
        Console.WriteLine("PASS local startup failure releases completed and pending Xbox sessions exactly once.");
    }

    private sealed class TestPlayback : IXboxPlayback
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stopping => Completion.IsCompleted;
        public Task Ready => _ready.Task;
        public Task Completion => _completion.Task;
        internal void Present() => _ready.TrySetResult();
        public void Cancel() { _ready.TrySetCanceled(); _completion.TrySetResult(); }
    }

    private static async Task CheckPlaybackOwnerAsync()
    {
        var owner = new XboxPlaybackOwner<TestPlayback>();
        int created = 0, released = 0, stopped = 0;
        Task Open(bool waiting = false, CancellationToken ct = default) =>
            owner.ConnectAsync(() => { created++; return new TestPlayback(); },
                playback => { if (!waiting) playback.Present(); }, _ => released++, () => stopped++, ct);
        await Open();
        var first = owner.Current!;
        try { await Open(); throw new Exception("A second surface opened a second stream."); }
        catch (InvalidOperationException) { }
        Check(created == 1, "A duplicate connection allocated a player.");
        await owner.DisconnectAsync();
        await Open();
        var second = owner.Current!;
        owner.Stop(first);
        Check(owner.Current == second && !second.Stopping, "A stale window closed a newer session.");
        second.Cancel(); // The transport disappeared.
        await owner.Shutdown;
        Check(stopped == 2, "Transport loss did not release the controller.");
        using var cancel = new CancellationTokenSource();
        var interrupted = Open(waiting: true, ct: cancel.Token);
        cancel.Cancel();
        try { await interrupted; throw new Exception("Cancelled playback reached ready."); }
        catch (OperationCanceledException) { }
        Check(owner.Current == null && owner.Shutdown.IsCompleted && created == 3 && stopped == created && released == created,
            "A connection was lost or released more than once.");
        Console.WriteLine("PASS single player ownership, stale close, loss and cancellation.");
    }

    private static void CheckMediaProgress()
    {
        const string answer = "m=video 9 UDP/TLS/RTP/SAVPF 98 96 99\r\na=rtpmap:98 H264/90000\r\n" +
            "a=fmtp:98 packetization-mode=1; profile-level-id=4d0033;level-asymmetry-allowed=1\r\n" +
            "a=rtpmap:96 H264/90000\r\na=fmtp:96 profile-level-id=invalid\r\na=ice-pwd:private\r\n" +
            "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=fmtp:96 profile-level-id=ffffff\r\n";
        Check(XboxRemoteConnection.VideoAnswerSummary(answer) == "PT98 4d0033, PT96",
            "Keep the video negotiation summary limited to validated formats.");
        Check(XboxRemoteConnection.DescribeSessionFailure(new XboxHomeHttpException(HttpStatusCode.Gone, "SessionExpired")) == "HTTP 410 Gone, code SessionExpired"
            && XboxRemoteConnection.DescribeSessionFailure(new XboxHomeHttpException(HttpStatusCode.BadRequest, "bad/private code\n")) == "HTTP 400 BadRequest"
            && XboxRemoteConnection.DescribeSessionFailure(new HttpRequestException("private", null, HttpStatusCode.ServiceUnavailable)) is var httpDesc
            && httpDesc.Contains("503", StringComparison.Ordinal) && !httpDesc.Contains("private", StringComparison.Ordinal)
            && XboxRemoteConnection.DescribeSessionFailure(new TaskCanceledException("private")) == nameof(TaskCanceledException),
            "Keep session failure descriptions informative and free of private text.");
        foreach (var (json, expected) in new[]
        {
            ("""{"error":"invalid_grant"}""", "invalid_grant"),
            ("""{"code":"InvalidSessionState"}""", "InvalidSessionState"),
            ("""{"reason":"SessionExpired"}""", "SessionExpired"),
            ("""{"errorDetails":{"code":"ConsoleDisconnected"}}""", "ConsoleDisconnected")
        })
        {
            using var doc = JsonDocument.Parse(json);
            Check(XboxHomeAccount.ExtractErrorCode(doc.RootElement) == expected, $"Unexpected error code from {json}.");
        }
        var badRequest = new XboxHomeHttpException(HttpStatusCode.BadRequest, "InvalidSessionState");
        Check(XboxRemoteConnection.CanFallbackFromKeepAlive(badRequest, true, true, "Provisioned")
            && XboxRemoteConnection.CanFallbackFromKeepAlive(badRequest, true, true, "Provisioning")
            && !XboxRemoteConnection.CanFallbackFromKeepAlive(new XboxHomeHttpException(HttpStatusCode.Gone, "Gone"), true, true, "Provisioned")
            && !XboxRemoteConnection.CanFallbackFromKeepAlive(new XboxHomeHttpException(HttpStatusCode.NotFound, "NotFound"), true, true, "Provisioned")
            && !XboxRemoteConnection.CanFallbackFromKeepAlive(badRequest, false, true, "Provisioned")
            && !XboxRemoteConnection.CanFallbackFromKeepAlive(badRequest, true, false, "Provisioned")
            && !XboxRemoteConnection.CanFallbackFromKeepAlive(badRequest, true, true, "Failed")
            && !XboxRemoteConnection.CanFallbackFromKeepAlive(badRequest, true, true, "Error")
            && !XboxRemoteConnection.CanFallbackFromKeepAlive(badRequest, true, true, "Invalid"),
            "Unexpected keepalive 400 fallback behavior.");
        const string initialOffer = "v=0\r\na=group:BUNDLE 0 1 2\r\n" +
            "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=ice-ufrag:secretUfrag\r\na=ice-pwd:secretPwd\r\na=fingerprint:sha-256 AA:BB:CC\r\na=setup:actpass\r\na=sendrecv\r\n" +
            "m=video 9 UDP/TLS/RTP/SAVPF 96 98\r\na=sendonly\r\n" +
            "m=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n";
        string changedUfrag = initialOffer.Replace("secretUfrag", "otherSecretUfrag", StringComparison.Ordinal);
        string sameSummary = XboxRemoteConnection.VoiceOfferSummary(initialOffer, initialOffer);
        string changedSummary = XboxRemoteConnection.VoiceOfferSummary(initialOffer, changedUfrag);
        string answerSummary = XboxRemoteConnection.VoiceAnswerSummary(initialOffer.Replace("a=setup:actpass", "a=setup:active", StringComparison.Ordinal));
        foreach (string summary in new[] { sameSummary, changedSummary, answerSummary })
            Check(!summary.Contains("secret", StringComparison.OrdinalIgnoreCase) && !summary.Contains("AA:BB:CC", StringComparison.Ordinal),
                "SDP summaries must never leak ICE or DTLS credentials.");
        Check(sameSummary.Contains("audio=sendrecv pt=[111]", StringComparison.Ordinal)
            && sameSummary.Contains("video=sendonly pt=[96,98]", StringComparison.Ordinal)
            && sameSummary.Contains("data=accepted", StringComparison.Ordinal)
            && sameSummary.Contains("setup=actpass", StringComparison.Ordinal)
            && sameSummary.Contains("ufrag=same, pwd=same, fp=same, bundle=same", StringComparison.Ordinal)
            && changedSummary.Contains("ufrag=changed", StringComparison.Ordinal)
            && answerSummary.Contains("setup=active", StringComparison.Ordinal),
            "Unexpected SDP structure summary.");
        var channel = new XboxPlaybackFault(XboxPlaybackFault.ChannelCategory("Failed to send data (private)"), "private");
        Check(XboxPlaybackFault.Interruption(channel, true, false) == "channelSend"
            && XboxPlaybackFault.ChannelCategory("SCTP association went into error state (private)") == "channelAssociation"
            && XboxPlaybackFault.ChannelCategory("private") == "channelTransport"
            && XboxPlaybackFault.Interruption(new IOException("private"), true, false) == "playback"
            && XboxPlaybackFault.Interruption(channel, true, true) == null
            && XboxPlaybackFault.Interruption(channel, false, false) == null, "Unexpected playback failure category.");
        Check(GStreamerPeer.TrackKind("video", 1) == 2 && GStreamerPeer.TrackKind("audio", 2) == 1 &&
            GStreamerPeer.TrackKind(null, 1) == 1 && GStreamerPeer.TrackKind("unexpected", 2) == 0,
            "Bundled WebRTC media was routed to the wrong decoder.");
        Check(XboxStatsCollector.IsVideo("video/H264", "audio") && !XboxStatsCollector.IsVideo("audio/OPUS", "video")
            && XboxStatsCollector.IsVideo("", "video") && !XboxStatsCollector.IsVideo("", "audio"),
            "Bundled audio statistics were confused with video.");
        try
        {
            LocalPlaybackMedia.RequireLoopback([new XboxIce("candidate:1 1 UDP 100 192.0.2.5 9002 typ host", 0, null)]);
            throw new Exception("Non-local ICE passed verification.");
        }
        catch (InvalidDataException) { }
        var progress = new XboxMediaProgress();
        static XboxTransportStats Frame(long second, ulong? audio = 1, ulong? video = 1, double? fps = 0) =>
            new(second * System.Diagnostics.Stopwatch.Frequency, null, null, null, fps, 1920, 1080, null, null, null, null, null)
            { DecodedAudioBuffers = audio, RenderedFrames = video };
        for (int i = 0; i < 10; i++)
            Check(!progress.Stalled(Frame(i, 0, 0)), "Startup counted as stalled playback.");
        for (int i = 10; i < 20; i++)
            Check(!progress.Stalled(Frame(i, fps: 60)), "A minimized player stopped while decoding.");
        for (int i = 20; i < 30; i++)
            Check(!progress.Stalled(Frame(i, (ulong)i)), "Audio was still arriving.");
        for (int i = 30; i < 40; i++)
            Check(!progress.Stalled(Frame(i, video: (ulong)i)), "Video was still presenting.");
        foreach (var unknown in new[] { Frame(40, null), Frame(41, video: null), Frame(42, fps: null) })
            Check(!progress.Stalled(unknown), "Missing evidence counted as a media outage.");
        for (int i = 43; i < 51; i++)
            Check(!progress.Stalled(Frame(i)), "Disconnected on a transient interruption.");
        Check(!progress.Stalled(Frame(51, fps: 1)), "Failed to reset after a late frame.");
        for (int i = 52; i < 59; i++)
            Check(!progress.Stalled(Frame(i)), "Outage timer was not reset.");
        for (int i = 100; i < 108; i++)
            Check(!progress.Stalled(Frame(i)), "Sleep or a gap counted toward an outage.");
        Check(progress.Stalled(Frame(108)), "Lost audio and video did not release a dead peer.");
        Console.WriteLine("PASS media outage, minimized rendering, transient recovery and sample gaps.");
    }

    private static void CheckConsoleSelection()
    {
        string directory = Path.Combine(Path.GetTempPath(), "AccessRelay-XboxSelection-" + Guid.NewGuid().ToString("N"));
        var first = new XboxConsole("fixture-one", "Shared name", "On");
        var second = new XboxConsole("fixture-two", "Shared name", "Off");
        var selection = new XboxConsoleSelection(directory);
        selection.Update([]);
        Check(selection.Selected == null, "An empty account must have no selected console.");
        selection.Update([first, second]);
        Check(selection.Selected == null, "Multiple consoles need an initial choice.");
        Check(!selection.RestoreDirect() && !Directory.Exists(directory), "Discovery must not choose a capture source.");
        selection.Select(second.Id);
        string file = Directory.GetFiles(directory).Single();
        string source = Path.Combine(directory, "capture-source.txt");
        try
        {
            string saved = File.ReadAllText(file);
            Check(saved.Length == 64 && saved.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "Expected an opaque selection digest.");
            Check(new XboxConsoleSelection(directory).RestoreDirect(), "An existing Xbox choice did not restore direct capture.");
            selection.RememberSource(false);
            Check(!new XboxConsoleSelection(directory).RestoreDirect(), "Window capture did not override the earlier Xbox choice.");
            selection.RememberSource(true);
            selection.Select(first.Id);
            var renamed = second with { Name = "Updated name", PowerState = "On" };
            selection.Update([renamed, first]);
            Check(selection.Selected == first, "A refresh overwrote an explicit choice.");
            selection = new(directory);
            Check(selection.RestoreDirect(), "Direct capture was lost on restart.");
            Check(!selection.TakePlayer(), "A player was restored without an open session.");
            selection.RememberPlayer();
            Check(new XboxConsoleSelection(directory).TakePlayer(), "An open player was not restored on restart.");
            Check(!new XboxConsoleSelection(directory).TakePlayer(), "A player was restored more than once.");
            Check(selection.Items.Count == 0 && selection.Selected == null, "Cached identity appeared before discovery.");
            selection.Update([renamed, first]);
            Check(selection.Selected == first, "Restart lost an explicit selection made without connecting.");
            selection.Select(renamed.Id);
            selection = new(directory);
            selection.Update([first, renamed]);
            Check(selection.Selected == renamed, "Restart did not use the latest selection and a fresh name.");
            selection.Update([first]);
            Check(selection.Selected == null && selection.MissingChoice, "Silently redirected playback to a replacement console.");
            selection.Update([]);
            selection.Update([renamed]);
            Check(selection.Selected == renamed, "Temporary unavailability lost a remembered console.");
            selection.Clear();
            Check(!File.Exists(file) && selection.Selected == null && selection.Items.Count == 0, "Sign-out retained a console.");
            selection = new(directory);
            selection.Update([first]);
            Check(selection.Selected == first, "A single available console was not selected automatically.");
            File.WriteAllText(file, "invalid");
            selection = new(directory);
            selection.Update([first, second]);
            Check(selection.Selected == null, "A damaged preference selected a console.");
            var blocked = new XboxConsoleSelection(file);
            blocked.Update([second]);
            blocked.RememberSource(true);
            blocked.RememberChoice();
            Check(blocked.Selected == second, "Unwritable preference interrupted playback.");
            Console.WriteLine("PASS console recall, changing lists, shared names, account reset and unavailable storage.");
        }
        finally { File.Delete(file); File.Delete(source); Directory.Delete(directory); }
    }

    private static async Task CheckVideoPreferencesAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "studio-video-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(directory, "xbox-video.json");
        var selection = new XboxConsoleSelection(directory);
        Check(selection.LoadVideo() == new XboxVideoPreferences(), "Missing video settings were not automatic.");
        try
        {
            foreach (var (resolution, width, height) in new[]
            {
                (XboxVideoResolution.Automatic, 1920, 1080), (XboxVideoResolution.P720, 1280, 720),
                (XboxVideoResolution.P1080, 1920, 1080), (XboxVideoResolution.P1440, 2560, 1440)
            })
            {
                using var http = new HttpClient(new ServiceHandler((request, _) =>
                {
                    using var info = JsonDocument.Parse(request.Headers.GetValues("X-MS-Device-Info").Single());
                    var display = info.RootElement.GetProperty("dev").GetProperty("displayInfo").GetProperty("dimensions");
                    Check(display.GetProperty("widthInPixels").GetInt32() == width &&
                        display.GetProperty("heightInPixels").GetInt32() == height, "Incorrect session display size.");
                    if (request.RequestUri!.AbsolutePath.EndsWith("/play")) return Reply(new { sessionId = "test" });
                    return Reply(new { state = "Provisioned" });
                }));
                var service = TestService(http);
                await using var session = await service.WithVideo(new(resolution)).OpenAsync("home", CancellationToken.None);
                Check(service.Video == new XboxVideoPreferences(), "A connection changed another session's settings.");
                foreach (var fps in Enum.GetValues<XboxVideoFrameRate>())
                foreach (var decoder in Enum.GetValues<XboxVideoDecoder>())
                {
                    var p = new XboxVideoPreferences(resolution, fps, decoder);
                    Check(selection.SaveVideo(p) && new XboxConsoleSelection(directory).LoadVideo() == p, "Video settings did not persist.");
                    Check(p.Display == new DimensionsConfig(width, height, width, height, 0, 0, width, height, true),
                        "Player dimensions disagree with the client display.");
                    int flags = LocalPlaybackMedia.ExpectedHandshake;
                    var json = GStreamerMessages.Default;
                    if (p.Video is { } video)
                        flags |= LocalPlaybackMedia.ValidateMessage(JsonSerializer.Serialize(video, json.VideoPreference), p);
                    if (p.Update is { } update)
                        flags |= LocalPlaybackMedia.ValidateMessage(JsonSerializer.Serialize(update, json.ResolutionUpdate), p);
                    Check(flags == LocalPlaybackMedia.HandshakeFor(p), "A video setting overrode an independent preference.");
                }
            }
            // Every buffer choice must reach the player, with room for the pictures it holds back.
            foreach (var (buffer, ms, frames) in new[]
            {
                (XboxStreamBuffer.Low, 15, 2), (XboxStreamBuffer.Standard, 25, 2),
                (XboxStreamBuffer.High, 40, 3), (XboxStreamBuffer.Highest, 60, 4)
            })
            foreach (var audio in Enum.GetValues<XboxAudioBuffer>())
            {
                var p = new XboxVideoPreferences(StreamBuffer: buffer, AudioBuffer: audio);
                Check(selection.SaveVideo(p) && new XboxConsoleSelection(directory).LoadVideo() == p, "Buffer settings did not persist.");
                Check(p.Video == null && p.Update == null, "A buffer setting changed the console's stream.");
                string player = GStreamerPeer.PlaybackPipeline(true, "identity", "video/x-raw", true, false, p);
                Check(player.Contains($" latency={ms} ") && player.Contains("d3d12swapchainsink name=videoDisplay sync=false") &&
                    player.Contains("name=displayQueue leaky=downstream max-size-buffers=1 "),
                    "The default low-latency pipeline did not apply the buffer setting.");
                string syncedPlayer = GStreamerPeer.PlaybackPipeline(true, "identity", "video/x-raw", true, false, p, lowLatency: false);
                Check(syncedPlayer.Contains($" latency={ms} ") && syncedPlayer.Contains($"name=displayQueue leaky=downstream max-size-buffers={frames} "),
                    "A buffer setting did not reach the synchronized player.");
            }
            File.WriteAllText(file, """{"Resolution":720,"FrameRate":60,"Decoder":2}""");
            Check(selection.LoadVideo() == new XboxVideoPreferences(XboxVideoResolution.P720, XboxVideoFrameRate.Fps60, XboxVideoDecoder.Software),
                "Settings saved by an earlier version changed.");
            Check(!new XboxConsoleSelection(file).SaveVideo(new()), "An unwritable folder reported success.");
            foreach (string invalid in new[] { "invalid", "null", """{"Resolution":999}""", """{"Decoder":-1}""", """{"StreamBuffer":0}""", """{"AudioBuffer":9}""" })
            {
                File.WriteAllText(file, invalid);
                Check(selection.LoadVideo() == new XboxVideoPreferences(), "Invalid settings did not recover.");
            }
            Console.WriteLine("PASS 24 saved video preferences, 8 buffer settings, connection headers, independent requests and damaged settings.");
        }
        finally { File.Delete(file); if (Directory.Exists(directory)) Directory.Delete(directory); }
    }

    private static async Task CheckTeardownStressAsync()
    {
        for (int i = 0; i < 40; i++)
        {
            var store = new Store();
            store.Save("seed-" + i);
            var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var http = new HttpClient(new AsyncServiceHandler(async (request, ct) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/token"))
                    return await release.Task.WaitAsync(ct);
                return Reply(new { sessionId = "stress-" + i });
            }));
            var account = new XboxHomeAccount(http, store);
            var transfer = account.ServiceAsync(CancellationToken.None);
            account.SignOut();
            release.SetResult(Reply(new { access_token = "stale-" + i, refresh_token = "rotated-" + i, expires_in = 3600 }));
            try { await transfer; }
            catch (Exception e) when (e is InvalidOperationException or OperationCanceledException or HttpRequestException) { }
            Check(!account.HasAccount && store.Read() is null, $"Stress cycle {i}: SignOut resurrected refresh token.");

            using var cts = new CancellationTokenSource();
            var service = TestService(http);
            var openTask = service.OpenAsync("console-" + i, cts.Token);
            cts.Cancel();
            try { await using var session = await openTask; }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or HttpRequestException) { }
        }
        Console.WriteLine("PASS 40 rapid auth/session SignOut and cancellation stress cycles.");
    }

    private static void CheckDxgiPresentTrackerAndLowLatencyPipeline()
    {
        var tracker = new XboxPresentationStats.DxgiPresentTracker();
        var stages = new StreamStages();
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        long p1 = t0 + System.Diagnostics.Stopwatch.Frequency / 100; // +10 ms
        long p2 = p1 + System.Diagnostics.Stopwatch.Frequency / 60;  // +16.67 ms
        tracker.RecordSubmission(10, t0);
        tracker.RecordSubmission(11, p1 - System.Diagnostics.Stopwatch.Frequency / 200);
        // Unmatched present count must be ignored.
        tracker.Reconcile(new(11, 9, 9, p1), stages);
        Check(stages.Take().DecodeToPresentMs is null, "Unmatched DXGI present count must not record latency.");
        // Stale SyncQpcTime before decodedQpc must be ignored.
        tracker.Reconcile(new(11, 10, 10, t0 - 10), stages);
        Check(stages.Take().DecodeToPresentMs is null, "Stale DXGI SyncQpcTime must not record latency.");
        // Matched presents produce exact QPC correlation.
        tracker.RecordSubmission(12, t0);
        tracker.Reconcile(new(12, 12, 12, p1), stages);
        tracker.RecordSubmission(13, p1);
        tracker.Reconcile(new(13, 13, 13, p2), stages);
        var sample = stages.Take();
        Check(sample.DecodeToPresentMs is > 9 and < 20 && sample.PresentIntervalP95Ms is > 15 and < 18,
            $"Unexpected DXGI QPC correlation sample: {sample}");

        var prefs = new XboxVideoPreferences(StreamBuffer: XboxStreamBuffer.High);
        string defaultPipe = GStreamerPeer.PlaybackPipeline(true, "identity", "video/x-raw", true, false, prefs);
        string synced = GStreamerPeer.PlaybackPipeline(true, "identity", "video/x-raw", true, false, prefs, lowLatency: false);
        string lowLat = GStreamerPeer.PlaybackPipeline(true, "identity", "video/x-raw", true, false, prefs, lowLatency: true);
        Check(defaultPipe.Contains("d3d12swapchainsink name=videoDisplay sync=false") && defaultPipe.Contains("max-size-buffers=1"),
            "Default presentation pipeline should enable low-latency presentation.");
        Check(synced.Contains("d3d12swapchainsink name=videoDisplay sync=true") && synced.Contains("max-size-buffers=3"),
            "Synchronized pipeline did not keep buffer settings.");
        Check(lowLat.Contains("d3d12swapchainsink name=videoDisplay sync=false") && lowLat.Contains("max-size-buffers=1"),
            "Low-latency presentation pipeline did not disable sink sync and queue depth.");
        Console.WriteLine("PASS DXGI present QPC correlation and low-latency presentation pipeline.");
    }

    private sealed class StreamClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task CheckStreamRenewalAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var clock = new StreamClock();
        var store = new Store();
        store.Save("private-refresh");
        var trace = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var refreshing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending401 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var send401 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int oauth = 0, logins = 0, sessions = 0, releases = 0, heartbeats = 0;
        string? rejected = null, latest = null;
        bool unavailable = false;
        using var http = new HttpClient(new AsyncServiceHandler(async (request, stop) =>
        {
            string host = request.RequestUri!.Host, path = request.RequestUri.AbsolutePath;
            if (host != "original.xboxlive.com") Check(request.Headers.Authorization is null, "Streaming credential left its region.");
            if (path.EndsWith("/token"))
                return Reply(new { access_token = "private-access", refresh_token = $"private-refresh-{++oauth}", expires_in = 3600 });
            if (host is "user.auth.xboxlive.com" or "xsts.auth.xboxlive.com")
                return Reply(new Dictionary<string, string> { ["Token"] = "private-ticket" });
            if (path == "/v2/login/user")
            {
                int login = Interlocked.Increment(ref logins);
                if (login == 2)
                {
                    refreshing.SetResult();
                    await resume.Task.WaitAsync(stop);
                }
                if (unavailable) return Reply(null, HttpStatusCode.ServiceUnavailable);
                string region = login == 1 ? "https://original.xboxlive.com" : "https://other.xboxlive.com";
                latest = $"private-stream-{login}";
                return Reply(new { gsToken = latest, durationInSeconds = 14400,
                    offeringSettings = new { regions = new[] { new { isDefault = true, baseUri = region } } } });
            }
            var token = request.Headers.Authorization?.Parameter;
            Check(host == "original.xboxlive.com" && token != null && token == latest, "Wrong session region or stale bearer.");
            if (path.EndsWith("/play")) { sessions++; return Reply(new { sessionId = "running" }); }
            const string sessionPath = "/v5/sessions/home/running";
            if (request.Method == HttpMethod.Delete && path == sessionPath) { releases++; return Reply(); }
            bool heartbeat = path == sessionPath + "/keepalive" && request.Method == HttpMethod.Post;
            Check(heartbeat || path == sessionPath + "/state", "Unexpected request during token rotation.");
            if (heartbeat) Interlocked.Increment(ref heartbeats);
            if (token == rejected)
            {
                if (heartbeat) { pending401.TrySetResult(); await send401.Task.WaitAsync(stop); }
                return Reply(null, HttpStatusCode.Unauthorized);
            }
            return heartbeat ? Reply() : Reply(new { state = "Provisioned" });
        }));
        var account = new XboxHomeAccount(http, store) { Clock = clock };
        var service = (await account.ServiceAsync(ct)).WithVideo(new(XboxVideoResolution.P720));
        await using (var session = await service.OpenAsync("home", ct, trace.Enqueue))
        {
            clock.Now = clock.Now.AddSeconds(14400 - 121);
            await session.KeepAliveAsync(ct);
            Check(logins == 1 && heartbeats == 1, "Healthy heartbeat unexpectedly rotated the token.");
            clock.Now = clock.Now.AddSeconds(1);
            var ping = XboxRemoteConnection.CheckSessionAsync(session, false, false, true, ct);
            await refreshing.Task.WaitAsync(ct);
            var chat = session.SessionStateAsync(ct);
            var discovery = account.ServiceAsync(ct);
            Check(!ping.IsCompleted && !chat.IsCompleted && !discovery.IsCompleted && logins == 2 && releases == 0,
                "Concurrent checks bypassed the in-flight renewal.");
            resume.SetResult();
            await Task.WhenAll(ping, chat, discovery);
            Check(!await ping && logins == 2 && oauth == 2 && store.Read() == "private-refresh-2" && heartbeats == 2,
                "The proactive rotation was not shared by playback, chat and discovery.");

            // A late 401 for an old bearer must not replace a newer grant.
            rejected = latest;
            var late = session.KeepAliveAsync(ct);
            await pending401.Task.WaitAsync(ct);
            await session.SessionStateAsync(ct);
            send401.SetResult();
            await late;
            Check(logins == 3 && heartbeats == 4 && oauth == 2, "A delayed 401 caused redundant authentication or lost the heartbeat.");

            clock.Now = clock.Now.AddMinutes(238);
            unavailable = true;
            await session.KeepAliveAsync(ct);
            Check(logins == 4 && heartbeats == 5, "An early refresh outage suppressed a still-authorized heartbeat.");
            clock.Now = clock.Now.AddSeconds(20);
            unavailable = false;
            await session.KeepAliveAsync(ct);
            clock.Now = clock.Now.AddHours(4);
            await session.KeepAliveAsync(ct);
            Check(logins == 6 && heartbeats == 7 && sessions == 1 && releases == 0, "Long playback reopened or lost its session.");
            rejected = latest;
            Check(!await XboxRemoteConnection.CheckSessionAsync(session, false, false, true, ct) && logins == 7 && heartbeats == 9,
                "A rejected keepalive did not obtain and use a fresh grant on the same session.");
            account.SignOut();
            store.Save("new-account");
            try { await session.KeepAliveAsync(ct); throw new Exception("A stale session used a new account."); }
            catch (InvalidOperationException) { }
        }
        Check(logins == 7 && releases == 1 && store.Read() == "new-account" && trace.Any(s => s.Contains("401")) &&
            trace.All(s => !s.Contains("private-")), "Teardown reauthenticated or diagnostics mishandled credentials.");
        Console.WriteLine("PASS simulated long Xbox session, proactive and concurrent renewals, delayed 401, outage and account change.");
    }

    private static async Task CheckKeepAliveRetriesAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        int attempts = 0;
        string state = "Provisioned";
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<int, HttpResponseMessage> respond = attempt => attempt switch
        {
            1 => throw new HttpRequestException("private network error"),
            2 => Reply(null, HttpStatusCode.ServiceUnavailable),
            _ => Reply()
        };
        using var http = new HttpClient(new ServiceHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/state")) return Reply(new { state });
            if (request.Method == HttpMethod.Delete) return Reply();
            return respond(++attempts);
        }));
        var service = TestService(http);
        await using var session = new XboxHomeSession(service, "/v5/sessions/home/active", line =>
        {
            Check(!line.Contains("private"), "Retry diagnostics exposed a network error.");
            if (line.Contains("30000 ms")) delayed.TrySetResult();
        });
        await session.KeepAliveAsync(ct);
        Check(attempts == 3, "A network failure and HTTP 503 did not recover.");
        attempts = 0;
        respond = attempt => attempt == 1 ? throw new TaskCanceledException("private timeout") : Reply();
        await session.KeepAliveAsync(ct);
        Check(attempts == 2, "A timeout was treated as a user cancellation.");

        foreach (var (status, limit) in new[] { (HttpStatusCode.Unauthorized, 2), (HttpStatusCode.Forbidden, 1),
            (HttpStatusCode.NotFound, 1), (HttpStatusCode.Gone, 1), (HttpStatusCode.RequestTimeout, 3) })
        {
            attempts = 0;
            respond = _ => Reply(null, status);
            try { await session.KeepAliveAsync(ct); throw new Exception("An unsuccessful heartbeat was accepted."); }
            catch (XboxHomeHttpException e) when (e.StatusCode == status)
            {
                Check(attempts == limit && XboxRemoteConnection.SessionRetryDelay(e, false) is null &&
                    XboxRemoteConnection.SessionRetryDelay(e, true) == (status == HttpStatusCode.RequestTimeout ? TimeSpan.FromSeconds(20) : null),
                    $"Incorrect retry policy for HTTP {(int)status}.");
            }
        }
        attempts = 0;
        respond = _ =>
        {
            var response = Reply(null, HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
            return response;
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = XboxRemoteConnection.CheckSessionAsync(session, false, false, true, stop.Token);
        await delayed.Task.WaitAsync(ct);
        stop.Cancel();
        try { await pending.WaitAsync(ct); throw new Exception("Stop did not cancel heartbeat backoff."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        Check(attempts == 1, "A cancelled heartbeat was retried.");

        respond = _ => Reply(null, HttpStatusCode.BadRequest);
        state = "Provisioning";
        Check(await XboxRemoteConnection.CheckSessionAsync(session, false, true, true, ct), "Chat fallback was lost.");
        state = "Provisioned";
        Check(!await XboxRemoteConnection.CheckSessionAsync(session, true, true, true, ct), "Keepalive did not resume after chat.");
        foreach (var path in new[] { "play", "connect", "sdp", "ice" })
        {
            attempts = 0;
            respond = _ => Reply(null, HttpStatusCode.ServiceUnavailable);
            try { await service.RequestAsync(HttpMethod.Post, session.Path + "/" + path, new { }, ct); throw new Exception("Failed POST accepted."); }
            catch (XboxHomeHttpException) { }
            Check(attempts == 1, $"A non-repeatable {path} request was replayed.");
        }
        Console.WriteLine("PASS bounded Xbox heartbeat retries, permanent denials, Retry-After, Stop, chat fallback and single-send signaling.");
    }

    internal static async Task Run()
    {
        await CheckStreamRenewalAsync();
        await CheckKeepAliveRetriesAsync();
        await CheckVideoPreferencesAsync();
        await CheckUnclaimedAsync();
        await CheckSignOutRaceAsync();
        await CheckTeardownStressAsync();
        CheckDxgiPresentTrackerAndLowLatencyPipeline();
        CheckConsoleSelection();
        CheckMediaProgress();
        await CheckPlaybackOwnerAsync();
        CheckIceRoutes();
        var store = new Store();
        int polls = 0, lists = 0, states = 0, tickets = 0, offers = 0, icePosts = 0, releases = 0, keepalives = 0;
        object? failedState = null;
        bool conflict = false, revoke = false, unauthorizedPage = false, empty = false, missingConfiguration = false;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancelledDuringCreation = new CancellationTokenSource();
        bool cancelCreation = false;
        using var http = new HttpClient(new ServiceHandler((request, body) =>
        {
            string host = request.RequestUri!.Host, path = request.RequestUri.AbsolutePath;
            string method = request.Method.Method;
            if (host != "test.xboxlive.com") Check(request.Headers.Authorization is null, "Regional bearer left its service.");
            if (path.EndsWith("/devicecode")) return Reply(new { device_code = "opaque", user_code = "DISPLAY", interval = 1, expires_in = 30,
                verification_uri = unauthorizedPage ? "https://example.com" : "https://microsoft.com/link" });
            if (path.EndsWith("/token"))
            {
                if (body.Contains("refresh_token="))
                    return revoke ? Reply(new { error = "invalid_grant" }, HttpStatusCode.BadRequest)
                        : Reply(new { access_token = "access", expires_in = 3600, refresh_token = "rotated" });
                Check(body.Contains("device_code=opaque"), "Missing device grant.");
                return ++polls == 1 ? Reply(new { error = "authorization_pending" }, HttpStatusCode.BadRequest)
                    : Reply(new { access_token = "access", refresh_token = "refresh", expires_in = 3600 });
            }
            if (host == "user.auth.xboxlive.com")
            {
                using var data = JsonDocument.Parse(body);
                Check(data.RootElement.GetProperty("Properties").GetProperty("RpsTicket").GetString() == "d=access", "Xbox user grant casing or ticket changed.");
                return Reply(new Dictionary<string,string> { ["Token"] = "user" });
            }
            if (host == "xsts.auth.xboxlive.com") return Reply(new Dictionary<string,string> { ["Token"] = "gssv" });
            if (path == "/v2/login/user") return Reply(new { gsToken = "regional", durationInSeconds = 3600,
                offeringSettings = new { regions = new[] { new { isDefault = true, baseUri = "https://test.xboxlive.com" } } } });
            if (host == "login.live.com") { tickets++; return Reply(new { access_token = "transfer" }); }
            Check(host == "test.xboxlive.com" && request.Headers.Authorization?.Parameter == "regional", "Wrong regional route or authorization.");
            if (path == "/v6/servers/home")
            {
                if (++lists == 1) return Reply(null, HttpStatusCode.ServiceUnavailable);
                if (empty || request.RequestUri.Query.Length != 0) return Reply(new { results = Array.Empty<object>() });
                return Reply(new { results = new[] { new { serverId = "home", deviceName = "My Xbox", powerState = "On" } }, continuationToken = "next" });
            }
            if (path.EndsWith("/play"))
            {
                using var device = JsonDocument.Parse(request.Headers.GetValues("X-MS-Device-Info").Single());
                var dimensions = device.RootElement.GetProperty("dev").GetProperty("displayInfo").GetProperty("dimensions");
                Check(dimensions.GetProperty("widthInPixels").GetInt32() == 1920 &&
                    dimensions.GetProperty("heightInPixels").GetInt32() == 1080, "The automatic client display changed.");
                Check(body.Contains("\"serverId\":\"home\""), "Missing selected console.");
                if (cancelCreation) cancelledDuringCreation.Cancel();
                return conflict ? Reply(null, HttpStatusCode.Conflict) : Reply(new { sessionPath = "/v5/sessions/home/abc" });
            }
            Check(path.StartsWith("/v5/sessions/home/abc"), "Unexpected session path.");
            if (path.EndsWith("/state")) return Reply(failedState ?? new { state = ++states <= 2 ? "ReadyToConnect" : "Provisioned" });
            if (path.EndsWith("/connect")) { Check(body.Contains("transfer"), "Missing console transfer token."); return Reply(); }
            if (path.EndsWith("/sdp"))
            {
                if (method == "POST") { offers++; Check(body.Contains("offer-sdp"), "Offer not submitted.");
                    Check(body.Contains("\"isMediaStreamsChatRenegotiation\":true") == (offers == 2), "Only the voice offer may open chat audio."); return Reply(); }
                return Reply(new { exchangeResponse = """{"sdp":"answer-sdp"}""" });
            }
            if (path.EndsWith("/ice"))
            {
                if (method == "POST") { icePosts++; Check(body.Contains("\"sdpMLineIndex\":0"), "Missing ICE media index."); return Reply(); }
                return Reply(new { exchangeResponse = """[{"candidate":"a=candidate:1 1 UDP 100 2001:db8::1 9002 typ host","sdpMLineIndex":"0","sdpMid":0},{"candidate":"a=end-of-candidates","sdpMLineIndex":0}]""" });
            }
            if (path.EndsWith("/configuration")) return missingConfiguration ? Reply(null, HttpStatusCode.NotFound)
                : Reply(new { serverDetails = new { ipV4Address = "192.0.2.5", ipV4Port = 9002 } });
            if (path.EndsWith("/keepalive")) { keepalives++; return Reply(); }
            if (method == "DELETE") { releases++; return Reply(); }
            throw new InvalidOperationException("Unexpected fixture request.");
        }));
        var account = new XboxHomeAccount(http, store);
        List<string?> prompts = [];
        await account.SignInAsync(p => prompts.Add(p?.Code), stop.Token);
        Check(prompts.SequenceEqual(["DISPLAY", null]) && account.HasAccount && polls == 2, "Device sign-in did not finish.");
        var service = await new XboxHomeAccount(http, store).ServiceAsync(stop.Token);
        Check(store.Read() == "rotated", "Refresh token did not rotate.");
        var consoles = await service.ConsolesAsync(stop.Token);
        Check(lists == 3 && consoles.Single() is { Name: "My Xbox", PowerState: "On" }, "Discovery retry/pagination failed.");
        empty = true;
        Check((await service.ConsolesAsync(stop.Token)).Count == 0, "Empty console list failed.");
        List<string> trace = [];
        var session = await service.OpenAsync("home", stop.Token, trace.Add);
        Check(trace.Count == 3 && trace[0] == "Home session state: ReadyToConnect." &&
            trace[1] == "Home session state: Provisioned." && Timed(trace[2], "Home session ready"),
            "Home session traces must report each transition once and the elapsed time.");
        await using (session)
        {
            Check(await session.ExchangeSdpAsync("offer-sdp", stop.Token) == "answer-sdp", "SDP exchange failed.");
            Check(await session.ExchangeVoiceSdpAsync("voice-offer-sdp", stop.Token) == "answer-sdp", "Voice SDP exchange failed.");
            var voiceIceTrace = new List<string>();
            await session.CompleteVoiceIceAsync([new("candidate:local", 0, "audio0")], stop.Token, voiceIceTrace.Add);
            Check(voiceIceTrace.Count == 1 && voiceIceTrace[0].Contains("session state: Provisioned", StringComparison.Ordinal),
                "Voice ICE completion did not confirm session state.");
            var iceTrace = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var routes = await session.ExchangeIceAsync([new("candidate:local", 0, "audio0")], stop.Token, iceTrace.Enqueue);
            string[] messages = iceTrace.ToArray();
            Check(messages.Length == 3 && messages.Count(line => Timed(line, "Xbox ICE response")) == 1 &&
                messages.Count(line => Timed(line, "Console endpoint lookup")) == 1 &&
                messages[2] == "ICE exchange: 1 local entries, 2 Xbox entries, 1 configured endpoints, 2 remote candidates.",
                "ICE traces must contain both elapsed times and the final candidate counts only.");
            Check(routes.Length == 3 && routes[0].SdpMid == "0" && routes[1].Candidate.Contains("192.0.2.5 9002")
                && routes[2].Candidate == "", "Configured console address or end-of-candidates was lost.");
            missingConfiguration = true;
            var nativeRoutes = await session.ExchangeIceAsync([new("candidate:local", 0, "audio0")], stop.Token);
            Check(nativeRoutes.Length == 2 && nativeRoutes[0] == routes[0], "Missing optional configuration blocked the native ICE path.");
            await session.KeepAliveAsync(stop.Token);
            Check(await session.SessionStateAsync(stop.Token) == ("Provisioned", null), "Session state check failed.");
        }
        await session.DisposeAsync();
        Check((tickets, offers, icePosts, keepalives, releases) == (1, 2, 3, 1, 1), "Session messages or idempotent close failed.");
        async Task CheckFailure(object response, string hint, params string[] expected)
        {
            failedState = response;
            trace.Clear();
            int before = releases;
            try { await service.OpenAsync("home", stop.Token, trace.Add); throw new Exception("Failed provisioning was accepted."); }
            catch (InvalidOperationException e)
            {
                Check(e.Message.Contains(hint) && !e.Message.Contains("private") && trace.SequenceEqual(expected),
                    "Provisioning lost the safe reason or disclosed private service details.");
            }
            Check(releases == before + 1 && tickets == 1, "Failed session was leaked or retried.");
        }
        await CheckFailure(new { state = "Failed", errorDetails = new { code = "ConsoleStreamingDisabled", message = "private console" } },
            "Enable remote features", "Home session state: Failed.", "Home session error: ConsoleStreamingDisabled.");
        await CheckFailure(new { state = "Failed", errorDetails = new { code = "Unknown", message = "InternalCode :TransferTokenPackageDecryptFailed : private details" } },
            "TransferTokenPackageDecryptFailed", "Home session state: Failed.", "Home session error: TransferTokenPackageDecryptFailed.");
        await CheckFailure(new { state = "Error", errorDetails = new { code = "Bad\nprivate", message = "private" } },
            "Error", "Home session state: Error.");
        await CheckFailure(new { state = "Bad/private", errorDetails = "private" }, "Invalid", "Home session state: Invalid.");
        int beforeCancel = releases;
        cancelCreation = true;
        try { await service.OpenAsync("home", cancelledDuringCreation.Token); throw new Exception("Late allocation survived Stop."); }
        catch (OperationCanceledException) { }
        Check(releases == beforeCancel + 1, "A cancelled allocation was leaked.");
        conflict = true;
        try { await service.OpenAsync("home", stop.Token); throw new Exception("Session conflict was accepted."); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict) { }
        Check(releases == beforeCancel + 1, "A conflict attempted to release another user's session.");
        revoke = true;
        try { await new XboxHomeAccount(http, store).ServiceAsync(stop.Token); throw new Exception("Revoked sign-in was accepted."); }
        catch (InvalidOperationException) { }
        Check(!account.HasAccount, "Revoked sign-in was retained.");
        unauthorizedPage = true;
        try { await account.SignInAsync(_ => throw new Exception("Foreign browser page opened."), stop.Token); throw new Exception("Foreign sign-in URL accepted."); }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS home sign-in, refresh, console discovery, session exchange, keepalive, failure and cancellation fixtures.");
    }

    private sealed class AsyncServiceHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> serve) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => serve(request, ct);
    }

    private static async Task CheckSignOutRaceAsync()
    {
        var store = new Store();
        store.Save("initial-refresh");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new AsyncServiceHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token"))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return Reply(new { access_token = "stale-access", refresh_token = "stale-refresh", expires_in = 3600 });
            }
            return Reply(new { }, HttpStatusCode.BadRequest);
        }));
        var account = new XboxHomeAccount(http, store);
        var pending = account.ServiceAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        account.SignOut();
        release.SetResult();
        try { await pending; throw new Exception("In-flight refresh succeeded after SignOut."); }
        catch (InvalidOperationException) { }
        Check(!account.HasAccount && store.Read() is null, "SignOut race resurrected a stale refresh token.");
        Console.WriteLine("PASS SignOut during in-flight token refresh does not resurrect credentials.");
    }

    private static void CheckIceRoutes()
    {
        XboxIce[] remote = [new("a=end-of-candidates", 0, "audio0"),
            new("a=candidate:1 1 UDP 100 2001:0:c000:201::3caf:3fff:fdf5 9002 typ host", 0, "audio0"),
            new("candidate:2 1 UDP 100 192.0.2.10 9002 typ host", 0, "audio0"),
            new("candidate:3 1 UDP 100 2001:db8::11 9002 typ host", 0, "audio0")];
        var routes = XboxIceCandidates.ForPeer(remote, []);
        Check(routes.Length == 5 && routes.Count(r => r.Candidate.Contains(" 192.0.2.10 9002 ")) == 1
            && routes[3].Candidate.Contains(" 192.0.2.10 50000 ") && routes[^1].Candidate == "",
            "Teredo fallback, native IPv6, deduplication or completion ordering failed.");
        var configuration = JsonSerializer.SerializeToElement(new { serverDetails = new { ipAddress = "192.0.2.5", port = 53000,
            ipV4Address = "192.0.2.5", ipV4Port = 9002, ipV6Address = "::", ipV6Port = 1 } });
        var endpoints = XboxIceCandidates.ConsoleEndpoints(configuration);
        Check(endpoints.Count == 2 && endpoints.Any(e => e.Port == 53000) && endpoints.Any(e => e.Port == 9002)
            && XboxIceCandidates.ConsoleEndpoints(default).Count == 0, "Console endpoint selection failed.");
    }
}
