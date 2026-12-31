using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;
using static Program;

// The real catalog, download and pack validation run against an isolated controller library.
internal sealed class CatalogChecks(GamePackLibrary library) : IMarketplaceInstallation
{
    private readonly List<GamePackDefinition> _installed = [];
    private int _imports;
    public GamePackDefinition? InstalledMarketplacePack(string id) =>
        _installed.Where(p => p.Manifest.Id == id).OrderByDescending(p => p.Manifest.Version, GamePackVersions.Order).FirstOrDefault();
    public bool HasMarketplacePack(string id, string version, string hash) =>
        _installed.Any(p => p.Manifest.Id == id && p.Manifest.Version == version && p.ManifestSha256 == hash);
    public Task RefreshInstalledPacksAsync(InstalledGamePlugins plugins, Action? requireIdle, CancellationToken cancellation,
        (string Id, string Version)? changed) => Task.CompletedTask;
    public Task UninstallMarketplacePackAsync(GamePackDefinition pack, InstalledGamePlugins plugins, Action? requireIdle,
        CancellationToken cancellation) => library.UninstallAsync(pack, null, inventory =>
    {
        requireIdle?.Invoke();
        _installed.RemoveAll(p => p.Manifest.Id == pack.Manifest.Id);
    }, cancellation);
    public Task ImportMarketplacePackAsync(string path, MarketplaceEntry entry, InstalledGamePlugins plugins, Action? requireIdle,
        CancellationToken cancellation)
    {
        requireIdle?.Invoke();
        _installed.Add(library.Import(path, cancellation));
        _imports++;
        return Task.CompletedTask;
    }

    internal static async Task RunAsync(string root)
    {
        var feed = new TestFeed();
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixture");
        var template = GamePackDefinition.Read(Path.Combine(fixture, "pack.json"));
        var library = new GamePackLibrary(Path.Combine(root, "InstalledPacks"));
        var store = new CatalogChecks(library);
        var plugins = new InstalledGamePlugins(root, _ => null);
        MarketplaceEntry Listing(string id, string version, uint? xboxTitleId = null)
        {
            var manifest = template.Manifest with { Id = id, Version = version, GameId = xboxTitleId.HasValue ? id : "",
                XboxTitleId = xboxTitleId };
            var raw = JsonSerializer.SerializeToUtf8Bytes(manifest, GamePackDefinition.Json);
            string path = $"packages/{id}/{version}/";
            feed.Data[MarketplaceClient.ContentUrl + path + "pack.json"] = raw;
            foreach (var item in manifest.Assets)
                feed.Data[MarketplaceClient.ContentUrl + path + item.Path] = File.ReadAllBytes(Path.Combine(fixture, item.Path));
            return new(id, manifest.Name, manifest.Description, "Example", version, "script", manifest.License,
                path + "pack.json", Convert.ToHexStringLower(SHA256.HashData(raw)), [], GameId: manifest.GameId, XboxTitleId: xboxTitleId);
        }

        bool busy = false;
        void CheckIdle() { if (busy) throw new InvalidOperationException("Busy"); }
        var covers = new Dictionary<uint, string>();
        using var service = new DesktopMarketplaceService(store, plugins, CheckIdle, http: new HttpClient(feed),
            libraryCover: id => covers.GetValueOrDefault(id));
        Task<object?> Command(string action, object data) =>
            service.InvokeAsync(action, JsonSerializer.SerializeToElement(data, DesktopJson.Options));
        JsonElement Snapshot() => JsonSerializer.SerializeToElement(service.GetState(), DesktopJson.Options);
        var prior = library.Import(template, default);
        store._installed.Add(prior);
        store._installed.Add(template with { Manifest = template.Manifest with { Id = "second" } });
        store._installed.Add(template with { Manifest = template.Manifest with { Id = "ahead", Version = "2.4.0" } });
        var offer = Listing(template.Manifest.Id, "1.0.10");
        const string catalog = MarketplaceClient.CatalogUrl;
        // Both the API and raw fallback may serve release notes. A refresh must
        // still reject every package manifest, binary and cover request.
        const string rawNotes = MarketplaceClient.ContentUrl + MarketplaceClient.ChangelogsFile;
        bool OnlyLists(string url) => url is catalog or MarketplaceClient.ContentUrl + MarketplaceClient.ThemesFile
            or MarketplaceClient.ChangelogsUrl or rawNotes;
        await Throws<HttpRequestException>(() => service.CheckInstalledAsync(default));
        Require(Snapshot().GetProperty("retryPending").GetBoolean(), "Offline failure was hidden.");
        Require(store._imports == 0 && feed.Requests.SequenceEqual([catalog, MarketplaceClient.ContentUrl + "catalog.json"]),
            "An offline check should only try the catalog API and its raw fallback.");
        feed.Requests.Clear();
        feed.Data[catalog] = JsonSerializer.SerializeToUtf8Bytes(new MarketplaceCatalog(1, [
            Listing(template.Manifest.Id, "1.0.9"), offer, Listing("second", "1.2.0"),
            Listing("ahead", "2.0.0"), Listing("new", "1.0.0")]), GamePackDefinition.Json);
        // Omit the API response so the raw fallback must supply the notes.
        feed.Data[rawNotes] = JsonSerializer.SerializeToUtf8Bytes(new MarketplaceChangelogCatalog(1, new()
        {
            [offer.Id] = [new(offer.Version, "2026-12-30", "Sample update")]
        }), GamePackDefinition.Json);
        await service.CheckInstalledAsync(default);
        await Command("refresh", new { });
        var pending = Snapshot().GetProperty("entries").EnumerateArray().Where(e => e.GetProperty("updateAvailable").GetBoolean()).ToArray();
        Require(pending.Length == 2 && pending[0].GetProperty("version").GetString() == offer.Version &&
            !Snapshot().GetProperty("retryPending").GetBoolean(), "Wrong package update set.");
        Require(feed.Requests.Contains(MarketplaceClient.ChangelogsUrl) && feed.Requests.Contains(rawNotes)
            && pending.Single(e => e.GetProperty("id").GetString() == offer.Id).GetProperty("updateChangelog")
                .EnumerateArray().Single().GetProperty("notes").GetString() == "Sample update",
            "The catalog did not show the selected update's fallback release notes.");
        Require(store._imports == 0, "A refresh installed a package.");
        Require(feed.Requests.All(OnlyLists), "A refresh requested a non-metadata asset.");
        await Throws<InvalidOperationException>(() => Command("install", new { offer.Id, offer.Version, manifestSha256 = "changed" }));
        var confirmed = new { offer.Id, offer.Version, offer.ManifestSha256 };
        busy = true;
        await Throws<InvalidOperationException>(() => Command("install", confirmed));
        Require(store._imports == 0 && feed.Requests.All(OnlyLists), "Stale or busy request installed code.");
        busy = false;
        await Command("install", confirmed);
        await Command("install", confirmed);
        Require(store._imports == 1 && store.InstalledMarketplacePack(offer.Id)?.Manifest.Version == offer.Version &&
            store.InstalledMarketplacePack("second")?.Manifest.Version == "1.0.0" &&
            store.HasMarketplacePack(template.Manifest.Id, template.Manifest.Version, template.ManifestSha256),
            "The selected package was installed twice, changed a different package or discarded its prior version.");
        Require(JsonSerializer.SerializeToElement(service.UpdateSummary()).GetProperty("count").GetInt32() == 1,
            "Remaining update count is incorrect.");
        await Throws<InvalidOperationException>(() => Command("uninstall", new { offer.Id, version = "stale" }));
        busy = true;
        await Throws<InvalidOperationException>(() => Command("uninstall", confirmed));
        busy = false;
        var selected = store.InstalledMarketplacePack(offer.Id)!;
        await Throws<InvalidOperationException>(() => store.UninstallMarketplacePackAsync(selected, plugins,
            () => throw new InvalidOperationException("Busy at commit"), default));
        Require(store.HasMarketplacePack(template.Manifest.Id, template.Manifest.Version, template.ManifestSha256)
            && Directory.Exists(prior.DirectoryPath) && Directory.Exists(selected.DirectoryPath), "Failed activation lost an installed release.");
        await Command("uninstall", confirmed);
        Require(store.InstalledMarketplacePack(offer.Id) == null && !Directory.Exists(selected.DirectoryPath) && !Directory.Exists(prior.DirectoryPath)
            && store.InstalledMarketplacePack("second") != null, "Uninstall changed the wrong packages.");

        // The catalog may be unavailable or describe a different kind in the next release.
        // Use a real package import, with this test assembly standing in for the provider.
        byte[] assembly = File.ReadAllBytes(typeof(CatalogChecks).Assembly.Location);
        MarketplaceEntry Provider(string id, string version)
        {
            var manifest = new GamePackManifest
            {
                SchemaVersion = 2, ApiVersion = 2, Id = id, Version = version,
                Name = "Example provider", Description = "Example", License = "0BSD",
                Runtime = new("runtime/provider.dll", "Example.Factory", "", "", "", 35, AiProvider: true),
                Assets = [new("runtime/provider.dll", GamePackAssetKind.Runtime, assembly.Length, Convert.ToHexStringLower(SHA256.HashData(assembly)))]
            };
            string path = $"packages/{id}/{version}/";
            var raw = JsonSerializer.SerializeToUtf8Bytes(manifest, GamePackDefinition.Json);
            feed.Data[MarketplaceClient.ContentUrl + path + "pack.json"] = raw;
            feed.Data[MarketplaceClient.ContentUrl + path + manifest.Runtime.Assembly] = assembly;
            return new(id, manifest.Name, manifest.Description, "Example", version, "plugin", manifest.License,
                path + "pack.json", Convert.ToHexStringLower(SHA256.HashData(raw)), [], NativeCode: true);
        }
        var provider = Provider("example-provider", "1.0.0");
        var replacement = Provider("second", "2.0.0");
        var profile = Listing("controller", "1.0.0") with { Kind = "controller-profile" };
        feed.Data[catalog] = JsonSerializer.SerializeToUtf8Bytes(new MarketplaceCatalog(1, [provider, replacement, profile]), GamePackDefinition.Json);
        await Command("refresh", new { });
        busy = true;
        await Throws<InvalidOperationException>(() => Command("install", profile));
        await Throws<InvalidOperationException>(() => Command("install", replacement));
        await Command("install", provider);
        Require(store.HasMarketplacePack(provider.Id, provider.Version, provider.ManifestSha256), "Gameplay blocked the AI provider install.");
        using (var offline = new DesktopMarketplaceService(store, plugins, CheckIdle, offline: true))
        {
            await Throws<InvalidOperationException>(() => offline.InvokeAsync("uninstall", JsonSerializer.SerializeToElement(new { id = "second" })));
            await offline.InvokeAsync("uninstall", JsonSerializer.SerializeToElement(provider, DesktopJson.Options));
        }
        Require(store.InstalledMarketplacePack(provider.Id) is null && store.InstalledMarketplacePack("second") is not null,
            "Offline removal did not distinguish a non-game provider from a controller script.");
        busy = false;
        Console.WriteLine("PASS non-game provider changes during play and offline controller protection.");

        var first = Listing("racer-assist", "1.0.0", 11) with {
            CoverPath = "packages/racer-assist/1.0.0/data/cover.jpg", CoverSha256 = new string('a', 64) };
        var second = Listing("racer-timing", "1.0.0", 11);
        var other = Listing("other", "1.0.0", 12);
        feed.Requests.Clear();
        feed.Data[catalog] = JsonSerializer.SerializeToUtf8Bytes(new MarketplaceCatalog(1, [first, second, other]), GamePackDefinition.Json);
        await Command("refresh", new { });
        string?[] Art() => Snapshot().GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("coverUrl").GetString()).ToArray();
        Require(Art().All(url => url is null) && feed.Requests.All(OnlyLists), "A game requested a bundled cover without library art.");
        const string poster = "https://store-images.s-microsoft.com/image/poster?w=400&q=80";
        covers[11] = poster;
        var local = template.Manifest with { GameId = "local", XboxTitleId = 11 };
        Require(Art().SequenceEqual([poster, poster, null]) && service.InstalledGameCover(local) == poster,
            "Independent add-ons for one title did not share the signed-in library's cover.");
        covers.Clear();
        Require(Art().All(url => url is null) && service.InstalledGameCover(local) is null, "An account change retained a game cover.");
        await Throws<InvalidDataException>(() => { (local with { XboxTitleId = 0 }).Validate(); return Task.CompletedTask; });
        await Throws<InvalidDataException>(() => { new MarketplaceCatalog(1, [second with { GameId = "" }]).Validate(); return Task.CompletedTask; });
        using var http = new HttpClient(feed);
        var client = new MarketplaceClient(http);
        await Throws<InvalidDataException>(() => client.DownloadPackAsync(second with { XboxTitleId = 12 }, Path.Combine(root, "mismatch"), default));
        await client.DownloadPackAsync(second, Path.Combine(root, "matched"), default);
        Console.WriteLine("PASS library covers for installed and listed games, account change and unrelated titles.");
        Console.WriteLine("PASS uninstall, stale version, busy state and rollback.");
        Console.WriteLine("PASS update discovery, recovery, newest offers, manual approval, busy and stale rejection, exact selection and pin preservation.");
    }
}
