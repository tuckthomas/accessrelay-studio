using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

/// <summary>Configuration and completed results only. Live samples stay inside the engine.</summary>
internal static partial class RustEngineSpeech
{
    internal static bool Enabled => AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool experimental) && experimental;
    internal static string Host => Path.Combine(AppContext.BaseDirectory, "accessrelay_speech_host.exe");

    internal static object? Model(VoiceModelOption model, VoiceProfile? profile)
    {
        if (!model.UsesReference) return null;
        if (!model.IsAvailable) throw new InvalidOperationException("The selected AI model package is missing.");
        string? reference = model.Source(profile);
        if (string.IsNullOrWhiteSpace(reference) || (model.Trainer is null ? !File.Exists(reference) : !Directory.Exists(reference)))
            throw new InvalidOperationException("The saved reference clip or trained voice is missing.");
        var start = model.HostCommand(Path.GetFullPath(reference));
        if (model.Download is not null) start.FileName = Host;
        return new { launch = Launch(start), primeMs = model.OutputPrimeMilliseconds };
    }

    private static object Launch(ProcessStartInfo start) => new
    {
        path = Path.GetFullPath(start.FileName),
        cwd = Path.GetFullPath(start.WorkingDirectory),
        args = start.ArgumentList.ToArray()
    };
}

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_voice_commands_v1(ulong id, ulong owner, in byte data, nuint length);
    [LibraryImport(Library)]
    internal static partial int ar_voice_status_v1(ulong ticket, ref byte data, nuint size, out nuint written);
    [LibraryImport(Library)]
    internal static partial int ar_voice_stop_v1(ulong ticket);
}

internal static partial class RustEngineSpeech
{
    internal sealed record CommandState(VoiceRecognitionStatus Recognition, VoiceCommandOutputStatus? Output,
        AcousticTemplate? Learned, bool Done);

    internal sealed class Listener : IDisposable
    {
        private readonly ulong _id, _owner, _ticket = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray()) | 1UL;
        private readonly byte[] _settings;
        private readonly bool _learning;
        private int _active;
        internal Task Retirement { get; private set; } = Task.CompletedTask;

        internal Listener(RustEngineSession? session, string device, VoiceCommandSettings settings, long generation, bool learning)
        {
            settings.Validate();
            VoiceSession.ValidateDevice(device, capture: true);
            int language = 0;
            if (!learning && settings.Bindings.Any(binding => binding.Phrase.Length != 0))
            {
                var recognizer = VoiceCommandSession.Engines().FirstOrDefault(engine => engine.Id == settings.RecognizerId)
                    ?? throw new InvalidOperationException("Choose an installed Windows desktop speech recognizer for phrase commands.");
                language = CultureInfo.GetCultureInfo(recognizer.Culture).LCID & 0xffff;
            }
            _id = session?.NativeId ?? 0;
            _owner = session?.Generation ?? 0;
            _learning = learning;
            _settings = JsonSerializer.SerializeToUtf8Bytes(new { ticket = _ticket, device, settings, generation, learning, language },
                JsonSerializerOptions.Web);
        }

        internal void Start()
        {
            ThrowIfFailed(ar_voice_commands_v1(_id, _owner, in _settings[0], (nuint)_settings.Length), nameof(ar_voice_commands_v1));
            Array.Clear(_settings);
            Volatile.Write(ref _active, 1);
        }

        internal CommandState Read()
        {
            int capacity = _learning ? 64 * 1024 : 8192;
            var bytes = ArrayPool<byte>.Shared.Rent(capacity);
            try
            {
                ThrowIfFailed(ar_voice_status_v1(_ticket, ref bytes[0], (nuint)capacity, out nuint count), nameof(ar_voice_status_v1));
                return JsonSerializer.Deserialize<CommandState>(bytes.AsSpan(0, checked((int)count)), JsonSerializerOptions.Web)
                    ?? throw new InvalidDataException("No voice recognition status.");
            }
            finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
        }

        // Only during recognizer startup and one-shot learning. Live command capture,
        // recognition, stale handling and output continue without a managed timer.
        internal async Task<AcousticTemplate?> WaitAsync(bool learning, CancellationToken token, Func<bool>? current = null)
        {
            long start = Stopwatch.GetTimestamp();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (current?.Invoke() == false) throw new InvalidOperationException("Controller setup changed during recording. Template discarded.");
                var state = Read();
                if (learning && state.Learned is { } template) { template.Validate(); return template; }
                if (!state.Recognition.Running || state.Recognition.Error is not null)
                    throw new InvalidOperationException(state.Recognition.Error ?? state.Recognition.Message);
                if (!learning && state.Recognition.Ready) return null;
                if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(10))
                    throw new TimeoutException("The local speech recognizer did not finish in time.");
                await Task.Delay(40, token).ConfigureAwait(false);
            }
        }

        private async Task RetireAsync()
        {
            // The native worker owns its process and microphone until teardown finishes.
            for (int i = 0; i < 50; i++)
            {
                await Task.Delay(25).ConfigureAwait(false);
                try { if (Read().Done) return; }
                catch (InvalidOperationException) { return; } // A newer listener replaced this ticket.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _active, 0) == 0) return;
            _ = ar_voice_stop_v1(_ticket);
            Retirement = RetireAsync();
        }
    }
}

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_board_config_v1(ulong ticket, in byte data, nuint length);
    [LibraryImport(Library)]
    internal static partial int ar_board_action_v1(ulong ticket, uint action, uint flags, in byte id, in float pcm, nuint count);
    [LibraryImport(Library)]
    internal static partial int ar_board_status_v1(ulong ticket, ref byte data, nuint size, out nuint written);
}

internal static partial class RustEngineSpeech
{
    internal sealed record BoardStatus(bool Enabled, bool Busy, string? Playing, string Error);

    internal sealed class Board : IDisposable
    {
        private readonly ulong _ticket = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray()) | 1UL;
        private bool _configured;
        private uint _flags = uint.MaxValue;
        internal bool Enabled { get; private set; }

        internal void Configure(object catalog, bool enabled)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(catalog, JsonSerializerOptions.Web);
            ThrowIfFailed(ar_board_config_v1(_ticket, in data[0], (nuint)data.Length), nameof(ar_board_config_v1));
            _configured = true;
            Enabled = enabled;
        }

        private void Action(uint action, uint flags = 0, Guid id = default, float[]? preview = null)
        {
            if (!_configured) return;
            Span<byte> bytes = stackalloc byte[16];
            id.TryWriteBytes(bytes, bigEndian: true, out _);
            float silent = 0;
            ref float pcm = ref (preview is { Length: > 0 } ? ref preview[0] : ref silent);
            ThrowIfFailed(ar_board_action_v1(_ticket, action, flags, in bytes[0], in pcm,
                (nuint)(preview?.Length ?? 0)), nameof(ar_board_action_v1));
        }

        internal void SetBusy(bool ignoreKeys, bool blocked)
        {
            uint flags = (ignoreKeys ? 1u : 0u) | (blocked ? 2u : 0u);
            if (flags == _flags || !_configured) return;
            Action(0, flags);
            _flags = flags;
        }

        internal BoardStatus? Status()
        {
            if (!_configured) return null;
            var data = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                ThrowIfFailed(ar_board_status_v1(_ticket, ref data[0], 8192, out nuint count), nameof(ar_board_status_v1));
                return JsonSerializer.Deserialize<BoardStatus>(data.AsSpan(0, checked((int)count)), JsonSerializerOptions.Web);
            }
            finally { ArrayPool<byte>.Shared.Return(data); }
        }

        internal void Play(Guid id, float[]? preview, bool scripted) =>
            Action(preview is not null ? 5u : scripted ? 4u : 3u, id: id, preview: preview);

        internal void Stop() => Action(1);
        public void Dispose() { Action(2); _configured = Enabled = false; }
    }
}

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_speech_start_v1(ulong owner, ulong ticket, in byte data, nuint length, in float pcm, nuint count);
    [LibraryImport(Library)]
    internal static partial int ar_speech_wait_v1(ulong owner, ulong ticket);
    [LibraryImport(Library)]
    internal static partial int ar_speech_control_v1(ulong owner, ulong ticket, uint code);
    [LibraryImport(Library)]
    internal static partial int ar_speech_read_v1(ulong owner, out uint stage, ref float output, nuint capacity, out nuint count);
}

internal static partial class RustEngineSpeech
{
    internal sealed class Speaker : IDisposable
    {
        private readonly ulong _owner = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray()) | 1UL;
        private readonly object _gate = new();
        private bool _disposed;

        internal Task SayAsync(ProcessStartInfo model, string text, string destination, string? output, CancellationToken token)
        {
            model.FileName = Host;
            return PlayAsync(new { mode = "speak", launch = Launch(model), text, destination, output = output ?? "" }, null, token);
        }

        internal Task SendAsync(float[]? samples, string destination, string? output, CancellationToken token) =>
            PlayAsync(new { mode = samples is null ? "replay" : "samples", destination, output = output ?? "" }, samples, token);

        private Task PlayAsync(object config, float[]? samples, CancellationToken token)
        {
            // RunSpeech already dispatches this hand-off away from the UI thread.
            ulong ticket = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray()) | 1UL;
            var data = JsonSerializer.SerializeToUtf8Bytes(config, JsonSerializerOptions.Web);
            float zero = 0;
            ref float first = ref (samples is { Length: > 0 } ? ref samples[0] : ref zero);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                token.ThrowIfCancellationRequested();
                ThrowIfFailed(ar_speech_start_v1(_owner, ticket, in data[0], (nuint)data.Length, in first, (nuint)(samples?.Length ?? 0)),
                    nameof(ar_speech_start_v1));
            }
            using var cancel = token.Register(() => ar_speech_control_v1(_owner, ticket, 1));
            int status = ar_speech_wait_v1(_owner, ticket);
            token.ThrowIfCancellationRequested();
            ThrowIfFailed(status, nameof(ar_speech_wait_v1));
            return Task.CompletedTask;
        }

        internal (string? Stage, int Samples) Status()
        {
            float unused = 0;
            ThrowIfFailed(ar_speech_read_v1(_owner, out uint stage, ref unused, 0, out nuint count), nameof(ar_speech_read_v1));
            return (stage switch { 1 => "loading", 2 => "generating", 3 => "speaking", _ => null }, checked((int)count));
        }

        internal float[] Snapshot()
        {
            int count = Status().Samples;
            if (count <= 0) throw new InvalidOperationException("Speak a message first.");
            var audio = GC.AllocateUninitializedArray<float>(count);
            ThrowIfFailed(ar_speech_read_v1(_owner, out _, ref audio[0], (nuint)count, out _), nameof(ar_speech_read_v1));
            return audio;
        }

        internal void Unload() => _ = ar_speech_control_v1(_owner, 0, 2);

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _ = ar_speech_control_v1(_owner, 0, 3);
            }
        }
    }
}

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_narration_setup_v1(ulong owner, in byte data, nuint length);
    [LibraryImport(Library)]
    internal static partial int ar_narration_request_v1(ulong owner, uint cue, in byte data, nuint length);
    [LibraryImport(Library)]
    internal static partial int ar_narration_status_v1(ulong owner, ref byte data, nuint capacity, out nuint length);
}

internal static partial class RustEngineSpeech
{
    internal sealed class Narrator(string profileDirectory) : IAsyncDisposable
    {
        private readonly ulong _owner = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray()) | 1UL;
        private int _closed;

        internal NarrationStatus Status
        {
            get
            {
                var data = ArrayPool<byte>.Shared.Rent(4096);
                try
                {
                    ThrowIfFailed(ar_narration_status_v1(_owner, ref data[0], 4096, out nuint length), nameof(ar_narration_status_v1));
                    return JsonSerializer.Deserialize<NarrationStatus>(data.AsSpan(0, checked((int)length)), JsonSerializerOptions.Web)
                        ?? new("off");
                }
                finally { ArrayPool<byte>.Shared.Return(data); }
            }
        }

        internal void Configure(NarrationSettings settings, bool resume)
        {
            settings.Validate();
            var data = JsonSerializer.SerializeToUtf8Bytes(new
            {
                settings.Mode, settings.Voice, settings.Rate, settings.Volume, settings.ReadFocus, settings.ReadStatus,
                root = profileDirectory, resume
            }, JsonSerializerOptions.Web);
            ThrowIfFailed(ar_narration_setup_v1(_owner, in data[0], (nuint)data.Length), nameof(ar_narration_setup_v1));
        }

        internal void Say(NarrationCue cue, string text)
        {
            if (Volatile.Read(ref _closed) != 0 || string.IsNullOrWhiteSpace(text)) return;
            // This queue accepts UI labels only. The worker normalizes and bounds the spoken phrase.
            if (text.Length > 1024) text = text[..(char.IsHighSurrogate(text[1023]) ? 1023 : 1024)];
            var data = Encoding.UTF8.GetBytes(text);
            ThrowIfFailed(ar_narration_request_v1(_owner, (uint)cue, in data[0], (nuint)data.Length), nameof(ar_narration_request_v1));
        }

        private void Control(uint cue)
        {
            byte empty = 0;
            _ = ar_narration_request_v1(_owner, cue, in empty, 0);
        }

        internal void Interrupt(bool pause) => Control(pause ? 4u : 3u);

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return ValueTask.CompletedTask;
            Control(4);
            return new ValueTask(Task.Run(() => Control(5)));
        }
    }
}
