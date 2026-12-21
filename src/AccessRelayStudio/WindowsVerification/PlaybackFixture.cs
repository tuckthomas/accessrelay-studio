#if STUDIO_PLAYBACK_FIXTURE
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Desktop;

/// <summary>Test-only xHome signaling plus a second, local WebRTC peer. No network
/// HTTP handler, user credential store, physical controller or microphone.</summary>
internal sealed class PlaybackFixture : HttpMessageHandler
{
    private sealed class MemoryStore : IXboxRefreshStore
    {
        private string? _value = "fixture";
        public string? Read() => _value;
        public void Save(string value) => _value = value;
        public void Clear() => _value = null;
    }

    internal static bool Enabled => DesktopEnvironment.IsVerification &&
        Environment.GetCommandLineArgs().Contains("--ui-offline", StringComparer.Ordinal) &&
        Environment.GetCommandLineArgs().Contains("--verify-local-player", StringComparer.Ordinal);

    internal static XboxHomeAccount CreateAccount()
    {
        if (!Enabled) throw new InvalidOperationException("This verification build only works with an isolated offline test profile.");
        if (ResponseDirectory != null) GStreamerPeer.ArmLocalCues();
        BenchmarkTrace.Record("fixture.account");
        // Abrupt loss is restricted to a disposable offline verification build.
        if (Requested("exit-armed"))
        {
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 600 && Requested("exit-armed"); i++)
                {
                    if (Requested("exit-now")) Environment.Exit(86);
                    await Task.Delay(100);
                }
            });
        }
        return new(new HttpClient(new PlaybackFixture()), new MemoryStore());
    }

    internal static bool MonitorController => Enabled && (Requested("controller") || Requested("buttons"));
    internal static Input.FakeControllerInput? TestPad { get; } = Enabled && Requested("buttons") ? new() : null;
    private static string? ResponseDirectory => Enabled && Requested("response")
        ? DesktopEnvironment.DataDirectory("Response") : null;

    internal static void ObserveConnection(XboxRemoteConnection connection)
    {
        if (ResponseDirectory is not { } directory) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await connection.Ready;
                var peer = connection.Peer ?? throw new IOException("No local peer.");
                await LocalPlaybackSender.ExerciseInputAsync(peer, directory, CancellationToken.None);
            }
            catch (Exception error)
            {
                BenchmarkTrace.Record("fixture.response.failed", new { type = error.GetType().Name });
                connection.Cancel();
            }
        });
    }

    private LocalPlaybackSender? _sender;
    private string? _answer, _ice;
    private int _session;
    private static HttpResponseMessage Reply(object? value = null, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = JsonContent.Create(value ?? new { }) };

    private static bool Requested(string scenario) => File.Exists(DesktopEnvironment.DataDirectory("fixture-" + scenario));

    // Hold the worker at a deterministic point to exercise Stop while a
    // profile switch is waiting on model files. Only the offline build has this.
    internal static void WaitForModelScan()
    {
        if (!Enabled || !Requested("hold-scan")) return;
        string started = DesktopEnvironment.DataDirectory("fixture-scanning")!;
        File.WriteAllText(started, "");
        try
        {
            for (int i = 0; i < 480 && Requested("hold-scan"); i++) Thread.Sleep(25);
        }
        finally { File.Delete(started); }
    }
    // Keep the signaling service reachable while the media peer disappears.
    // Only the fixture may remove the in-process sender. Deletion still owns cleanup.
    private async Task CutSenderAsync(LocalPlaybackSender sender)
    {
        while (ReferenceEquals(Volatile.Read(ref _sender), sender))
        {
            await Task.Delay(200);
            if (!Requested("cut")) continue;
            if (Interlocked.CompareExchange(ref _sender, null, sender) == sender)
            {
                BenchmarkTrace.Record("fixture.cut");
                sender.Dispose();
            }
            return;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath;
        if (path.EndsWith("/token") && Requested("hold"))
            while (Requested("hold")) await Task.Delay(50, ct);
        if (path.EndsWith("/token") && Requested("expired"))
            return Reply(new { error = "invalid_grant" }, HttpStatusCode.BadRequest);
        if (path.EndsWith("/token"))
            return Reply(new { access_token = "fixture", expires_in = 3600, refresh_token = "fixture" });
        if (uri.Host is "user.auth.xboxlive.com" or "xsts.auth.xboxlive.com")
            return Reply(new Dictionary<string, string> { ["Token"] = "fixture" });
        if (path == "/v2/login/user")
            return Reply(new { gsToken = "fixture", durationInSeconds = 3600,
                offeringSettings = new { regions = new[] { new { isDefault = true, baseUri = "https://test.xboxlive.com" } } } });
        if (uri.Host != "test.xboxlive.com") throw new HttpRequestException("Unknown fixture endpoint.");
        if (path == "/v6/servers/home")
        {
            BenchmarkTrace.Record("fixture.list");
            if (Requested("delay")) await Task.Delay(15000, ct);
            if (Requested("unavailable")) throw new HttpRequestException("The simulated network is unavailable.");
            if (Requested("empty")) return Reply(new { results = Array.Empty<object>() });
            var first = new { serverId = "fixture", deviceName = "Local verification player", powerState = "On" };
            var second = new { serverId = "alternative", deviceName = "Second verification player", powerState = "On" };
            return Reply(new { results = Requested("reversed") ? new[] { second, first }
                : Requested("multiple") ? new[] { first, second } : new[] { first } });
        }
        if (path.EndsWith("/play"))
        {
            if (_sender != null || Requested("conflict")) return Reply(null, HttpStatusCode.Conflict);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (body.GetProperty("serverId").GetString() != (Requested("multiple") || Requested("reversed") ? "alternative" : "fixture"))
                throw new InvalidOperationException("Playback targeted the wrong test console.");
            _sender = new LocalPlaybackSender(Requested("hd"), ResponseDirectory);
            if (Requested("watch-cut")) _ = CutSenderAsync(_sender);
            _answer = _ice = null;
            BenchmarkTrace.Record("fixture.create", new { session = ++_session });
            return Reply(new { sessionId = "local" + _session });
        }
        if (!path.StartsWith("/v5/sessions/home/local" + _session, StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected playback owner.");
        if (request.Method == HttpMethod.Delete)
        {
            // Keep the old session alive for multiple Home refreshes so that a
            // stopped media worker cannot masquerade as a completed disconnect.
            if (Requested("slow-close")) await Task.Delay(2000, ct);
            Interlocked.Exchange(ref _sender, null)?.Dispose();
            BenchmarkTrace.Record("fixture.delete", new { session = _session });
            if (Requested("release-error"))
            {
                BenchmarkTrace.Record("fixture.releaseError");
                return Reply(null, HttpStatusCode.ServiceUnavailable);
            }
            return Reply();
        }
        if (path.EndsWith("/state")) return Reply(new { state = "Provisioned" });
        if (path.EndsWith("/configuration")) return Reply(null, HttpStatusCode.NotFound);
        if (path.EndsWith("/keepalive"))
        {
            if (Requested("interrupt"))
            {
                BenchmarkTrace.Record("fixture.interrupted");
                return Reply(null, HttpStatusCode.Gone);
            }
            BenchmarkTrace.Record("fixture.keepalive");
            return Reply();
        }
        var sender = _sender ?? throw new InvalidOperationException("Local player has ended.");
        if (path.EndsWith("/sdp"))
        {
            if (request.Method == HttpMethod.Get) return Reply(new { exchangeResponse = _answer });
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            _answer = JsonSerializer.Serialize(new { sdp = sender.Answer(payload.GetProperty("sdp").GetString()!, ct) });
            return Reply();
        }
        if (path.EndsWith("/ice"))
        {
            if (request.Method == HttpMethod.Get) return Reply(new { exchangeResponse = _ice });
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var localIce = payload.GetProperty("candidate").EnumerateArray().Select(item =>
                new XboxIce(item.GetProperty("candidate").GetString()!, item.GetProperty("sdpMLineIndex").GetInt32(), null));
            var remote = await sender.ExchangeAsync(localIce, ct);
            _ice = JsonSerializer.Serialize(remote.Select(c => new { candidate = "a=" + c.Candidate, sdpMLineIndex = c.SdpMLineIndex, sdpMid = c.SdpMid }));
            return Reply();
        }
        throw new InvalidOperationException("Unexpected local streaming request.");
    }
}
#endif
