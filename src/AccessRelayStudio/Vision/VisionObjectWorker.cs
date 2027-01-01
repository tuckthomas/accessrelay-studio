using System.Diagnostics;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

/// <summary>What the detector did since it started. Times are in milliseconds and null until measured.</summary>
internal sealed record VisionObjectTelemetry(string? ModelId, VisionObjectState State, string? Provider, string? Reason, int Consumers)
{
    internal static readonly VisionObjectTelemetry Off = new(null, VisionObjectState.Off, null, null, 0);
    internal ulong MetricsId { get; init; }
    public bool MetricsAvailable { get; init; } = true;
    public long? ThumbnailDrops { get; init; }
    public long? InferenceDrops { get; init; }
    public long Admitted { get; init; }
    public long Completed { get; init; }
    // A newer frame replaced one that was still waiting.
    public long QueueDrops { get; init; }
    // The result was too old, or its video source had changed.
    public long StaleDrops { get; init; }
    public long OutOfOrder { get; init; }
    // A multiple-frame model did not have the required earlier frames.
    public long HistoryGaps { get; init; }
    public long Reads { get; init; }
    public long LateReads { get; init; }
    public VisionObjectTiming? Inference { get; init; }
    public VisionObjectTiming? CaptureToUse { get; init; }
    public VisionObjectTiming? Copy { get; init; }
}

internal sealed record VisionObjectTiming(int Count, double P50Ms, double P95Ms, double P99Ms);

/// <summary>The most recent samples. One lock guards short array copies only.</summary>
internal sealed class VisionObjectTimes
{
    private readonly double[] _values = new double[512];
    private int _count, _next;
    internal void Add(double value)
    {
        lock (_values)
        {
            _values[_next] = value;
            _next = (_next + 1) % _values.Length;
            _count = Math.Min(_count + 1, _values.Length);
        }
    }
    internal VisionObjectTiming? Read()
    {
        double[] sorted;
        lock (_values) sorted = _values[.._count];
        if (sorted.Length == 0) return null;
        Array.Sort(sorted);
        double At(double p) => sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1)];
        return new(sorted.Length, At(.5), At(.95), At(.99));
    }
}

/// <summary>Runs one loaded model on its own thread. The capture thread lends a frame only while a small
/// copy is made. One newer frame can wait. Nothing waits for inference except disposal.</summary>
internal sealed class VisionObjectWorker : IDisposable
{
    private const int HistoryLimit = 8, ResultLimit = 8, MinimumGapMs = 8;

    // Each queued frame and each history entry owns one reference. The buffer returns once.
    internal sealed class Slot(int bytes)
    {
        internal readonly byte[] Pixels = GC.AllocateUninitializedArray<byte>(bytes);
        internal VisionLetterbox Fit;
        internal long Ticks, Sequence;
        internal int References;
        internal byte[]? Scene;
    }

    private sealed record Job(Slot[] Frames, long Generation)
    {
        internal Slot Newest => Frames[^1];
    }

    private readonly VisionObjectManifest _manifest;
    private readonly VisionObjectInput _shape;
    private readonly Func<string?, (IVisionObjectModel Model, string? Fallback)> _open;
    private readonly Func<long> _clock;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new();
    private readonly Stack<Slot> _free = [];
    private readonly List<Slot> _history = [];
    private readonly Thread _thread;
    private readonly Task _previous;
    private readonly VisionObjectTimes _inference = new(), _use = new(), _copy = new();
    private Job? _queued;
    private int _allocated;
    private bool _disposed;
    // One worker writes this array. Readers take a complete immutable snapshot.
    private volatile VisionObjectDetections[] _results = [];
    private volatile VisionObjectTelemetry _status;
    private long _generation = -1, _lastTicks, _lastAdmitted;
    private int _width, _height;
    private long _admitted, _completed, _queueDrops, _staleDrops, _outOfOrder, _gaps, _reads, _late;

    /// <summary>The opener receives a CUDA failure when it must try the next provider.</summary>
    internal VisionObjectWorker(VisionObjectManifest manifest, Func<string?, (IVisionObjectModel Model, string? Fallback)> open,
        Task? previous = null, Func<long>? clock = null)
    {
        _manifest = manifest;
        _shape = manifest.Input!;
        _open = open;
        _previous = previous ?? Task.CompletedTask;
        _clock = clock ?? Stopwatch.GetTimestamp;
        _status = new(manifest.ModelId, VisionObjectState.Loading, null, null, 0);
        _thread = new(Work) { IsBackground = true, Name = "AccessRelay objects", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    internal VisionObjectState State => _status.State;
    internal VisionObjectDetections? Latest => _results is [.., var latest] ? latest : null;
    /// <summary>Buffers held by the queue, the history or the model. It is zero after disposal.</summary>
    internal int Outstanding { get { lock (_gate) return _allocated - _free.Count; } }

    internal VisionObjectTelemetry Telemetry(int consumers) => _status with
    {
        Consumers = consumers, Admitted = Interlocked.Read(ref _admitted), Completed = Interlocked.Read(ref _completed),
        QueueDrops = Interlocked.Read(ref _queueDrops), StaleDrops = Interlocked.Read(ref _staleDrops),
        OutOfOrder = Interlocked.Read(ref _outOfOrder), HistoryGaps = Interlocked.Read(ref _gaps),
        Reads = Interlocked.Read(ref _reads), LateReads = Interlocked.Read(ref _late),
        Inference = _inference.Read(), CaptureToUse = _use.Read(), Copy = _copy.Read()
    };

    /// <summary>Call from the capture thread. An aligned frame is one that the pose model also received.</summary>
    internal bool Offer(CapturedVisionFrame frame, bool aligned)
    {
        if (_disposed || _status.State != VisionObjectState.Current) return false;
        long ticks = frame.CaptureTicks;
        if (frame.SourceGeneration != _generation || frame.Width != _width || frame.Height != _height)
        {
            Clear();
            Volatile.Write(ref _generation, frame.SourceGeneration);
            (_width, _height, _lastTicks, _lastAdmitted) = (frame.Width, frame.Height, 0, 0);
        }
        else if (ticks <= _lastTicks) { Interlocked.Increment(ref _outOfOrder); return false; }
        _lastTicks = ticks;
        if (_lastAdmitted > 0 && Milliseconds(_lastAdmitted, ticks) < (aligned ? MinimumGapMs : _manifest.IntervalMs)) return false;
        var region = _shape.Region ?? new(0, 0, 1, 1);
        long start = Stopwatch.GetTimestamp();
        var slot = Rent();
        try
        {
            slot.Fit = VisionLetterbox.Fit(frame.Width, frame.Height, region, _shape.Width, _shape.Height);
            VisionPoseWorker.CopyThumbnail(frame, region, slot.Fit.ContentWidth, slot.Fit.ContentHeight, slot.Pixels);
        }
        catch (Exception error)
        {
            Release(slot);
            if (!D3D11ClassifiedSurface.Unavailable(error)) throw;
            Fail("The frame copy is unavailable: " + error.GetBaseException().Message);
            return false;
        }
        (slot.Ticks, slot.Sequence) = (ticks, frame.Sequence);
        _lastAdmitted = ticks;
        _copy.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        if (Select(slot) is not { } frames) { Interlocked.Increment(ref _gaps); return false; }
        Interlocked.Increment(ref _admitted);
        Job? replaced;
        lock (_gate) (replaced, _queued) = (_queued, new(frames, frame.SourceGeneration));
        if (replaced is not null) { Interlocked.Increment(ref _queueDrops); Release(replaced); }
        _wake.Set();
        return true;
    }

    // The caller's reference moves to the returned job, or is released after a gap.
    private Slot[]? Select(Slot newest)
    {
        if (_shape.Frames == 1) return [newest];
        newest.Scene = Scene(newest);
        // A camera cut makes earlier frames unrelated.
        if (_history is [.., var last] && Cut(last.Scene!, newest.Scene)) ClearHistory();
        var frames = new Slot[_shape.Frames];
        frames[^1] = newest;
        bool complete = true;
        for (int back = 1; back < frames.Length && complete; back++)
        {
            Slot? best = null;
            double error = _shape.ToleranceMs;
            foreach (var old in _history)
            {
                double off = Math.Abs(Milliseconds(old.Ticks, newest.Ticks) - back * _shape.SpacingMs);
                if (off <= error) (best, error) = (old, off);
            }
            if (best is null) complete = false;
            else frames[^(back + 1)] = best;
        }
        lock (_gate)
        {
            newest.References++;
            _history.Add(newest);
            if (complete) for (int i = 0; i + 1 < frames.Length; i++) frames[i].References++;
        }
        while (_history.Count > HistoryLimit) { Release(_history[0]); _history.RemoveAt(0); }
        if (complete) return frames;
        Release(newest);
        return null;
    }

    // Compare 16 by 9 average brightness. Ordinary play and camera movement change far fewer cells.
    private static byte[] Scene(Slot slot)
    {
        var cells = new byte[16 * 9];
        int w = slot.Fit.ContentWidth, h = slot.Fit.ContentHeight;
        for (int y = 0; y < 9; y++)
            for (int x = 0; x < 16; x++)
            {
                int sum = 0;
                for (int s = 0; s < 16; s++)
                {
                    int px = Math.Min(w - 1, (int)((x + (s % 4 + .5) / 4) * w / 16)), py = Math.Min(h - 1, (int)((y + (s / 4 + .5) / 4) * h / 9));
                    int at = (py * w + px) * 4;
                    sum += slot.Pixels[at] + 2 * slot.Pixels[at + 1] + slot.Pixels[at + 2];
                }
                cells[y * 16 + x] = (byte)(sum / 64);
            }
        return cells;
    }
    private static bool Cut(byte[] a, byte[] b)
    {
        int difference = 0;
        for (int i = 0; i < a.Length; i++) difference += Math.Abs(a[i] - b[i]);
        return difference > 38 * a.Length;
    }

    /// <summary>The nearest result for this moment. Every other state asks the caller to use its fallback.</summary>
    internal (VisionObjectState State, VisionObjectDetections? Detections) Read(long captureTicks, long sourceGeneration)
    {
        var state = _status.State;
        if (state != VisionObjectState.Current) return (state, null);
        Interlocked.Increment(ref _reads);
        VisionObjectDetections? best = null;
        double skew = _manifest.MaximumSkewMs;
        long now = _clock();
        foreach (var result in _results)
        {
            if (result.SourceGeneration != sourceGeneration || Milliseconds(result.CaptureTicks, now) > _manifest.MaximumAgeMs) continue;
            double off = Math.Abs(Milliseconds(result.CaptureTicks, captureTicks));
            if (off <= skew) (best, skew) = (result, off);
        }
        if (best is null) { Interlocked.Increment(ref _late); return (VisionObjectState.Late, null); }
        _use.Add(Milliseconds(best.CaptureTicks, now));
        return (VisionObjectState.Current, best);
    }

    private void Work()
    {
        IVisionObjectModel? model = null;
        try
        {
            // The previous model leaves video memory before this one loads.
            try { _previous.Wait(_lifetime.Token); }
            catch (AggregateException) { }
            model = Load(null);
            var stop = _lifetime.Token;
            WaitHandle[] waits = [stop.WaitHandle, _wake];
            while (model is not null && WaitHandle.WaitAny(waits) != 0)
            {
                Job? job;
                lock (_gate) (job, _queued) = (_queued, null);
                if (job is null) continue;
                try
                {
                    if (Expired(job)) { Interlocked.Increment(ref _staleDrops); continue; }
                    long start = Stopwatch.GetTimestamp();
                    var objects = model.Detect(Array.ConvertAll(job.Frames, f => new VisionObjectImage(f.Pixels, f.Fit)), stop);
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    _inference.Add(elapsed);
                    Interlocked.Increment(ref _completed);
                    if (Expired(job)) { Interlocked.Increment(ref _staleDrops); continue; }
                    var result = new VisionObjectDetections(_manifest.ModelId, job.Newest.Ticks, job.Generation, job.Newest.Sequence, objects)
                    { CompletedTicks = _clock(), ProcessingMs = elapsed };
                    var kept = _results.Where(r => r.SourceGeneration == job.Generation).TakeLast(ResultLimit - 1);
                    _results = [.. kept, result];
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception error) when (!stop.IsCancellationRequested)
                {
                    string reason = error.GetBaseException().Message;
                    Trace.TraceWarning("Object detection stopped ({0}: {1}). Add-ons use their own detection.", error.GetType().Name, reason);
                    bool cuda = model.ExecutionProvider.StartsWith("CUDA", StringComparison.Ordinal);
                    model.Dispose();
                    model = null;
                    if (cuda) model = Load("CUDA stopped: " + reason);
                    else Fail(reason);
                }
                finally { Release(job); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Fail(error.GetBaseException().Message); }
        finally { model?.Dispose(); }
    }

    private IVisionObjectModel? Load(string? failure)
    {
        IVisionObjectModel? model = null;
        try
        {
            (model, string? fallback) = _open(failure);
            // The first run compiles kernels. Do it before a frame depends on the result.
            var fit = VisionLetterbox.Fit(_shape.Width, _shape.Height, new(0, 0, 1, 1), _shape.Width, _shape.Height);
            var blank = new byte[_shape.Width * _shape.Height * 4];
            model.Detect([.. Enumerable.Repeat(new VisionObjectImage(blank, fit), _shape.Frames)], _lifetime.Token);
            _status = _status with { State = VisionObjectState.Current, Provider = model.ExecutionProvider, Reason = fallback };
            return model;
        }
        catch (Exception error)
        {
            model?.Dispose();
            _lifetime.Token.ThrowIfCancellationRequested();
            Fail(error.GetBaseException().Message);
            return null;
        }
    }

    private void Fail(string reason)
    {
        _status = _status with { State = VisionObjectState.Failed, Reason = reason };
        _results = [];
    }

    private bool Expired(Job job) => job.Generation != Volatile.Read(ref _generation) || Milliseconds(job.Newest.Ticks, _clock()) > _manifest.MaximumAgeMs;
    private static double Milliseconds(long from, long to) => (to - from) * 1000d / Stopwatch.Frequency;

    private Slot Rent()
    {
        lock (_gate)
        {
            if (!_free.TryPop(out var slot))
            {
                slot = new(_shape.Width * _shape.Height * 4);
                _allocated++;
            }
            slot.References = 1;
            slot.Scene = null;
            return slot;
        }
    }
    private void Release(Slot slot)
    {
        lock (_gate)
        {
            if (slot.References <= 0) throw new InvalidOperationException("A detector buffer was released twice.");
            if (--slot.References == 0) _free.Push(slot);
        }
    }
    private void Release(Job job) { foreach (var slot in job.Frames) Release(slot); }
    private void ClearHistory()
    {
        foreach (var slot in _history) Release(slot);
        _history.Clear();
    }
    private void Clear()
    {
        Job? job;
        lock (_gate) (job, _queued) = (_queued, null);
        if (job is not null) { Interlocked.Increment(ref _staleDrops); Release(job); }
        ClearHistory();
    }

    /// <summary>Waits for one inference to stop. Do not call it from the capture thread.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _thread.Join();
        Clear();
        _status = _status with { State = VisionObjectState.Off };
        _results = [];
        _wake.Dispose();
        _lifetime.Dispose();
    }
}

/// <summary>Connects one capture session to the detector for its title. The capture thread owns
/// <see cref="Update"/> and <see cref="Offer"/>. Any thread may read.</summary>
internal sealed class VisionObjectHost(Func<VisionObjectPlan, Task, VisionObjectWorker>? create = null) : IVisionObjectDetector, IDisposable
{
    private readonly Func<VisionObjectPlan, Task, VisionObjectWorker> _create = create ??
        ((plan, previous) => new(plan.Manifest, plan.Open, previous));
    private readonly List<string> _consumers = [];
    private Task _retired = Task.CompletedTask;
    private VisionObjectPolicy? _applied;
    private VisionObjectPlan? _plan;
    private volatile VisionObjectWorker? _worker;
    private volatile VisionObjectPolicy _policy = VisionObjectPolicy.None;
    private volatile int _active;

    /// <summary>Replace the snapshot to change a mode. Reads use it immediately.</summary>
    internal VisionObjectPolicy Policy { get => _policy; set => _policy = value; }
    internal VisionObjectTelemetry Telemetry => _worker?.Telemetry(_active) ?? VisionObjectTelemetry.Off;
    internal VisionObjectDetections? Latest => _worker?.Latest;

    /// <summary>Name the running add-ons for this frame. An unchanged list costs one comparison.</summary>
    internal void Update(ReadOnlySpan<string?> running)
    {
        var policy = _policy;
        bool same = ReferenceEquals(policy, _applied) && running.Length == _consumers.Count;
        for (int i = 0; same && i < running.Length; i++) same = _consumers[i] == (running[i] ?? "");
        if (same) return;
        _applied = policy;
        _consumers.Clear();
        foreach (string? id in running) _consumers.Add(id ?? "");
        // The first enabled add-on selects the title's model. Others share it.
        var wanted = _consumers.Distinct().Where(id => policy.Mode(id) != VisionObjectMode.Heuristics).Select(policy.Plan).OfType<VisionObjectPlan>().ToArray();
        var plan = wanted.FirstOrDefault();
        _active = wanted.Count(p => p.Equals(plan));
        if (Equals(plan, _plan)) return;
        _plan = plan;
        if (_worker is { } old)
        {
            _worker = null;
            // Disposal can wait for one inference, so it runs away from capture.
            _retired = Task.WhenAll(_retired, Task.Run(old.Dispose));
        }
        if (plan is not null) _worker = _create(plan, _retired);
    }

    internal void Offer(CapturedVisionFrame frame, bool aligned) => _worker?.Offer(frame, aligned);

    public VisionObjectRead Read(string? consumer, long captureTicks, long sourceGeneration)
    {
        var policy = _policy;
        var mode = policy.Mode(consumer);
        if (mode == VisionObjectMode.Heuristics) return default;
        if (policy.Plan(consumer) is null) return new(VisionObjectState.Missing, mode);
        if (_worker is not { } worker) return new(VisionObjectState.Loading, mode);
        var (state, detections) = worker.Read(captureTicks, sourceGeneration);
        return new(state, mode, detections);
    }

    public void Dispose()
    {
        _worker?.Dispose();
        _worker = null;
        _plan = null;
        _active = 0;
        _retired.GetAwaiter().GetResult();
    }
}
