using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

internal sealed record VisionDiagnosticStatus(bool IsRecording, bool IsFinalized, bool Failed,
    string DirectoryPath, long ObservedFrames, long StoredFrames, long DroppedFrames, string Message)
{
    public int? SavedClips { get; init; }
}

internal abstract class DiagnosticRecording : IDisposable
{
    internal const long MaximumBytes = 4L * 1024 * 1024 * 1024;
    internal const long MinimumFreeDiskBytes = 512L * 1024 * 1024;
    internal const int MaximumFrames = 36000;
    internal const long ExperimentalImageLimit = 1L << 30;
    protected static bool Experimental => AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool active) && active;
    protected static long DiskReserve => Experimental ? GameRecorder.ReservedDiskBytes : MinimumFreeDiskBytes;
    private protected static long? ImageBudget(long? limit) =>
        Experimental ? Math.Min(limit ?? ExperimentalImageLimit, ExperimentalImageLimit) : limit;
    protected static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { WriteIndented = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    internal sealed record FrameEntry(long Sequence, long CaptureTicks, long? CompositorTicks, long SourceGeneration,
        int Width, int Height, int Stride, long CompletedTicks, double ProcessingMs,
        VisionSignalObservation? Signal, VisionSignalContext? PhysicalContext, ControllerState? RequestedOutput,
        VisionStatusSnapshot Output, VisionActionReceipt? LastAction, bool SourceFresh,
        bool PredictionSubmitted, bool PredictionAccepted, CapturePipelineSnapshot? CapturePipeline)
    {
        public VisionActionReceipt? LastAttempt { get; init; }
        public StreamTelemetryAssessment? StreamTelemetry { get; init; }
        // Set once, on the first frame processed after the scan finished. Use its own capture time.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public VisionSceneView? Scene { get; init; }
        // Set once, on the first frame processed after detection finished. Use its own capture time.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public VisionObjectDetections? Objects { get; init; }
        public string? File { get; set; }
        public string ImageStatus { get; set; } = "pending";
        public long? SourcePtsNs { get; init; }
        public double CopyMs { get; set; }
        public double QueueMs { get; set; }
        public double WriteMs { get; set; }
        public long CompressedBytes { get; set; }
    }
    internal string DirectoryPath { get; }
    protected readonly string DriveRoot;
    protected readonly long Started = Stopwatch.GetTimestamp();
    protected readonly DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
    protected readonly object Context;
    internal abstract bool AcceptingFrames { get; }
    internal abstract VisionDiagnosticStatus Snapshot { get; }
    internal abstract Task Completion { get; }
    internal abstract void Stop(string reason = "Recording stopped by the player.");
    public abstract void Dispose();

    protected DiagnosticRecording(string parent, object context, TimeSpan? duration = null, long? byteLimit = null)
    {
        if (duration is { } requestedDuration && requestedDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration));
        if (byteLimit is { } explicitLimit && (explicitLimit <= 0 || explicitLimit > MaximumBytes))
            throw new ArgumentOutOfRangeException(nameof(byteLimit));
        Context = context;
        parent = Path.GetFullPath(parent);
        Directory.CreateDirectory(parent);
        DriveRoot = Path.GetPathRoot(parent)!;
        long required = Experimental ? DiskReserve : byteLimit ?? MinimumFreeDiskBytes;
        if (new DriveInfo(DriveRoot).AvailableFreeSpace < required + 64L * 1024 * 1024)
            throw new IOException("Diagnostic recording needs more free disk space in its destination.");
        DirectoryPath = Path.Combine(parent, "diagnostic-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(DirectoryPath);
        using var review = typeof(DiagnosticRecording).Assembly.GetManifestResourceStream("VisionDiagnosticReview.html")
            ?? throw new InvalidOperationException("The diagnostic viewer is missing from the installation.");
        using var destination = File.Create(Path.Combine(DirectoryPath, "review.html"));
        review.CopyTo(destination);
    }

    internal void Capture(CapturedVisionFrame frame, long completedTicks, double processingMs,
        VisionSignalObservation? signal, VisionSignalContext? physical, ControllerState? requested,
        VisionStatusSnapshot output, VisionActionReceipt? receipt, bool fresh, bool submitted, bool accepted,
        CapturePipelineSnapshot? pipeline, VisionActionReceipt? attempt = null, StreamTelemetryAssessment? streamTelemetry = null,
        VisionSceneView? scene = null, VisionObjectDetections? objects = null)
    {
        Record(frame, new FrameEntry(frame.Sequence, frame.CaptureTicks, frame.CompositorTicks, frame.SourceGeneration,
            frame.Width, frame.Height, frame.Stride, completedTicks, processingMs, signal, physical,
            requested, output, receipt, fresh, submitted, accepted, pipeline) { SourcePtsNs = frame.SourcePtsNs, LastAttempt = attempt, StreamTelemetry = streamTelemetry, Scene = scene, Objects = objects });
    }
    protected abstract void Record(CapturedVisionFrame frame, FrameEntry entry);
}

/// <summary>Explicit, bounded recording of the exact analyzed pixels and their decisions. Never controls output.</summary>
internal sealed class VisionDiagnosticRecorder : DiagnosticRecording
{
    private sealed record Pending(byte[] Pixels, int Length, FrameEntry Entry, long QueuedAt);
    private readonly object _gate = new();
    private readonly Channel<Pending> _queue = Channel.CreateUnbounded<Pending>(new() { SingleReader = true, SingleWriter = true });
    // Reserve a slot before copying. A slow disk cannot accumulate full-resolution images in memory.
    private readonly SemaphoreSlim _slots = new(3, 3);
    private readonly List<FrameEntry> _frames = [];
    private readonly Task _writer;
    private readonly Timer? _timeout;
    private readonly TimeSpan? _duration;
    private readonly Func<string, Stream> _createStream;
    private readonly long? _byteLimit;
    private long _stored, _dropped, _bytes;
    private bool _stopped, _finalized, _failed, _atLimit;
    private string? _stopReason;
    private string _message;
    internal override bool AcceptingFrames => !Volatile.Read(ref _stopped);
    internal override VisionDiagnosticStatus Snapshot
    {
        get { lock (_gate) return new(!_stopped, _finalized, _failed, DirectoryPath, _frames.Count, _stored, _dropped, _message); }
    }
    internal override Task Completion => _writer;

    internal VisionDiagnosticRecorder(string parent, object context, Func<string, Stream>? createStream = null,
        TimeSpan? duration = null, long? byteLimit = null) : base(parent, context, duration, byteLimit)
    {
        _duration = duration;
        _byteLimit = ImageBudget(byteLimit);
        _createStream = createStream ?? (path => new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.Read, 65536, FileOptions.SequentialScan));
        _message = duration is null
            ? "Recording diagnostics. Stop recording when finished."
            : $"Recording diagnostics for up to {duration.Value.TotalSeconds:0.#} seconds.";
        if (Experimental)
            _message += $" Image budget {_byteLimit / (1024 * 1024)} MiB. Keeps 5 GiB free.";
        WriteManifest();
        _writer = Task.Run(WriteFrames);
        if (duration is { } limit)
            _timeout = new Timer(_ => Stop("The diagnostic recording time limit was reached."), null, limit, Timeout.InfiniteTimeSpan);
    }

    protected override void Record(CapturedVisionFrame frame, FrameEntry entry)
    {
        lock (_gate)
        {
            if (_stopped) return;
            if ((_duration is not null || Experimental) && _frames.Count >= MaximumFrames) { Stop("The diagnostic frame limit was reached."); return; }
            _frames.Add(entry);
            if (!_slots.Wait(0)) { entry.ImageStatus = "writerQueueFull"; _dropped++; return; }
            byte[]? pixels = null;
            long began = Stopwatch.GetTimestamp();
            try
            {
                int length = checked(frame.Stride * frame.Height);
                pixels = ArrayPool<byte>.Shared.Rent(length);
                frame.Pixels.Span.CopyTo(pixels);
                entry.CopyMs = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                if (!_queue.Writer.TryWrite(new(pixels, length, entry, Stopwatch.GetTimestamp())))
                    throw new IOException("The diagnostic image writer is closed.");
            }
            catch (Exception error)
            {
                if (pixels is not null) ArrayPool<byte>.Shared.Return(pixels);
                _slots.Release(); entry.ImageStatus = "copyFailed"; _dropped++;
                Fail(error);
            }
        }
    }

    internal override void Stop(string reason = "Recording stopped by the player.")
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true; _stopReason = reason; _message = reason + " Saving diagnostic recording…";
            _queue.Writer.TryComplete();
        }
    }
    private void Fail(Exception error)
    {
        lock (_gate) { _failed = true; Stop(); _message = "Diagnostic recording failed: " + error.Message; }
    }
    private async Task WriteFrames()
    {
        try
        {
            await foreach (var pending in _queue.Reader.ReadAllAsync())
            {
                try
                {
                    var entry = pending.Entry;
                    if (_failed) { entry.ImageStatus = "writerFailed"; lock (_gate) _dropped++; continue; }
                    if (_atLimit || _byteLimit is { } limitBefore && _bytes >= limitBefore) { entry.ImageStatus = "sizeLimit"; lock (_gate) _dropped++; continue; }
                    if (Experimental && new DriveInfo(DriveRoot).AvailableFreeSpace <= DiskReserve + pending.Length + (64L << 20))
                    {
                        entry.ImageStatus = "diskReserve";
                        lock (_gate) _dropped++;
                        Stop("Recording stopped to keep 5 GiB free.");
                        continue;
                    }
                    long began = Stopwatch.GetTimestamp();
                    entry.QueueMs = Stopwatch.GetElapsedTime(pending.QueuedAt, began).TotalMilliseconds;
                    string name = $"frame-{entry.Sequence:D8}.bgra.gz";
                    using (var file = _createStream(Path.Combine(DirectoryPath, name)))
                    {
                        using (var gzip = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true))
                            gzip.Write(pending.Pixels, 0, pending.Length);
                        entry.CompressedBytes = file.Position;
                    }
                    if (Experimental && _byteLimit is { } budget && entry.CompressedBytes > budget - _bytes)
                    {
                        File.Delete(Path.Combine(DirectoryPath, name));
                        entry.CompressedBytes = 0;
                        entry.ImageStatus = "sizeLimit";
                        lock (_gate) { _dropped++; _atLimit = true; }
                        Stop("The diagnostic image budget was reached.");
                        continue;
                    }
                    entry.File = name; entry.ImageStatus = "saved";
                    entry.WriteMs = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                    bool checkDisk = false;
                    lock (_gate)
                    {
                        _bytes += entry.CompressedBytes; _stored++;
                        if (_byteLimit is { } limitAfter && _bytes >= limitAfter)
                            Stop("The diagnostic size limit was reached.");
                        else if (_byteLimit is null && (_stored % 50) == 0)
                            checkDisk = true;
                    }
                    if (checkDisk && new DriveInfo(DriveRoot).AvailableFreeSpace < MinimumFreeDiskBytes)
                        Stop("Free disk space dropped below 512 MiB.");
                }
                catch (Exception error) { pending.Entry.ImageStatus = "writeFailed"; lock (_gate) _dropped++; Fail(error); }
                finally { ArrayPool<byte>.Shared.Return(pending.Pixels); _slots.Release(); }
            }
        }
        catch (Exception error) { Fail(error); }
        finally
        {
            try
            {
                lock (_gate)
                {
                    if (!_failed) _message = _stored == 0 ? "No frames were recorded. Start another diagnostic recording while the preview is running."
                        : $"Diagnostic recording saved: {_stored} images, {_dropped} images skipped. Detection details retained for all {_frames.Count} observed frames.";
                    if (Experimental && !_failed && _stopReason is not null) _message = _stopReason + " " + _message;
                    _finalized = true;
                    WriteManifest();
                }
            }
            catch (Exception error) { lock (_gate) { _failed = true; _finalized = true; _message = "Could not save the diagnostic report: " + error.Message; } }
        }
    }
    private void WriteManifest()
    {
        string path = Path.Combine(DirectoryPath, "diagnostic.json"), temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new
        {
            version = 1, createdAtUtc = CreatedAt, stopwatchFrequency = Stopwatch.Frequency, startedTicks = Started,
            finalized = _finalized, failed = _failed, message = _message, stopReason = _stopReason, context = Context,
            scope = "Diagnostic observations, not training labels. Exact native-resolution BGRA8 images are individually gzip-compressed; row layout is given per frame. Controller states are sampled with each processed frame, not a complete output-delivery trace. Capture timestamps are local PC receipt, not Xbox render time. Recording adds copying/compression/disk work; skipped images and copy/queue/write times are explicit.",
            limits = new { durationSeconds = _duration?.TotalSeconds, compressedBytes = _byteLimit, sizeLimitMayExceedByOneImage = !Experimental, pendingImages = 3, maximumFrames = _duration is null && _byteLimit is null ? (int?)null : MaximumFrames },
            observedFrames = _frames.Count, storedFrames = _stored, droppedFrames = _dropped, compressedBytes = _bytes, frames = _frames
        }, Json));
        File.Move(temporary, path, true);
    }
    public override void Dispose()
    {
        Stop(); _timeout?.Dispose(); _writer.GetAwaiter().GetResult();
    }
}
