using System.Net.Http.Json;
using AccessRelayStudio.RemotePlay;

internal static class XboxLibraryChecks
{
    private sealed class Store(string? token) : IXboxRefreshStore
    {
        private string? _token = token;
        public string? Read() => _token;
        public void Save(string value) => _token = value;
        public void Clear() => _token = null;
    }
    private sealed class Handler(Func<HttpRequestMessage, string, object> serve) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            new() { Content = JsonContent.Create(serve(request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct))) };
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task Run()
    {
        string code = "OK", command = "";
        bool offline = false;
        int authorizations = 0;
        using var http = new HttpClient(new Handler((request, body) =>
        {
            string host = request.RequestUri!.Host, path = request.RequestUri.AbsolutePath;
            if (path.EndsWith("/token")) return new { access_token = "access", expires_in = 3600, refresh_token = "rotated" };
            if (host == "user.auth.xboxlive.com") return new Dictionary<string, string> { ["Token"] = "user" };
            if (host == "xsts.auth.xboxlive.com")
            {
                authorizations++;
                Check(body.Contains("\"http://xboxlive.com\""), "The library asked for the wrong service.");
                return new Dictionary<string, object> { ["Token"] = "library", ["NotAfter"] = DateTimeOffset.UtcNow.AddHours(1),
                    ["DisplayClaims"] = new { xui = new[] { new { xid = "42", uhs = "hash" } } } };
            }
            if (host == "displaycatalog.mp.microsoft.com")
            {
                string query = request.RequestUri.Query;
                bool lookup = path.EndsWith("/lookup");
                Check(!request.Headers.Contains("Authorization") && (lookup ? query.Contains("alternateId=XboxTitleId&value=") : query.Contains("bigIds=NEWGAME&")),
                    "The public catalog received a sign-in or the wrong games.");
                if (lookup && !query.Contains("value=20&")) return new { Products = Array.Empty<object>() };
                return new Dictionary<string, object> { ["Products"] = new[] { new Dictionary<string, object> { ["ProductId"] = lookup ? "OLDER" : "NEWGAME",
                    ["LocalizedProperties"] = new[] { new Dictionary<string, object> { ["Images"] = new[] { new Dictionary<string, string> {
                        ["ImagePurpose"] = "Poster", ["Uri"] = "//store-images.s-microsoft.com/image/" + (lookup ? "older" : "new") } } } } } } };
            }
            Check(request.Headers.GetValues("Authorization").Single() == "XBL3.0 x=hash;library", "Wrong library authorization.");
            if (host == "titlehub.xboxlive.com")
            {
                Check(path.Contains("/xuid(42)/"), "Wrong library account.");
                return new { titles = new object[] {
                    new { titleId = "10", modernTitleId = "11", name = "Racer", type = "Game", devices = new[] { "XboxSeries", "PC" },
                        displayImage = "http://store-images.s-microsoft.com/image/tile",
                        images = new[] { new { type = "Poster", url = "http://store-images.s-microsoft.com/image/poster" } },
                        titleHistory = new { lastTimePlayed = "2026-12-01T00:00:00Z" } },
                    new { titleId = "20", name = "Older", type = "Game", devices = new[] { "Xbox360" }, displayImage = "https://example.com/tracker.png",
                        titleHistory = new { lastTimePlayed = "2020-01-01T00:00:00Z" } },
                    new { titleId = "30", name = "PC only", type = "Game", devices = new[] { "PC" } },
                    new { titleId = "40", name = "Video app", type = "Application", devices = new[] { "XboxOne" } } } };
            }
            if (host == "profile.xboxlive.com")
            {
                Check(path == "/users/xuid(42)/profile/settings", "Another player's profile was requested.");
                return new { profileUsers = new[] { new { settings = new[] {
                    new { id = "GameDisplayName", value = "Example" }, new { id = "Gamerscore", value = "1200" },
                    new { id = "GameDisplayPicRaw", value = "http://images-eds.xboxlive.com/image?url=abc&format=png" } } } } };
            }
            Check(host == "xccs.xboxlive.com", "Unexpected library service.");
            if (path == "/commands") { command = body; return new { status = new { errorCode = code } }; }
            Check(path == "/lists/installedApps" && request.RequestUri.Query == "?deviceId=home", "Wrong console for installed games.");
            if (offline) return new { status = new { errorCode = "CurrentConsoleNotFound" } };
            return new { status = new { errorCode = "OK" }, result = new object[] {
                new { titleId = 11, contentType = "Game", oneStoreProductId = "RACER1", name = "Racer" },
                new { titleId = 50, contentType = "Game", isGame = true, oneStoreProductId = "NEWGAME", name = "Never played" },
                new { titleId = 60, contentType = "Dlc", isGame = true, oneStoreProductId = "EXTRA", name = "Extra" },
                new { titleId = 70, isGame = false, name = "App" } } };
        }));
        var account = new XboxHomeAccount(http, new Store("refresh"));
        var client = await account.LibraryAsync(default);
        Check(client == await account.LibraryAsync(default) && authorizations == 1, "A valid library sign-in was not reused.");
        var library = await client.LoadAsync("home", default);
        Check(library.InstalledKnown && library.Games.Select(g => g.Name).SequenceEqual(["Racer", "Older", "Never played"]),
            "The library lost a console game or kept an app, extra content or a PC title.");
        Check(library.Games[0] is { Installed: true, ProductId: "RACER1", TitleId: 10 } racer && racer.TitleIds.SequenceEqual([10u, 11u])
            && racer.ImageUrl == "https://store-images.s-microsoft.com/image/poster?w=400&q=80", "An installed game did not match its history.");
        Check(library.Games[1] is { Installed: false, ProductId: null, ImageUrl: "https://store-images.s-microsoft.com/image/older?w=400&q=80" },
            "An uninstalled game could start, lost its catalog art, or used art from another host.");
        Check(library.Games[2] is { Installed: true, LastPlayed: null, ImageUrl: "https://store-images.s-microsoft.com/image/new?w=400&q=80" },
            "An installed, unplayed game lost its details or cover art.");
        var covers = library.IndexCovers();
        Check(covers.Count == 4 && covers[10] == library.Games[0].ImageUrl && covers[11] == covers[10]
            && covers[20] == library.Games[1].ImageUrl && covers[50] == library.Games[2].ImageUrl && !covers.ContainsKey(30),
            "Game add-ons must share library artwork by primary or modern title ID and exclude unrelated titles.");
        Check(new XboxLibraryResult([library.Games[0] with { ImageUrl = null }], false).IndexCovers().Count == 0,
            "A library without artwork retained an old cover.");

        Check(await client.ProfileAsync(default) == new XboxProfile("Example", "1200", "https://images-eds-ssl.xboxlive.com/image?url=abc&format=png"),
            "The signed-in player's name, score or picture is wrong.");

        await client.LaunchAsync("home", "RACER1", default);
        Check(command.Contains("ActivateApplicationWithOneStoreProductId") && command.Contains("\"linkedXboxId\":\"home\"")
            && command.Contains("\"oneStoreProductId\":\"RACER1\""), "The start request names the wrong game or console.");
        code = "RemoteManagementDisabled";
        string? refusal = null;
        try { await client.LaunchAsync("home", "RACER1", default); }
        catch (XboxConsoleRefusedException refused) { refusal = refused.Code; }
        Check(refusal == code, "A refusal inside HTTP 200 looked successful.");

        offline = true;
        library = await client.LoadAsync("home", default);
        Check(!library.InstalledKnown && library.Games.Count == 2 && library.Games.All(g => g.Installed is null && g.ProductId is null),
            "An unreachable console hid play history or claimed to know what is installed.");
        account.SignOut();
        bool signedOut = false;
        try { await account.LibraryAsync(default); }
        catch (InvalidOperationException) { signedOut = true; }
        Check(signedOut, "Signing out kept library access.");
        Console.WriteLine("PASS Xbox library merge, filtering, trusted art, start requests, console refusals and sign-out.");
    }
}
