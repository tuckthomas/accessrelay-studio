using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using Microsoft.Windows.Storage.Pickers;

namespace AccessRelayStudio.Desktop;

/// <summary>Whole-game recordings. They are separate from live view: stopping the preview, a shot or assistance never ends one.</summary>
internal sealed partial class DesktopVisionService
{
    private const int MaximumContextBytes = 16 * 1024;
    private static readonly string RecordingPreference = PreferenceFile("game-recording.json"), DiagnosticPreference = PreferenceFile("diagnostic-recording.json");
    private GameRecorder? _gameRecorder;
    private Task _gameRecordingClosed = Task.CompletedTask;
    private bool _gameRecordingStarting, _gameRecordingForDiagnostics;

    private GameRecordingStatus? CurrentGameRecording => _nativeGame?.Status ?? _gameRecorder?.Status;
    internal bool HasActiveGameRecording => _gameRecordingStarting || CurrentGameRecording is { IsFinished: false };
    /// <summary>Completes once the last recording is playable on disk.</summary>
    internal Task GameRecordingShutdown => _gameRecordingClosed;
    internal void StopGameRecording()
    {
        _nativeGameOpening?.Cancel();
        _nativeGame?.Stop();
        _gameRecorder?.Stop();
    }
    internal bool Capturing => _session?.Status.Running == true;
    /// <summary>Whether a recording is being moved, or waits for it.</summary>
    internal Func<string, bool>? IsMoving { get; set; }
    private string? ActiveGameFolder => CurrentGameRecording is { IsFinished: false } game
        ? game.Folder : Volatile.Read(ref _nativeGameFolder);
    /// <summary>The folders that are being written now.</summary>
    internal (string? Game, string? Diagnostics) ActiveRecordings => (ActiveGameFolder,
        _session?.DiagnosticSnapshot is { IsFinalized: false } diagnostics ? diagnostics.DirectoryPath : null);

    private bool CanRecordGame => _direct ? _xbox is { Stopping: false, Peer: not null } : _selectedSourceId.Length != 0;

    private object GameRecordingSnapshot()
    {
        var current = CurrentGameRecording;
        return new { available = CanRecordGame || current?.IsRecording == true, starting = _gameRecordingStarting,
            forDiagnostics = _gameRecordingForDiagnostics, current, backend = _nativeGame != null ? "rust" : _gameRecorder != null ? "managed" : "off" };
    }

    private async Task<object?> InvokeGameRecordingAsync(string action, JsonElement args)
    {
        switch (action)
        {
            case "gameRecordStart": await StartGameRecordingAsync(args, forDiagnostics: false); return null;
            case "gameRecordStop": StopGameRecording(); return null;
            case "gameRecordList": return await ListGameRecordingsAsync();
            case "gameRecordFolder":
            {
                if (await PickFolderAsync(args) is not { } picked) return null;
                await Task.Run(() => SaveRoot(RecordingPreference, picked));
                return await ListGameRecordingsAsync();
            }
            case "gameRecordOpen":
            {
                string folder = args.Text("id") is { Length: > 0 } id ? RecordingFolder(id) : RecordingRoot();
                if (args.Text("id").Length == 0) Directory.CreateDirectory(folder);
                await Windows.System.Launcher.LaunchFolderPathAsync(folder);
                return null;
            }
            case "gameRecordDelete":
            {
                string folder = RecordingFolder(args.Text("id"));
                if (ActiveGameFolder is { } active && SamePath(active, folder))
                    throw new InvalidOperationException("Stop this recording before deleting it.");
                if (IsMoving?.Invoke(args.Text("id")) == true) throw new InvalidOperationException("This recording is being moved. Stop the move before deleting it.");
                await Task.Run(() => DeleteRecording(folder));
                await MarkCatalogDeletedAsync(args.Text("id"));
                return await ListGameRecordingsAsync();
            }
            case "diagnosticList": return await ListDiagnosticsAsync();
            case "diagnosticFolder":
            {
                if (await PickFolderAsync(args) is not { } picked) return null;
                await Task.Run(() => SaveRoot(DiagnosticPreference, picked));
                return await ListDiagnosticsAsync();
            }
            case "diagnosticOpen":
            {
                string folder = DiagnosticRoot();
                if (args.Text("id") is { Length: > 0 } id) folder = DiagnosticName().IsMatch(id) ? Path.Combine(folder, id) : throw new InvalidDataException("Choose a saved recording.");
                else Directory.CreateDirectory(folder);
                if (!Directory.Exists(folder)) throw new InvalidOperationException("That recording is no longer on this PC.");
                await Windows.System.Launcher.LaunchFolderPathAsync(folder);
                return null;
            }
            default: throw new InvalidOperationException("That recording action is unavailable.");
        }
    }

    private async Task StartGameRecordingAsync(JsonElement args, bool forDiagnostics, CancellationToken cancellation = default)
    {
        if (HasActiveGameRecording) throw new InvalidOperationException("A game recording is already running.");
        // Only what a plugin chooses to describe, such as the game mode. It is stored beside the video and never interpreted here.
        JsonElement? notes = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("context", out var given) && given.ValueKind == JsonValueKind.Object ? given.Clone() : null;
        if (notes is { } text && text.GetRawText().Length > MaximumContextBytes) throw new InvalidDataException("The recording description is too long.");
        var peer = _direct ? _xbox is { Stopping: false } connection && connection.Peer is { } live ? live
            : throw new InvalidOperationException("Connect to your Xbox before recording.") : null;
        var window = _direct ? null : SelectedSource();
        var profile = _profile?.ExportProfile();
        string title = SelectedSourceTitle;
        var context = new { profile, notes, titleId = peer?.Title?.Id, game = _plugin?.Name };
        string? plugin = _plugin?.Id;
        var runtime = _runtime();
        _gameRecordingStarting = true;
        try
        {
            if (runtime?.UsesNativeEngine == true)
            {
                if (peer != null && peer is not RustMediaPeer)
                    throw new InvalidOperationException("Connect a native Xbox stream before recording.");
                var source = new GameRecordingSource(title, window == null ? "copy" : "hardware-h264", plugin, context);
                await StartNativeGameAsync(runtime, peer as RustMediaPeer, window, source, forDiagnostics, cancellation);
                return;
            }
            if (AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool experimental) && experimental)
                throw new InvalidOperationException("Wait for the native recording engine to start.");
            var input = new GameInputLog();
            var (recorder, video) = await Task.Run(() =>
            {
                string root = RecordingRoot();
                var capture = window is null ? null : WindowGameVideo.Open(window.Hwnd);
                try { return (new GameRecorder(root, new(title, capture?.Encoding ?? "copy", plugin, context), input), capture); }
                catch { capture?.Dispose(); throw; }
            });
            if (_disposed) { recorder.Stop(); video?.Dispose(); return; }
            _gameRecorder = recorder; _gameRecordingForDiagnostics = forDiagnostics;
            CatalogChanged();
            try
            {
                if (peer is not null) peer.Record(recorder); else video!.Record(recorder);
                runtime?.AttachGameInputLog(input);
            }
            catch (Exception error) { recorder.SourceEnded(error.Message); }
            _gameRecordingClosed = Task.Run(async () =>
            {
                await recorder.Completion.ConfigureAwait(false);
                video?.Dispose(); peer?.StopRecording(recorder); runtime?.DetachGameInputLog(input);
                // Someone playing cannot see the Capture page, so say here how the recording ended.
                var ended = recorder.Status;
                ReportGameRecording(ended);
            });
        }
        finally { _gameRecordingStarting = false; }
    }

    /// <summary>The two switches in the player are independent, so turning one off never ends the other.</summary>
    private async Task SetPlayerRecordingAsync(string control, bool record)
    {
        if (control == PlayerRecordingControls.Game)
        {
            await InvokeAsync(record ? "gameRecordStart" : "gameRecordStop", default);
            return;
        }
        if (!record)
        {
            _gameRecordingForDiagnostics = false;
            await InvokeAsync("diagnosticStop", default);
            return;
        }
        // Clips come from live detection. It can run with assistance off.
        if (_session?.Status.Running != true && Volatile.Read(ref _busy) == 0)
            await InvokeAsync("start", JsonSerializer.SerializeToElement(new { loadModel = _profile?.CreateLivePredictor(_settings) is not null, armed = false }));
        await InvokeAsync("diagnosticStart", default);
    }

    [GeneratedRegex(@"\Agame-\d{8}-\d{6}-[0-9a-f]{6}\z")] private static partial Regex RecordingName();
    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static string PreferenceFile(string name) => Path.Combine(DesktopEnvironment.DataDirectory("Preferences") ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Preferences"), name);

    // Isolated test copies name the folder, because a script cannot use the Windows folder window.
    private async Task<string?> PickFolderAsync(JsonElement args) => DesktopEnvironment.IsVerification && args.Text("path") is { Length: > 0 } path ? path
        : (await new FolderPicker(_owner).PickSingleFolderAsync())?.Path;

    private static string RecordingRoot() => SavedRoot(RecordingPreference) ?? DesktopEnvironment.DataDirectory("GameRecordings") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "AccessRelay Studio");

    private static string? SavedRoot(string preference)
    {
        try
        {
            if (File.Exists(preference) && new FileInfo(preference).Length < 4096)
            {
                using var saved = JsonDocument.Parse(File.ReadAllText(preference));
                if (saved.RootElement.Text("folder") is { Length: > 0 } folder && Path.IsPathFullyQualified(folder)) return folder;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    private static void SaveRoot(string preference, string folder)
    {
        folder = Path.GetFullPath(folder);
        RequireWritable(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(preference)!);
        string temporary = preference + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { folder }));
        File.Move(temporary, preference, overwrite: true);
    }

    // Find out now, not at tip-off, that a folder cannot be written.
    private static void RequireWritable(string folder)
    {
        string probe = Path.Combine(folder, "accessrelay-" + Guid.NewGuid().ToString("N") + ".tmp");
        try { File.WriteAllBytes(probe, []); File.Delete(probe); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new InvalidOperationException("Studio cannot save to that folder. Choose another one.", error); }
    }

    /// <summary>Checks a folder that finished recordings are moved to.</summary>
    internal static void RequireSeparateFolder(string folder, string kind)
    {
        string own = Path.TrimEndingDirectorySeparator(Path.GetFullPath(kind == RecordingMover.Diagnostics ? DiagnosticRoot() : RecordingRoot())) + Path.DirectorySeparatorChar;
        if ((Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar).StartsWith(own, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Studio already records to that folder. Choose a different one to move recordings to.");
        RequireWritable(folder);
    }

    private static string RecordingFolder(string id)
    {
        if (!RecordingName().IsMatch(id)) throw new InvalidDataException("Choose a saved recording.");
        string folder = Path.Combine(RecordingRoot(), id);
        return Directory.Exists(folder) ? folder : throw new InvalidOperationException("That recording is no longer in this folder.");
    }

    private Task<object> ListGameRecordingsAsync()
    {
        var active = ActiveGameFolder;
        return Task.Run<object>(() =>
        {
            string root = RecordingRoot();
            var recordings = Directory.Exists(root) ? new DirectoryInfo(root).EnumerateDirectories("game-*")
                .Where(folder => RecordingName().IsMatch(folder.Name)).OrderByDescending(folder => folder.Name, StringComparer.Ordinal)
                .Select(folder =>
                {
                    var manifest = GameRecorder.ReadManifest(folder.FullName);
                    bool recording = active is not null && SamePath(active, folder.FullName);
                    return new
                    {
                        id = folder.Name, startedUtc = manifest?.StartedUtc ?? folder.CreationTimeUtc, source = manifest?.Source ?? "",
                        seconds = (manifest?.DurationMs ?? 0) / 1000, bytes = folder.EnumerateFiles().Sum(file => file.Length),
                        width = manifest?.Segments.LastOrDefault()?.Width ?? 0, height = manifest?.Segments.LastOrDefault()?.Height ?? 0,
                        missedFrames = manifest?.MissedFrames ?? 0, recording, interrupted = !recording && manifest?.Finished != true
                    };
                }).ToArray() : [];
            long? free = null;
            try { free = GameRecorder.FreeBytes(root); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
            return new { folder = root, freeBytes = free, reservedBytes = GameRecorder.ReservedDiskBytes, totalBytes = recordings.Sum(item => item.bytes), recordings };
        });
    }

    private static string DiagnosticRoot() => SavedRoot(DiagnosticPreference) ?? DesktopEnvironment.DataDirectory("VisionDiagnostics")
        ?? Path.Combine(AppContext.BaseDirectory, "Diagnostics", "VisionRecordings");
    [GeneratedRegex(@"\Adiagnostic-\d{8}-\d{6}-[0-9a-f]{8}\z")] private static partial Regex DiagnosticName();
    private sealed record DiagnosticSummary(string Folder, string Id, DateTimeOffset StartedUtc, string? PluginId, string Game, string Source, int Shots, bool Finished, long Bytes);

    private static DiagnosticSummary ReadDiagnostic(DirectoryInfo folder)
    {
        DateTimeOffset started = folder.CreationTimeUtc;
        string game = "", source = ""; string? plugin = null; int shots = 0; bool finished = false;
        try
        {
            var manifest = new FileInfo(Path.Combine(folder.FullName, "diagnostic.json"));
            if (manifest.Exists && manifest.Length < 64 * 1024 * 1024)
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(manifest.FullName));
                var root = document.RootElement;
                if (root.TryGetProperty("createdAtUtc", out var created) && created.TryGetDateTimeOffset(out var given)) started = given;
                finished = root.Flag("finalized");
                if (root.TryGetProperty("clips", out var clips) && clips.ValueKind == JsonValueKind.Array) shots = clips.GetArrayLength();
                if (root.TryGetProperty("context", out var context) && context.ValueKind == JsonValueKind.Object
                    && context.TryGetProperty("selection", out var selection) && selection.ValueKind == JsonValueKind.Object)
                { plugin = selection.Text("pluginId"); game = selection.Text("game"); source = selection.Text("source"); }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        return new(folder.FullName, folder.Name, started, plugin, game, source, shots, finished, folder.EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length));
    }

    private static IEnumerable<DirectoryInfo> DiagnosticFolders() => Directory.Exists(DiagnosticRoot())
        ? new DirectoryInfo(DiagnosticRoot()).EnumerateDirectories("diagnostic-*").Where(folder => DiagnosticName().IsMatch(folder.Name)).OrderByDescending(folder => folder.Name, StringComparer.Ordinal) : [];

    private Task<object> ListDiagnosticsAsync()
    {
        string? active = ActiveRecordings.Diagnostics;
        return Task.Run<object>(() =>
        {
            string root = DiagnosticRoot();
            var recordings = DiagnosticFolders().Select(ReadDiagnostic).Select(item => new
            {
                id = item.Id, startedUtc = item.StartedUtc, source = item.Source, shots = item.Shots, bytes = item.Bytes,
                recording = active is not null && SamePath(active, item.Folder)
            }).ToArray();
            long? free = null;
            try { free = GameRecorder.FreeBytes(root); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
            return new { folder = root, freeBytes = free, totalBytes = recordings.Sum(item => item.bytes), recordings };
        });
    }

    /// <summary>Recordings that are complete, or were cut off some time ago. One that is still being written is left out.</summary>
    internal Task<SavedRecording[]> SavedRecordingsAsync(string kind)
    {
        var (game, diagnostics) = ActiveRecordings;
        var names = _plugins().ToDictionary(plugin => plugin.Id, plugin => plugin.Name);
        string Title(string saved, string? plugin) => saved.Length > 0 ? saved : plugin is not null && names.TryGetValue(plugin, out string? name) ? name : "";
        // The program that writes these files may be another copy of Studio, or have only just stopped.
        static bool Settled(DirectoryInfo folder) => DateTime.UtcNow - folder.LastWriteTimeUtc > TimeSpan.FromMinutes(2)
            && folder.EnumerateFiles().All(file => DateTime.UtcNow - file.LastWriteTimeUtc > TimeSpan.FromMinutes(2));
        return Task.Run(() =>
        {
            if (kind == RecordingMover.Diagnostics) return DiagnosticFolders().Where(folder => diagnostics is null || !SamePath(diagnostics, folder.FullName))
                .Select(folder => (folder, item: ReadDiagnostic(folder))).Where(pair => pair.item.Finished || Settled(pair.folder))
                .Select(pair => new SavedRecording(pair.item.Id, pair.item.Folder, pair.item.StartedUtc, Title(pair.item.Game, pair.item.PluginId), pair.item.Source, 0)).ToArray();
            string root = RecordingRoot();
            return !Directory.Exists(root) ? [] : new DirectoryInfo(root).EnumerateDirectories("game-*")
                .Where(folder => RecordingName().IsMatch(folder.Name) && (game is null || !SamePath(game, folder.FullName)))
                .Select(folder => (folder, manifest: GameRecorder.ReadManifest(folder.FullName))).Where(pair => pair.manifest?.Finished == true || Settled(pair.folder))
                .Select(pair => new SavedRecording(pair.folder.Name, pair.folder.FullName, pair.manifest?.StartedUtc ?? pair.folder.CreationTimeUtc,
                    Title(pair.manifest?.Context?.Text("game") ?? "", pair.manifest?.PluginId), pair.manifest?.Source ?? "", (pair.manifest?.DurationMs ?? 0) / 1000)).ToArray();
        });
    }

    // Remove only what a recording writes. Anything else someone put there keeps the folder.
    private static void DeleteRecording(string folder)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(folder))
                if (Path.GetFileName(file) is GameRecorder.ManifestName or GameRecorder.FramesName or GameRecorder.InputName or GameRecorder.ManifestName + ".tmp" ||
                    RecordingVideo().IsMatch(Path.GetFileName(file))) File.Delete(file);
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new InvalidOperationException("Part of this recording is in use. Close the video and try again.", error); }
    }
    [GeneratedRegex(@"\Agame(-\d+)?\.mp4\z")] private static partial Regex RecordingVideo();
}
