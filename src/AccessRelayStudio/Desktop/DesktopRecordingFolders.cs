using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Vision;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.Storage.Pickers;

namespace AccessRelayStudio.Desktop;

/// <summary>The folders that finished recordings and diagnostics are moved to. Any folder Windows can write to works, including a network or cloud drive.</summary>
internal sealed class DesktopRecordingFolders : IAsyncDisposable
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(1);
    private readonly WindowId _owner;
    private readonly DesktopVisionService _vision;
    private readonly Func<bool> _playing;
    private readonly Action _changed;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private readonly RecordingMover _mover;
    private long _scannedAt;
    private bool _catalogRequested = true;
    private (string? Game, string? Diagnostics) _recording;
    private bool _scanning, _posting, _disposed;

    internal DesktopRecordingFolders(WindowId owner, DesktopVisionService vision, Func<bool> playing, Action changed)
    {
        _owner = owner; _vision = vision; _playing = playing; _changed = changed;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _mover = new(Path.Combine(DesktopEnvironment.DataDirectory("Preferences") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Preferences"), "recording-folders.json"), Changed);
        _vision.IsMoving = _mover.Holds;
        _timer = _dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    internal async Task<object?> InvokeAsync(string action, JsonElement args)
    {
        switch (action)
        {
            case "state": break;
            case "folder":
            {
                string kind = Kind(args);
                // Isolated test copies name the folder, because a script cannot use the Windows folder window.
                string? folder = DesktopEnvironment.IsVerification && args.Text("path") is { Length: > 0 } path ? path : (await new FolderPicker(_owner).PickSingleFolderAsync())?.Path;
                if (folder is null) return null;
                await Task.Run(() => DesktopVisionService.RequireSeparateFolder(folder, kind));
                _mover.SetFolder(kind, folder);
                _ = AddNewAsync();
                break;
            }
            case "folderClear": _mover.SetFolder(Kind(args), null); break;
            case "refresh": await AddNewAsync(); _catalogRequested = true; break;
            case "move":
            {
                string kind = Kind(args), id = args.Text("id");
                var recording = (await _vision.SavedRecordingsAsync(kind)).FirstOrDefault(item => item.Id == id)
                    ?? throw new InvalidOperationException("That recording is still being saved or is no longer on this PC.");
                _mover.Add(kind, recording);
                break;
            }
            case "moveStop": _mover.Stop(args.Text("id")); break;
            case "open":
            {
                string target = _mover.Target(args.Text("id"));
                if (!await Task.Run(() => Directory.Exists(target))) throw new InvalidOperationException("That recording is not available. Its drive may be disconnected, or it was moved or deleted.");
                await Windows.System.Launcher.LaunchFolderPathAsync(target);
                return null;
            }
            default: throw new InvalidOperationException("That recording action is unavailable.");
        }
        return State();
    }

    private static string Kind(JsonElement args) => args.Text("kind") is RecordingMover.Recordings or RecordingMover.Diagnostics ? args.Text("kind")
        : throw new InvalidDataException("Choose a recording.");

    private object State()
    {
        string? Location(string kind) => _mover.Folder(kind) is { } folder ? RecordingMover.Location(folder, kind) : null;
        return new
        {
            hold = _mover.Hold,
            folders = new { recordings = Location(RecordingMover.Recordings), diagnostics = Location(RecordingMover.Diagnostics) },
            moves = _mover.Moves.Select(move => new
            {
                move.Id, move.Kind, move.StartedUtc, move.Title, move.Source, move.Seconds, state = move.State.ToString().ToLowerInvariant(),
                move.Message, move.Target, move.OnThisPc, move.Bytes, move.Copied
            })
        };
    }

    private void Tick()
    {
        if (_disposed) return;
        // A large copy could disturb the game, and the chosen folder may upload what it receives.
        bool playing = _playing();
        _mover.SetHold(playing ? "Waiting until you stop playing." : null);
        var recording = _vision.ActiveRecordings;
        if (recording != _recording)
        {
            _recording = recording;
            _catalogRequested = true;
            _scannedAt = 0;
        }
        _vision.CatalogTick(playing, _catalogRequested);
        _catalogRequested = false;
        if (playing || _scannedAt != 0 && Stopwatch.GetElapsedTime(_scannedAt) <= ScanInterval) return;
        // Only a changed capture root or a recording transition requires rediscovering local candidates.
        _ = AddNewAsync(checkRoots: _scannedAt != 0);
    }

    private (long Game, long Diagnostics) _rootStamp;
    private async Task AddNewAsync(bool checkRoots = false)
    {
        if (_scanning) return;
        _scanning = true; _scannedAt = Stopwatch.GetTimestamp();
        try
        {
            var stamp = await Task.Run(DesktopVisionService.LocalRecordingStamp);
            if (checkRoots && stamp == _rootStamp) return;
            _rootStamp = stamp;
            foreach (string kind in new[] { RecordingMover.Recordings, RecordingMover.Diagnostics })
                if (_mover.Folder(kind) is not null) _mover.AddNew(kind, await _vision.SavedRecordingsAsync(kind));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.TraceWarning("Could not list recordings: {0}", error.GetType().Name); }
        finally { _scanning = false; }
    }

    // Moves report from their own thread, several times for one change.
    private void Changed()
    {
        if (_disposed || _posting) return;
        _posting = true;
        if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _posting = false;
            if (_disposed) return;
            _catalogRequested = true;
            _changed();
        })) _posting = false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        await _mover.DisposeAsync();
    }
}
