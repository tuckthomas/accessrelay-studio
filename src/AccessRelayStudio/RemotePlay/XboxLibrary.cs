using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AccessRelayStudio.RemotePlay;

/// <summary>A console game the signed-in account has played, or that is installed on the console.
/// Installed is null when Xbox did not report the console's games.</summary>
internal sealed record XboxGame(uint TitleId, uint[] TitleIds, string Name, string? ImageUrl, DateTimeOffset? LastPlayed,
    bool? Installed, string? ProductId);

internal sealed record XboxLibraryResult(IReadOnlyList<XboxGame> Games, bool InstalledKnown)
{
    internal Dictionary<uint, string> IndexCovers()
    {
        var covers = new Dictionary<uint, string>();
        foreach (var game in Games)
            if (game.ImageUrl is { Length: > 0 } url)
                foreach (uint id in game.TitleIds) covers.TryAdd(id, url);
        return covers;
    }
}

/// <summary>The signed-in player's own public card. Fields are null when Xbox does not report them.</summary>
internal sealed record XboxProfile(string? Name, string? Gamerscore, string? ImageUrl);

internal sealed class XboxConsoleRefusedException(string code) : HttpRequestException("The Xbox did not accept the request.")
{
    internal string Code { get; } = code;
}

/// <summary>Reads Xbox play history and installed games, and starts a game on the owner's console.
/// These are the services the Xbox apps use. Microsoft does not document them for other apps.</summary>
internal sealed class XboxLibraryClient(HttpClient http, string xuid, string authorization)
{
    private const int MaximumBytes = 32 * 1024 * 1024;
    private const string Remote = "https://xccs.xboxlive.com";
    private readonly string _session = Guid.NewGuid().ToString();

    internal async Task<XboxLibraryResult> LoadAsync(string? console, CancellationToken ct)
    {
        var played = SendAsync(HttpMethod.Get, $"https://titlehub.xboxlive.com/users/xuid({xuid})/titles/titlehistory/decoration/image", "2", null, ct);
        var installed = InstalledAsync(console, ct);
        await Task.WhenAll(played, installed);
        var library = Merge(await played, await installed);
        return library with { Games = await AddArtAsync(library.Games, ct) };
    }

    // Play history has no art for some games. The public Store catalog needs no sign-in, so none is sent.
    // Installed games have a product ID, and the rest are looked up one at a time by title ID.
    private async Task<IReadOnlyList<XboxGame>> AddArtAsync(IReadOnlyList<XboxGame> games, CancellationToken ct)
    {
        var missing = games.Where(g => g.ImageUrl is null).ToArray();
        if (missing.Length == 0) return games;
        var art = new ConcurrentDictionary<uint, string>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        var options = new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = limit.Token };
        try
        {
            await Parallel.ForEachAsync(missing.Where(g => g.ProductId is not null).Chunk(20), options, async (group, token) =>
            {
                var found = (await CatalogAsync("?bigIds=" + string.Join(',', group.Select(g => g.ProductId)), token))
                    .ToLookup(item => item.Id, item => item.Url, StringComparer.OrdinalIgnoreCase);
                foreach (var game in group)
                    if (found[game.ProductId!].FirstOrDefault() is { } url) art[game.TitleId] = url;
            });
            await Parallel.ForEachAsync(missing.Where(g => !art.ContainsKey(g.TitleId)), options, async (game, token) =>
            {
                foreach (uint id in game.TitleIds)
                    if ((await CatalogAsync("/lookup?alternateId=XboxTitleId&value=" + id.ToString(CultureInfo.InvariantCulture), token))
                        .Select(item => item.Url).FirstOrDefault() is { } url) { art[game.TitleId] = url; return; }
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { XboxRemoteConnection.Trace("Library: cover art lookup stopped at its time limit."); }
        return games.Select(g => art.TryGetValue(g.TitleId, out var url) ? g with { ImageUrl = url } : g).ToArray();
    }

    private async Task<(string Id, string Url)[]> CatalogAsync(string query, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://displaycatalog.mp.microsoft.com/v7.0/products"
                + query + "&market=US&languages=en-us&fieldsTemplate=details");
            return CatalogArt(await XboxHomeAccount.ReadAsync(http, request, ct, MaximumBytes)).ToArray();
        }
        // One missing game must not cost the others their art.
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidDataException) { return []; }
    }

    internal static IEnumerable<(string Id, string Url)> CatalogArt(JsonElement catalog)
    {
        foreach (var product in Items(catalog, "Products"))
        {
            if (Text(product, "ProductId") is not { } id) continue;
            var images = Items(product, "LocalizedProperties").SelectMany(p => Items(p, "Images")).ToArray();
            foreach (string kind in new[] { "Poster", "BoxArt" })
                if (images.FirstOrDefault(i => Text(i, "ImagePurpose") == kind) is { ValueKind: JsonValueKind.Object } match
                    && Text(match, "Uri") is { } uri && Image(uri.StartsWith("//", StringComparison.Ordinal) ? "https:" + uri : uri) is { } url)
                { yield return (id, url); break; }
        }
    }

    private static JsonElement[] Items(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [];

    private async Task<JsonElement?> InstalledAsync(string? console, CancellationToken ct)
    {
        try
        {
            string query = console is null ? "" : "?deviceId=" + Uri.EscapeDataString(console);
            var apps = await SendAsync(HttpMethod.Get, Remote + "/lists/installedApps" + query, "4", null, ct);
            CheckStatus(apps);
            return apps.ValueKind == JsonValueKind.Object && apps.TryGetProperty("result", out var list) && list.ValueKind == JsonValueKind.Array ? list : null;
        }
        // Play history is still useful when the console's list is unavailable.
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            XboxRemoteConnection.Trace($"Library: installed games unavailable ({Reason(e)}).");
            return null;
        }
    }

    /// <summary>Asks the console to open a game. Success means Xbox accepted the request, not that the game is on screen.</summary>
    internal async Task LaunchAsync(string console, string productId, CancellationToken ct) =>
        CheckStatus(await SendAsync(HttpMethod.Post, Remote + "/commands", "4", new
        {
            destination = "Xbox", type = "Shell", command = "ActivateApplicationWithOneStoreProductId",
            sessionId = _session, sourceId = "com.microsoft.smartglass",
            parameters = new[] { new { oneStoreProductId = productId } }, linkedXboxId = console
        }, ct));

    // An unreachable or unwilling console answers HTTP 200 with the reason in the body.
    private static void CheckStatus(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("status", out var status) || Text(status, "errorCode") is not { } code
            || code.Equals("OK", StringComparison.OrdinalIgnoreCase) || code is "0" or "None") return;
        throw new XboxConsoleRefusedException(code.Length <= 64 && code.All(char.IsAsciiLetterOrDigit) ? code : "Unknown");
    }

    internal async Task<XboxProfile> ProfileAsync(CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Get,
            $"https://profile.xboxlive.com/users/xuid({xuid})/profile/settings?settings=GameDisplayName,Gamerscore,GameDisplayPicRaw", "3", null, ct);
        var settings = Items(response, "profileUsers").SelectMany(user => Items(user, "settings")).ToArray();
        string? Read(string id) => Text(settings.FirstOrDefault(item => Text(item, "id") == id), "value");
        return new(Read("GameDisplayName"), Read("Gamerscore") is { } score && score.All(char.IsAsciiDigit) ? score : null,
            Image(Read("GameDisplayPicRaw")));
    }

    internal static string Reason(Exception error) =>
        error switch
        {
            XboxConsoleRefusedException refused => refused.Code,
            HttpRequestException { StatusCode: { } status } => "HTTP " + (int)status,
            _ => error.GetType().Name
        };

    private async Task<JsonElement> SendAsync(HttpMethod method, string url, string contract, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body, options: new JsonSerializerOptions());
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.Add("x-xbl-contract-version", contract);
        if (url.StartsWith(Remote, StringComparison.Ordinal)) request.Headers.Add("skillplatform", "RemoteManagement");
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(
            CultureInfo.CurrentUICulture.Name is { Length: > 0 } name ? name : "en-US"));
        return await XboxHomeAccount.ReadAsync(http, request, ct, MaximumBytes);
    }

    internal static XboxLibraryResult Merge(JsonElement history, JsonElement? installed)
    {
        var games = new List<XboxGame>();
        var byTitle = new Dictionary<uint, int>();
        foreach (var title in Items(history, "titles"))
        {
            if (Text(title, "type") is { } type && !type.Equals("Game", StringComparison.OrdinalIgnoreCase)) continue;
            if (!OnConsole(title) || Text(title, "name") is not { } name) continue;
            uint[] ids = new[] { Id(title, "titleId"), Id(title, "modernTitleId") }.Where(id => id != 0).Distinct().ToArray();
            if (ids.Length == 0 || ids.Any(byTitle.ContainsKey)) continue;
            foreach (uint id in ids) byTitle.Add(id, games.Count);
            DateTimeOffset? last = title.TryGetProperty("titleHistory", out var record) && record.ValueKind == JsonValueKind.Object ? Date(record, "lastTimePlayed") : null;
            games.Add(new(ids[0], ids, name, Art(title), last, installed is null ? null : false, null));
        }
        foreach (var app in installed is { } list ? list.EnumerateArray().ToArray() : [])
        {
            // Either field can be missing.
            if (app.ValueKind != JsonValueKind.Object || (Text(app, "contentType") is { } content ? content != "Game"
                : !app.TryGetProperty("isGame", out var game) || game.ValueKind != JsonValueKind.True)) continue;
            uint id = Id(app, "titleId");
            if (id == 0) continue;
            string? product = Text(app, "oneStoreProductId") is { Length: <= 32 } value && value.All(char.IsAsciiLetterOrDigit) ? value : null;
            if (byTitle.TryGetValue(id, out int index))
                games[index] = games[index] with { Installed = true, ProductId = games[index].ProductId ?? product };
            else if (Text(app, "name") is { } name)
            {
                byTitle.Add(id, games.Count);
                games.Add(new(id, [id], name, null, null, true, product));
            }
        }
        return new(games.OrderByDescending(g => g.LastPlayed ?? DateTimeOffset.MinValue).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            installed is not null);
    }

    // Play history also covers PC and phone titles, which Remote Play cannot open.
    private static bool OnConsole(JsonElement title) =>
        !title.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array
        || devices.EnumerateArray().Any(d => d.ValueKind == JsonValueKind.String && d.GetString() is "XboxOne" or "XboxSeries" or "Xbox360");

    private static string? Art(JsonElement title)
    {
        var images = Items(title, "images");
        foreach (string kind in new[] { "Poster", "BoxArt" })
            if (images.FirstOrDefault(i => Text(i, "type") == kind) is { ValueKind: JsonValueKind.Object } match
                && Image(Text(match, "url")) is { } art) return art;
        return Image(Text(title, "displayImage"));
    }

    // The interface may load art only from Microsoft's image hosts. Keep this list equal to img-src in index.html.
    internal static string? Image(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")
            || !address.IsDefaultPort || address.UserInfo.Length != 0) return null;
        return address.Host switch
        {
            "store-images.s-microsoft.com" => "https://" + address.Host + address.AbsolutePath + "?w=400&q=80",
            "store-images.microsoft.com" or "images-eds-ssl.xboxlive.com" => "https://" + address.Host + address.PathAndQuery,
            "images-eds.xboxlive.com" => "https://images-eds-ssl.xboxlive.com" + address.PathAndQuery,
            _ => null
        };
    }

    private static string? Text(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;

    private static uint Id(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetUInt32(out uint number) ? number : 0;
        return value.ValueKind == JsonValueKind.String && uint.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out uint id) ? id : 0;
    }

    private static DateTimeOffset? Date(JsonElement item, string key) => DateTimeOffset.TryParse(Text(item, key), CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var value) && value.Year > 2000 ? value : null;
}
