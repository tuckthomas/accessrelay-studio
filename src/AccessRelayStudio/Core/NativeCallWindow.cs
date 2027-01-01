using System.Diagnostics;

namespace AccessRelayStudio.Core;

/// <summary>Opt-in per-thread bridge measurements. Bound both retained buckets and pending trace writes.</summary>
internal static class NativeCallWindow
{
    [ThreadStatic] private static Bucket[]? _buckets;
    [ThreadStatic] private static Measurement? _measurement;
    private static int _pending;

    private struct Bucket
    {
        public long Start, Calls, Ticks, RequestBytes, ResponseBytes, ManagedBytes;
    }

    // A synchronous, thread-local window for the offline verification process.
    // It keeps short runs and non-image calls, without enqueueing trace writes.
    internal static bool Measuring => _measurement is not null;
    internal readonly record struct Totals(long Calls, long Ticks, long RequestBytes, long ResponseBytes, long ManagedBytes);
    internal sealed class Measurement : IDisposable
    {
        private readonly Totals[] _counts = new Totals[6];
        internal Measurement()
        {
            if (!BenchmarkTrace.Enabled || Measuring)
                throw new InvalidOperationException("Use one verification window per thread with benchmark tracing enabled.");
            _measurement = this;
        }
        private static int Index(string operation) => operation switch
        {
            "observe" => 0, "analyze" => 1, "prepareTrack" => 2, "searchRegion" => 3, "track" => 4, _ => 5
        };
        internal Totals Read(string operation) => _counts[Index(operation)];
        internal void Add(string operation, long started, int request, long response, long allocated)
        {
            ref Totals total = ref _counts[Index(operation)];
            total = new(total.Calls + 1, total.Ticks + (Stopwatch.GetTimestamp() - started),
                total.RequestBytes + request, total.ResponseBytes + response, total.ManagedBytes + allocated);
        }
        public void Dispose()
        {
            if (!ReferenceEquals(_measurement, this))
                throw new InvalidOperationException("Close the measurement on its owning thread.");
            _measurement = null;
        }
    }

    internal static void Add(string operation, long started, int request, long response, long managedBytes)
    {
        if (_measurement is { } measurement)
        {
            measurement.Add(operation, started, request, response, managedBytes);
            return;
        }
        int index = operation switch { "observe" => 0, "track" => 1, "analyze" => 2, _ => 3 };
        ref Bucket b = ref (_buckets ??= new Bucket[4])[index];
        if (b.Calls++ == 0) b.Start = started;
        long now = Stopwatch.GetTimestamp();
        b.Ticks += now - started;
        b.RequestBytes += request;
        b.ResponseBytes += response;
        b.ManagedBytes += managedBytes;
        if (now - b.Start < Stopwatch.Frequency) return;
        if (Interlocked.Increment(ref _pending) > 8)
        {
            Interlocked.Decrement(ref _pending);
            return;
        }
        var sample = new
        {
            operation = index switch { 0 => "observe", 1 => "track", 2 => "analyze", _ => "other" },
            startTicks = b.Start, endTicks = now, frequency = Stopwatch.Frequency,
            sourceThread = Environment.CurrentManagedThreadId, calls = b.Calls, elapsedTicks = b.Ticks,
            requestBytes = b.RequestBytes, responseBytes = b.ResponseBytes, managedThreadBytes = b.ManagedBytes
        };
        b = default;
        if (!ThreadPool.QueueUserWorkItem(static state =>
        {
            try { BenchmarkTrace.Record("vision.native-bridge", state); }
            finally { Interlocked.Decrement(ref _pending); }
        }, sample, preferLocal: false)) Interlocked.Decrement(ref _pending);
    }
}
