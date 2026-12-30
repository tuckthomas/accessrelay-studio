using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace AccessRelayStudio.RemotePlay;

internal sealed class XboxHomeService(HttpClient http, Uri region, string bearer, Func<CancellationToken, Task<string>> transferToken,
    Func<string?, CancellationToken, Task<string>> streamToken, XboxVideoPreferences? video = null)
{
    private string _lastBearer = bearer;
    internal XboxStreamHistory? StreamHistory { get; set; }
    internal XboxVideoPreferences Video { get; } = video ?? new();
    internal XboxHomeService WithVideo(XboxVideoPreferences preferences) =>
        new(http, region, Volatile.Read(ref _lastBearer), transferToken, streamToken, preferences);

    private readonly string DeviceInfo = DescribeDevice((video ?? new()).DisplaySize);

    private static string DescribeDevice(VideoSize size) => JsonSerializer.Serialize(new
    {
        appInfo = new { env = new { clientAppId = "www.xbox.com", clientAppType = "browser",
            clientAppVersion = "21.1.98", clientSdkVersion = "8.5.3", httpEnvironment = "prod", sdkInstallId = "" } },
        dev = new
        {
            hw = new { make = "Microsoft", model = "unknown", sdktype = "web" },
            os = new { name = "windows", platform = "desktop" },
            displayInfo = new
            {
                dimensions = new { widthInPixels = size.Width, heightInPixels = size.Height },
                pixelDensity = new { dpiX = 1, dpiY = 1 }
            }
        }
    });

    internal async Task<IReadOnlyList<XboxConsole>> ConsolesAsync(CancellationToken ct)
    {
        List<XboxConsole> consoles = [];
        HashSet<string> cursors = new(StringComparer.Ordinal);
        string path = "/v6/servers/home";
        while (true)
        {
            var page = await RequestAsync(HttpMethod.Get, path, null, ct);
            foreach (var item in page.GetProperty("results").EnumerateArray())
                consoles.Add(new(item.GetProperty("serverId").GetString()!, item.GetProperty("deviceName").GetString()!,
                    item.TryGetProperty("powerState", out var power) ? power.GetString() ?? "Unknown" : "Unknown"));
            if (!page.TryGetProperty("continuationToken", out var token) || string.IsNullOrEmpty(token.GetString())) return consoles;
            string cursor = token.GetString()!;
            if (!cursors.Add(cursor) || cursors.Count > 64) throw new InvalidDataException("Xbox returned inconsistent console pages.");
            path = "/v6/servers/home?continuationToken=" + Uri.EscapeDataString(cursor);
        }
    }

    private async Task<XboxHomeSession> CreateSessionAsync(string console, CancellationToken ct, Action<string>? trace)
    {
        ct.ThrowIfCancellationRequested();
        // Finish the creation request so a concurrent Stop can release the allocated session by ID.
        using var creation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var response = await RequestAsync(HttpMethod.Post, "/v5/sessions/home/play", new
        {
            clientSessionId = Guid.NewGuid().ToString(), titleId = "", serverId = console, systemUpdateGroup = "", fallbackRegionNames = Array.Empty<string>(),
            settings = new { nanoVersion = "V3;WebrtcTransport.dll", enableOptionalDataCollection = false, enableTextToSpeech = false, highContrast = 0,
                locale = CultureInfo.CurrentUICulture.Name is { Length: > 0 } name ? name : "en-US",
                useIceConnection = false, timezoneOffsetMinutes = -(int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes, sdkType = "web", osName = "windows" }
        }, creation.Token);
        string id = response.TryGetProperty("sessionId", out var field) ? field.GetString() ?? "" : "";
        if (id.Length == 0 && response.TryGetProperty("sessionPath", out var p)) id = p.GetString()?.TrimEnd('/').Split('/')[^1] ?? "";
        if (id.Length is 0 or > 128 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new InvalidDataException("Xbox returned an invalid home session ID.");
        return new XboxHomeSession(this, "/v5/sessions/home/" + id, trace);
    }

    internal async Task<XboxHomeSession> OpenAsync(string console, CancellationToken ct, Action<string>? trace = null)
    {
        long started = Stopwatch.GetTimestamp();
        var session = await CreateSessionAsync(console, ct, trace);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            bool connected = false, retried = false;
            string? previous = null;
            int delayMs = 100;
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var state = await RequestAsync(HttpMethod.Get, session.Path + "/state", null, timeout.Token);
                string status = Symbol(state, "state") ?? "Invalid";
                if (status != previous)
                {
                    trace?.Invoke($"Home session state: {status}.");
                    previous = status;
                    delayMs = 100;
                }
                switch (status)
                {
                    case "Provisioned":
                        trace?.Invoke($"Home session ready in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms.");
                        return session;
                    case "ReadyToConnect" when !connected:
                        string ticket = await transferToken(timeout.Token);
                        await RequestAsync(HttpMethod.Post, session.Path + "/connect", new { userToken = ticket }, timeout.Token);
                        connected = true;
                        delayMs = 100;
                        break;
                    case "New": case "Provisioning": case "WaitingForResources": case "ReadyToConnect": break;
                    default:
                        var failure = ProvisioningFailure(state, status, trace, out var code);
                        // A failed wake notification is terminal for this allocation. Only retry
                        // before sign-in, once, on the same console under the original deadline.
                        if (retried || connected || status != "Failed" || code != "WNSError" ||
                            !await CanRetryWakeAsync(session, console, timeout.Token)) throw failure;
                        retried = true;
                        previous = null;
                        delayMs = 100;
                        session = await CreateSessionAsync(console, timeout.Token, trace);
                        continue;
                }
                await Task.Delay(delayMs, timeout.Token);
                delayMs = delayMs switch { < 200 => 200, < 350 => 350, _ => 500 };
            }
        }
        catch
        {
            try { await session.DisposeAsync(); }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { /* Preserve the provisioning failure. */ }
            throw;
        }
    }

    private async Task<bool> CanRetryWakeAsync(XboxHomeSession failed, string console, CancellationToken ct)
    {
        try
        {
            // Never overlap sessions or retry an ambiguous play request. Dispose is idempotent.
            await failed.DisposeAsync();
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            var consoles = await ConsolesAsync(ct);
            return consoles.Any(c => c.Id == console && c.PowerState is "On" or "ConnectedStandby");
        }
        catch (Exception e) when (!ct.IsCancellationRequested &&
            e is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            return false;
        }
    }

    // Service messages can contain account, console and session identifiers. Never echo that text.
    internal static string? Symbol(JsonElement item, string key)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out var field) ||
            field.ValueKind != JsonValueKind.String) return null;
        string? value = field.GetString();
        return value is { Length: >= 2 and <= 64 } && value[0] is >= 'A' and <= 'Z' &&
            value.All(char.IsAsciiLetter) ? value : null;
    }

    private static InvalidOperationException ProvisioningFailure(JsonElement state, string status, Action<string>? trace, out string? code)
    {
        JsonElement details = default;
        if (state.ValueKind == JsonValueKind.Object) state.TryGetProperty("errorDetails", out details);
        code = Symbol(details, "code");
        if (code is null or "Unknown" && details.ValueKind == JsonValueKind.Object &&
            details.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String &&
            message.GetString()!.Contains("TransferTokenPackageDecryptFailed", StringComparison.Ordinal))
            code = "TransferTokenPackageDecryptFailed";
        if (code != null) trace?.Invoke($"Home session error: {code}.");
        string reason = code switch
        {
            "ConsoleStreamingDisabled" => "Xbox reports that Remote Play is disabled. Enable remote features on the console, then reconnect.",
            "SigninBlockedByPasswordPrompt" or "SignInBlockedByPasswordPrompt" =>
                "Xbox is waiting for a password. Finish signing in on the console, then reconnect.",
            "TransferTokenPackageDecryptFailed" => "Xbox could not complete sign-in on the console. Check your sign-in on the console, then reconnect.",
            _ => $"Xbox Remote Play could not start (session state: {status})."
        };
        return new(code is null ? reason : $"{reason} Xbox code: {code}.");
    }

    internal static bool IsTransient(Exception error) => error is
        HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
        or OperationCanceledException or HttpIOException or TimeoutException;

    internal async Task<JsonElement> RequestAsync(HttpMethod method, string path, object? body, CancellationToken ct,
        Action<string>? trace = null)
    {
        // Only the repeatable heartbeat POST and reads are safe to replay. Never
        // reallocate a session, re-send a connect ticket or repeat SDP/ICE posts.
        bool repeatable = method == HttpMethod.Get || method == HttpMethod.Post && path.EndsWith("/keepalive", StringComparison.Ordinal);
        string? rejected = null;
        bool renewed = false;
        int retries = 0;
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string? sent = null;
            try
            {
                // Teardown must never start a new login after Stop or sign-out.
                sent = method == HttpMethod.Delete ? Volatile.Read(ref _lastBearer) : await streamToken(rejected, ct);
                rejected = null;
                if (Interlocked.Exchange(ref _lastBearer, sent) != sent)
                {
                    StreamHistory?.Event("signInRenewed", "ok", retries, started);
                    trace?.Invoke("Xbox streaming authorization renewed for the active session.");
                }
                var result = await SendAsync(method, path, body, sent, ct);
                if (renewed || retries != 0)
                {
                    StreamHistory?.Event("recovered", "ok", retries + (renewed ? 1 : 0), started, "sessionCheck");
                    trace?.Invoke("Xbox session check recovered.");
                }
                return result;
            }
            catch (HttpRequestException e) when (repeatable && sent is not null && !renewed &&
                e.StatusCode == HttpStatusCode.Unauthorized && !ct.IsCancellationRequested)
            {
                renewed = true;
                rejected = sent;
                StreamHistory?.Event("signInRenewed", "retrying", retries + 1, started, "401");
                trace?.Invoke("Xbox session check returned HTTP 401. Renewing authorization and retrying once.");
            }
            catch (Exception e) when (repeatable && retries < 2 && !ct.IsCancellationRequested && IsTransient(e))
            {
                var delay = TimeSpan.FromMilliseconds(250 << retries++);
                if (e is XboxHomeHttpException { RetryAfter: { } after } && after > delay) delay = after;
                if (delay > TimeSpan.FromMinutes(2)) throw;
                StreamHistory?.Event("sessionCheck", "retrying", retries, started, XboxStreamHistory.Reason(e));
                trace?.Invoke($"Temporary Xbox session check failure. Retrying in {delay.TotalMilliseconds:F0} ms.");
                await Task.Delay(delay, ct);
            }
            catch (Exception e) when (renewed && sent is null && !ct.IsCancellationRequested)
            {
                StreamHistory?.Event("signInRenewed", "failed", retries + 1, started, XboxStreamHistory.Reason(e));
                throw;
            }
        }
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(region, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Gssv-Client", "XboxComBrowser");
        request.Headers.Add("X-MS-Device-Info", DeviceInfo);
        request.Headers.Accept.Add(new("application/json"));
        if (body is not null) request.Content = JsonContent.Create(body);
        else if (method == HttpMethod.Post) request.Content = new ByteArrayContent([]);
        return await XboxHomeAccount.ReadAsync(http, request, ct);
    }
}

internal sealed class XboxHomeSession(XboxHomeService service, string path, Action<string>? trace) : IAsyncDisposable
{
    private int _closed;
    internal string Path { get; } = path;

    // Local startup failed or was cancelled. OpenAsync cleans up a pending
    // allocation, but an already provisioned session belongs to us.
    internal static async Task ReleaseUnclaimedAsync(Task<XboxHomeSession> opening, CancellationTokenSource provisioning)
    {
        provisioning.Cancel();
        await ((Task)opening).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!opening.IsCompletedSuccessfully) return;
        try { await opening.Result.DisposeAsync(); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
    }

    internal async Task<string> ExchangeSdpAsync(string offer, CancellationToken ct)
    {
        var v1 = new { minVersion = 1, maxVersion = 1 };
        var answer = await ExchangeAsync("sdp", new { messageType = "offer", requestId = "1", sdp = offer,
            configuration = new { chat = v1, control = new { minVersion = 1, maxVersion = 3 },
                input = new { minVersion = 1, maxVersion = 8 }, message = v1,
                chatConfiguration = new { bytesPerSample = 2, expectedClipDurationMs = 20, format = new { codec = "opus", container = "webm" }, numChannels = 1, sampleFrequencyHz = 24000 } } }, ct);
        return answer.GetProperty("sdp").GetString() ?? throw new InvalidDataException("Xbox returned an empty SDP answer.");
    }

    /// <summary>Opens the console's chat audio on the running session. The first exchange only reserves its track.</summary>
    internal async Task<string> ExchangeVoiceSdpAsync(string offer, CancellationToken ct)
    {
        var answer = await ExchangeAsync("sdp", new { messageType = "offer", requestId = "2", sdp = offer,
            configuration = new { isMediaStreamsChatRenegotiation = true } }, ct);
        return answer.GetProperty("sdp").GetString() ?? throw new InvalidDataException("Xbox returned an empty voice answer.");
    }

    /// <summary>Completes the signaling exchange after chat-audio SDP renegotiation so GSSV returns from Provisioning to Provisioned.</summary>
    internal async Task CompleteVoiceIceAsync(IReadOnlyList<XboxIce> candidates, CancellationToken ct, Action<string>? trace = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        long started = Stopwatch.GetTimestamp();
        await ExchangeAsync("ice", new { messageType = "iceCandidate", candidate = candidates }, timeout.Token);
        var (state, errorCode) = await SessionStateAsync(timeout.Token);
        trace?.Invoke($"Voice: Xbox ICE exchange finished in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms (session state: {state}{(errorCode is null ? "" : ", " + errorCode)}).");
    }

    internal async Task<XboxIce[]> ExchangeIceAsync(IReadOnlyList<XboxIce> candidates, CancellationToken ct, Action<string>? trace = null)
    {
        var exchange = Timed("Xbox ICE response", () => ExchangeAsync("ice", new { messageType = "iceCandidate", candidate = candidates }, ct));
        var configuration = Timed("Console endpoint lookup", () => ConsoleEndpointsAsync(ct));
        await Task.WhenAll(exchange, configuration);
        var result = await exchange;
        var remote = result.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("candidate", out var s) && s.ValueKind == JsonValueKind.String)
            .Select(v => new XboxIce(v.GetProperty("candidate").GetString()!, v.TryGetProperty("sdpMLineIndex", out var m) && int.TryParse(m.ToString(), out int index) ? index : 0,
                v.TryGetProperty("sdpMid", out var mid) && mid.ValueKind is JsonValueKind.String or JsonValueKind.Number ? mid.ToString() : null)).ToArray();
        var endpoints = await configuration;
        var routes = XboxIceCandidates.ForPeer(remote, endpoints);
        trace?.Invoke($"ICE exchange: {candidates.Count} local entries, {remote.Length} Xbox entries, {endpoints.Count} configured endpoints, {routes.Count(c => c.Candidate.Length != 0)} remote candidates.");
        return routes;

        async Task<T> Timed<T>(string label, Func<Task<T>> operation)
        {
            long started = Stopwatch.GetTimestamp();
            try { return await operation(); }
            finally { trace?.Invoke($"{label} in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms."); }
        }
    }

    private async Task<IReadOnlyList<System.Net.IPEndPoint>> ConsoleEndpointsAsync(CancellationToken ct)
    {
        // Some consoles supply their reachable LAN endpoint only in session configuration.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try { return XboxIceCandidates.ConsoleEndpoints(await service.RequestAsync(HttpMethod.Get, Path + "/configuration", null, timeout.Token)); }
        catch (HttpRequestException) { return []; }
        catch (JsonException) { return []; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return []; }
    }

    private async Task<JsonElement> ExchangeAsync(string name, object body, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        string endpoint = Path + "/" + name;
        await service.RequestAsync(HttpMethod.Post, endpoint, body, deadline.Token);
        int delayMs = 100;
        while (true)
        {
            var json = await service.RequestAsync(HttpMethod.Get, endpoint, null, deadline.Token);
            if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("exchangeResponse", out var response) && !string.IsNullOrEmpty(response.GetString()))
            {
                using var inner = JsonDocument.Parse(response.GetString()!);
                return inner.RootElement.Clone();
            }
            await Task.Delay(delayMs, deadline.Token);
            delayMs = Math.Min(400, delayMs + 100);
        }
    }

    internal Task KeepAliveAsync(CancellationToken ct) => service.RequestAsync(HttpMethod.Post, Path + "/keepalive", null, ct, trace);

    internal async Task<(string State, string? ErrorCode)> SessionStateAsync(CancellationToken ct)
    {
        var json = await service.RequestAsync(HttpMethod.Get, Path + "/state", null, ct, trace);
        string state = XboxHomeService.Symbol(json, "state") ?? "Invalid";
        string? errorCode = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("errorDetails", out var details)
            ? XboxHomeService.Symbol(details, "code") : null;
        return (state, errorCode);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await service.RequestAsync(HttpMethod.Delete, Path, null, timeout.Token); }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { }
    }
}
