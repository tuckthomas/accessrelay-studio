using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.Storage.Pickers;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVoiceService
{
    private readonly Soundboard _board = new(DesktopEnvironment.DataDirectory("Soundboard") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlaySignalStudio", "Soundboard"));
    private DispatcherQueueTimer? _boardTimer;
    private CancellationTokenSource? _boardStop;
    private Queue<Guid>? _scriptSounds;
    private Task _boardPlayback = Task.CompletedTask;
    private string _boardRoute = "headphones", _boardError = "";
    private string? _boardPlaying, _boardSource;
    private string? _boardDownloadTitle;
    private VoiceWaveform? _boardWave;
    private bool _hasPadBinding;

    private object BoardState()
    {
        try
        {
            return new
            {
                profiles = _board.Profiles, activeProfileId = _board.Active,
                sounds = _board.Sounds.Select(s => new { s.Id, s.Name, s.DurationMs, s.Binding, s.ProfileId, builtIn = s.Id == Soundboard.Duck }),
                bindings = Soundboard.Bindings.Keys, destination = _boardRoute, enabled = BoardEnabled,
                clip = _boardWave is null ? null : new { name = _boardDownloadTitle ?? Path.GetFileNameWithoutExtension(_boardSource),
                    durationMs = (int)_boardWave.Duration.TotalMilliseconds, waveform = _boardWave.Bins }
            };
        }
        catch (Exception e) { return new { error = e.Message }; }
    }

    private static Guid? BoardProfile(JsonElement args) => args.Text("boardProfileId") switch
    {
        "" => null,
        var value when Guid.TryParse(value, out var id) => id,
        _ => throw new InvalidDataException("Choose a soundboard profile.")
    };

    private async Task<object?> BoardAsync(string action, JsonElement args)
    {
        _boardError = "";
        switch (action)
        {
            case "soundProfileCreate":
            case "soundProfileSelect":
            case "soundProfileDelete":
            case "soundMove":
                if (action == "soundProfileCreate") _board.CreateProfile(args.Text("name"));
                else if (action == "soundProfileSelect") _board.SelectProfile(BoardProfile(args));
                else if (action == "soundProfileDelete") _board.DeleteProfile(args.Id());
                else _board.Move(args.Id(), BoardProfile(args));
                EnableBoard(_board.ResumeShortcuts);
                return new { activeProfileId = _board.Active };
            case "soundStop": StopBoard(); break;
            case "soundEnable":
                bool enabled = args.Flag("enabled");
                _board.SetShortcuts(enabled);
                EnableBoard(enabled);
                break;
            case "soundRoute":
                StopBoard(); _boardRoute = SpeechDestination(args); ConfigureEngineBoard(BoardEnabled); break;
            case "soundBind":
                string binding = args.Text("binding");
                _board.Bind(args.Id(), binding);
                EnableBoard(binding != "" || BoardEnabled);
                break;
            case "soundRemove":
                StopBoard(); _board.Remove(args.Id());
                if (_engineBoard is not null || BoardEnabled) EnableBoard(BoardEnabled);
                break;
            case "soundPlay": PlayBoard(_board.Find(args.Id())); break;
            case "soundFetch":
                return await SourceAsync(action, args);
            case "soundBrowse":
                RequireIdle();
                var picker = new FileOpenPicker(_owner) { SuggestedStartLocation = PickerLocationId.MusicLibrary };
                foreach (string extension in VoiceProfiles.ClipExtensions) picker.FileTypeFilter.Add(extension);
                if (await picker.PickSingleFileAsync() is not { } file) break;
                await LoadBoardClipAsync(file.Path);
                break;
            case "soundPreview":
            case "soundSave":
                RequireIdle();
                int start = args.Number("startMs"), end = args.Number("endMs");
                if (_boardSource is not { } path || _boardWave is null || start < 0 ||
                    end > _boardWave.Duration.TotalMilliseconds || end - start is < 100 or > 30000)
                    throw new InvalidDataException("Select 0.1 to 30 seconds.");
                var samples = await RunAsync("sound", "Preparing clip.", token => Task.Run(() =>
                    VoiceProfiles.ReadSelection(path, TimeSpan.FromMilliseconds(start), TimeSpan.FromMilliseconds(end),
                        VoiceSignal.SampleRate, token, soundboard: true), token));
                if (action == "soundPreview") { PlayBoard(null, samples); break; }
                _board.Add(ValidName(args.Text("name")), samples, _board.Active);
                ConfigureEngineBoard(BoardEnabled);
                goto case "soundClear";
            case "soundClear":
                StopBoard(); ClearBoardClip(); break;
            default: throw new InvalidDataException("Unknown soundboard action.");
        }
        return null;
    }

    private async Task LoadBoardClipAsync(string path, string? downloadTitle = null)
    {
        var wave = await RunAsync("analysis", "Reading audio.", token => VoiceProfiles.ReadWaveformAsync(path, token));
        if (wave.Duration.TotalMilliseconds is < 100 or > int.MaxValue)
            throw new InvalidDataException("Choose at least 0.1 seconds of audio.");
        ClearBoardClip();
        _boardSource = path;
        _boardDownloadTitle = downloadTitle;
        _boardWave = wave;
        SyncEngineBoard();
    }

    private void ClearBoardClip()
    {
        if (_boardDownloadTitle != null) _sourceFiles.Discard(_boardSource);
        _boardDownloadTitle = _boardSource = null;
        _boardWave = null;
        SyncEngineBoard();
    }

    internal void PlayScriptSound(Guid id)
    {
        if (_disposed) return;
        try
        {
            if (_scriptSounds is { } pending)
            {
                if (pending.Count < Soundboard.ScriptQueueLimit) pending.Enqueue(id);
                else _boardError = "The sound queue is full.";
                return;
            }
            Prepare();
            PlayBoard(_board.Find(id), scripted: true);
        }
        catch (Exception error) { _boardError = error.Message; }
    }

    private void StopBoard()
    {
        _engineBoard?.Stop();
        _scriptSounds = null;
        _boardStop?.Cancel();
        _boardPlaying = null;
    }

    private void PlayBoard(Soundboard.Sound? sound, float[]? preview = null, bool scripted = false)
    {
        string destination = preview is null ? _boardRoute : "headphones";
        if (SpeechActive) throw new InvalidOperationException("Stop text to speech before playing a sound.");
        RequireSpeechRoute(destination);
        if (_engineBoard is not null)
        {
            SyncEngineBoard();
            _engineBoard.Play(sound?.Id ?? Guid.Empty, preview, scripted);
            _boardError = "";
            return;
        }
        var audio = preview ?? _board.Read(sound!);
        StopBoard();
        var stop = _boardStop = new CancellationTokenSource();
        if (scripted) _scriptSounds = new();
        _boardPlaying = sound?.Name ?? "Preview";
        _boardError = "";
        _boardPlayback = SendBoardAsync(_boardPlayback, stop, audio, destination, _outputId);
    }

    private async Task SendBoardAsync(Task previous, CancellationTokenSource stop, float[] audio, string destination, string? output)
    {
        try
        {
            await previous;
            while (true)
            {
                stop.Token.ThrowIfCancellationRequested();
                await (destination switch
                {
                    "xbox" => SpeechPlayback.SendToXboxAsync(audio, _xbox, stop.Token),
                    "virtual" => SpeechPlayback.SendToVirtualMicAsync(audio, stop.Token),
                    _ => SpeechPlayback.PlayAsync(audio, output!, stop.Token)
                });
                // Only the current playback owns the queue. Load one clip at a time.
                if (_boardStop != stop || stop.IsCancellationRequested ||
                    _scriptSounds is null || !_scriptSounds.TryDequeue(out var id)) break;
                var next = _board.Find(id);
                audio = _board.Read(next);
                _boardPlaying = next.Name;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) { if (!stop.IsCancellationRequested) _boardError = e.Message; }
        finally
        {
            if (_boardStop == stop) { _scriptSounds = null; _boardStop = null; _boardPlaying = null; }
            stop.Dispose();
        }
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("xinput1_4.dll")] private static extern uint XInputGetState(uint index, out PadState state);
    [StructLayout(LayoutKind.Sequential)]
    private struct PadState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LX, LY, RX, RY;
    }

    private void EnableBoard(bool enabled)
    {
        if (_engineBoard is not null)
        {
            ConfigureEngineBoard(enabled);
            return;
        }
        _boardTimer?.Stop();
        _board.Reset();
        if (!enabled || !_board.Sounds.Any(s => s.Binding != "")) return;
        _hasPadBinding = _board.ActiveSounds.Any(s => Soundboard.Bindings.GetValueOrDefault(s.Binding) < 0);
        if (_boardTimer is null)
        {
            _boardTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _boardTimer.Interval = TimeSpan.FromMilliseconds(20);
            _boardTimer.Tick += (_, _) => PollBoard(false);
        }
        PollBoard(true);
        _boardTimer.Start();
    }

    private void PollBoard(bool prime)
    {
        if (_disposed) return;
        try
        {
            int buttons = 0;
            if (_hasPadBinding)
                for (uint i = 0; i < 4; i++)
                    if (XInputGetState(i, out var pad) == 0)
                        buttons |= (pad.Buttons & 0xf3ff) | (pad.LeftTrigger > 30 ? 1024 : 0) | (pad.RightTrigger > 30 ? 2048 : 0);
            var sound = _board.Pressed(key => GetAsyncKeyState(key) < 0, buttons);
            if (!prime && sound is not null && _boardWave is null && _operation is null)
            {
                Prepare();
                PlayBoard(sound);
            }
        }
        catch (Exception e) { _boardError = e.Message; }
    }
}
