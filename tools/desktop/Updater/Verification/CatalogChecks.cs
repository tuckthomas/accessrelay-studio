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
        MarketplaceEntry Listing(string id, string version)
        {
            var manifest = template.Manifest with { Id = id, Version = version };
            var raw = JsonSerializer.SerializeToUtf8Bytes(manifest, GamePackDefinition.Json);
            string path = $"packages/{id}/{version}/";
            feed.Data[MarketplaceClient.ContentUrl + path + "pack.json"] = raw;
            foreach (var item in manifest.Assets)
                feed.Data[MarketplaceClient.ContentUrl + path + item.Path] = File.ReadAllBytes(Path.Combine(fixture, item.Path));
            return new(id, manifest.Name, manifest.Description, "Example", version, "script", manifest.License,
                path + "pack.json", Convert.ToHexStringLower(SHA256.HashData(raw)), []);
        }

        bool busy = false;
        void CheckIdle() { if (busy) throw new InvalidOperationException("Busy"); }
        using var service = new DesktopMarketplaceService(store, plugins, CheckIdle, http: new HttpClient(feed));
        Task<object?> Command(string action, object data) =>
            service.InvokeAsync(action, JsonSerializer.SerializeToElement(data, DesktopJson.Options));
        JsonElement Snapshot() => JsonSerializer.SerializeToElement(service.GetState(), DesktopJson.Options);
        var prior = library.Import(template, default);
        store._installed.Add(prior);
        store._installed.Add(template with { Manifest = template.Manifest with { Id = "second" } });
        store._installed.Add(template with { Manifest = template.Manifest with { Id = "ahead", Version = "2.4.0" } });
        var offer = Listing(template.Manifest.Id, "1.0.10");
        const string catalog = MarketplaceClient.CatalogUrl;
        // The theme list is optional, and this feed has none.
        bool OnlyLists(string url) => url is catalog or MarketplaceClient.ContentUrl + MarketplaceClient.ThemesFile;
        await Throws<HttpRequestException>(() => service.CheckInstalledAsync(default));
        Require(Snapshot().GetProperty("retryPending").GetBoolean(), "Offline failure was hidden.");
        Require(store._imports == 0 && feed.Requests.SequenceEqual([catalog, MarketplaceClient.ContentUrl + "catalog.json"]),
            "An offline check should only try the catalog API and its raw fallback.");
        feed.Requests.Clear();
        feed.Data[catalog] = JsonSerializer.SerializeToUtf8Bytes(new MarketplaceCatalog(1, [
            Listing(template.Manifest.Id, "1.0.9"), offer, Listing("second", "1.2.0"),
            Listing("ahead", "2.0.0"), Listing("new", "1.0.0")]), GamePackDefinition.Json);
        await service.CheckInstalledAsync(default);
        await Command("refresh", new { });
        var pending = Snapshot().GetProperty("entries").EnumerateArray().Where(e => e.GetProperty("updateAvailable").GetBoolean()).ToArray();
        Require(pending.Length == 2 && pending[0].GetProperty("version").GetString() == offer.Version &&
            !Snapshot().GetProperty("retryPending").GetBoolean(), "Wrong package update set.");
        Require(store._imports == 0 && feed.Requests.All(OnlyLists), "A refresh downloaded code or auto-installed.");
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
        Console.WriteLine("PASS uninstall, stale version, busy state and rollback.");
        Console.WriteLine("PASS update discovery, recovery, newest offers, manual approval, busy and stale rejection, exact selection and pin preservation.");
    }
}
