using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal enum EngineRecordingMode : uint { Game = 1, Images, Clips, Training }

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct RecordingSnapshot
    {
        public uint Phase;
        public EngineRecordingMode Mode;
        public long Started, First, Last;
        public ulong Observed, Saved, Missed, LostInputs, LostMetadata, Bytes, Free;
        public uint Width, Height, Clips, Depth;
    }

    [LibraryImport(Library)]
    internal static partial int ar_engine_record_v1(ulong id, ulong generation, in byte config, nuint length, nuint size);
    [LibraryImport(Library)]
    internal static partial int ar_engine_record_status_v1(ulong id, EngineRecordingMode mode, ulong ticket,
        out RecordingSnapshot status, nuint size, ref byte message, nuint capacity);
    [LibraryImport(Library)]
    internal static partial int ar_engine_end_record_v1(ulong id, EngineRecordingMode mode, ulong ticket);
}

/// <summary>UI view of a consent-scoped recording. Reading this never drives capture.</summary>
internal sealed class EngineRecording(ulong engine, ulong ticket, EngineRecordingMode mode, string id, string folder, DateTimeOffset created)
{
    private readonly object _gate = new();
    private readonly byte[] _message = new byte[512];
    private RecordingSnapshot _state = new() { Mode = mode, Phase = 1 };
    private string _text = "Starting recording.";
    internal EngineRecordingMode Mode => mode;
    internal string Folder => folder;

    private (RecordingSnapshot State, string Message) Read()
    {
        lock (_gate)
        {
            if (_state.Phase >= 3) return (_state, _text);
            int code = ar_engine_record_status_v1(engine, mode, ticket, out var s, (nuint)Marshal.SizeOf<RecordingSnapshot>(),
                ref _message[0], (nuint)_message.Length);
            if (code != 0 || s.Mode != mode || s.Phase is < 1 or > 4)
            {
                _state.Phase = 4;
                _text = "The recording owner closed. Check the recording folder for saved data.";
            }
            else
            {
                _state = s;
                _text = Encoding.UTF8.GetString(_message.AsSpan()[..Array.IndexOf(_message, (byte)0)]);
                if (s.LostMetadata != 0) _text += $" {s.LostMetadata} metadata events were skipped.";
                if (s.LostInputs != 0) _text += $" {s.LostInputs} controller samples were skipped.";
            }
            return (_state, _text);
        }
    }

    internal bool Finished => Read().State.Phase >= 3;

    internal GameRecordingStatus Game()
    {
        var (s, message) = Read();
        return new(id, folder, created, s.Phase == 1, s.Phase >= 3, s.Phase == 4, message,
            Math.Max(0, s.Last - s.First) / (double)Stopwatch.Frequency, (long)s.Bytes, (long)s.Saved,
            (long)s.Missed, (int)s.Width, (int)s.Height, (long)s.Free);
    }

    // A game ticket outlives preview and controller owners. Only its desktop
    // recording lease, explicit stop or video source teardown ends the game.
    internal void RequestGameStop()
    {
        if (mode != EngineRecordingMode.Game) throw new InvalidOperationException("Expected a whole-game recording.");
        ThrowIfFailed(ar_engine_end_record_v1(engine, mode, ticket), "Stop game recording");
    }

    internal VisionTrainingStatus Training(bool acquisitionOnly)
    {
        var (s, message) = Read();
        return new(true, s.Phase == 1, s.Phase >= 3, s.Phase == 3, folder, (long)s.Saved, (long)s.Missed, message, acquisitionOnly);
    }

    internal VisionDiagnosticStatus Diagnostic()
    {
        var (s, message) = Read();
        return new(s.Phase == 1, s.Phase >= 3, s.Phase == 4, folder,
            (long)s.Observed, (long)s.Saved, (long)s.Missed, message)
        { SavedClips = mode == EngineRecordingMode.Clips ? checked((int)s.Clips) : null };
    }

    internal async Task FinishAsync(CancellationToken cancellation = default)
    {
        if (Finished) return;
        ThrowIfFailed(ar_engine_end_record_v1(engine, mode, ticket), nameof(ar_engine_end_record_v1));
        long start = Stopwatch.GetTimestamp();
        while (!Finished)
        {
            if (Stopwatch.GetElapsedTime(start).TotalSeconds > 20)
                throw new IOException("Saving is taking too long. The recorder still owns the unfinished files.");
            await Task.Delay(75, cancellation).ConfigureAwait(false);
        }
    }
}

internal sealed partial class RustEngineSession
{
    private static readonly JsonSerializerOptions RecordingJson = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };
    private readonly SemaphoreSlim _recordingTransaction = new(1, 1);
    private readonly EngineRecording?[] _recordings = new EngineRecording?[2];

    internal async Task<EngineRecording> RecordAsync(EngineRecordingMode mode, string root, GameRecordingSource source,
        nint window, uint pid, CancellationToken cancellation, TimeSpan? duration = null, long? byteLimit = null,
        Action<string>? openingGame = null)
    {
        int slot = mode == EngineRecordingMode.Game ? 0 : 1;
        if (!Enum.IsDefined(mode) || duration is { } d && (d <= TimeSpan.Zero || d > TimeSpan.FromDays(1))
            || byteLimit is <= 0 or > DiagnosticRecording.MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (mode is not (EngineRecordingMode.Images or EngineRecordingMode.Training) && byteLimit != null)
            throw new ArgumentException("The image limit applies only to frame diagnostics.", nameof(byteLimit));
        root = Path.GetFullPath(root);
        if (root.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase) || root.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("Choose a non-system recording drive.");
        await _recordingTransaction.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_recordings[slot] is { Finished: false })
                throw new InvalidOperationException("Another recording of this type is still running or saving.");
            ulong engine = Id;
            var result = await Task.Run(() =>
            {
                var created = DateTimeOffset.UtcNow;
                string date = (slot == 0 ? created.LocalDateTime : created.UtcDateTime).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                var key = Guid.NewGuid();
                string suffix = key.ToString("N");
                ulong ticket = BitConverter.ToUInt64(key.ToByteArray()) | 1UL;
                string id = mode switch
                {
                    EngineRecordingMode.Game => $"game-{date}-{suffix[..6]}",
                    EngineRecordingMode.Training => $"take-{date}-{suffix[..8]}",
                    _ => $"diagnostic-{date}-{suffix[..8]}"
                };
                string folder = Path.Combine(root, id);
                if (mode == EngineRecordingMode.Game) openingGame?.Invoke(folder);
                using var review = mode is EngineRecordingMode.Images or EngineRecordingMode.Clips ? typeof(DiagnosticRecording).Assembly.GetManifestResourceStream("VisionDiagnosticReview.html")
                    ?? throw new IOException("The diagnostic viewer is missing.") : null;
                var config = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    mode, ticket, root, id, created, hwnd = (long)window, pid, source.Title, source.Encoding, plugin = source.PluginId,
                    source.Context, durationMs = duration is null ? 0 : (uint)Math.Ceiling(duration.Value.TotalMilliseconds),
                    bytes = byteLimit ?? 0, gst = mode is EngineRecordingMode.Images or EngineRecordingMode.Training ? "" : GStreamerNative.RecordingBin
                }, RecordingJson);
                Directory.CreateDirectory(root);
                cancellation.ThrowIfCancellationRequested();
                ThrowIfFailed(ar_engine_record_v1(engine, _generation, in config[0], (nuint)config.Length,
                    (nuint)Marshal.SizeOf<RecordingSnapshot>()), nameof(ar_engine_record_v1));
                try
                {
                    if (review is not null)
                    {
                        using var output = File.Open(Path.Combine(folder, "review.html"), FileMode.CreateNew, FileAccess.Write);
                        review.CopyTo(output);
                    }
                    // A game start that races cancellation must return its
                    // ticket so the desktop lease can wait for finalization.
                    if (mode != EngineRecordingMode.Game) cancellation.ThrowIfCancellationRequested();
                    return new EngineRecording(engine, ticket, mode, id, folder, created);
                }
                catch
                {
                    _ = ar_engine_end_record_v1(engine, mode, ticket);
                    throw;
                }
            }, cancellation).ConfigureAwait(false);
            // Game ownership belongs to the desktop recording lease. A
            // controller restart retires only capture-scoped recordings.
            if (mode != EngineRecordingMode.Game) _recordings[slot] = result;
            return result;
        }
        finally { _recordingTransaction.Release(); }
    }

    private async Task FinishRecordingsAsync(bool all)
    {
        await _recordingTransaction.WaitAsync().ConfigureAwait(false);
        try
        {
            for (int i = all ? 0 : 1; i < _recordings.Length; ++i)
            {
                if (_recordings[i] is not { } recording) continue;
                try { await recording.FinishAsync().ConfigureAwait(false); }
                catch (Exception error) { Trace.TraceWarning("Recording close failed. {0}", error.Message); }
            }
        }
        finally { _recordingTransaction.Release(); }
    }
}
