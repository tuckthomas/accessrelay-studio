using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using EliteScriptStudio.Core;

namespace EliteScriptStudio.Desktop;

internal sealed class DesktopMarketplaceService(DesktopControllerService controller, InstalledGamePlugins visionPlugins, Action? requirePluginIdle = null) : IDisposable
{
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, (byte[] Bytes, string ContentType)> _covers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _taskGate = new();
    private MarketplaceCatalog? _catalog;
    private string? _statusMessage;
    private Task<bool>? _refreshTask;
    private CancellationTokenSource? _refreshCancellation;

    internal void CancelRefresh()
    {
        lock (_taskGate) _refreshCancellation?.Cancel();
    }
    private bool _installing;

    internal object GetState() => new { repositoryUrl = MarketplaceClient.RepositoryUrl, loaded = _catalog is not null, statusMessage = _statusMessage,
        entries = (_catalog?.Entries ?? []).Select(entry =>
        {
            bool exactInstalled = controller.HasMarketplacePack(entry.Id, entry.Version, entry.ManifestSha256);
            var installedPack = controller.InstalledMarketplacePack(entry.Id);
            bool installed = exactInstalled || installedPack is not null;
            bool updateAvailable = installedPack is not null && !exactInstalled && GamePackVersions.Order.Compare(entry.Version, installedPack.Manifest.Version) >= 0;
            string? coverKey = !string.IsNullOrEmpty(entry.CoverSha256) && _covers.ContainsKey(entry.CoverSha256)
                ? entry.CoverSha256
                : installed && visionPlugins.HasCover(entry.Id, installedPack?.Manifest.Version ?? entry.Version)
                    ? $"{entry.Id}/{installedPack?.Manifest.Version ?? entry.Version}" : null;
            return new { entry.Id, entry.Name, entry.Description, entry.Author, entry.Version,
                entry.Kind, entry.GameId, entry.License, entry.Tags, entry.NativeCode,
                installed, installedVersion = installedPack?.Manifest.Version, updateAvailable,
                coverUrl = coverKey is null ? null : "https://media.accessrelay.test/marketplace/cover/" + coverKey,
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

    internal async Task<bool> RefreshAndUpdateInstalledAsync()
    {
        if (_stop.IsCancellationRequested) return false;
        Task<bool> task;
        lock (_taskGate)
        {
            if (_installing) return false;
            task = _refreshTask is { IsCompleted: false } existing
                ? existing
                : (_refreshTask = RunRefreshTaskAsync());
        }
        try { return await task; }
        catch { return false; }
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
            Task<bool> task;
            lock (_taskGate)
            {
                if (_installing) throw new InvalidOperationException("A marketplace operation is already running.");
                task = _refreshTask is { IsCompleted: false } existing
                    ? existing
                    : (_refreshTask = RunRefreshTaskAsync(checkInstalled: true));
            }
            await task;
            return GetState();
        }
        if (action != "install") throw new InvalidDataException("Unknown marketplace action.");

        // If startup/mount refresh is currently running, wait for it so auto-update and explicit install never collide.
        Task<bool>? pendingRefresh;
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
            var client = new MarketplaceClient(_http);
            string id = args.Text("id"), version = args.Text("version");
            var entry = _catalog?.Entries.FirstOrDefault(item => item.Id == id && item.Version == version)
                ?? throw new InvalidOperationException("Refresh the marketplace and choose a listed package.");
            if (controller.HasMarketplacePack(entry.Id, entry.Version, entry.ManifestSha256))
            {
                requirePluginIdle?.Invoke();
                await controller.RefreshInstalledPacksAsync(visionPlugins, requirePluginIdle, _stop.Token, (entry.Id, entry.Version));
                if (controller.HasMarketplacePack(entry.Id, entry.Version, entry.ManifestSha256))
                    return GetState();
            }
            _statusMessage = null;
            await InstallEntryAsync(client, entry, _stop.Token);
            return GetState();
        }
        finally
        {
            lock (_taskGate) _installing = false;
        }
    }

    private async Task<bool> RunRefreshTaskAsync(bool checkInstalled = false)
    {
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _refreshCancellation = refresh;
        try
        {
            if (checkInstalled)
                await controller.RefreshInstalledPacksAsync(visionPlugins, requirePluginIdle, refresh.Token);
            refresh.Token.ThrowIfCancellationRequested();
            if (DesktopEnvironment.IsVerification && Environment.GetCommandLineArgs().Contains("--ui-offline", StringComparer.Ordinal))
                throw new HttpRequestException("The marketplace is offline. Check your connection and try refreshing again.");
            return await RefreshCoreAsync(new MarketplaceClient(_http), refresh.Token);
        }
        finally
        {
            lock (_taskGate) { _refreshTask = null; _refreshCancellation = null; }
        }
    }

    private async Task<bool> RefreshCoreAsync(MarketplaceClient client, CancellationToken cancellation)
    {
        var catalog = await client.ReadAsync(cancellation);
        cancellation.ThrowIfCancellationRequested();
        await CacheCoversAsync(client, catalog, cancellation);
        cancellation.ThrowIfCancellationRequested();
        _catalog = catalog;
        var updated = new List<string>();
        foreach (var entry in catalog.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            var installedPack = controller.InstalledMarketplacePack(entry.Id);
            if (installedPack is null) continue;
            if (controller.HasMarketplacePack(entry.Id, entry.Version, entry.ManifestSha256)) continue;
            if (GamePackVersions.Order.Compare(entry.Version, installedPack.Manifest.Version) < 0) continue;
            try
            {
                await InstallEntryAsync(client, entry, cancellation);
                updated.Add($"{entry.Name} ({entry.Version})");
            }
            catch (OperationCanceledException) { break; }
            catch (Exception) { /* Leave updateAvailable flagged so user can retry when idle. */ }
        }
        if (updated.Count != 0) _statusMessage = "Updated add-on: " + string.Join(", ", updated) + ".";
        return updated.Count != 0;
    }

    private async Task InstallEntryAsync(MarketplaceClient client, MarketplaceEntry entry, CancellationToken cancellation)
    {
        requirePluginIdle?.Invoke();
        string cache = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "MarketplaceCache"));
        string staging = Path.GetFullPath(Path.Combine(cache, Guid.NewGuid().ToString("N")));
        try
        {
            var path = await client.DownloadPackAsync(entry, staging, cancellation);
            cancellation.ThrowIfCancellationRequested();
            requirePluginIdle?.Invoke();
            await controller.ImportMarketplacePackAsync(path, entry, visionPlugins, requirePluginIdle, cancellation);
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
        string coverDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "MarketplaceCache", "covers"));
        foreach (var entry in catalog.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.CoverPath) || string.IsNullOrEmpty(entry.CoverSha256)) continue;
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
