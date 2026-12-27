using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.UI;
using Microsoft.Windows.Storage.Pickers;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace AccessRelayStudio.Desktop;

/// <summary>PC games from folders the user added. Only the folder list is saved.</summary>
internal sealed class DesktopPcLibrary(WindowId owner, string? directory = null) : IDisposable
{
    private const int MaximumFolders = 32, MaximumIcons = 120, MaximumIconBytes = 256 * 1024;
    private readonly string _directory = directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Preferences");
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, string?> _icons = new(StringComparer.OrdinalIgnoreCase);
    private List<string>? _folders;
    private (string Path, bool Available, IReadOnlyList<PcGame> Games)[]? _scan;
    internal object? CachedLibrary { get; private set; }
    private string PathName => Path.Combine(_directory, "library-folders.json");

    internal async Task PreloadAsync()
    {
        try { await UseAsync(_ => false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Leave the cache empty so opening Library can retry and report the error there.
            Trace.TraceWarning("PC library preload failed: {0}", error.GetType().Name);
        }
    }

    internal async Task<object?> InvokeAsync(string action, JsonElement args)
    {
        if (action == "folderAdd")
        {
            var picked = await new FolderPicker(owner).PickSingleFolderAsync();
            if (picked is null) return null;
            return await UseAsync(folders =>
            {
                string path = PcGameScanner.Normalize(picked.Path);
                if (Path.GetPathRoot(path) is { } drive && string.Equals(PcGameScanner.Normalize(drive), path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Choose the folder that holds your games instead of a whole drive.");
                if (folders.Contains(path, StringComparer.OrdinalIgnoreCase)) return false;
                if (folders.Count >= MaximumFolders) throw new InvalidOperationException($"You can add up to {MaximumFolders} folders.");
                Save([.. folders, path]);
                return true;
            });
        }
        switch (action)
        {
            case "load": return await UseAsync(_ => args.Flag("refresh"));
            case "folderRemove":
                string removed = args.Text("path");
                return await UseAsync(folders =>
                {
                    var kept = folders.Where(path => !string.Equals(path, removed, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (kept.Count == folders.Count) return false;
                    Save(kept);
                    return true;
                });
            case "play": Play(args.Text("id")); return null;
            default: throw new InvalidOperationException("That library action is unavailable.");
        }
    }

    /// <summary>Runs one change at a time, rescans when it returns true, then describes the library.</summary>
    private async Task<object> UseAsync(Func<List<string>, bool> change)
    {
        await _gate.WaitAsync(_stop.Token);
        try
        {
            _folders ??= await Task.Run(Load, _stop.Token);
            if (!change(_folders) && CachedLibrary is { } cached) return cached;
            CachedLibrary = null;
            string[] folders = [.. _folders];
            string? epic = DesktopEnvironment.IsVerification ? null : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
            _scan = await Task.Run(() => folders.Select(path => (path, Directory.Exists(path)))
                .Select(item => (item.path, item.Item2, item.Item2 ? PcGameScanner.Scan(item.path, epic, _stop.Token) : [])).ToArray(), _stop.Token);
            var games = _scan.SelectMany(item => item.Games).DistinctBy(game => game.Id)
                .OrderBy(game => game.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            foreach (string program in games.Where(game => game.ImageUrl is null).Select(game => game.Program).OfType<string>().Take(MaximumIcons))
            {
                _stop.Token.ThrowIfCancellationRequested();
                if (!_icons.ContainsKey(program)) _icons[program] = await IconAsync(program);
            }
            return CachedLibrary = new
            {
                folders = _scan.Select(item => new { path = item.Path, available = item.Available, games = item.Games.Count }).ToArray(),
                games = games.Select(game => new
                {
                    id = game.Id, name = game.Name, store = game.Store, program = game.Store is null ? Path.GetFileName(game.Program) : null,
                    imageUrl = game.ImageUrl, iconUrl = game.Program is { } program ? _icons.GetValueOrDefault(program) : null
                }).ToArray()
            };
        }
        finally { _gate.Release(); }
    }

    private static async Task<string?> IconAsync(string program)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(program);
            using var icon = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 96);
            if (icon is null || icon.Size is 0 or > MaximumIconBytes || icon.ContentType is not ("image/png" or "image/bmp" or "image/jpeg")) return null;
            using var stream = icon.AsStreamForRead();
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            return $"data:{icon.ContentType};base64,{Convert.ToBase64String(copy.ToArray())}";
        }
        // A missing icon only leaves the placeholder on the card.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException) { return null; }
    }

    // The page sends only an ID. The program or launcher address always comes from the last scan.
    private void Play(string id)
    {
        var game = _scan?.SelectMany(item => item.Games).FirstOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException("Refresh your library and choose the game again.");
        if (DesktopEnvironment.IsVerification) throw new InvalidOperationException("Isolated verification does not start games.");
        if (game.Store is null && !File.Exists(game.Start)) throw new InvalidOperationException("That game was moved or removed. Refresh your library.");
        try
        {
            Process.Start(new ProcessStartInfo(game.Start)
            {
                UseShellExecute = true, WorkingDirectory = game.Store is null ? Path.GetDirectoryName(game.Start)! : ""
            })?.Dispose();
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { throw new InvalidOperationException("The game was not started because Windows permission was declined.", error); }
        catch (Exception error) when (error is Win32Exception or FileNotFoundException)
        {
            throw new InvalidOperationException(game.Store is null ? "Windows could not start that game."
                : $"Windows could not start that game. Check that {game.Store} is installed.", error);
        }
    }

    private List<string> Load()
    {
        try
        {
            if (!File.Exists(PathName) || new FileInfo(PathName).Length > 256 * 1024) return [];
            return (JsonSerializer.Deserialize<string[]>(File.ReadAllText(PathName)) ?? []).Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                .Select(PcGameScanner.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaximumFolders).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return []; }
    }

    private void Save(List<string> folders)
    {
        Directory.CreateDirectory(_directory);
        string temporary = Path.Combine(_directory, "library-folders-" + Guid.NewGuid().ToString("N") + ".tmp");
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(folders)); File.Move(temporary, PathName, overwrite: true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        _folders = folders;
    }

    public void Dispose() => _stop.Cancel();
}
