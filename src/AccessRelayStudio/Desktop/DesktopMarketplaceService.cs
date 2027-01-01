using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

internal interface IMarketplaceInstallation
{
    bool HasMarketplacePack(string id, string version, string hash);
    GamePackDefinition? InstalledMarketplacePack(string id);
    Task UninstallMarketplacePackAsync(GamePackDefinition pack, InstalledGamePlugins plugins, Action? requireIdle,
        CancellationToken cancellation);
    Task ImportMarketplacePackAsync(string path, MarketplaceEntry entry, InstalledGamePlugins plugins, Action? requireIdle,
        CancellationToken cancellation);
    Task RefreshInstalledPacksAsync(InstalledGamePlugins plugins, Action? requireIdle, CancellationToken cancellation,
        (string Id, string Version)? changed = null);
}

internal sealed class DesktopMarketplaceService(IMarketplaceInstallation controller, InstalledGamePlugins visionPlugins,
    Action? requirePluginIdle = null, bool offline = false, HttpClient? http = null, Func<uint, string?>? libraryCover = null) : IDisposable
{
    private readonly HttpClient _http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, (byte[] Bytes, string ContentType)> _covers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _taskGate = new();
    private MarketplaceCatalog? _catalog;
    private long _catalogAt;
    internal bool RefreshOnReturn => _catalog is not null && Environment.TickCount64 - _catalogAt >= 30_000;
    private bool _retryPending;
    private Task? _refreshTask;
    private CancellationTokenSource? _refreshCancellation;

    internal void CancelRefresh()
    {
        lock (_taskGate) _refreshCancellation?.Cancel();
    }
    private bool _installing;

    internal bool Busy => _installing || _refreshTask is { IsCompleted: false };

    private static bool IsUpdate(MarketplaceEntry entry, GamePackDefinition? installed) =>
        installed is not null && GamePackVersions.Order.Compare(entry.Version, installed.Manifest.Version) > 0;

    private static bool RequiresGameplayIdle(string gameId, string kind) =>
        gameId.Length > 0 || kind is "controller-profile" or "script" or "training-plugin";

    // Installed manifests have no catalog kind. Game-neutral scripts and controller
    // profiles lack a runtime, while audio, workspace and AI add-ons declare one.
    private static bool RequiresGameplayIdle(GamePackManifest manifest) =>
        manifest.GameId.Length > 0 || (manifest.Runtime is null && !manifest.IsTheme);

    internal object? UpdateSummary()
    {
        if (_catalog is null) return null;
        var offers = _catalog.Entries.Where(e => IsUpdate(e, controller.InstalledMarketplacePack(e.Id)))
            .OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();
        if (offers.Length == 0) return null;
        // Keep Home compact. Include the name only when it identifies the entire update.
        var key = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Concat(offers.Select(e => e.ManifestSha256)))));
        return new { count = offers.Length, key, name = offers.Length == 1 ? offers[0].Name : null };
    }

    internal string? InstalledGameCover(GamePackManifest manifest)
    {
        var titleId = manifest.XboxTitleId ?? _catalog?.Entries.FirstOrDefault(entry =>
            entry.Id == manifest.Id && entry.GameId == manifest.GameId)?.XboxTitleId;
        return titleId is uint id ? libraryCover?.Invoke(id) : null;
    }

    private string? CoverUrl(MarketplaceEntry entry, GamePackDefinition? installed)
    {
        if (entry.GameId.Length != 0)
        {
            var titleId = entry.XboxTitleId ?? installed?.Manifest.XboxTitleId;
            return titleId is uint id ? libraryCover?.Invoke(id) : null;
        }
        const string prefix = "https://media.accessrelay.test/marketplace/cover/";
        if (!string.IsNullOrEmpty(entry.CoverSha256) && _covers.ContainsKey(entry.CoverSha256))
            return prefix + entry.CoverSha256;
        return installed is not null && visionPlugins.HasCover(entry.Id, installed.Manifest.Version)
            ? prefix + entry.Id + "/" + installed.Manifest.Version : null;
    }

    internal object GetState() => new { repositoryUrl = MarketplaceClient.RepositoryUrl, loaded = _catalog is not null,
        retryPending = _retryPending,
        entries = (_catalog?.Entries ?? []).Select(entry =>
        {
            var installedPack = controller.InstalledMarketplacePack(entry.Id);
            bool installed = installedPack is not null;
            bool updateAvailable = IsUpdate(entry, installedPack);
            var changelog = (entry.Changelog ?? []).Select(note => new { version = note.Version, date = note.Date, notes = note.Notes }).ToArray();
            object[] updateChangelog = [];
            if (updateAvailable && installedPack is not null)
            {
                var range = (entry.Changelog ?? [])
                    .Where(note => GamePackVersions.Order.Compare(note.Version, installedPack.Manifest.Version) > 0
                        && GamePackVersions.Order.Compare(note.Version, entry.Version) <= 0)
                    .OrderByDescending(note => note.Version, GamePackVersions.Order)
                    .ToArray();
                if (range.Length == 0)
                    range = (entry.Changelog ?? []).Where(note => string.Equals(note.Version, entry.Version, StringComparison.Ordinal)).ToArray();
                updateChangelog = range.Select(note => (object)new { version = note.Version, date = note.Date, notes = note.Notes }).ToArray();
            }
            return new { entry.Id, entry.Name, entry.Description, entry.Author, entry.Version,
                entry.Kind, entry.GameId, entry.GameName, entry.License, entry.Tags, entry.NativeCode, entry.ManifestSha256,
                prerequisites = entry.Prerequisites ?? [],
                changelog, updateChangelog,
                installed, installedVersion = installedPack?.Manifest.Version, updateAvailable,
                coverUrl = CoverUrl(entry, installedPack),
                suppliesAudio = visionPlugins.AudioSources.Any(source => source.Id == entry.Id),
                trainingPluginId = entry.Kind == "training-plugin" && installed
                    ? visionPlugins.Plugins.FirstOrDefault(plugin => plugin.Id == entry.GameId)?.Id : null };
        }) };

    internal DesktopMedia? ReadCover(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;
        if (_covers.TryGetValue(relative, out var cached)) return new(cached.Bytes, cached.ContentType);
        string[] parts = relative.Split('/', 2);
        if (parts.Length == 2 && visionPlugins.ReadCoverByPackage(parts[0], parts[1]) is { } installed)
            return new(installed.Bytes, installed.ContentType);
        return null;
    }

    internal async Task CheckInstalledAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var pause = cancellation.Register(CancelRefresh);
        await RefreshAsync(checkInstalled: false);
    }

    private Task RefreshAsync(bool checkInstalled)
    {
        lock (_taskGate)
        {
            if (_installing) throw new InvalidOperationException("A marketplace installation is running.");
            if (_refreshTask is { IsCompleted: false }) return _refreshTask;
            return _refreshTask = RunRefreshTaskAsync(checkInstalled);
        }
    }

    internal async Task<object?> InvokeAsync(string action, JsonElement args)
    {
        if (action == "sourceOpen")
        {
            string id = args.Text("id"), requestedVersion = args.Text("version");
            var entry = _catalog?.Entries.FirstOrDefault(item => item.Id == id && (requestedVersion.Length == 0 || item.Version == requestedVersion));
            var url = entry is null ? MarketplaceClient.RepositoryUrl : MarketplaceClient.RepositoryUrl + "/tree/main/" + entry.ManifestPath[..^"pack.json".Length];
            await Windows.System.Launcher.LaunchUriAsync(new Uri(url)); return null;
        }
        if (action == "refresh")
        {
            await RefreshAsync(checkInstalled: true);
            return GetState();
        }
        if (action is not ("install" or "uninstall")) throw new InvalidDataException("Unknown marketplace action.");

        // A check can only discover updates. Installing always requires a separate, explicit selection.
        Task? pendingRefresh;
        lock (_taskGate)
        {
            pendingRefresh = _refreshTask is { IsCompleted: false } running ? running : null;
        }
        if (pendingRefresh is not null)
        {
            try { await pendingRefresh; } catch { /* explicit install proceeds cleanly */ }
        }

        lock (_taskGate)
        {
            if (_installing || _refreshTask is { IsCompleted: false })
                throw new InvalidOperationException("A marketplace operation is already running.");
            _installing = true;
        }
        try
        {
            string id = args.Text("id"), version = args.Text("version");
            if (action == "uninstall")
            {
                var pack = controller.InstalledMarketplacePack(id);
                if (pack is null || (version.Length > 0 && pack.Manifest.Version != version))
                    throw new InvalidOperationException("The installed add-on changed. Refresh Add-ons and try again.");
                Action? uninstallIdle = RequiresGameplayIdle(pack.Manifest) ? requirePluginIdle : null;
                uninstallIdle?.Invoke();
                await controller.UninstallMarketplacePackAsync(pack, visionPlugins, uninstallIdle, _stop.Token);
                return GetState();
            }
            var client = new MarketplaceClient(_http);
            var entry = _catalog?.Entries.FirstOrDefault(item => item.Id == id && item.Version == version)
                ?? throw new InvalidOperationException("Refresh the marketplace and choose a listed package.");
            if (!string.Equals(args.Text("manifestSha256"), entry.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The listing changed. Review the add-on and select it again.");
            var plan = MarketplaceCatalog.ResolveInstallOrder(_catalog!.Entries, entry);
            var missing = plan.Where(item => item.Id != entry.Id && controller.InstalledMarketplacePack(item.Id) is null).ToArray();
            if (missing.Length > 0)
            {
                var approved = new List<(string Id, string Version, string Sha)>();
                if (args.TryGetProperty("prerequisites", out var approvedProp) && approvedProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in approvedProp.EnumerateArray())
                        approved.Add((item.Text("id"), item.Text("version"), item.Text("manifestSha256")));
                }
                bool allApproved = missing.All(req => approved.Any(a =>
                    a.Id == req.Id && a.Version == req.Version &&
                    string.Equals(a.Sha, req.ManifestSha256, StringComparison.OrdinalIgnoreCase)));
                if (!allApproved)
                    throw new InvalidOperationException($"Review and confirm required add-ons before installing: {string.Join(", ", missing.Select(m => m.Name))}.");
                foreach (var req in missing)
                {
                    if (controller.InstalledMarketplacePack(req.Id) is null)
                    {
                        bool reqNeedsIdle = RequiresGameplayIdle(req.GameId, req.Kind);
                        await InstallEntryAsync(client, req, reqNeedsIdle ? requirePluginIdle : null, _stop.Token);
                    }
                }
            }
            var installed = controller.InstalledMarketplacePack(entry.Id);
            bool needsIdle = RequiresGameplayIdle(entry.GameId, entry.Kind)
                || (installed is not null && RequiresGameplayIdle(installed.Manifest));
            Action? installIdle = needsIdle ? requirePluginIdle : null;
            if (installed is not null && !IsUpdate(entry, installed)
                && !controller.HasMarketplacePack(entry.Id, entry.Version, entry.ManifestSha256))
                throw new InvalidOperationException("A newer or different package is already installed. Refresh Marketplace.");
            if (controller.HasMarketplacePack(entry.Id, entry.Version, entry.ManifestSha256))
            {
                installIdle?.Invoke();
                await controller.RefreshInstalledPacksAsync(visionPlugins, installIdle, _stop.Token, (entry.Id, entry.Version));
                if (controller.HasMarketplacePack(entry.Id, entry.Version, entry.ManifestSha256))
                    return GetState();
            }
            await InstallEntryAsync(client, entry, installIdle, _stop.Token);
            return GetState();
        }
        finally
        {
            lock (_taskGate) _installing = false;
        }
    }

    private async Task RunRefreshTaskAsync(bool checkInstalled)
    {
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _refreshCancellation = refresh;
        try
        {
            if (checkInstalled)
                await controller.RefreshInstalledPacksAsync(visionPlugins, requirePluginIdle, refresh.Token);
            refresh.Token.ThrowIfCancellationRequested();
            if (offline)
                throw new HttpRequestException("The marketplace is offline. Check your connection and try refreshing again.");
            var client = new MarketplaceClient(_http);
            var catalog = await client.ReadAsync(refresh.Token);
            refresh.Token.ThrowIfCancellationRequested();
            // A catalog can retain multiple versions. Only offer the newest per package.
            var latest = catalog with { Entries = catalog.Entries.GroupBy(e => e.Id)
                .Select(group => group.OrderByDescending(e => e.Version, GamePackVersions.Order).First()).ToArray() };
            await CacheCoversAsync(client, latest, refresh.Token);
            refresh.Token.ThrowIfCancellationRequested();
            _catalog = latest;
            _catalogAt = Environment.TickCount64;
            _retryPending = false;
        }
        catch
        {
            _retryPending = true;
            throw;
        }
        finally
        {
            lock (_taskGate) { _refreshTask = null; _refreshCancellation = null; }
        }
    }

    private async Task InstallEntryAsync(MarketplaceClient client, MarketplaceEntry entry, Action? idleCheck, CancellationToken cancellation)
    {
        idleCheck?.Invoke();
        // Hidden staging shares the installed library's model store and is never scanned as a package.
        string cache = Path.GetFullPath(visionPlugins.LibraryDirectory);
        string staging = Path.Combine(cache, ".download-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = await client.DownloadPackAsync(entry, staging, cancellation);
            cancellation.ThrowIfCancellationRequested();
            idleCheck?.Invoke();
            await controller.ImportMarketplacePackAsync(path, entry, visionPlugins, idleCheck, cancellation);
            if (visionPlugins.Errors.Length != 0) throw new InvalidOperationException(string.Join("\n", visionPlugins.Errors));
        }
        finally
        {
            if (staging.StartsWith(cache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Directory.Exists(staging))
            {
                GamePackDefinition.RejectLinks(cache, staging);
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    public void Dispose() { _stop.Cancel(); _http.Dispose(); }
    private async Task CacheCoversAsync(MarketplaceClient client, MarketplaceCatalog catalog, CancellationToken cancellation)
    {
        string coverDirectory = Path.GetFullPath(Path.Combine(StudioDataPaths.ExperimentalRoot ?? AppContext.BaseDirectory, "MarketplaceCache", "covers"));
        foreach (var entry in catalog.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry.GameId.Length != 0 || string.IsNullOrEmpty(entry.CoverPath) || string.IsNullOrEmpty(entry.CoverSha256)) continue;
            if (_covers.ContainsKey(entry.CoverSha256)) continue;
            try
            {
                string extension = Path.GetExtension(entry.CoverPath).ToLowerInvariant();
                string diskPath = Path.Combine(coverDirectory, entry.CoverSha256 + extension);
                byte[]? bytes = null;
                if (File.Exists(diskPath))
                {
                    byte[] existing = await File.ReadAllBytesAsync(diskPath, cancellation);
                    if (Convert.ToHexStringLower(SHA256.HashData(existing)).Equals(entry.CoverSha256, StringComparison.OrdinalIgnoreCase))
                        bytes = existing;
                }
                if (bytes is null)
                {
                    bytes = await client.DownloadCoverAsync(entry, cancellation);
                    Directory.CreateDirectory(coverDirectory);
                    await File.WriteAllBytesAsync(diskPath, bytes, cancellation);
                }
                _covers[entry.CoverSha256] = (bytes, InstalledGamePlugins.ContentTypeForImage(entry.CoverPath));
            }
            catch (OperationCanceledException) { break; }
            catch (Exception) { /* Cover art is optional visual enhancement; never block catalog loading. */ }
        }
    }
}
