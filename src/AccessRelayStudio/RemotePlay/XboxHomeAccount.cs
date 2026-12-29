using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AccessRelayStudio.RemotePlay;

internal interface IXboxRefreshStore
{
    string? Read();
    void Save(string value);
    void Clear();
}

internal sealed record XboxDevicePrompt(string Code, Uri VerificationUri, DateTimeOffset Expires);
internal sealed record XboxConsole(string Id, string Name, string PowerState);

// Implements the interactive xHome path used by Greenlight/xal-node 1.1.6-beta2.
internal sealed class XboxHomeAccount(HttpClient http, IXboxRefreshStore store)
{
    private const string Login = "https://login.microsoftonline.com/consumers/oauth2/v2.0/";
    private const string ClientId = "1f907974-e22b-4810-a9de-d9647380c97e";
    private const string Scope = "xboxlive.signin openid profile offline_access";
    private string? _access, _streamToken;
    private DateTimeOffset _accessExpires, _streamExpires, _streamRenewAt;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    private Uri? _region;
    private XboxLibraryClient? _library;
    private DateTimeOffset _libraryExpires;
    // Remote Play, the library and transfer-token requests can run concurrently.
    // _refresh serializes OAuth refresh-token rotations; _stateGate guards cached
    // in-memory tokens and _generation so SignOut never races with in-flight calls.
    private readonly SemaphoreSlim _refresh = new(1, 1);
    // Discovery, playback and chat can all request the same replacement grant.
    // Separate from _refresh because the Xbox login can itself rotate OAuth.
    private readonly SemaphoreSlim _streamLogin = new(1, 1);
    private readonly object _stateGate = new();
    private long _generation;

    internal bool HasAccount => store.Read() is not null;
    internal void SignOut() => ClearAccount(null);

    private void ClearAccount(long? expectedGeneration)
    {
        lock (_stateGate)
        {
            if (expectedGeneration.HasValue && expectedGeneration != _generation) return;
            _generation++;
            _access = _streamToken = null;
            _accessExpires = _streamExpires = _streamRenewAt = _libraryExpires = default;
            _region = null;
            _library = null;
            store.Clear();
        }
    }

    internal async Task SignInAsync(Action<XboxDevicePrompt?> show, CancellationToken ct)
    {
        var device = await FormAsync(Login + "devicecode", new() { ["client_id"] = ClientId, ["scope"] = Scope }, ct);
        int expires = Math.Clamp(device.GetProperty("expires_in").GetInt32(), 1, 1800);
        var url = new Uri(device.GetProperty("verification_uri").GetString()!);
        if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0 || !(url.Host == "microsoft.com" || url.Host.EndsWith(".microsoft.com", StringComparison.Ordinal)
            || url.Host == "login.microsoftonline.com")) throw new InvalidDataException("Microsoft returned an unexpected sign-in page.");
        string code = device.GetProperty("device_code").GetString()!;
        int interval = Math.Clamp(device.GetProperty("interval").GetInt32(), 1, 60);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(expires));
        try
        {
            show(new(device.GetProperty("user_code").GetString()!, url, DateTimeOffset.UtcNow.AddSeconds(expires)));
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), deadline.Token);
                try
                {
                    var token = await FormAsync(Login + "token", new() { ["client_id"] = ClientId,
                        ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["device_code"] = code }, deadline.Token);
                    ct.ThrowIfCancellationRequested();
                    lock (_stateGate)
                    {
                        _generation++;
                        AcceptTokenCore(token, requireRefresh: true);
                        _region = null; _streamToken = null; _library = null;
                        _streamExpires = _streamRenewAt = _libraryExpires = default;
                    }
                    return;
                }
                catch (XboxHomeHttpException e) when (e.Code == "authorization_pending") { }
                catch (XboxHomeHttpException e) when (e.Code == "slow_down") { interval = Math.Min(90, interval + 5); }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The Microsoft sign-in code expired."); }
        finally { show(null); }
    }

    internal async Task<XboxHomeService> ServiceAsync(CancellationToken ct)
    {
        long generation;
        lock (_stateGate) generation = _generation;
        var grant = await StreamLoginAsync(generation, null, ct);
        // A running allocation belongs to the region that created it, even if
        // the next login advertises a different default for new allocations.
        return new(http, grant.Region, grant.Bearer,
            stop => TransferTokenAsync(generation, stop),
            async (rejected, stop) => (await StreamLoginAsync(generation, rejected, stop)).Bearer);
    }

    private void CheckGeneration(long generation)
    {
        if (generation != _generation)
            throw new InvalidOperationException("Sign in to your Microsoft account first.");
    }

    private async Task<(Uri Region, string Bearer)> StreamLoginAsync(long generation, string? rejected, CancellationToken ct)
    {
        await _streamLogin.WaitAsync(ct);
        try
        {
            lock (_stateGate)
            {
                CheckGeneration(generation);
                // A delayed 401 must not invalidate a replacement another caller just acquired.
                if (rejected is not null && rejected == _streamToken) _streamToken = null;
                if (_region is not null && _streamToken is not null && Clock.GetUtcNow() < _streamRenewAt)
                    return (_region, _streamToken);
            }
            try { return await LoginToHomeAsync(generation, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested && XboxHomeService.IsTransient(e))
            {
                // An early refresh failure need not cost a heartbeat. Never use
                // an expired or rejected grant, or one from another account.
                lock (_stateGate)
                {
                    CheckGeneration(generation);
                    if (_region is null || _streamToken is null || Clock.GetUtcNow() >= _streamExpires) throw;
                    return (_region, _streamToken);
                }
            }
        }
        finally { _streamLogin.Release(); }
    }

    private async Task<(Uri Region, string Bearer)> LoginToHomeAsync(long generation, CancellationToken ct)
    {
        var xsts = await AuthorizeAsync("http://gssv.xboxlive.com/", generation, ct);
        using var login = new HttpRequestMessage(HttpMethod.Post, "https://xhome.gssv-play-prod.xboxlive.com/v2/login/user");
        login.Headers.Add("X-Gssv-Client", "XboxComBrowser");
        login.Content = JsonContent.Create(new { token = xsts.GetProperty("Token").GetString(), offeringId = "xhome" });
        var stream = await ReadAsync(http, login, ct);
        var region = stream.GetProperty("offeringSettings").GetProperty("regions").EnumerateArray()
            .FirstOrDefault(r => r.TryGetProperty("isDefault", out var flag) && flag.ValueKind == JsonValueKind.True);
        if (region.ValueKind != JsonValueKind.Object || !Uri.TryCreate(region.GetProperty("baseUri").GetString(), UriKind.Absolute, out var address)
            || address.Scheme != "https" || !address.IsDefaultPort || address.UserInfo.Length != 0 || !address.Host.EndsWith(".xboxlive.com", StringComparison.Ordinal))
            throw new InvalidDataException("Xbox did not return a default home streaming region.");
        ct.ThrowIfCancellationRequested();
        var nextRegion = new Uri(address.GetLeftPart(UriPartial.Authority));
        string nextToken = stream.GetProperty("gsToken").GetString() ?? throw new InvalidDataException("Xbox did not return a home token.");
        int lifetime = Math.Min(stream.GetProperty("durationInSeconds").GetInt32(), 86400);
        if (string.IsNullOrWhiteSpace(nextToken) || lifetime <= 0)
            throw new InvalidDataException("Xbox returned an invalid home streaming token.");
        var nextExpires = Clock.GetUtcNow().AddSeconds(lifetime);
        lock (_stateGate)
        {
            CheckGeneration(generation);
            _region = nextRegion;
            _streamToken = nextToken;
            _streamExpires = nextExpires;
            _streamRenewAt = nextExpires.AddSeconds(-Math.Min(120, lifetime / 4.0));
            return (nextRegion, nextToken);
        }
    }

    /// <summary>Uses the same Microsoft sign-in as Remote Play. No further permission is requested.</summary>
    internal async Task<XboxLibraryClient> LibraryAsync(CancellationToken ct)
    {
        long generation;
        lock (_stateGate)
        {
            if (_library is not null && _libraryExpires > DateTimeOffset.UtcNow.AddMinutes(1)) return _library;
            generation = _generation;
        }
        var xsts = await AuthorizeAsync("http://xboxlive.com", generation, ct);
        var claims = xsts.GetProperty("DisplayClaims").GetProperty("xui")[0];
        string xuid = claims.GetProperty("xid").GetString() ?? "", hash = claims.GetProperty("uhs").GetString() ?? "";
        if (xuid.Length is 0 or > 20 || !xuid.All(char.IsAsciiDigit) || hash.Length == 0) throw new InvalidDataException("Xbox did not identify the signed-in account.");
        ct.ThrowIfCancellationRequested();
        var expires = xsts.TryGetProperty("NotAfter", out var notAfter) && notAfter.TryGetDateTimeOffset(out var until)
            ? until : DateTimeOffset.UtcNow.AddMinutes(30);
        var client = new XboxLibraryClient(http, xuid, $"XBL3.0 x={hash};{xsts.GetProperty("Token").GetString()}");
        lock (_stateGate)
        {
            CheckGeneration(generation);
            _libraryExpires = expires;
            return _library = client;
        }
    }

    private async Task<JsonElement> AuthorizeAsync(string service, long generation, CancellationToken ct)
    {
        string access;
        await _refresh.WaitAsync(ct);
        try
        {
            string? cached;
            string? refresh;
            lock (_stateGate)
            {
                CheckGeneration(generation);
                cached = _access is not null && _accessExpires > Clock.GetUtcNow().AddMinutes(1) ? _access : null;
                refresh = cached is null ? store.Read() : null;
            }
            if (cached is not null)
            {
                access = cached;
            }
            else
            {
                if (refresh is null) throw new InvalidOperationException("Sign in to your Microsoft account first.");
                var token = await FormAsync(Login + "token", new() { ["client_id"] = ClientId, ["grant_type"] = "refresh_token",
                    ["refresh_token"] = refresh, ["scope"] = Scope }, ct);
                ct.ThrowIfCancellationRequested();
                lock (_stateGate)
                {
                    CheckGeneration(generation);
                    access = AcceptTokenCore(token, requireRefresh: false);
                }
            }
        }
        catch (XboxHomeHttpException e) when (e.Code == "invalid_grant")
        {
            ClearAccount(generation);
            throw new InvalidOperationException("Your Microsoft sign-in expired. Sign in again.");
        }
        finally { _refresh.Release(); }
        var user = await XboxPost("https://user.auth.xboxlive.com/user/authenticate", new { Properties = new {
            AuthMethod = "RPS", RpsTicket = "d=" + access, SiteName = "user.auth.xboxlive.com" }, RelyingParty = "http://auth.xboxlive.com", TokenType = "JWT" }, ct);
        return await XboxPost("https://xsts.auth.xboxlive.com/xsts/authorize", new { Properties = new {
            SandboxId = "RETAIL", UserTokens = new[] { user.GetProperty("Token").GetString() } }, RelyingParty = service, TokenType = "JWT" }, ct);
    }

    private async Task<string> TransferTokenAsync(long generation, CancellationToken ct)
    {
        await _refresh.WaitAsync(ct);
        try
        {
            string refresh;
            lock (_stateGate)
            {
                CheckGeneration(generation);
                refresh = RefreshCore();
            }
            var result = await FormAsync("https://login.live.com/oauth20_token.srf", new() { ["client_id"] = ClientId,
                ["grant_type"] = "refresh_token", ["refresh_token"] = refresh,
                ["scope"] = "service::http://Passport.NET/purpose::PURPOSE_XBOX_CLOUD_CONSOLE_TRANSFER_TOKEN" }, ct);
            ct.ThrowIfCancellationRequested();
            lock (_stateGate)
            {
                CheckGeneration(generation);
                if (result.TryGetProperty("refresh_token", out var rotated) && !string.IsNullOrEmpty(rotated.GetString()))
                    store.Save(rotated.GetString()!);
            }
            return result.GetProperty("access_token").GetString()!;
        }
        finally { _refresh.Release(); }
    }

    private string RefreshCore() => store.Read() ?? throw new InvalidOperationException("Sign in to your Microsoft account first.");
    private string AcceptTokenCore(JsonElement token, bool requireRefresh)
    {
        string? access = token.GetProperty("access_token").GetString();
        if (string.IsNullOrWhiteSpace(access)) throw new InvalidDataException("Microsoft returned an empty access token.");
        var expires = Clock.GetUtcNow().AddSeconds(Math.Clamp(token.GetProperty("expires_in").GetInt32(), 1, 86400));
        if (token.TryGetProperty("refresh_token", out var refresh) && !string.IsNullOrEmpty(refresh.GetString())) store.Save(refresh.GetString()!);
        else if (requireRefresh) throw new InvalidDataException("Microsoft did not return a refresh token.");
        _access = access; _accessExpires = expires;
        return access;
    }

    private async Task<JsonElement> FormAsync(string url, Dictionary<string,string> values, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(values) };
        return await ReadAsync(http, request, ct);
    }
    private async Task<JsonElement> XboxPost(string url, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body, options: new JsonSerializerOptions()) };
        request.Headers.Add("x-xbl-contract-version", "1");
        return await ReadAsync(http, request, ct);
    }

    internal static string ExtractErrorCode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return "";
        foreach (string key in new[] { "error", "code", "Code", "errorCode", "ErrorCode", "reason", "Reason" })
            if (root.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String &&
                field.GetString() is { Length: > 0 } value)
                return value;
        if (root.TryGetProperty("errorDetails", out var details) && details.ValueKind == JsonValueKind.Object)
            foreach (string key in new[] { "code", "Code" })
                if (details.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String &&
                    field.GetString() is { Length: > 0 } value)
                    return value;
        return "";
    }

    internal static async Task<JsonElement> ReadAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct, int limit = 1024 * 1024)
    {
        // ResponseHeadersRead ends HttpClient's timeout at the headers. A stalled
        // response body must also time out so the next heartbeat can run.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(client.Timeout);
        ct = deadline.Token;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Xbox returned an oversized response.");
        await response.Content.LoadIntoBufferAsync(limit, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            string code = "";
            try { using var error = JsonDocument.Parse(bytes); code = ExtractErrorCode(error.RootElement); }
            catch (JsonException) { }
            var retry = response.Headers.RetryAfter;
            throw new XboxHomeHttpException(response.StatusCode, code, retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow);
        }
        if (bytes.Length == 0) return default;
        using var json = JsonDocument.Parse(bytes);
        return json.RootElement.Clone();
    }
}

internal sealed class XboxHomeHttpException(HttpStatusCode status, string code, TimeSpan? retryAfter = null)
    : HttpRequestException(status == HttpStatusCode.Conflict ? "Xbox reports another Remote Play session is active."
        : $"Xbox request failed (HTTP {(int)status}).", null, status)
{
    internal string Code { get; } = code;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
}
