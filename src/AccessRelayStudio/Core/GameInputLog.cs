using System.Threading;

namespace AccessRelayStudio.Core;

/// <summary>One controller change in Stopwatch ticks. Accepted means this PC handed the state on, not that the console received it.</summary>
internal readonly record struct GameInputEntry(long SampleTicks, long SentTicks, ControllerState Physical, ControllerState Output,
    PaddleButtons Paddles, bool Connected, bool Accepted);

/// <summary>Controller changes for a long recording. The input loop is the only writer and never
/// allocates, waits or performs I/O here. One background reader empties the buffer.</summary>
internal sealed class GameInputLog
{
    private const int Capacity = 1 << 14;
    private readonly GameInputEntry[] _entries = new GameInputEntry[Capacity];
    private GameInputEntry _last;
    private bool _any;
    private long _written, _read, _missed;
    internal long Missed => Interlocked.Read(ref _missed);

    internal void Record(in GameInputEntry entry)
    {
        if (_any && entry.Physical == _last.Physical && entry.Output == _last.Output && entry.Paddles == _last.Paddles &&
            entry.Connected == _last.Connected && entry.Accepted == _last.Accepted) return;
        long at = _written;
        if (at - Volatile.Read(ref _read) >= Capacity) { Interlocked.Increment(ref _missed); return; }
        // Only a stored change becomes the baseline, so a full buffer cannot hide the final state.
        _last = entry; _any = true;
        _entries[at % Capacity] = entry;
        Volatile.Write(ref _written, at + 1);
    }

    internal bool TryRead(out GameInputEntry entry)
    {
        long at = _read;
        if (at == Volatile.Read(ref _written)) { entry = default; return false; }
        entry = _entries[at % Capacity];
        Volatile.Write(ref _read, at + 1);
        return true;
    }
}
