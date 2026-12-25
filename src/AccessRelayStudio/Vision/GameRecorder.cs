using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.Vision;

internal sealed record GameRecordingStatus(string Id, string Folder, DateTimeOffset StartedUtc, bool IsRecording, bool IsFinished,
    bool Failed, string Message, double Seconds, long Bytes, long Frames, long MissedFrames, int Width, int Height, long FreeBytes);

internal sealed record GameRecordingSegment(string File, double StartMs, long StartTicks, int Width, int Height, long Frames, bool Complete);

/// <summary>What a recording folder says about itself. Times use the PC clock that also stamps both CSV files.</summary>
internal sealed record GameRecordingManifest(int Version, string Id, DateTimeOffset StartedUtc, bool Finished, bool Failed, string Message,
    string Source, string Encoding, string? PluginId, JsonElement? Context, long StopwatchFrequency, long? StartTicks, double DurationMs,
    long Frames, long MissedFrames, long MissedInputs, IReadOnlyList<GameRecordingSegment> Segments);

internal sealed record GameRecordingSource(string Title, string Encoding, string? PluginId = null, object? Context = null);

/// <summary>Writes already-compressed video to disk without decoding or encoding it.
/// The stream thread only copies each picture. A lower-priority thread owns every file.</summary>
internal sealed partial class GameRecorder : IStreamRecorder
{
    internal const string ManifestName = "recording.json", FramesName = "frames.csv", InputName = "controller.csv";
    internal const long ReservedDiskBytes = 5L * 1024 * 1024 * 1024;
    private const long MaximumQueuedBytes = 96L * 1024 * 1024;
    private const ulong MaximumWriterBytes = 16UL * 1024 * 1024;
    private const int MaximumPicture = 32 * 1024 * 1024, MaximumWriteFailures = 5;
    private const uint DeltaUnit = 1u << 13;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly record struct Picture(byte[] Data, int Length, long Ticks, long SourcePts, string? Caps);
    private readonly ConcurrentQueue<Picture> _queue = new();
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly GameRecordingSource _source;
    private readonly GameInputLog? _input;
    private readonly DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
    private readonly string _id, _folder;
    private readonly JsonElement? _context;
    private readonly long _reserve;
    private long _queuedBytes, _missed, _keyframeAskedAt;
    private volatile bool _needKeyframe = true, _closing;
    private string? _closingMessage;
    private volatile bool _closingFailed;

    // Everything below belongs to the writer thread.
    private readonly List<GameRecordingSegment> _segments = [];
    private DiagnosticVideoPipeline? _video;
    private string? _videoCaps;
    private StreamWriter? _frameLog, _inputLog;
    private GameInputEntry? _heldInput;
    private long _firstTicks, _lastTicks, _segmentTicks, _segmentPts, _frames, _segmentFrames, _bytes, _free;
    private int _width, _height, _failures;
    private GameRecordingStatus _status;

    internal GameRecordingStatus Status => Volatile.Read(ref _status);
    internal Task Completion => _completed.Task;

    internal GameRecorder(string root, GameRecordingSource source, GameInputLog? input = null, long reservedDiskBytes = ReservedDiskBytes)
    {
        Initialize();
        _source = source; _input = input; _reserve = reservedDiskBytes;
        // Freeze the setup now. The profile can change while the game is being saved.
        _context = source.Context is null ? null : JsonSerializer.SerializeToElement(source.Context, Json);
        Directory.CreateDirectory(root);
        _free = FreeBytes(root);
        if (_free <= _reserve)
            throw new InvalidOperationException($"This drive has {Gigabytes(_free)} free. Recording keeps {Gigabytes(_reserve)} free, so choose another folder or make room.");
        _id = "game-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
        _folder = Path.Combine(root, _id);
        Directory.CreateDirectory(_folder);
        _status = Describe(false, "Waiting for the next complete picture.");
        SaveManifest(false, "Recording.");
        new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Game recording" }.Start();
    }

    /// <summary>Free space for this folder. Unlike a drive letter, it also covers network folders and drives mounted in a folder.</summary>
    internal static long FreeBytes(string path)
    {
        string? folder = Path.GetFullPath(path);
        while (folder is not null && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
        if (folder is null) throw new DirectoryNotFoundException("The drive is not available.");
        return GetDiskFreeSpaceEx(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, out long available, 0, 0) ? available : throw new IOException("The free space is unavailable.", Marshal.GetHRForLastWin32Error());
    }
    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceEx(string folder, out long available, nint total, nint free);
    private static string Gigabytes(long bytes) => (bytes / 1e9).ToString("0.#", CultureInfo.InvariantCulture) + " GB";

    // Stream thread. Never wait, write or keep a reference to the native picture: the decoder
    // setting that follows needs to be its only owner.
    public bool IsFinished => Status.IsFinished;
    public void Offer(nint buffer, long ticks, nint element) => Copy(buffer, ticks, element, 0);
    public void OfferBytes(ReadOnlySpan<byte> annexB, long ptsNs, long arrivalTicks, bool isKeyFrame, string? caps) =>
        Offer(annexB, arrivalTicks, ptsNs, isKeyFrame ? caps : null);
    internal void OfferSample(nint buffer, long ticks, nint caps) => Copy(buffer, ticks, 0, caps);

    private void Copy(nint buffer, long ticks, nint element, nint sampleCaps)
    {
        if (_closing) return;
        try
        {
            bool key = (gst_buffer_get_flags(buffer) & DeltaUnit) == 0;
            if (_needKeyframe && !key) return;
            int length = checked((int)gst_buffer_get_size(buffer));
            if (!Reserve(length)) return;
            string? caps = !key ? null : sampleCaps != 0 ? CapsText(sampleCaps) : CapsOf(element);
            var data = ArrayPool<byte>.Shared.Rent(length);
            gst_buffer_extract(buffer, 0, ref data[0], (nuint)length);
            Accept(new(data, length, ticks, XboxStatsCollector.PresentationTimestamp(buffer), caps));
        }
        catch (Exception error) { Close("Recording stopped because a picture could not be copied. " + error.Message, failed: true); }
    }

    internal void Offer(ReadOnlySpan<byte> picture, long ticks, long sourcePts, string? keyframeCaps)
    {
        if (_closing || _needKeyframe && keyframeCaps is null || !Reserve(picture.Length)) return;
        var data = ArrayPool<byte>.Shared.Rent(picture.Length);
        picture.CopyTo(data);
        Accept(new(data, picture.Length, ticks, sourcePts, keyframeCaps));
    }

    private bool Reserve(int length)
    {
        if (length <= 0) return false;
        // After one lost picture the rest would show damage until the next complete one.
        if (length > MaximumPicture || Interlocked.Read(ref _queuedBytes) + length > MaximumQueuedBytes)
        {
            Interlocked.Increment(ref _missed);
            _needKeyframe = true;
            return false;
        }
        Interlocked.Add(ref _queuedBytes, length);
        return true;
    }
    private void Accept(Picture picture) { _queue.Enqueue(picture); _needKeyframe = false; }

    internal static string? CapsOf(nint element)
    {
        var pad = gst_element_get_static_pad(element, "src");
        if (pad == 0) return null;
        try
        {
            var caps = gst_pad_get_current_caps(pad);
            if (caps == 0) return null;
            try { return CapsText(caps); } finally { gst_mini_object_unref(caps); }
        }
        finally { gst_object_unref(pad); }
    }
    internal static string CapsText(nint caps)
    {
        var text = gst_caps_to_string(caps);
        try { return Text(text); } finally { g_free(text); }
    }

    /// <summary>True when the source should be asked for a complete picture. Backs off when it does not answer.</summary>
    public bool TakeKeyframeRequest()
    {
        if (!_needKeyframe || _closing) return false;
        long asked = _keyframeAskedAt;
        if (asked != 0 && Stopwatch.GetElapsedTime(asked).TotalSeconds < 2) return false;
        _keyframeAskedAt = Stopwatch.GetTimestamp();
        return true;
    }

    internal void Stop() => Close("Recording saved.", failed: false);
    public void SourceEnded(string reason) => Close(reason + " The recording up to that point was saved.", failed: false);
    private void Close(string message, bool failed)
    {
        if (Interlocked.CompareExchange(ref _closingMessage, message, null) is not null) return;
        _closingFailed = failed;
        _closing = true;
    }

    private void Run()
    {
        string message = "Recording saved.";
        bool failed = false;
        try
        {
            _frameLog = new StreamWriter(Path.Combine(_folder, FramesName));
            _frameLog.WriteLine("frame,video_ms,pc_ticks,source_pts_ns,bytes,keyframe,file");
            _inputLog = new StreamWriter(Path.Combine(_folder, InputName));
            _inputLog.WriteLine("video_ms,pc_ticks,sent_ticks,connected,sent,buttons,left_trigger,right_trigger,left_x,left_y,right_x,right_y,paddles," +
                "sent_buttons,sent_left_trigger,sent_right_trigger,sent_left_x,sent_left_y,sent_right_x,sent_right_y");
            long checkedAt = Stopwatch.GetTimestamp(), savedAt = checkedAt, stalledAt = 0;
            while (true)
            {
                bool closing = _closing;
                bool drained = DrainVideo();
                DrainInput();
                if (closing && drained) break;
                // A disk that stops answering must not keep Studio open forever.
                if (!closing || Status.Frames != _frames) stalledAt = 0;
                else if (stalledAt == 0) stalledAt = Stopwatch.GetTimestamp();
                else if (Stopwatch.GetElapsedTime(stalledAt).TotalSeconds > 20) throw new IOException("The disk stopped accepting the recording.");
                if (Stopwatch.GetElapsedTime(checkedAt).TotalSeconds >= 1)
                {
                    checkedAt = Stopwatch.GetTimestamp();
                    _frameLog.Flush(); _inputLog.Flush();
                    _free = FreeBytes(_folder);
                    if (_free <= _reserve) Close($"Recording stopped and was saved because this drive has {Gigabytes(_free)} free.", failed: false);
                    if (Stopwatch.GetElapsedTime(savedAt).TotalSeconds >= 30) { savedAt = checkedAt; SaveManifest(false, "Recording."); }
                }
                Volatile.Write(ref _status, Describe(false, closing ? "Saving the recording." :
                    _needKeyframe ? "Waiting for the next complete picture." : "Recording."));
                Thread.Sleep(15);
            }
            CloseSegment(complete: true);
            message = _closingMessage ?? message;
            failed = _closingFailed;
            if (_frames == 0) { failed = true; message = "Nothing was recorded because no complete picture arrived."; }
        }
        catch (Exception error)
        {
            failed = true;
            message = "Recording stopped. " + error.Message;
        }
        finally
        {
            _closing = true;
            _video?.Dispose(); _video = null;
            while (_queue.TryDequeue(out var picture)) ArrayPool<byte>.Shared.Return(picture.Data);
            foreach (var log in new[] { _frameLog, _inputLog })
                try { log?.Dispose(); } catch (IOException) { failed = true; }
            try
            {
                // There is no video to keep, only this recorder's own empty lists.
                if (_segments.Count == 0) Directory.Delete(_folder, recursive: true);
                else SaveManifest(true, message, failed);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed = true; }
            Volatile.Write(ref _status, Describe(true, message, failed));
            _completed.TrySetResult();
        }
    }

    private bool DrainVideo()
    {
        while (true)
        {
            if (_video is { } open)
            {
                try { open.ThrowIfFailed(); if (open.BufferedBytes > MaximumWriterBytes) return false; }
                catch (IOException) { RecoverWriter(); }
            }
            if (!_queue.TryDequeue(out var picture)) return true;
            Interlocked.Add(ref _queuedBytes, -picture.Length);
            try { WritePicture(picture); }
            catch (IOException) { RecoverWriter(); }
            finally { ArrayPool<byte>.Shared.Return(picture.Data); }
        }
    }

    private void WritePicture(in Picture picture)
    {
        if (picture.Caps is { } caps && caps != _videoCaps) { CloseSegment(complete: true); OpenSegment(caps, picture.Ticks); }
        if (_video is null) { Interlocked.Increment(ref _missed); return; }
        long pts = Math.Max((long)((picture.Ticks - _segmentTicks) * (1e9 / Stopwatch.Frequency)), _segmentFrames == 0 ? 0 : _segmentPts + 11_112);
        _video.Write(picture.Data, picture.Length, pts);
        _segmentPts = pts; _lastTicks = picture.Ticks; _bytes += picture.Length;
        _frameLog!.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{_frames},{Milliseconds(picture.Ticks):0.000},{picture.Ticks},{picture.SourcePts},{picture.Length},{(picture.Caps is null ? 0 : 1)},{_segments[^1].File}"));
        _frames++; _segmentFrames++;
    }

    private double Milliseconds(long ticks) => (ticks - _firstTicks) * (1000d / Stopwatch.Frequency);

    [GeneratedRegex(@"codec_data=\(buffer\)([0-9a-fA-F]+)")] private static partial Regex CodecData();
    [GeneratedRegex(@"stream-format=(?:\(string\))?([a-z0-9-]+)")] private static partial Regex StreamFormat();
    [GeneratedRegex(@"(width|height)=(?:\(int\))?(\d+)")] private static partial Regex Dimension();

    internal static string TimedCaps(string caps)
    {
        // Real arrival times set the cadence. A nominal rate would let the muxer move pictures.
        string stream = "video/x-h264,alignment=au,framerate=0/1,stream-format=" + (StreamFormat().Match(caps) is { Success: true } format ? format.Groups[1].Value : "byte-stream");
        if (CodecData().Match(caps) is { Success: true } codec) stream += ",codec_data=(buffer)" + codec.Groups[1].Value;
        return stream;
    }

    private void OpenSegment(string caps, long ticks)
    {
        var stream = TimedCaps(caps);
        _width = _height = 0;
        foreach (Match size in Dimension().Matches(caps))
            if (size.Groups[1].Value == "width") _width = int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture);
            else _height = int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture);
        string file = _segments.Count == 0 ? "game.mp4" : $"game-{_segments.Count + 1}.mp4";
        _video = DiagnosticVideoPipeline.Mp4Stream(Path.Combine(_folder, file), stream);
        if (_frames == 0) _firstTicks = ticks;
        _videoCaps = caps; _segmentTicks = ticks; _segmentPts = 0; _segmentFrames = 0;
        _segments.Add(new(file, Milliseconds(ticks), ticks, _width, _height, 0, false));
        SaveManifest(false, "Recording.");
    }

    private void CloseSegment(bool complete)
    {
        if (_video is not { } video) return;
        _video = null; _videoCaps = null;
        bool saved = false;
        try { if (complete) { video.Complete(TimeSpan.FromSeconds(60)); saved = true; } }
        finally
        {
            video.Dispose();
            _segments[^1] = _segments[^1] with { Frames = _segmentFrames, Complete = saved };
        }
    }

    // Keep what is on disk and continue in a new file. Give up when the drive keeps refusing.
    private void RecoverWriter()
    {
        CloseSegment(complete: false);
        _needKeyframe = true;
        if (++_failures >= MaximumWriteFailures) throw new IOException("The drive kept rejecting the video.");
    }

    private void DrainInput()
    {
        if (_input is null) return;
        while (_input.TryRead(out var entry))
        {
            // Hold only the newest state until the video starts, so the file opens with what was pressed.
            if (_frames == 0) { _heldInput = entry; continue; }
            if (_heldInput is { } held) { _heldInput = null; WriteInput(held); }
            WriteInput(entry);
        }
        if (_frames != 0 && _heldInput is { } first) { _heldInput = null; WriteInput(first); }
    }
    private void WriteInput(in GameInputEntry entry)
    {
        var (p, o) = (entry.Physical, entry.Output);
        _inputLog!.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{Milliseconds(entry.SampleTicks):0.000},{entry.SampleTicks},{entry.SentTicks},{(entry.Connected ? 1 : 0)},{(entry.Accepted ? 1 : 0)},{p.Buttons},{p.LeftTrigger},{p.RightTrigger},{p.LeftX},{p.LeftY},{p.RightX},{p.RightY},{(byte)entry.Paddles},{o.Buttons},{o.LeftTrigger},{o.RightTrigger},{o.LeftX},{o.LeftY},{o.RightX},{o.RightY}"));
    }

    private GameRecordingStatus Describe(bool finished, string message, bool failed = false) => new(_id, _folder, _startedUtc, !finished && !_closing, finished,
        failed, message, _frames == 0 ? 0 : Milliseconds(_lastTicks) / 1000, _bytes, _frames, Interlocked.Read(ref _missed), _width, _height, _free);

    private void SaveManifest(bool finished, string message, bool failed = false)
    {
        var segments = _segments.ToArray();
        if (segments.Length != 0 && _video is not null) segments[^1] = segments[^1] with { Frames = _segmentFrames };
        var manifest = new GameRecordingManifest(1, _id, _startedUtc, finished, failed, message, _source.Title, _source.Encoding, _source.PluginId, _context,
            Stopwatch.Frequency, _frames == 0 ? null : _firstTicks, _frames == 0 ? 0 : Milliseconds(_lastTicks), _frames,
            Interlocked.Read(ref _missed), _input?.Missed ?? 0, segments);
        string path = Path.Combine(_folder, ManifestName), temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        File.Move(temporary, path, overwrite: true);
    }

    internal static GameRecordingManifest? ReadManifest(string folder)
    {
        try { return JsonSerializer.Deserialize<GameRecordingManifest>(File.ReadAllBytes(Path.Combine(folder, ManifestName)), Json); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
