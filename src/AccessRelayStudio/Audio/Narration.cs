using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace EliteScriptStudio.Audio;

internal enum NarrationMode { Off, OnDemand, Ready }
internal enum NarrationCue { Focus, Status, Preview }

internal sealed record NarrationSettings(NarrationMode Mode = NarrationMode.Off, string Voice = "windows",
    int Volume = 70, int Rate = 0, bool ReadFocus = true, bool ReadStatus = true)
{
    [JsonIgnore] internal bool Neural => Voice is "kitten:jasper" or "kitten:luna" || ProfileId.HasValue;
    [JsonIgnore] internal Guid? ProfileId => Voice.StartsWith("pocket:profile:", StringComparison.Ordinal)
        && Guid.TryParseExact(Voice[15..], "N", out var id) && id != Guid.Empty ? id : null;

    internal void Validate()
    {
        if (!Enum.IsDefined(Mode) || Volume is < 1 or > 100 || Rate is < -5 or > 5)
            throw new InvalidDataException("Choose a supported narration mode, volume and speed.");
        if (Voice is null || Voice.Length > 160 || Voice.Any(char.IsControl) ||
            !(Voice == "windows" || Neural
              || (Voice.StartsWith("windows:", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(Voice[8..]))))
            throw new InvalidDataException("Select a narration voice.");
        if (Mode != NarrationMode.Off && !ReadFocus && !ReadStatus)
            throw new InvalidDataException("Select what to read, or turn Studio narration off.");
    }

    internal bool Allows(NarrationCue cue) => Mode != NarrationMode.Off && cue switch
    {
        NarrationCue.Focus => ReadFocus,
        NarrationCue.Status => ReadStatus,
        NarrationCue.Preview => true,
        _ => false
    };
}

internal sealed class NarrationStore(string directory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { Converters = { new JsonStringEnumConverter<NarrationMode>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) } };
    private readonly string _file = Path.Combine(directory, "narration.json");

    internal NarrationSettings Load()
    {
        if (!File.Exists(_file)) return new();
        try
        {
            using var file = File.Open(_file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > 4096) return new();
            var settings = JsonSerializer.Deserialize<NarrationSettings>(file, Json) ?? new();
            settings.Validate();
            return settings;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { return new(); }
    }

    internal void Save(NarrationSettings settings)
    {
        settings.Validate();
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"narration-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Json));
            File.Move(temporary, _file, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

// Both installed Windows voices and the optional neural pack produce 24 kHz
// mono, signed 16-bit PCM. No microphone or virtual output is part of this path.
internal interface INarrationVoice : IDisposable
{
    Task RenderAsync(string text, int rate, Action<byte[]> write, CancellationToken cancellation);
}

internal interface INarrationOutput : IDisposable
{
    void Write(byte[] samples);
    Task DrainAsync(CancellationToken cancellation);
}

internal sealed record NarrationStatus(string State, string? Error = null);

/// <summary>One owner for generation, playback and disposal. A focus move
/// replaces pending work. Off never starts a worker, timer or audio device.</summary>
internal sealed class NarrationSession : IAsyncDisposable
{
    private sealed record Request(long Version, NarrationSettings Settings, string? Text, NarrationCue Cue);
    private readonly object _gate = new();
    private readonly Func<NarrationSettings, CancellationToken, Task<INarrationVoice>> _open;
    private readonly Func<int, CancellationToken, INarrationOutput> _output;
    private readonly Func<bool> _screenReader;
    private readonly TimeSpan _idle;
    private readonly Channel<Request> _requests = Channel.CreateBounded<Request>(new BoundedChannelOptions(1)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private Task? _owner;
    private CancellationTokenSource? _current, _loading;
    private NarrationSettings _settings = new();
    private NarrationStatus _status = new("off");
    private long _version;
    private bool _paused, _closed;

    internal NarrationSession(Func<NarrationSettings, CancellationToken, Task<INarrationVoice>> open,
        Func<int, CancellationToken, INarrationOutput> output, Func<bool> screenReader, TimeSpan? idle = null)
    {
        _open = open; _output = output; _screenReader = screenReader;
        _idle = idle ?? TimeSpan.FromSeconds(30);
    }

    internal NarrationStatus Status { get { lock (_gate) return _status; } }

    internal void Configure(NarrationSettings settings, bool resume = false)
    {
        settings.Validate();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_loading != null && (settings.Voice != _settings.Voice || settings.Mode == NarrationMode.Off))
                _ = _loading.CancelAsync();
            _settings = settings;
            if (resume || settings.Mode == NarrationMode.Off) _paused = false;
            if (_paused) return;
            _status = new(settings.Mode switch
                { NarrationMode.Off => "off", NarrationMode.Ready => "loading", _ => "idle" });
            Queue(null, NarrationCue.Status);
        }
    }

    internal void Say(NarrationCue cue, string message)
    {
        lock (_gate)
        {
            if (_closed || _paused || !_settings.Allows(cue) || string.IsNullOrWhiteSpace(message)) return;
            // The bridge accepts short UI labels only. Never send markup or
            // unbounded content to an engine, even if a control is malformed.
            message = string.Join(" ", message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (message.Length > 180) message = message[..(char.IsHighSurrogate(message[179]) ? 179 : 180)];
            Queue(message, cue);
        }
    }

    internal void Interrupt(bool pause = false)
    {
        lock (_gate)
        {
            if (_closed || _settings.Mode == NarrationMode.Off || _paused || (!pause && _owner == null)) return;
            if (pause)
            {
                _paused = true;
                _status = new("paused");
                if (_loading != null) _ = _loading.CancelAsync();
            }
            Queue(null, NarrationCue.Status);
        }
    }

    private void Queue(string? text, NarrationCue cue)
    {
        _version++;
        if (_current != null) _ = _current.CancelAsync();
        var settings = _paused ? new NarrationSettings() : _settings;
        if (_owner == null && text == null && settings.Mode != NarrationMode.Ready) return;
        _owner ??= Task.Run(RunAsync);
        _requests.Writer.TryWrite(new(_version, settings, text, cue));
    }

    private void SetStatus(long version, string state, string? error = null)
    {
        lock (_gate) if (version == _version && !_closed) _status = new(state, error);
    }

    private async Task RunAsync()
    {
        INarrationVoice? voice = null;
        NarrationSettings? active = null;
        // Cache only small, completed focus phrases for the current loaded
        // voice. No files, reference audio or transient status text are retained.
        var cache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void Release()
        {
            try { voice?.Dispose(); }
            catch (Exception) { /* A failing provider cannot own future requests. */ }
            voice = null; active = null; cache.Clear();
        }

        try
        {
            long version = 0;
            while (true)
            {
                using var idle = active?.Mode == NarrationMode.OnDemand ? new CancellationTokenSource(_idle) : null;
                try
                {
                    if (!await _requests.Reader.WaitToReadAsync(idle?.Token ?? default).ConfigureAwait(false)) break;
                }
                catch (OperationCanceledException) when (idle?.IsCancellationRequested == true)
                {
                    Release();
                    SetStatus(version, "idle");
                    continue;
                }
                if (!_requests.Reader.TryRead(out var request)) continue;
                using var stop = new CancellationTokenSource();
                lock (_gate)
                {
                    if (_closed || request.Version != _version) continue;
                    version = request.Version;
                    _current = stop;
                }
                try
                {
                    var settings = request.Settings;
                    if (active?.Voice != settings.Voice || settings.Mode == NarrationMode.Off) Release();
                    if (settings.Mode == NarrationMode.Off) continue;
                    if (active != null)
                    {
                        if (active.Rate != settings.Rate) cache.Clear();
                        active = settings;
                    }
                    if (request.Cue != NarrationCue.Preview && _screenReader())
                    {
                        Release();
                        SetStatus(version, "screenReader");
                        continue;
                    }
                    if (request.Text == null && settings.Mode != NarrationMode.Ready)
                    {
                        SetStatus(version, voice == null ? "idle" : "ready");
                        continue;
                    }
                    var token = stop.Token;
                    if (voice == null)
                    {
                        SetStatus(version, "loading");
                        // Scanning can move many times during a cold launch.
                        // Keep the same load alive, but discard obsolete speech.
                        using var loading = new CancellationTokenSource();
                        lock (_gate)
                        {
                            token.ThrowIfCancellationRequested();
                            _loading = loading;
                        }
                        try
                        {
                            voice = await _open(settings, loading.Token).ConfigureAwait(false);
                            active = settings;
                        }
                        finally { lock (_gate) _loading = null; }
                    }
                    token.ThrowIfCancellationRequested();
                    if (request.Text is { } text)
                    {
                        SetStatus(version, "speaking");
                        using var output = _output(settings.Volume, token);
                        if (request.Cue == NarrationCue.Focus && cache.TryGetValue(text, out var saved)) output.Write(saved);
                        else
                        {
                            using var phrase = request.Cue == NarrationCue.Focus && text.Length <= 72 ? new MemoryStream() : null;
                            bool received = false;
                            await voice.RenderAsync(text, settings.Rate, block =>
                            {
                                token.ThrowIfCancellationRequested();
                                if (block.Length == 0) return;
                                received = true;
                                if (phrase is { Length: <= 144000 }) phrase.Write(block);
                                output.Write(block);
                            }, token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            if (!received) throw new InvalidDataException("The narration voice returned no audio.");
                            if (phrase is { Length: <= 144000 })
                            {
                                if (cache.Count >= 12) cache.Remove(cache.Keys.First());
                                cache[text] = phrase.ToArray();
                            }
                        }
                        await output.DrainAsync(token).ConfigureAwait(false);
                    }
                    SetStatus(version, "ready");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception e)
                {
                    Release();
                    SetStatus(version, "error", e is InvalidDataException ? e.Message :
                        "Studio could not play narration. Check your speakers and voice, then try Preview.");
                }
                finally { lock (_gate) _current = null; }
            }
        }
        finally { Release(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _closed = true; _version++;
            _requests.Writer.TryComplete();
            if (_current != null) _ = _current.CancelAsync();
            if (_loading != null) _ = _loading.CancelAsync();
            return new(_owner ?? Task.CompletedTask);
        }
    }
}
