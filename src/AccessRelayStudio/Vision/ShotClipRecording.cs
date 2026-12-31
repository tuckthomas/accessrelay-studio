using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

// Input, OCR and capture producers never wait for encoding or file I/O. Only the encoder
// worker owns the rolling window. The disk worker sees finished, immutable cuts.
internal sealed class ShotClipRecording : DiagnosticRecording
{
    private const int PreRollMs = 300, FeedbackTailMs = 500, NoFeedbackMs = 4000;
    private static long Ticks(int ms) => Stopwatch.Frequency * ms / 1000;
    private abstract record Work;
    private sealed record Press(long Generation, VisionTriggerSample Trigger) : Work;
    private sealed record Result(VisionActionReceipt Receipt, long Captured, object? Feedback) : Work;
    private sealed record Frame(FrameEntry Entry, long Queued) : Work
    {
        internal byte[]? Pixels, Packet;
        internal nint Texture;
        internal bool Counted;
    }
    private sealed class Shot(int number, Press press)
    {
        internal readonly int Number = number;
        internal readonly Press Press = press;
        internal readonly List<Frame> Frames = [];
        internal CompressedShotRing.Cut? Cut;
        internal long End = press.Trigger.Timestamp + Ticks(NoFeedbackMs);
        internal long? FeedbackTicks;
        internal VisionActionReceipt? Attempt;
        internal object? Feedback;
        internal string EndReason = "timeout";
    }
    private sealed record Clip(int Number, long PressTicks, string Report, string? Video, int VideoFrames,
        int SkippedFrames, string EndReason, long? FeedbackTicks);
    private readonly VisionDiagnosticEvents _events;
    private readonly Channel<Work> _incoming = Channel.CreateBounded<Work>(new BoundedChannelOptions(1024) { SingleReader = true });
    private readonly Channel<Shot> _cuts = Channel.CreateBounded<Shot>(new BoundedChannelOptions(3) { SingleReader = true, SingleWriter = true });
    private readonly SemaphoreSlim _slots = new(10, 10);
    private readonly Queue<Frame> _recent = new(), _encoding = new();
    private readonly List<Shot> _shots = [];
    private readonly List<Clip> _clips = [];
    private DiagnosticVideoPipeline? _encoder;
    private readonly GpuShotPool? _gpu;
    private readonly ICompressedVideoSource? _sourceTap;
    private readonly CompressedShotRing? _ring;
    private int _width, _height, _presses, _clipCount;
    private long _observed, _stored, _dropped, _bytes, _lastTicks, _source;
    private string? _stopReason, _failure;
    private volatile bool _finalized;
    internal override bool AcceptingFrames => Volatile.Read(ref _stopReason) is null;
    internal override Task Completion { get; }

    internal override VisionDiagnosticStatus Snapshot
    {
        get
        {
            int clips = Volatile.Read(ref _clipCount);
            string? failure = Volatile.Read(ref _failure), stopped = Volatile.Read(ref _stopReason);
            string message = failure is not null ? "Diagnostic recording failed. " + failure
                : !_finalized ? stopped is null ? "Recording shot clips. Press the assigned trigger to save a shot." : "Saving shot clips…"
                : clips > 0 ? $"Saved {clips} shot clip{(clips == 1 ? "" : "s")} with detection and timing details."
                : _clips.Count == 0 ? "No trigger presses were recorded." : "No video frames were available. Shot details were saved.";
            return new(stopped is null, _finalized, failure is not null, DirectoryPath, Interlocked.Read(ref _observed),
                Interlocked.Read(ref _stored), Interlocked.Read(ref _dropped), message) { SavedClips = clips };
        }
    }

    internal ShotClipRecording(string parent, object context, VisionDiagnosticEvents events, DiagnosticVideoPipeline? encoder, ICompressedVideoSource? source = null, bool gpu = false)
        : base(parent, context)
    {
        _events = events;
        _encoder = encoder;
        if (gpu) _gpu = new();
        if ((gpu ? 1 : 0) + (encoder != null ? 1 : 0) + (source != null ? 1 : 0) != 1) throw new ArgumentException("Select exactly one clip source.");
        _sourceTap = source;
        if (source != null) _ring = new();
        WriteManifest();
        source?.AttachDiagnostics(_ring!);
        _events.Pressed += OnPress;
        _events.Attempted += OnAttempt;
        Completion = Task.Run(ProcessAsync);
    }

    private void OnPress(long generation, VisionTriggerSample trigger) => Enqueue(new Press(generation, trigger));
    private void OnAttempt(VisionActionReceipt receipt) => Enqueue(new Result(receipt, 0, null));
    internal void Feedback(VisionActionReceipt receipt, long captured, object entry) => Enqueue(new Result(receipt, captured, entry));

    private bool Enqueue(Work work)
    {
        if (_incoming.Writer.TryWrite(work)) return true;
        if (Volatile.Read(ref _stopReason) is null) Fail(new IOException("The diagnostic video queue filled up."));
        return false;
    }

    protected override void Record(CapturedVisionFrame frame, FrameEntry entry)
    {
        if (Volatile.Read(ref _stopReason) is not null) return;
        long began = Stopwatch.GetTimestamp();
        var item = new Frame(entry, began);
        if (_ring != null) { Enqueue(item); return; }
        if (_gpu != null)
        {
            if (frame.Surface is not D3D11ClassifiedSurface surface)
            {
                Fail(new IOException("GPU clips require a D3D11 classified source. Select compressed clips instead."));
                return;
            }
            try { item.Texture = surface.SnapshotForClip(_gpu); }
            catch (Exception error) { Fail(error); return; }
            if (item.Texture == 0) entry.ImageStatus = "encoderQueueFull";
            if (!Enqueue(item)) Release(item);
            return;
        }
        if (_slots.Wait(0))
        {
            try
            {
                var pixels = frame.Pixels.Span;
                item.Pixels = ArrayPool<byte>.Shared.Rent(pixels.Length);
                pixels.CopyTo(item.Pixels);
                entry.CopyMs = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
            }
            catch (Exception error)
            {
                if (item.Pixels is not null) ArrayPool<byte>.Shared.Return(item.Pixels);
                _slots.Release();
                Fail(error);
                return;
            }
        }
        else entry.ImageStatus = "encoderQueueFull";
        if (!Enqueue(item)) Release(item);
    }

    private void Release(Frame frame)
    {
        if (frame.Texture != 0) { _gpu!.Return(frame.Texture); frame.Texture = 0; }
        if (frame.Pixels is not { } data) return;
        frame.Pixels = null;
        ArrayPool<byte>.Shared.Return(data);
        _slots.Release();
    }

    internal override void Stop(string reason = "Recording stopped by the player.")
    {
        if (Interlocked.CompareExchange(ref _stopReason, reason, null) is not null) return;
        _sourceTap?.DetachDiagnostics(_ring!);
        _ring?.SourceEnded(reason);
        _events.Pressed -= OnPress;
        _events.Attempted -= OnAttempt;
        _incoming.Writer.TryComplete();
    }

    private void Fail(Exception error)
    {
        Interlocked.CompareExchange(ref _failure, error.GetBaseException().Message, null);
        Stop("Video recording failed.");
    }

    public override void Dispose()
    {
        Stop();
        Completion.GetAwaiter().GetResult();
    }

    private async Task ProcessAsync()
    {
        Task writer = Task.Run(SaveAsync);
        try
        {
            await foreach (var item in _incoming.Reader.ReadAllAsync())
            {
                switch (item)
                {
                    case Press start:
                        if (_shots.Count >= 64) throw new IOException("Too many simultaneous shot clips.");
                        var shot = new Shot(++_presses, start);
                        shot.Frames.AddRange(_recent.Where(f => InWindow(shot, f.Entry.CaptureTicks)));
                        _shots.Add(shot);
                        break;
                    case Result result:
                        Apply(result);
                        break;
                    case Frame frame:
                        Accept(frame);
                        break;
                }
                await CloseReadyAsync(false);
            }
            if (_encoder != null) DrainEncoder();
            await CloseReadyAsync(true);
        }
        catch (Exception error) { Fail(error); }
        finally
        {
            _encoder?.Dispose();
            while (_incoming.Reader.TryRead(out var pending)) if (pending is Frame frame) Release(frame);
            _gpu?.Dispose();
            _ring?.Dispose();
            _encoding.Clear(); _recent.Clear(); _shots.Clear();
            _cuts.Writer.TryComplete();
            await writer;
            _finalized = true;
            try { WriteManifest(); }
            catch (Exception error) { Fail(error); }
        }
    }

    private static bool InWindow(Shot shot, long ticks) => ticks >= shot.Press.Trigger.Timestamp - Ticks(PreRollMs)
        && ticks <= shot.Press.Trigger.Timestamp + Ticks(NoFeedbackMs + FeedbackTailMs);

    private void Apply(Result result)
    {
        // A later press may arrive while OCR is still reading the prior shot.
        var shot = _shots.FirstOrDefault(s => s.Press.Generation == result.Receipt.SessionGeneration
            && (s.Press.Trigger.Timestamp == result.Receipt.TriggerSample?.Timestamp ||
                (s.Attempt?.Id == result.Receipt.Id && s.Attempt.RunId == result.Receipt.RunId)));
        if (shot is null) return;
        var trigger = shot.Press.Trigger;
        shot.Attempt = result.Receipt with { TriggerSample = trigger };
        if (result.Feedback is null) return;
        shot.Feedback = result.Feedback;
        if (result.Captured < trigger.Timestamp || result.Captured > trigger.Timestamp + Ticks(NoFeedbackMs)) return;
        shot.FeedbackTicks = result.Captured;
        shot.End = result.Captured + Ticks(FeedbackTailMs);
        shot.EndReason = "feedback";
    }

    private async Task CloseReadyAsync(bool stopping)
    {
        for (int i = 0; i < _shots.Count;)
        {
            Shot shot = _shots[i];
            // Give OCR time to finish evaluating the last frame without extending the saved cut.
            long ready = shot.End + (shot.FeedbackTicks is null ? Ticks(250) : 0);
            if (!stopping && (_lastTicks <= ready || (_encoding.TryPeek(out var pending) && pending.Entry.CaptureTicks <= shot.End)))
            { i++; continue; }
            if (_lastTicks < shot.End) shot.EndReason = "stopped";
            shot.Frames.RemoveAll(f => f.Entry.CaptureTicks > shot.End);
            shot.Cut = _ring?.Slice(shot.Frames.Select(f => f.Entry));
            _shots.RemoveAt(i);
            try { await _cuts.Writer.WriteAsync(shot); }
            catch { shot.Cut?.Dispose(); throw; }
        }
    }

    private void Accept(Frame frame)
    {
        var f = frame.Entry;
        Interlocked.Increment(ref _observed);
        f.QueueMs = Stopwatch.GetElapsedTime(frame.Queued).TotalMilliseconds - f.CopyMs;
        try
        {
            if (_lastTicks != 0 && (f.Width != _width || f.Height != _height || f.SourceGeneration != _source))
            {
                // Never splice two streams or incompatible video formats into one file.
                Stop("The capture source or resolution changed.");
                return;
            }
            _width = f.Width; _height = f.Height; _source = f.SourceGeneration;
            if (f.CaptureTicks <= _lastTicks)
            {
                f.ImageStatus = "nonMonotonicTime";
                Release(frame);
            }
            _lastTicks = Math.Max(f.CaptureTicks, _lastTicks);
            while (_recent.TryPeek(out var old) && old.Entry.CaptureTicks < _lastTicks - Ticks(PreRollMs)) _recent.Dequeue();
            _recent.Enqueue(frame);
            foreach (var shot in _shots) if (InWindow(shot, f.CaptureTicks)) shot.Frames.Add(frame);

            if (frame.Texture != 0)
            {
                _encoder ??= DiagnosticVideoPipeline.GpuEncoder(_gpu!, f.Width, f.Height);
                _encoding.Enqueue(frame);
                _encoder.EncodeTexture(_gpu!, ref frame.Texture);
            }
            if (frame.Pixels is not null)
            {
                _encoding.Enqueue(frame);
                try { _encoder!.Encode(ref frame.Pixels, checked(f.Stride * f.Height)); }
                finally { if (frame.Pixels is null) _slots.Release(); }
            }
            Receive(false);
        }
        finally { Release(frame); }
    }

    private void Receive(bool drain)
    {
        while (_encoding.Count > 0)
        {
            // Bound native appsrc backlog too. This wait can only stall the encoder worker.
            byte[]? packet = _encoder!.Read(drain || _encoding.Count >= 8);
            if (packet is null) return;
            var frame = _encoding.Dequeue();
            frame.Packet = packet;
            frame.Entry.CompressedBytes = packet.Length;
            frame.Entry.ImageStatus = "encoded";
            frame.Entry.WriteMs = Stopwatch.GetElapsedTime(frame.Queued).TotalMilliseconds - frame.Entry.CopyMs - frame.Entry.QueueMs;
        }
    }

    private void DrainEncoder()
    {
        _encoder!.Finish();
        Receive(true);
    }

    private async Task SaveAsync()
    {
        try
        {
            await foreach (var shot in _cuts.Reader.ReadAllAsync())
                using (shot.Cut) Save(shot);
        }
        catch (Exception error)
        {
            Fail(error);
            _cuts.Writer.TryComplete(error);
            while (_cuts.Reader.TryRead(out var pending)) pending.Cut?.Dispose();
        }
    }

    private void Save(Shot shot)
    {
        string name = $"shot-{shot.Number:D5}";
        var samples = shot.Cut?.Samples ?? shot.Frames.Where(f => f.Packet is not null).Select(f => (f.Entry.CaptureTicks, f.Packet!, Length: f.Packet!.Length)).ToArray();
        string? video = null;
        if (samples.Length > 0)
        {
            if (new DriveInfo(DriveRoot).AvailableFreeSpace < MinimumFreeDiskBytes + samples.Sum(s => (long)s.Length))
                throw new IOException("Insufficient disk space for the next shot clip.");
            video = name + ".mp4";
            string path = Path.Combine(DirectoryPath, video);
            try
            {
                DiagnosticVideoPipeline.WriteMp4(path + ".tmp", samples, shot.Cut?.Caps);
                File.Move(path + ".tmp", path);
                _bytes += new FileInfo(path).Length;
            }
            finally { File.Delete(path + ".tmp"); }
        }
        bool Saved(Frame f) => shot.Cut?.Matched.Contains(f.Entry.CaptureTicks) ?? (f.Packet != null);
        var clip = new Clip(shot.Number, shot.Press.Trigger.Timestamp, name + ".json", video,
            samples.Length, shot.Frames.Count(f => !Saved(f)), shot.EndReason, shot.FeedbackTicks);
        var press = shot.Press.Trigger;
        WriteJson(clip.Report, new
        {
            version = 2, stopwatchFrequency = Stopwatch.Frequency, shot = clip,
            trigger = new { press.Timestamp, press.LeftX, press.LeftY, press.ComposedLeftX, press.ComposedLeftY, press.MovementHistory },
            sessionGeneration = shot.Press.Generation, attempt = shot.Attempt, feedback = shot.Feedback,
            videoStartTicks = samples.Length == 0 ? (long?)null : samples[0].CaptureTicks,
            frames = shot.Frames.Select(f => shot.Cut == null ? f.Entry : f.Entry with
            { ImageStatus = Saved(f) ? "encoded" : "unmatchedSourcePts" })
        });
        foreach (var frame in shot.Frames)
        {
            if (frame.Counted) continue;
            frame.Counted = true;
            if (Saved(frame)) Interlocked.Increment(ref _stored);
            else Interlocked.Increment(ref _dropped);
        }
        _clips.Add(clip);
        if (video is not null) Interlocked.Increment(ref _clipCount);
        WriteManifest();
    }

    private void WriteManifest()
    {
        var state = Snapshot;
        WriteJson("diagnostic.json", new
        {
            version = 2, createdAtUtc = CreatedAt, stopwatchFrequency = Stopwatch.Frequency, startedTicks = Started,
            finalized = _finalized, state.Failed, state.Message, stopReason = _stopReason, context = Context,
            scope = "Local capture timestamps. Silent native-resolution H.264 video is compressed. Detection and controller data refer to original analyzed frames. Overlapping clips count each source frame once.",
            encoder = _encoder?.Name ?? (_gpu != null ? "GPU" : "H264 source"), preRollMs = PreRollMs, feedbackTailMs = FeedbackTailMs, noFeedbackMs = NoFeedbackMs,
            state.ObservedFrames, state.StoredFrames, state.DroppedFrames, compressedBytes = _bytes, clips = _clips.OrderBy(c => c.Number)
        });
    }

    private void WriteJson(string name, object value)
    {
        string path = Path.Combine(DirectoryPath, name);
        using (var stream = File.Create(path + ".tmp")) JsonSerializer.Serialize(stream, value, Json);
        File.Move(path + ".tmp", path, true);
    }
}
