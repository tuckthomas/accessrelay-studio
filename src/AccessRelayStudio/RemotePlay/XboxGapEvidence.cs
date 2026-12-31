using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.RemotePlay;

internal readonly record struct OutputThreadSample(long At, uint Id, long Created, long Cpu100Ns)
{
    [DllImport("kernel32.dll")]
    internal static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(nint thread, out long created, out long exit, out long kernel, out long user);

    internal static OutputThreadSample Capture()
    {
        // -2 is the calling thread's pseudo-handle. No thread is opened or retained.
        long at = Stopwatch.GetTimestamp();
        return GetThreadTimes(-2, out long created, out _, out long kernel, out long user)
            ? new(at, GetCurrentThreadId(), created, kernel + user) : default;
    }

    internal OutputThreadWindow? Since(OutputThreadSample previous)
    {
        if (previous.Id == 0 || Id == 0 || At <= previous.At) return null;
        bool same = previous.Id == Id && previous.Created == Created && Cpu100Ns >= previous.Cpu100Ns;
        return new(previous.At, At, previous.Id, Id, same ? (Cpu100Ns - previous.Cpu100Ns) / 10000d : null);
    }
}

// Independent managed timer callbacks. An extended interval can include timer resolution,
// ThreadPool contention or runtime suspension. It does not diagnose a descheduled decoder.
internal sealed class TimerDispatchHistory
{
    internal const int PeriodMs = 20;
    private readonly (long Start, long End, long Pending)[] _recent = new (long, long, long)[128];
    private long _previous;
    private int _next;

    internal void Tick(long now)
    {
        lock (_recent)
        {
            if (now <= _previous) return;
            if (_previous > 0) _recent[_next++ & 127] = (_previous, now, ThreadPool.PendingWorkItemCount);
            _previous = now;
        }
    }

    internal TimerDispatchWindow? Longest(long from, long through, long now)
    {
        lock (_recent)
        {
            long start = _previous, end = 0, pending = ThreadPool.PendingWorkItemCount;
            long duration = start > 0 && start < through && now > from ? now - start : 0;
            foreach (var interval in _recent)
            {
                if (interval.Start >= through || interval.End <= from || interval.End - interval.Start <= duration) continue;
                (start, end, pending) = interval;
                duration = end - start;
            }
            return duration > 0 ? new(PeriodMs, start, end == 0 ? null : end, pending) : null;
        }
    }
}

// Shared across the vision surfaces in this process. Record the actual CPU-side
// wait, including event setup and wake-up, never infer GPU execution time.
internal sealed class VisionFenceHistory
{
    internal static VisionFenceHistory Process { get; } = new();
    private readonly (long Start, long End, string Operation, uint ThreadId)[] _recent =
        new (long, long, string, uint)[4096];
    private int _next;

    internal int Begin(string operation, long start, uint threadId)
    {
        lock (_recent)
        {
            int ticket = _next++;
            _recent[ticket & 4095] = (start, 0, operation, threadId);
            return ticket;
        }
    }

    internal void End(int ticket, long end)
    {
        lock (_recent)
        {
            if ((uint)(_next - ticket) <= _recent.Length) _recent[ticket & 4095].End = end;
        }
    }

    internal FenceWaitWindow[] Overlap(long from, long through)
    {
        if (Volatile.Read(ref _next) == 0) return [];
        var groups = new Dictionary<string, (int Count, long Sum, long Peak, long Start, long End, uint ThreadId)>();
        lock (_recent)
        {
            foreach (var wait in _recent)
            {
                if (wait.Start == 0 || wait.Start >= through) continue;
                long overlap = Math.Min(wait.End == 0 ? through : wait.End, through) - Math.Max(wait.Start, from);
                if (overlap <= 0) continue;
                var g = groups.GetValueOrDefault(wait.Operation);
                g.Count++;
                g.Sum += overlap;
                if (overlap > g.Peak)
                    (g.Peak, g.Start, g.End, g.ThreadId) = (overlap, wait.Start, wait.End, wait.ThreadId);
                groups[wait.Operation] = g;
            }
        }
        return groups.Select(p => new FenceWaitWindow(p.Key, p.Value.Count, p.Value.Sum * 1000d / Stopwatch.Frequency,
            p.Value.Start, p.Value.End == 0 ? null : p.Value.End, p.Value.ThreadId)).ToArray();
    }
}

// EventPipe delivers these records asynchronously. Use the event's original time,
// never the callback's delivery time. A runtime suspension may overlap a stream
// interruption without causing it.
internal sealed class RuntimeSuspensions : EventListener
{
    private readonly RuntimeSuspension[] _recent = new RuntimeSuspension[256];
    private int _position;
    private long _start;
    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Informational, (EventKeywords)1);
    }
    protected override void OnEventWritten(EventWrittenEventArgs args)
    {
        if (args.EventSource.Name != "Microsoft-Windows-DotNETRuntime" || args.EventId is not (9 or 3) || _recent is null) return;
        double age = (DateTime.UtcNow - args.TimeStamp.ToUniversalTime()).TotalSeconds;
        if (age < -.02 || age > 60) return;
        long at = Stopwatch.GetTimestamp() - (long)(age * Stopwatch.Frequency);
        Record(args.EventId == 9, at);
    }
    internal void Record(bool begin, long at)
    {
        lock (_recent)
        {
            if (begin) { _start = at; return; }
            if (_start > 0 && at > _start)
                _recent[_position++ & 255] = new(_start, at);
            _start = 0;
        }
    }
    internal RuntimeSuspension[] Overlap(long from, long through)
    {
        lock (_recent)
            return _recent.Where(r => r.EndTicks > from && r.StartTicks < through)
                .OrderBy(r => r.StartTicks).ToArray();
    }
}

// Only intervals are retained. There are no network addresses, identifiers, or packet contents.
internal sealed class VideoIngress
{
    private readonly (long Native, long Managed)[] _samples = new (long, long)[16384];
    private int _next;
    // Caller holds the frame-clock lock.
    internal void Add(long native, long managed)
    {
        if (native > 0 && managed >= native) _samples[_next++ & (_samples.Length - 1)] = (native, managed);
    }
    internal IngressWindow? Window(long from, long through)
    {
        int count = 0;
        long lastBefore = 0, first = long.MaxValue, last = 0, slowStart = 0, slowEnd = 0;
        foreach (var (native, managed) in _samples)
        {
            if (native == 0 || native > through) continue;
            if (native < from)
            {
                lastBefore = Math.Max(lastBefore, native);
                if (managed < from) continue;
            }
            else
            {
                count++;
                first = Math.Min(first, native);
                last = Math.Max(last, native);
            }
            if (slowStart == 0 || managed - native > slowEnd - slowStart)
                (slowStart, slowEnd) = (native, managed);
        }
        if (lastBefore == 0 && count == 0) return null;
        return new(count, lastBefore == 0 ? null : lastBefore, count == 0 ? null : first,
            count == 0 ? null : last, slowStart == 0 ? null : slowStart, slowEnd == 0 ? null : slowEnd);
    }
}
