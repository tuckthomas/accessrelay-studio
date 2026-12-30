using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;

internal static class ThemeVerification
{
    internal static void Run()
    {
        foreach (string mode in new[] { "light", "dark" })
        {
            // The built-in colors must meet the rules that installed themes have to meet.
            Theme(mode, ("canvas", StudioTheme.Resolve(mode, null, "canvas"))).Validate();
        }
        var theme = Theme("dark", ("brand-navy", "#102030"), ("surface-tint", "#ffffff0d"));
        theme.Validate();
        Equal("#102030", StudioTheme.Resolve("dark", theme, "state-off-bg"));
        Equal(StudioThemeColors.Dark["canvas"], StudioTheme.Resolve("dark", theme, "sidebar"));
        Equal(((byte)13, (byte)255, (byte)0, (byte)16), StudioTheme.Parse("#ff00100d"));

        foreach (var bad in new[]
        {
            theme with { SchemaVersion = 2 }, theme with { Base = "sepia" }, Theme("dark"),
            Theme("dark", ("shadow-md", "#000000")), Theme("dark", ("control-height", "#000000")), Theme("dark", ("unknown", "#000000")),
            Theme("dark", ("line", "red")), Theme("dark", ("line", "url(x)")), Theme("dark", ("line", "#12345g")), Theme("dark", ("line", "#123")),
            Theme("dark", ("ink", "#30363c")), Theme("dark", ("ink", "#ffffff80")), Theme("dark", ("focus", "#11171d")),
        }) Expect<InvalidDataException>(bad.Validate);
        Expect<JsonException>(() => StudioTheme.Read("""{"schemaVersion":1,"base":"dark","colors":{"line":"#445566"},"css":"*{}"}"""u8));

        string root = Path.Combine(Path.GetTempPath(), "AccessRelay.Themes." + Guid.NewGuid().ToString("N"));
        try
        {
            var (manifest, colors) = Package("ember", "1.0.0", theme);
            string source = Write(Path.Combine(root, "source"), manifest, colors);
            var library = new GamePackLibrary(Path.Combine(root, "library"));
            Equal("#102030", library.Import(source, CancellationToken.None).Theme!.Colors["brand-navy"]);
            var installed = library.Scan();
            Equal(0, installed.Errors.Length); Equal("dark", installed.Packs.Single().Theme!.Base);

            var asset = manifest.Assets[0];
            foreach (var bad in new[]
            {
                manifest with { GameId = "example" }, manifest with { Assets = [asset, asset with { Path = "theme/other.json" }] },
                manifest with { Assets = [asset with { Path = "theme/other.json" }] }, manifest with { Assets = [asset with { Bytes = 33 * 1024 }] },
                manifest with { Assets = [asset, new("scripts/run.lua", GamePackAssetKind.Lua, 1, asset.Sha256)] },
                manifest with { Presets = [new("One", ImmutableDictionary<string, double>.Empty)] },
            }) Expect<InvalidDataException>(bad.Validate);
            var (unreadable, unreadableColors) = Package("ember", "1.0.1", Theme("dark", ("ink", "#30363c")));
            string rejected = Write(Path.Combine(root, "unreadable"), unreadable, unreadableColors);
            Expect<InvalidDataException>(() => library.Import(rejected, CancellationToken.None));

            Catalog(root, manifest, colors).GetAwaiter().GetResult();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    /// <summary>Checks a theme package built by the Marketplace tools.</summary>
    internal static void CheckPackage(string manifest)
    {
        var pack = GamePackDefinition.Read(manifest);
        var theme = pack.Theme ?? throw new Exception("This package is not a theme.");
        Console.WriteLine($"SUCCESS {pack.Manifest.Name} {pack.Manifest.Version}: {theme.Colors.Count} colors on the {theme.Base} base, all readable.");
    }

    private static async Task Catalog(string root, GamePackManifest manifest, byte[] colors)
    {
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(manifest, GamePackDefinition.Json);
        string folder = $"packages/{manifest.Id}/{manifest.Version}/";
        var listing = new MarketplaceEntry(manifest.Id, manifest.Name, manifest.Description, "Example", manifest.Version, "theme", manifest.License,
            folder + "pack.json", Convert.ToHexStringLower(SHA256.HashData(raw)), []);
        var script = listing with { Id = "script", Kind = "script", ManifestPath = $"packages/script/{manifest.Version}/pack.json" };
        var feed = new Feed();
        feed.Data[MarketplaceClient.CatalogUrl] = Json(script);
        using var http = new HttpClient(feed);
        var client = new MarketplaceClient(http);
        async Task<string> Ids() => string.Join(",", (await client.ReadAsync(default)).Entries.Select(entry => entry.Id));

        // A missing, broken or misused theme list never hides the add-ons.
        string themes = MarketplaceClient.ContentUrl + MarketplaceClient.ThemesFile;
        Equal("script", await Ids());
        feed.Data[themes] = "{"u8.ToArray(); Equal("script", await Ids());
        feed.Data[themes] = Json(listing, script); Equal("script", await Ids());
        feed.Data[themes] = Json(listing with { Id = "script", ManifestPath = script.ManifestPath }); Equal("script", await Ids());
        feed.Data[themes] = Json(listing); Equal("script,ember", await Ids());

        // Changelogs are attached when valid, and broken/missing changelogs never hide add-ons.
        string changelogsUrl = MarketplaceClient.ChangelogsUrl;
        feed.Data[changelogsUrl] = "{"u8.ToArray();
        Equal("script,ember", await Ids());
        var scriptNote = new MarketplaceReleaseNote("1.0.0", "2026-12-30", "- Added script notes.");
        feed.Data[changelogsUrl] = JsonSerializer.SerializeToUtf8Bytes(
            new MarketplaceChangelogCatalog(1, new() { ["script"] = [scriptNote] }), GamePackDefinition.Json);
        var loaded = await client.ReadAsync(default);
        Equal("- Added script notes.", loaded.Entries.Single(entry => entry.Id == "script").Changelog!.Single().Notes);
        Equal(true, loaded.Entries.Single(entry => entry.Id == "ember").Changelog is null);
        foreach (var bad in new[]
        {
            new MarketplaceChangelogCatalog(2, new() { ["script"] = [scriptNote] }),
            new MarketplaceChangelogCatalog(1, new() { ["script"] = [scriptNote with { Date = "2026-13-40" }] }),
            new MarketplaceChangelogCatalog(1, new() { ["script"] = [scriptNote with { Notes = "   " }] }),
            new MarketplaceChangelogCatalog(1, new() { ["script"] = [scriptNote, scriptNote] }),
        }) Expect<InvalidDataException>(bad.Validate);

        feed.Data[MarketplaceClient.ContentUrl + folder + "pack.json"] = raw;
        feed.Data[MarketplaceClient.ContentUrl + folder + StudioTheme.AssetPath] = colors;
        Equal(true, GamePackDefinition.Read(await client.DownloadPackAsync(listing, Path.Combine(root, "download"), default)).Theme is not null);
        try { await client.DownloadPackAsync(listing with { Kind = "script" }, Path.Combine(root, "mislabeled"), default); }
        catch (InvalidDataException) { return; }
        throw new Exception("A theme listed as a script was accepted.");
    }

    private static byte[] Json(params MarketplaceEntry[] entries) =>
        JsonSerializer.SerializeToUtf8Bytes(new MarketplaceCatalog(1, entries), GamePackDefinition.Json);
    private static StudioTheme Theme(string mode, params (string Name, string Color)[] colors) =>
        new(1, mode, colors.ToImmutableDictionary(color => color.Name, color => color.Color));
    private static (GamePackManifest, byte[]) Package(string id, string version, StudioTheme theme)
    {
        byte[] colors = JsonSerializer.SerializeToUtf8Bytes(theme, GamePackDefinition.Json);
        return (new() { Id = id, Version = version, Name = "Ember", Description = "Example colors.", License = "0BSD",
            Assets = [new(StudioTheme.AssetPath, GamePackAssetKind.Theme, colors.Length, Convert.ToHexStringLower(SHA256.HashData(colors)))] }, colors);
    }
    private static string Write(string folder, GamePackManifest manifest, byte[] colors)
    {
        Directory.CreateDirectory(Path.Combine(folder, "theme"));
        File.WriteAllBytes(Path.Combine(folder, "theme", "theme.json"), colors);
        string path = Path.Combine(folder, "pack.json");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(manifest, GamePackDefinition.Json));
        return path;
    }
    private static void Equal<T>(T expected, T actual)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}."); }
    private static void Expect<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name + "."); }

    private sealed class Feed : HttpMessageHandler
    {
        internal Dictionary<string, byte[]> Data { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Data.TryGetValue(request.RequestUri!.AbsoluteUri, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) } : new(HttpStatusCode.NotFound));
    }
}
