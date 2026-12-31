using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using Microsoft.Windows.Storage.Pickers;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
    internal Action? CaptionsChanged { get; init; }
    private Captions? _captions;
    internal bool Captioning => _captions?.Enabled == true;
    internal void StopCaptions() => _captions?.Stop();


    private Captions CaptionService => _captions ??= new(this);

    private async Task ToggleCaptionsAsync()
    {
        try
        {
            var service = CaptionService;
            await service.Loaded;
            if (!_disposed) service.SetEnabled(!service.Enabled);
        }
        catch (Exception e) { _xboxPlayer?.ShowNotice(e.Message); }
    }

    internal async Task<object?> CaptionCommandAsync(string action, JsonElement args)
    {
        var service = CaptionService;
        await service.Loaded;
        ObjectDisposedException.ThrowIf(_disposed, this);
        return await service.CommandAsync(action, args);
    }

    // Stable owns the managed pipeline. Experimental projects immutable display
    // updates from a native document. Both paths reject stale generation changes.
    private sealed partial class Captions : ILiveCaptionPipeline, IDisposable
    {
        private readonly DesktopVisionService _host;
        private readonly CaptionFusion _fusion = new();
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
        private readonly string _root = DesktopEnvironment.DataDirectory("Captions") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Captions");
        private string SettingsPath => Path.Combine(_root, "settings.json");
        private string FriendsPath => Path.Combine(_root, "friends.dat");
        private Dictionary<string, CaptionFriend[]> _friends = [];
        private CaptionSettings _settings = new();
        private readonly CancellationTokenSource _closing = new();
        private LiveCaptionPipeline? _pipeline;
        private LiveCaption[] _visible = [];
        private CaptionVisualWorker? _visual;
        private int _generation;
        private long _previewUntil;
        private string _error = "", _lastStatus = "";
        private bool _saving;
        private string ModelKey => _settings.SpeakerModel is "" or "campplus" ? "campplus" : _settings.SpeakerModel;
        private string Status => _error.Length > 0 ? _error : _engineOn
            ? _nativeCaptions?.Running == true ? _nativeCaptions.Status : "Preparing captions"
            : _pipeline?.Status ?? "Off";
        private IEnumerable<LiveCaption> Lines => _nativeCaptions?.Lines ?? _fusion.Lines();
        public bool Enabled => _engineOn || _pipeline != null;
        public event Action<LiveCaption>? CaptionChanged;
        internal Task Loaded { get; }

        internal Captions(DesktopVisionService host)
        {
            _host = host;
            _timer = host._dispatcher!.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(125);
            _timer.Tick += (_, _) => Refresh();
            Loaded = LoadAsync();
        }

        private async Task LoadAsync()
        {
            try
            {
                if (File.Exists(SettingsPath))
                    _settings = (JsonSerializer.Deserialize<CaptionSettings>(await File.ReadAllTextAsync(SettingsPath), DesktopJson.Options) ?? new()).Checked();
            }
            catch (Exception) { _error = "Caption settings could not be read. Using defaults."; }
            if (!File.Exists(FriendsPath)) return;
            try
            {
                var bytes = CryptographicBuffer.CreateFromByteArray(await File.ReadAllBytesAsync(FriendsPath));
                var plain = await new DataProtectionProvider().UnprotectAsync(bytes);
                CryptographicBuffer.CopyToByteArray(plain, out var decoded);
                try { _friends = JsonSerializer.Deserialize<Dictionary<string, CaptionFriend[]>>(decoded) ?? []; }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(decoded); }
                if (!_host._disposed) Reset();
            }
            catch (Exception) { _error = "Saved voices could not be read for this Windows account."; _friends = []; }
        }

        private void Reset()
        {
            var pinned = _friends.GetValueOrDefault(ModelKey) ?? [];
            if (RustEngineCaptions.Experimental)
            {
                if (_nativeCaptions != null) _nativeCaptions.Reset(pinned);
                else if (pinned.Length > 0) _nativeCaptions = new(pinned);
            }
            else _fusion.Reset(pinned);
        }
        private async Task WriteAsync(string path, byte[] bytes)
        {
            Directory.CreateDirectory(_root);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, bytes);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }

        private async Task SaveFriendsAsync()
        {
            var next = new Dictionary<string, CaptionFriend[]>(_friends);
            if ((_nativeCaptions?.PinnedForStorage() ?? _fusion.Friends) is { Length: > 0 } pinned) next[ModelKey] = pinned;
            else next.Remove(ModelKey);
            if (next.Count == 0) File.Delete(FriendsPath);
            else
            {
                var plain = JsonSerializer.SerializeToUtf8Bytes(next);
                var encoded = CryptographicBuffer.CreateFromByteArray(plain);
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain);
                var encrypted = await new DataProtectionProvider("LOCAL=user").ProtectAsync(encoded);
                CryptographicBuffer.CopyToByteArray(encrypted, out var bytes);
                await WriteAsync(FriendsPath, bytes);
            }
            _friends = next;
        }

        internal void Stop()
        {
            _previewUntil = 0;
            if (Enabled) SetEnabled(false);
            else Refresh(true);
        }

        public void SetEnabled(bool enabled)
        {
            if (enabled == Enabled) return;
            int generation = ++_generation;
            if (RustEngineCaptions.Experimental)
            {
                SetEngineCaptions(enabled, generation);
                Refresh(true);
                return;
            }
            if (enabled)
            {
                var s = _settings;
                var models = CaptionModels.SpeechModels();
                if (!models.Any(m => s.SpeechModel == "" || m.Id == s.SpeechModel))
                    throw new InvalidOperationException("Choose an installed speech-to-text model in Live captions.");
                _error = "";
                if (s.Visual != "off")
                {
                    try { _visual = _host.StartCaptionVisuals(s.Visual, s.Region); }
                    catch (Exception) { _error = "The speaker indicator is unavailable. Audio recognition is still available."; }
                }
                void Post(Action update) => _host._dispatcher!.TryEnqueue(() =>
                {
                    if (!_host._disposed && generation == _generation && Enabled) update();
                });
                try
                {
                    _pipeline = new(s, _visual, (line, lit, vector, duration, snr, self) => Post(() =>
                    {
                        if (line.Text.Length == 0) _fusion.DiscardPartial(line.Id);
                        else if (_fusion.Accept(line, _settings, lit, vector, duration, snr, self) is { } resolved)
                            CaptionChanged?.Invoke(resolved);
                        Refresh(true);
                    }), message => Post(() => { _error = message; Refresh(true); }));
                }
                catch { _visual?.Dispose(); _visual = null; throw; }
                _timer.Start();
            }
            else
            {
                _pipeline?.Dispose();
                _pipeline = null;
                _visual = null;
                _error = "";
                foreach (var line in _fusion.Lines().Where(l => !l.Final).ToArray()) _fusion.DiscardPartial(line.Id);
            }
            Refresh(true);
        }

        public void Clear()
        {
            _previewUntil = 0;
            bool resume = Enabled;
            SetEnabled(false);
            Reset();
            Refresh(true);
            if (resume) SetEnabled(true);
        }

        private long _version;
        private void Refresh(bool changed = false)
        {
            var now = Stopwatch.GetTimestamp();
            if (_nativeCaptions != null) changed |= RefreshEngineCaptions(now, changed);
            bool preview = _previewUntil > now;
            if (!Enabled && !preview) _timer.Stop();
            if (changed || _visible.Any(l => Stopwatch.GetElapsedTime(l.UpdatedTicks, now).TotalSeconds >= _settings.Fade))
            {
                _visible = Enabled ? Lines.Where(l => Stopwatch.GetElapsedTime(l.UpdatedTicks, now).TotalSeconds < _settings.Fade)
                    .TakeLast(_settings.Lines).ToArray() : [];
            }
            if (changed || Status != _lastStatus)
            {
                _lastStatus = Status;
                _version++;
                _host.CaptionsChanged?.Invoke();
            }
            VisionCrop? region = preview ? _engineRegion ?? _visual?.Region ?? CaptionVisualWorker.RegionFor(_settings.Visual, _settings.Region) : null;
            try
            {
                _host._xboxPlayer?.PresentCaptions(_visible, region, _settings);
                _host._gameOverlay?.PresentCaptions(_visible, region, _settings);
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                _error = "Player overlay unavailable. The transcript is still active.";
            }
        }

        private object State() => new { game = _host._plugin?.Name, version = _version, settings = _settings, enabled = Enabled, status = Status,
            speakers = _nativeCaptions?.Speakers ?? _fusion.Speakers, lines = Lines.ToArray(),
            backend = _nativeCaptions?.Running == true ? "rust" : _pipeline != null ? "managed" : "off",
            queued = _nativeCaptions?.Queued ?? 0, dropped = _nativeCaptions?.Dropped ?? 0 };

        internal async Task<object?> CommandAsync(string action, JsonElement args)
        {
            if (action == "state") return State();
            if (action == "models") return new { speech = CaptionModels.SpeechModels(), speakers = CaptionModels.SpeakerModels() };
            if (_saving) throw new InvalidOperationException("Finish the current caption change first.");
            _saving = true;
            try
            {
                switch (action)
                {
                    case "enable": SetEnabled(args.Flag("enabled")); break;
                    case "clear": Clear(); break;
                    case "preview":
                        _previewUntil = args.Flag("show") ? Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency : 0;
                        _timer.Start();
                        break;
                    case "configure":
                        var s = args.Read<CaptionSettings>().Checked();
                        var old = _settings;
                        if (s == old) return State();
                        await WriteAsync(SettingsPath, JsonSerializer.SerializeToUtf8Bytes(s, DesktopJson.Options));
                        if (_host._disposed) return null;
                        bool restart = Enabled && (s.Loopback != old.Loopback || s.SpeechModel != old.SpeechModel
                            || s.Language != old.Language || s.SpeakerModel != old.SpeakerModel || s.Self != old.Self
                            || s.Recognition != old.Recognition || s.Visual != old.Visual || s.Region != old.Region);
                        if (restart) SetEnabled(false);
                        _settings = s;
                        if (s.SpeakerModel != old.SpeakerModel) Reset();
                        if (s.Visual == "off") _previewUntil = 0;
                        if (_pipeline != null) _pipeline.Options = s;
                        _nativeCaptions?.Configure(s);
                        if (restart) SetEnabled(true);
                        break;
                    case "import":
                        var picker = new FileOpenPicker(_host._owner);
                        picker.FileTypeFilter.Add(".onnx");
                        if (await picker.PickSingleFileAsync() is { } file)
                            return await CaptionModels.ImportSpeakerAsync(file.Path, args.Text("sha256"), args.Text("license"), _closing.Token);
                        return null;
                    case "export":
                        var save = new FileSavePicker(_host._owner) { SuggestedFileName = "Live captions" };
                        save.FileTypeChoices.Add("Transcript", [".txt"]);
                        if (await save.PickSaveFileAsync() is { } target)
                            await File.WriteAllLinesAsync(target.Path, Lines.Where(l => l.Final)
                                .Select(l => $"[{l.At:HH:mm:ss}] {l.Formatted}").ToArray());
                        break;
                    case "hide": case "rename": case "pin": case "merge":
                        bool dirty;
                        if (_nativeCaptions != null)
                            dirty = _nativeCaptions.Manage(action, args.Number("id"), args.Text("name"), args.Number("target"));
                        else
                        {
                            var before = _fusion.Friends;
                            _fusion.Manage(action, args.Number("id"), args.Text("name"), args.Number("target"));
                            dirty = !before.SequenceEqual(_fusion.Friends);
                        }
                        if (dirty)
                        {
                            try { await SaveFriendsAsync(); }
                            catch
                            {
                                if (!_host._disposed) Clear();
                                throw;
                            }
                        }
                        break;
                    default: throw new InvalidDataException("Unknown caption action.");
                }
                Refresh(true);
                return State();
            }
            finally { _saving = false; }
        }

        public void Dispose()
        {
            _timer.Stop();
            _closing.Cancel();
            _closing.Dispose();
            ++_generation;
            _preparing?.Cancel();
            _nativeCaptions?.Dispose();
            _nativeCaptions = null;
            _engineOn = false;
            _pipeline?.Dispose();
            _pipeline = null;
            _fusion.Reset([]);
        }
    }
}
