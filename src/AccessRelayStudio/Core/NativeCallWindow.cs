using System.Diagnostics;

namespace AccessRelayStudio.Core;

/// <summary>Opt-in per-thread bridge measurements. Bound both retained buckets and pending trace writes.</summary>
internal static class NativeCallWindow
{
    [ThreadStatic] private static Bucket[]? _buckets;
    private static int _pending;

    private struct Bucket
    {
        public long Start, Calls, Ticks, RequestBytes, ResponseBytes, ManagedBytes;
    }

    internal static void Add(string operation, long started, int request, long response, long managedBytes)
    {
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
