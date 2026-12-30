using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AccessRelayStudio.Core;

internal sealed record MarketplaceReleaseNote(string Version, string Date, string Notes);
internal sealed record MarketplaceChangelogCatalog(int SchemaVersion, Dictionary<string, MarketplaceReleaseNote[]> Packages)
{
    internal void Validate()
    {
        if (SchemaVersion != 1 || Packages is null || Packages.Count > 500)
            throw new InvalidDataException("Unsupported or invalid marketplace changelog catalog.");
        foreach (var (id, releases) in Packages)
        {
            if (!GamePackManifest.Identifier(id, 60) || releases is null || releases.Length == 0 || releases.Length > 50
                || releases.Any(note => note is null)
                || releases.Select(note => note.Version).Distinct(StringComparer.Ordinal).Count() != releases.Length)
                throw new InvalidDataException("A marketplace changelog entry has invalid metadata.");
            foreach (var note in releases)
            {
                if (!GamePackManifest.Identifier(note.Version, 40)
                    || !DateOnly.TryParseExact(note.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    || string.IsNullOrWhiteSpace(note.Notes) || note.Notes.Length > 4000
                    || note.Notes.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t')))
                    throw new InvalidDataException("A marketplace release note has invalid version, date, or text.");
            }
        }
    }
}
internal sealed record MarketplaceEntry(string Id, string Name, string Description, string Author, string Version,
    string Kind, string License, string ManifestPath, string ManifestSha256, string[] Tags, string GameId = "", bool NativeCode = false,
    string? CoverPath = null, string? CoverSha256 = null, string GameName = "", string[]? Prerequisites = null,
    uint? XboxTitleId = null, [property: JsonIgnore] MarketplaceReleaseNote[]? Changelog = null);
internal sealed record MarketplaceCatalog(int SchemaVersion, MarketplaceEntry[] Entries)
{
    internal void Validate()
    {
        if (SchemaVersion != 1 || Entries is null || Entries.Length > 500 || Entries.Any(entry => entry is null)
            || Entries.Select(entry => entry.Id + "@" + entry.Version).Distinct().Count() != Entries.Length)
            throw new InvalidDataException("Unsupported or invalid marketplace catalog.");
        foreach (var entry in Entries)
        {
            if (!GamePackManifest.Identifier(entry.Id, 60) || !GamePackManifest.Identifier(entry.Version, 40)
                || entry.Kind is not ("script" or "plugin" or "controller-profile" or "training-plugin" or "theme")
                || entry.GameId is null || (entry.GameId.Length != 0 && !GamePackManifest.Identifier(entry.GameId, 60))
                || entry.XboxTitleId == 0 || (entry.XboxTitleId.HasValue && entry.GameId.Length == 0)
                || entry.GameName is null || (entry.GameName.Length != 0 && !Text(entry.GameName, 80))
                || (entry.Kind == "training-plugin" && entry.GameId.Length == 0)
                || (entry.Kind == "theme" && (entry.GameId.Length != 0 || entry.NativeCode)) || !Text(entry.Name, 80) || !Text(entry.Description, 1000)
                || !Text(entry.Author, 80) || !Text(entry.License, 300) || !GamePackManifest.Hash(entry.ManifestSha256)
                || entry.ManifestPath != $"packages/{entry.Id}/{entry.Version}/pack.json"
                || entry.Tags is null || entry.Tags.Length > 10 || entry.Tags.Any(tag => !Text(tag, 40)))
                throw new InvalidDataException("A marketplace listing has invalid metadata or a package path.");
            if (entry.Prerequisites is { Length: > 0 } prereqs)
            {
                if (entry.Kind == "theme" || prereqs.Length > 16
                    || prereqs.Any(req => !GamePackManifest.Identifier(req, 60) || string.Equals(req, entry.Id, StringComparison.Ordinal))
                    || prereqs.Distinct(StringComparer.Ordinal).Count() != prereqs.Length)
                    throw new InvalidDataException("A marketplace listing has invalid prerequisites.");
            }
            if (!string.IsNullOrEmpty(entry.CoverPath))
            {
                string expectedPrefix = $"packages/{entry.Id}/{entry.Version}/data/";
                if (!entry.CoverPath.StartsWith(expectedPrefix, StringComparison.Ordinal) || entry.CoverPath.Contains("..", StringComparison.Ordinal)
                    || Path.GetExtension(entry.CoverPath).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp")
                    || !GamePackManifest.Hash(entry.CoverSha256))
                    throw new InvalidDataException("A marketplace listing has invalid cover art metadata.");
            }
        }
    }
    private static bool Text(string? value, int limit) => !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);

    internal static MarketplaceEntry[] ResolveInstallOrder(IReadOnlyList<MarketplaceEntry> catalog, MarketplaceEntry target)
    {
        var byId = catalog.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var order = new List<MarketplaceEntry>();
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Visit(MarketplaceEntry current)
        {
            if (visited.Contains(current.Id)) return;
            if (!visiting.Add(current.Id))
                throw new InvalidDataException($"Circular prerequisite dependency involving {current.Id}.");
            foreach (string reqId in current.Prerequisites ?? [])
            {
                if (!byId.TryGetValue(reqId, out var req))
                    throw new InvalidDataException($"Missing required add-on '{reqId}' for {current.Name}.");
                Visit(req);
            }
            visiting.Remove(current.Id);
            visited.Add(current.Id);
            order.Add(current);
        }
        Visit(target);
        return order.ToArray();
    }
}

internal sealed class MarketplaceClient(HttpClient http)
{
    internal const string RepositoryUrl = "https://github.com/tuckthomas/accessrelay-marketplace";
    internal const string ContentUrl = "https://raw.githubusercontent.com/tuckthomas/accessrelay-marketplace/main/";
    // Themes have their own list, because Studio 1.9.0-beta.64 and earlier reject a whole catalog that names an unknown kind.
    internal const string ThemesFile = "themes.json";
    internal const string ChangelogsFile = "changelogs.json";
    internal const string CatalogUrl = "https://api.github.com/repos/tuckthomas/accessrelay-marketplace/contents/catalog.json?ref=main";
    internal const string ChangelogsUrl = "https://api.github.com/repos/tuckthomas/accessrelay-marketplace/contents/changelogs.json?ref=main";

    internal async Task<MarketplaceCatalog> ReadAsync(CancellationToken cancellation)
    {
        // The raw main URL can still return the previous catalog after a push,
        // even with no-cache. Read the branch through the contents API first.
        const int limit = 1024 * 1024;
        byte[] bytes;
        try
        {
            bytes = await DownloadAsync("catalog.json", limit, cancellation, apiUrl: CatalogUrl).ConfigureAwait(false);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested && error is HttpRequestException or TaskCanceledException)
        {
            // Retain public downloads when the API is rate limited or unreachable.
            bytes = await DownloadAsync("catalog.json", limit, cancellation).ConfigureAwait(false);
        }
        var catalog = Parse(bytes);
        var themes = await ReadThemesAsync(limit, cancellation).ConfigureAwait(false);
        var changelogs = await ReadChangelogsAsync(limit, cancellation).ConfigureAwait(false);
        var combined = catalog.Entries.Concat(themes.Where(theme => catalog.Entries.All(entry => entry.Id != theme.Id)))
            .Select(entry => changelogs.TryGetValue(entry.Id, out var notes) ? entry with { Changelog = notes } : entry)
            .ToArray();
        return catalog with { Entries = combined };
    }
    private async Task<Dictionary<string, MarketplaceReleaseNote[]>> ReadChangelogsAsync(int limit, CancellationToken cancellation)
    {
        try
        {
            byte[] bytes;
            try
            {
                bytes = await DownloadAsync(ChangelogsFile, limit, cancellation, apiUrl: ChangelogsUrl).ConfigureAwait(false);
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested && error is HttpRequestException or TaskCanceledException)
            {
                bytes = await DownloadAsync(ChangelogsFile, limit, cancellation).ConfigureAwait(false);
            }
            var parsed = JsonSerializer.Deserialize<MarketplaceChangelogCatalog>(bytes, GamePackDefinition.Json)
                ?? throw new InvalidDataException("The marketplace changelog catalog is empty.");
            parsed.Validate();
            return parsed.Packages;
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested
            && error is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException)
        {
            // Changelogs are supplementary metadata. Add-ons and updates must still load.
            System.Diagnostics.Trace.TraceWarning("Marketplace changelogs: {0}", error.Message);
            return [];
        }
    }
    private static MarketplaceCatalog Parse(byte[] bytes)
    {
        var catalog = JsonSerializer.Deserialize<MarketplaceCatalog>(bytes, GamePackDefinition.Json)
            ?? throw new InvalidDataException("The marketplace catalog is empty.");
        catalog.Validate(); return catalog;
    }
    private async Task<MarketplaceEntry[]> ReadThemesAsync(int limit, CancellationToken cancellation)
    {
        try
        {
            var themes = Parse(await DownloadAsync(ThemesFile, limit, cancellation).ConfigureAwait(false));
            if (themes.Entries.All(entry => entry.Kind == "theme")) return themes.Entries;
            throw new InvalidDataException("The theme list can only contain themes.");
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested
            && error is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException)
        {
            // Themes are optional. The add-ons and their updates must still load.
            System.Diagnostics.Trace.TraceWarning("Marketplace themes: {0}", error.Message);
            return [];
        }
    }
    internal async Task<string> DownloadPackAsync(MarketplaceEntry entry, string staging, CancellationToken cancellation)
    {
        new MarketplaceCatalog(1, [entry]).Validate();
        Directory.CreateDirectory(staging); GamePackDefinition.RejectLinks(staging, staging);
        byte[] bytes = await DownloadAsync(entry.ManifestPath, 128 * 1024, cancellation).ConfigureAwait(false);
        if (!Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(entry.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The package manifest changed. Refresh the marketplace before installing.");
        var manifest = JsonSerializer.Deserialize<GamePackManifest>(bytes, GamePackDefinition.Json)
            ?? throw new InvalidDataException("The package manifest is empty.");
        manifest.Validate();
        if (manifest.Id != entry.Id || manifest.Version != entry.Version || manifest.Name != entry.Name || manifest.License != entry.License)
            throw new InvalidDataException("The package does not match its listing.");
        if (entry.GameId != manifest.GameId || entry.GameName != manifest.GameName || entry.XboxTitleId != manifest.XboxTitleId
            || (entry.Kind == "training-plugin") != (manifest.TrainingAdapter != "none"))
            throw new InvalidDataException("The package capabilities or game do not match its listing.");
        if ((entry.Kind == "theme") != manifest.IsTheme) throw new InvalidDataException("The package type does not match its listing.");
        if (entry.NativeCode != (manifest.Runtime is not null)) throw new InvalidDataException("The package runtime does not match its listing.");
        string[] entryPrereqs = entry.Prerequisites ?? [];
        var manifestPrereqs = manifest.Prerequisites.IsDefault ? [] : manifest.Prerequisites.AsSpan();
        if (!manifestPrereqs.SequenceEqual(entryPrereqs))
            throw new InvalidDataException("The package prerequisites do not match its listing.");
        string prefix = entry.ManifestPath[..^"pack.json".Length];
        string library = SharedPoseStore.Library(staging, manifest);
        foreach (var asset in manifest.Assets)
        {
            cancellation.ThrowIfCancellationRequested();
            if (asset.Shared && SharedPoseStore.Verified(library, asset)) continue;
            string resource = asset.Shared ? "packages/" + SharedPoseStore.RelativePath(asset) : prefix + asset.Path;
            byte[] content = await DownloadAsync(resource, checked((int)asset.Bytes), cancellation).ConfigureAwait(false);
            if (content.LongLength != asset.Bytes || !Convert.ToHexStringLower(SHA256.HashData(content)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A downloaded package resource does not match its size or SHA-256.");
            if (asset.Shared)
            {
                using var stream = new MemoryStream(content, writable: false);
                SharedPoseStore.Install(library, asset, stream, cancellation);
                continue;
            }
            string destination = Path.Combine(staging, asset.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            GamePackDefinition.RejectLinks(staging, Path.GetDirectoryName(destination)!);
            await File.WriteAllBytesAsync(destination, content, cancellation).ConfigureAwait(false);
        }
        string path = Path.Combine(staging, "pack.json");
        await File.WriteAllBytesAsync(path, bytes, cancellation).ConfigureAwait(false);
        _ = GamePackDefinition.Read(path); // Includes sandbox compilation and declared-resource checks.
        return path;
    }
    internal async Task<byte[]> DownloadCoverAsync(MarketplaceEntry entry, CancellationToken cancellation)
    {
        new MarketplaceCatalog(1, [entry]).Validate();
        if (string.IsNullOrEmpty(entry.CoverPath) || string.IsNullOrEmpty(entry.CoverSha256))
            throw new InvalidDataException("No cover art is declared for this package.");
        byte[] bytes = await DownloadAsync(entry.CoverPath, 8 * 1024 * 1024, cancellation).ConfigureAwait(false);
        if (!Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(entry.CoverSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Downloaded cover art does not match its declared SHA-256.");
        return bytes;
    }
    private async Task<byte[]> DownloadAsync(string path, int limit, CancellationToken cancellation, string? apiUrl = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiUrl ?? ContentUrl + path));
        if (path is "catalog.json" or ThemesFile or ChangelogsFile)
        {
            request.Headers.UserAgent.ParseAdd("AccessRelayStudio-Windows-Updater/1");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true, MaxAge = TimeSpan.Zero };
            if (apiUrl is not null) request.Headers.Accept.ParseAdd("application/vnd.github.raw+json");
        }
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("The marketplace download exceeds its size limit.");
        await using var input = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16 * 1024]; int count;
        while ((count = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("The marketplace download exceeds its size limit.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
