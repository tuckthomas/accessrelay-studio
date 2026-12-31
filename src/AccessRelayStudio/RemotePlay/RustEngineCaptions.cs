using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_caption_create_v1(out ulong id);

    [LibraryImport(Library)]
    internal static partial int ar_caption_command_v1(ulong id, ref byte request, nuint size, out byte pinsChanged);

    [LibraryImport(Library)]
    internal static partial int ar_caption_snapshot_v1(ulong id, ulong since, ref byte buffer, nuint capacity, out nuint written);

    [LibraryImport(Library)]
    internal static partial int ar_caption_friends_v1(ulong id, ref byte buffer, nuint capacity, out nuint written);

    [LibraryImport(Library)]
    internal static partial int ar_caption_close_v1(ulong id);
}

/// <summary>Model selection and verification run off the dispatcher. The existing package
/// installer remains the authority for allowed models and their license and hash.</summary>
internal sealed class CaptionLaunch : IDisposable
{
    private readonly List<FileStream> _verified = [];
    internal object Speech { get; }
    internal object? Speaker { get; }
    internal string? Vad { get; }

    private static object Worker(ProcessStartInfo host) => new
    {
        path = host.FileName,
        cwd = Path.TrimEndingDirectorySeparator(string.IsNullOrEmpty(host.WorkingDirectory)
            ? AppContext.BaseDirectory : host.WorkingDirectory),
        args = host.ArgumentList.ToArray()
    };

    internal CaptionLaunch(CaptionSettings s, CancellationToken stop)
    {
        try
        {
            stop.ThrowIfCancellationRequested();
            Speech = Worker(CaptionModels.SpeechCommand(s.SpeechModel, s.Language, false));
            stop.ThrowIfCancellationRequested();
            try { Vad = CaptionModels.VerifySegmentation(_verified); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // Rust reports the fallback to the energy gate.
                Vad = null;
            }
            stop.ThrowIfCancellationRequested();
            if (s.Recognition)
            {
                try { Speaker = Worker(CaptionModels.SpeakerCommand(s.SpeakerModel, _verified)); }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Missing packages must leave speech and on-screen labeling available.
                    Speaker = null;
                }
            }
            stop.ThrowIfCancellationRequested();
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var file in _verified) file.Dispose();
        _verified.Clear();
    }
}

internal sealed record CaptionSource(ulong Engine, ulong Generation, long Window, uint Pid, bool Direct,
    ulong Provider, VisionCrop Region, VisionCrop Fallback, string[] Roster)
{
    private static double[] Rect(VisionCrop r) => [r.Left, r.Top, r.Width, r.Height];

    internal object Wire => new
    {
        Engine, Generation, Window, Pid, Direct, Provider, region = Rect(Region), fallback = Rect(Fallback), Roster
    };

    internal bool Same(CaptionSource other) => Engine == other.Engine && Generation == other.Generation
        && Window == other.Window && Pid == other.Pid && Direct == other.Direct && Provider == other.Provider
        && Region == other.Region && Fallback == other.Fallback && Roster.SequenceEqual(other.Roster);
}

/// <summary>Control and immutable transcript updates only. One native document survives
/// source changes and stops. The supervisor retires the previous tap before opening the next.</summary>
internal sealed class RustEngineCaptions : IDisposable
{
    internal static bool Experimental => AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool enabled) && enabled;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private sealed record Row(long Id, long First, long End, long Updated, long UtcMs, double InferenceMs,
        string Text, string Speaker, bool Final);
    private sealed record Delta(ulong Revision, long[] Retained, Row[] Lines, CaptionSpeaker[] Speakers);
    private sealed record Snapshot(string Status, bool Stopped, ulong Dropped, int Queued, Delta? Transcript);

    private ulong _id, _revision;
    private long _announced;
    private readonly Dictionary<long, LiveCaption> _rows = [];
    private byte[] _buffer = new byte[8192];
    private CaptionLaunch? _launch;
    private CaptionSource? _source;
    internal CaptionSpeaker[] Speakers { get; private set; } = [];
    internal LiveCaption[] Lines { get; private set; } = [];
    internal bool Running => _launch != null;
    internal string Status { get; private set; } = "Off";
    internal bool Stopped { get; private set; }
    internal ulong Dropped { get; private set; }
    internal int Queued { get; private set; }

    internal RustEngineCaptions(CaptionFriend[] friends)
    {
        CheckAbi();
        ThrowIfFailed(ar_caption_create_v1(out _id), "Open captions");
        try { Reset(friends); }
        catch { Dispose(); throw; }
    }

    private bool Command(object message, bool sensitive = false)
    {
        ObjectDisposedException.ThrowIf(_id == 0, this);
        var request = JsonSerializer.SerializeToUtf8Bytes(message, Wire);
        try
        {
            ThrowIfFailed(ar_caption_command_v1(_id, ref request[0], (nuint)request.Length, out byte changed), "Update captions");
            return changed != 0;
        }
        finally { if (sensitive) CryptographicOperations.ZeroMemory(request); }
    }

    private static object Options(CaptionSettings s) => new
    {
        s.Loopback, local = s.Self, s.Recognition, s.RequireIndicator, s.Lead, s.Lag, s.Hold, s.Threshold, s.Margin
    };

    internal void Reset(CaptionFriend[] friends)
    {
        Command(new { op = "reset", friends }, true);
        _rows.Clear();
        Lines = [];
        Speakers = [];
        _revision = 0;
        Poll(null);
    }

    internal void Start(CaptionSettings s, CaptionSource? source, CaptionLaunch launch)
    {
        if (Running) throw new InvalidOperationException("Stop the current caption session first.");
        Command(new
        {
            op = "start",
            setup = new { options = Options(s), launch.Speech, launch.Speaker, launch.Vad, visual = source?.Wire }
        });
        _source = source;
        _launch = launch;
        Stopped = false;
        Status = "Opening caption audio";
    }

    internal void SetSource(CaptionSource source)
    {
        if (!Running || _source == null || source.Same(_source)) return;
        Command(new { op = "visual", source = source.Wire });
        _source = source;
    }

    internal void Configure(CaptionSettings s)
    {
        if (Running) Command(new { op = "options", options = Options(s) });
    }

    internal bool Manage(string action, int id, string name, int target) =>
        Command(new { op = "manage", action, id, name, target });

    // The caller protects this data with the existing per-user Windows data
    // protection provider. Never reuse the UI snapshot buffer for embeddings.
    internal CaptionFriend[] PinnedForStorage()
    {
        byte[] storage = new byte[8192];
        for (;;)
        {
            int length;
            try
            {
                ThrowIfFailed(ar_caption_friends_v1(_id, ref storage[0], (nuint)storage.Length, out nuint n), "Read pinned speakers");
                length = CheckedSize(n);
                if (length <= storage.Length)
                    return JsonSerializer.Deserialize<CaptionFriend[]>(storage.AsSpan(0, length), Wire)
                        ?? throw new InvalidDataException("Invalid pinned speaker data.");
            }
            finally { CryptographicOperations.ZeroMemory(storage); }
            storage = new byte[length];
        }
    }

    private static int CheckedSize(nuint n) => n is > 0 and <= 64 * 1024 * 1024
        ? (int)n : throw new InvalidDataException("Unexpected caption response size.");

    internal bool Poll(Action<LiveCaption>? announce)
    {
        Snapshot current;
        for (;;)
        {
            ThrowIfFailed(ar_caption_snapshot_v1(_id, _revision, ref _buffer[0], (nuint)_buffer.Length, out nuint n), "Read captions");
            int length = CheckedSize(n);
            if (length > _buffer.Length) { _buffer = new byte[length]; continue; }
            current = JsonSerializer.Deserialize<Snapshot>(_buffer.AsSpan(0, length), Wire)
                ?? throw new InvalidDataException("Missing native caption response.");
            if (_buffer.Length > 256 * 1024) _buffer = new byte[8192];
            break;
        }
        Status = current.Status;
        Stopped = current.Stopped;
        Dropped = current.Dropped;
        Queued = current.Queued;
        if (current.Transcript is not { } delta) return false;
        var next = new List<LiveCaption>();
        foreach (var row in delta.Lines)
        {
            var caption = new LiveCaption(row.Id, row.First, row.End, row.Speaker, row.Text, row.Final, null,
                row.InferenceMs, DateTimeOffset.FromUnixTimeMilliseconds(row.UtcMs).ToLocalTime(), row.Updated);
            _rows[row.Id] = caption;
            if (caption.UpdatedTicks > _announced) next.Add(caption);
        }
        Lines = delta.Retained.Select(id => _rows[id]).ToArray();
        if (Lines.Length != _rows.Count)
        {
            _rows.Clear();
            foreach (var row in Lines) _rows[row.Id] = row;
        }
        Speakers = delta.Speakers;
        _revision = delta.Revision;
        foreach (var added in next)
        {
            _announced = Math.Max(_announced, added.UpdatedTicks);
            announce?.Invoke(added);
        }
        return true;
    }

    internal void Stop()
    {
        if (!Running) return;
        try { Command(new { op = "stop" }); }
        finally
        {
            _launch?.Dispose();
            _launch = null;
            _source = null;
        }
        Poll(null);
    }

    public void Dispose()
    {
        if (_id == 0) return;
        _ = ar_caption_close_v1(_id);
        _id = 0;
        _launch?.Dispose();
        _launch = null;
        _rows.Clear();
        Lines = [];
        Speakers = [];
        Array.Clear(_buffer);
    }
}
