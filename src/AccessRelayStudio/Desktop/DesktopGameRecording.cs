using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using Microsoft.Windows.Storage.Pickers;

namespace AccessRelayStudio.Desktop;

/// <summary>Whole-game recordings. They are separate from live view: stopping the preview, a shot or assistance never ends one.</summary>
internal sealed partial class DesktopVisionService
{
    private const int MaximumContextBytes = 16 * 1024;
    private static readonly string RecordingPreference = Path.Combine(DesktopEnvironment.DataDirectory("Preferences") ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Preferences"), "game-recording.json");
    private GameRecorder? _gameRecorder;
    private Task _gameRecordingClosed = Task.CompletedTask;
    private bool _gameRecordingStarting, _gameRecordingForDiagnostics;

    internal bool HasActiveGameRecording => _gameRecorder is { Status.IsFinished: false };
    /// <summary>Completes once the last recording is playable on disk.</summary>
    internal Task GameRecordingShutdown => _gameRecordingClosed;
    internal void StopGameRecording() => _gameRecorder?.Stop();

    private bool CanRecordGame => _direct ? _xbox is { Stopping: false, Peer: not null } : _selectedSourceId.Length != 0;

    private object GameRecordingSnapshot()
    {
        return new { available = CanRecordGame, starting = _gameRecordingStarting, forDiagnostics = _gameRecordingForDiagnostics, current = _gameRecorder?.Status };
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
                var picked = await new FolderPicker(_owner).PickSingleFolderAsync();
                if (picked is null) return null;
                await Task.Run(() => SaveRecordingRoot(picked.Path));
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
                if (_gameRecorder?.Status is { IsFinished: false } active && SamePath(active.Folder, folder))
                    throw new InvalidOperationException("Stop this recording before deleting it.");
                await Task.Run(() => DeleteRecording(folder));
                return await ListGameRecordingsAsync();
            }
            default: throw new InvalidOperationException("That recording action is unavailable.");
        }
    }

    private async Task StartGameRecordingAsync(JsonElement args, bool forDiagnostics)
    {
        if (_gameRecordingStarting || HasActiveGameRecording) throw new InvalidOperationException("A game recording is already running.");
        // Only what a plugin chooses to describe, such as the game mode. It is stored beside the video and never interpreted here.
        JsonElement? notes = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("context", out var given) && given.ValueKind == JsonValueKind.Object ? given.Clone() : null;
        if (notes is { } text && text.GetRawText().Length > MaximumContextBytes) throw new InvalidDataException("The recording description is too long.");
        var peer = _direct ? _xbox is { Stopping: false } connection && connection.Peer is { } live ? live
            : throw new InvalidOperationException("Connect to your Xbox before recording.") : null;
        var window = _direct ? null : SelectedSource();
        var profile = _profile?.ExportProfile();
        string title = SelectedSourceTitle;
        var context = new { profile, notes, titleId = peer?.Title?.Id };
        string? plugin = _plugin?.Id;
        var runtime = _runtime();
        var input = new GameInputLog();
        _gameRecordingStarting = true;
        try
        {
            var (recorder, video) = await Task.Run(() =>
            {
                string root = RecordingRoot();
                var capture = window is null ? null : WindowGameVideo.Open(window.Hwnd);
                try { return (new GameRecorder(root, new(title, capture?.Encoding ?? "copy", plugin, context), input), capture); }
                catch { capture?.Dispose(); throw; }
            });
            if (_disposed) { recorder.Stop(); video?.Dispose(); return; }
            _gameRecorder = recorder; _gameRecordingForDiagnostics = forDiagnostics;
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
                _dispatcher?.TryEnqueue(() => _xboxPlayer?.ShowNotice(recorder.Status.Message));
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

    private static string RecordingRoot()
    {
        try
        {
            if (File.Exists(RecordingPreference) && new FileInfo(RecordingPreference).Length < 4096)
            {
                using var saved = JsonDocument.Parse(File.ReadAllText(RecordingPreference));
                if (saved.RootElement.Text("folder") is { Length: > 0 } folder && Path.IsPathFullyQualified(folder)) return folder;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return DesktopEnvironment.DataDirectory("GameRecordings") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "AccessRelay Studio");
    }

    private static void SaveRecordingRoot(string folder)
    {
        folder = Path.GetFullPath(folder);
        // Find out now, not at tip-off, that a folder cannot be written.
        string probe = Path.Combine(folder, "accessrelay-" + Guid.NewGuid().ToString("N") + ".tmp");
        try { File.WriteAllBytes(probe, []); File.Delete(probe); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new InvalidOperationException("Studio cannot save to that folder. Choose another one.", error); }
        Directory.CreateDirectory(Path.GetDirectoryName(RecordingPreference)!);
        string temporary = RecordingPreference + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { folder }));
        File.Move(temporary, RecordingPreference, overwrite: true);
    }

    private static string RecordingFolder(string id)
    {
        if (!RecordingName().IsMatch(id)) throw new InvalidDataException("Choose a saved recording.");
        string folder = Path.Combine(RecordingRoot(), id);
        return Directory.Exists(folder) ? folder : throw new InvalidOperationException("That recording is no longer in this folder.");
    }

    private Task<object> ListGameRecordingsAsync()
    {
        var active = _gameRecorder?.Status is { IsFinished: false } running ? running : null;
        return Task.Run<object>(() =>
        {
            string root = RecordingRoot();
            var recordings = Directory.Exists(root) ? new DirectoryInfo(root).EnumerateDirectories("game-*")
                .Where(folder => RecordingName().IsMatch(folder.Name)).OrderByDescending(folder => folder.Name, StringComparer.Ordinal)
                .Select(folder =>
                {
                    var manifest = GameRecorder.ReadManifest(folder.FullName);
                    bool recording = active is not null && SamePath(active.Folder, folder.FullName);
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
