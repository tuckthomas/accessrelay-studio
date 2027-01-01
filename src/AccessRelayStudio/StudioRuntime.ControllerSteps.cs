using System.Diagnostics;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio;

// StudioRuntime serializes poll and deadline producers with its existing output
// lock. Only the optional background reader can contend for this separate ring.
internal sealed class ManagedControllerSteps
{
    private readonly ControllerStep[] _rows = new ControllerStep[ControllerStepTrace.Capacity];
    private readonly object _gate = new();
    private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _head, _count;
    private long _lost;
    private ulong _sequence, _epoch = 1;

    internal void Invalidate() => _epoch++;

    internal void Offer(long sample, long started, long before, long completed,
        bool command, bool live, bool accepted, bool neutral = false)
    {
        ulong sequence = ++_sequence;
        if (command || neutral || sample <= 0)
        {
            command = true;
            sample = started;
        }
        if (sample <= 0 || sample > started || started > before || before > completed ||
            !Monitor.TryEnter(_gate))
        {
            Interlocked.Increment(ref _lost);
            return;
        }
        try
        {
            if (_count == _rows.Length)
            {
                _head = (_head + 1) % _rows.Length;
                _count--;
                Interlocked.Increment(ref _lost);
            }
            _rows[(_head + _count) % _rows.Length] = new ControllerStep
            {
                Sequence = sequence, Epoch = _epoch, Sample = sample, Started = started,
                Before = before, Completed = completed,
                Flags = (command ? 1u : 0u) | (live ? 2u : 0u) |
                    (live && accepted && !neutral ? 4u : 0u) | (neutral ? 8u : 0u)
            };
            _count++;
        }
        finally { Monitor.Exit(_gate); }
    }

    internal int Read(Span<ControllerStep> batch, out ulong lost)
    {
        lock (_gate)
        {
            int count = Math.Min(_count, Math.Min(ControllerStepTrace.BatchSize, batch.Length));
            int first = Math.Min(count, _rows.Length - _head);
            _rows.AsSpan(_head, first).CopyTo(batch);
            _rows.AsSpan(0, count - first).CopyTo(batch[first..]);
            _head = (_head + count) % _rows.Length;
            _count -= count;
            lost = (ulong)Volatile.Read(ref _lost);
            return count;
        }
    }

    // A managed runtime keeps its initial process-wide generation throughout
    // its lifetime. The engine field distinguishes it from native handle IDs.
    internal void Start(ulong generation) => _ = Task.Run(() => DrainAsync(generation));
    internal void Stop() => _stop.TrySetResult();

    private async Task DrainAsync(ulong generation)
    {
        try
        {
            var batch = new ControllerStep[ControllerStepTrace.BatchSize];
            ulong lastLoss = 0;
            while (true)
            {
                bool final = _stop.Task.IsCompleted;
                for (int i = 0; i < _rows.Length / batch.Length; i++)
                {
                    int count = Read(batch, out ulong lost);
                    if (count > 0 || lost != lastLoss)
                    {
                        ControllerStepTrace.Write("managed", generation, generation, lost, batch, count);
                        lastLoss = lost;
                    }
                    if (count < batch.Length) break;
                }
                if (final) return;
                await Task.WhenAny(_stop.Task, Task.Delay(ControllerStepTrace.IntervalMs)).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Managed controller trace unavailable ({0}).", error.GetType().Name);
        }
    }
}
