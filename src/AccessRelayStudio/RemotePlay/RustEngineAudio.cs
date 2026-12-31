using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Audio;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct MediaAudioStatus
    {
        public ulong Request, Queued, Rejected, Dropped;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VoiceSnapshot
    {
        public ulong Generation;
        public long UpdatedQpc;
        public ulong DroppedSamples, Underflows, LateBlocks, CaptureDiscontinuities, Ticket;
        public uint Phase, SwitchPhase, Flags, RecordedMs, BufferedMs;
        public float InputPeak, OutputPeak;
        public uint MessageLength;
    }

    [LibraryImport(Library)] internal static partial int ar_audio_open_v1(out ulong handle);
    [LibraryImport(Library)] internal static partial int ar_audio_apply_v1(ulong handle, ulong generation, in byte json, nuint length);
    [LibraryImport(Library)] internal static partial int ar_audio_status_v1(ulong handle, ulong generation, out VoiceSnapshot status,
        nuint size, ref byte message, nuint capacity);
    [LibraryImport(Library)] internal static partial int ar_audio_close_v1(ulong handle);

    [LibraryImport(Library)]
    internal static partial int ar_audio_route_v1(nint handle, ulong generation, uint mode, out MediaAudioStatus status, nuint size);
}

internal sealed class RustEngineAudio : IDisposable
{
    internal static bool Enabled => AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool enabled) && enabled;

    private const uint Off = 0, Starting = 1, WaitEndpoint = 2, Running = 3, Finishing = 4, Playing = 5, Failed = 6;
    private const uint Replaced = 2, Rejected = 3;
    private const string OffMessage = "Voice processing is off.";
    private readonly object _gate = new();
    private ulong _handle, _generation, _ticket;
    private bool _disposed, _stopping, _replay;
    private string _message = OffMessage;

    private void Apply(object operation, bool start = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(operation, JsonSerializerOptions.Web);
        if (_handle == 0)
        {
            CheckAbi();
            ThrowIfFailed(ar_audio_open_v1(out _handle), "Open voice processing");
        }
        ulong generation = start ? checked(_generation + 1) : _generation;
        ThrowIfFailed(ar_audio_apply_v1(_handle, generation, in json[0], (nuint)json.Length), "Configure voice processing");
        if (start)
        {
            _generation = generation;
            _stopping = false;
        }
    }

    private unsafe VoiceSnapshot Read(out string? reason)
    {
        reason = null;
        if (_handle == 0 || _generation == 0) return default;
        Span<byte> bytes = stackalloc byte[1024];
        ThrowIfFailed(ar_audio_status_v1(_handle, _generation, out var result, (nuint)sizeof(VoiceSnapshot),
            ref MemoryMarshal.GetReference(bytes), (nuint)bytes.Length), "Read voice status");
        if (result.Generation != _generation || result.MessageLength > bytes.Length)
            throw new InvalidOperationException("Invalid voice status from the media engine.");
        if (result.MessageLength != 0)
            reason = Encoding.UTF8.GetString(bytes[..(int)result.MessageLength]);
        return result;
    }

    internal VoiceStatus Status
    {
        get
        {
            lock (_gate)
            {
                var current = Read(out string? reason);
                bool running = !_stopping && current.Phase is Running or Finishing;
                string? error = !_stopping && current.Phase == Failed ? reason ?? "Voice processing stopped." : null;
                string message = error ?? (running ? _message : OffMessage);
                return new(running, message, running ? current.InputPeak : 0, running ? current.OutputPeak : 0,
                    running ? (int)current.BufferedMs : 0, error)
                {
                    IsRecording = running && (current.Flags & 1) != 0,
                    RecordedMilliseconds = (int)current.RecordedMs,
                    HasRecording = (current.Flags & 2) != 0,
                    IsPlayingRecording = !_stopping && _replay && current.Phase is Starting or Playing
                };
            }
        }
    }

    private void Require(ulong generation, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_disposed || _stopping || generation != _generation)
            throw new OperationCanceledException("This voice session was stopped.", cancellation);
    }

    internal async Task StartAsync(string mic, string? output, string route, VoiceSettings settings,
        VoiceModelOption? model, VoiceProfile? profile, CancellationToken cancellation, string? destinationName = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!settings.IsValid) throw new InvalidOperationException("Check your voice settings.");
        VoiceSession.ValidateDevice(mic, capture: true);
        if (route == "headphones")
            destinationName = VoiceSession.ValidateDevice(output ?? "", capture: false);
        if (route == "virtual" && VirtualMicPipe.SetupIssue is { } setup) throw new InvalidOperationException(setup);
        object? conversion = model is null ? null : RustEngineSpeech.Model(model, profile);
        ulong generation;
        lock (_gate)
        {
            cancellation.ThrowIfCancellationRequested();
            Apply(new { operation = "start", mic, output = output ?? "", route, settings, model = conversion }, start: true);
            generation = _generation;
            _replay = false;
            _message = route == "record" ? "Recording your processed voice. Nothing plays until you stop."
                : $"Voice processing is live · {destinationName ?? VirtualMicPipe.DeviceName}";
        }

        try
        {
            bool attached = false;
            while (true)
            {
                bool needsEndpoint;
                lock (_gate)
                {
                    Require(generation, cancellation);
                    var current = Read(out string? reason);
                    if (current.Phase == Running) return;
                    if (current.Phase is Off or Failed)
                        throw new InvalidOperationException(reason ?? "Voice processing stopped during startup.");
                    needsEndpoint = !attached && current.Phase == WaitEndpoint;
                }
                if (needsEndpoint)
                {
                    string name = await VoiceSession.WaitForVirtualEndpointAsync(cancellation).ConfigureAwait(false);
                    lock (_gate)
                    {
                        Require(generation, cancellation);
                        Apply(new { operation = "attached" });
                        _message = $"Voice processing is live · {name}";
                        attached = true;
                    }
                }
                await Task.Delay(25, cancellation).ConfigureAwait(false);
            }
        }
        catch
        {
            lock (_gate)
                if (generation == _generation && !_disposed) StopLocked();
            throw;
        }
    }

    internal async Task FinishAsync(CancellationToken cancellation)
    {
        ulong generation;
        lock (_gate)
        {
            cancellation.ThrowIfCancellationRequested();
            var current = Read(out _);
            if (_stopping || (current.Flags & 1) == 0)
            {
                if ((current.Flags & 2) != 0 && current.Phase is Off or Failed) return;
                throw new InvalidOperationException("Start a recording first.");
            }
            generation = _generation;
            if (current.Phase == Running) Apply(new { operation = "finish" });
        }
        while (true)
        {
            lock (_gate)
            {
                Require(generation, cancellation);
                var current = Read(out string? reason);
                if (current.Phase == Failed) throw new InvalidOperationException(reason ?? "Voice recording stopped.");
                if (current.Phase == Off)
                {
                    if ((current.Flags & 2) == 0) throw new InvalidOperationException("No voice samples were recorded.");
                    return;
                }
            }
            await Task.Delay(25, cancellation).ConfigureAwait(false);
        }
    }

    internal async Task SwitchAsync(VoiceModelOption option, VoiceProfile profile, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var model = RustEngineSpeech.Model(option, profile)
            ?? throw new InvalidOperationException("Choose a reference-voice model to change profiles on this stream.");
        ulong generation, ticket;
        lock (_gate)
        {
            if (_handle == 0 || _stopping || Read(out _).Phase != Running)
                throw new InvalidOperationException("Start voice before changing its live profile.");
            generation = _generation;
            ticket = checked(++_ticket);
            Apply(new { operation = "switch", ticket, model });
        }
        while (true)
        {
            lock (_gate)
            {
                Require(generation, CancellationToken.None);
                if (cancellation.IsCancellationRequested)
                    Apply(new { operation = "cancelSwitch", ticket });
                var current = Read(out string? reason);
                if (current.Ticket == ticket && current.SwitchPhase == Replaced) return;
                cancellation.ThrowIfCancellationRequested();
                if (current.Ticket != ticket || current.Phase != Running || current.SwitchPhase == Rejected)
                    throw new InvalidOperationException(reason ?? "The new voice profile did not start.");
            }
            // Observe cancellation and a committed replacement together.
            await Task.Delay(25).ConfigureAwait(false);
        }
    }

    internal void PlayRecording(string output)
    {
        VoiceSession.ValidateDevice(output, capture: false);
        lock (_gate)
        {
            Apply(new { operation = "replay", output }, start: true);
            _replay = true;
        }
    }

    internal void SetSettings(VoiceSettings settings)
    {
        lock (_gate)
        {
            if (_handle == 0 || _stopping || _replay || Read(out _).Phase is not (Starting or WaitEndpoint or Running))
                return;
            if (!settings.IsValid) throw new InvalidOperationException("Check your voice settings.");
            Apply(new { operation = "update", settings });
        }
    }

    internal void Stop(bool replayOnly = false)
    {
        lock (_gate)
            if (!replayOnly || _replay) StopLocked();
    }

    private void StopLocked()
    {
        if (_disposed || _stopping || _handle == 0 || _generation == 0) return;
        Apply(new { operation = "stop" });
        _stopping = true;
        _message = OffMessage;
    }

    public void Dispose()
    {
        ulong handle;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            handle = _handle;
            _handle = 0;
        }
        if (handle != 0) _ = ar_audio_close_v1(handle);
    }
}
