/// <summary>
/// Collects one process's samples between the two verifier boundaries. Events must arrive in
/// trace order. That order decides what is inside the window, as in TraceGc, so equal ticks are safe.
/// </summary>
internal sealed class Evidence
{
    private int? _pid;
    private long _latest = long.MinValue;

    internal int Pid => _pid ?? 0;
    internal long Start { get; private set; } = -1;
    internal long End { get; private set; } = -1;
    internal long Birth { get; private set; }
    internal long ProcessStart { get; private set; }
    internal long Frequency { get; private set; }
    internal long ClockReadTicks { get; private set; }
    internal int? Runtime { get; private set; }
    internal Allocations Allocations { get; } = new();
    internal Profile Profile { get; } = new();

    internal void Begin(long tick, int eventPid, int pid, long birth, long processStart, long frequency, long clockReadTicks)
    {
        Observe(tick, eventPid);
        if (Start >= 0) throw Invalid("The trace has more than one begin boundary.");
        if (pid <= 0 || pid != eventPid) throw Invalid("The begin boundary names another process.");
        if (birth <= 0 || frequency <= 0 || processStart < 0 || processStart > tick || clockReadTicks < 0)
            throw Invalid("The begin boundary has an invalid process creation time or clock.");
        (Start, Birth, ProcessStart, Frequency, ClockReadTicks) = (tick, birth, processStart, frequency, clockReadTicks);
    }

    internal void Finish(long tick, int eventPid, int pid)
    {
        Observe(tick, eventPid);
        if (Start < 0 || End >= 0) throw Invalid("The end boundary is duplicated or comes before the begin boundary.");
        if (pid != eventPid) throw Invalid("The end boundary names another process.");
        if (tick <= Start) throw Invalid("The coverage window has no duration.");
        End = tick;
    }

    internal void SeeRuntime(int eventPid, int instance)
    {
        SeeProcess(eventPid);
        if (Runtime is { } known && known != instance) throw Invalid("The trace holds more than one CLR instance.");
        Runtime = instance;
    }

    internal void Allocate(long tick, int eventPid, int instance, int thread, long bytes, bool large, string? type,
        Func<StackPath> stack)
    {
        SeeRuntime(eventPid, instance);
        if (!Observe(tick, eventPid)) { Allocations.Outside++; return; }
        if (bytes < 0) throw Invalid("An allocation sample has a negative size.");
        Allocations.Add(tick, thread, bytes, large, type, stack());
    }

    internal void Sample(long tick, int eventPid, int thread, SampleKind kind, Func<StackPath> stack)
    {
        if (!Observe(tick, eventPid)) { Profile.Outside++; return; }
        Profile.Add(tick, thread, kind, stack());
    }

    internal void Complete(int lost)
    {
        if (lost != 0) throw Invalid($"The trace lost {lost} events, so its totals are unknown. Record it again with a larger buffer.");
        if (Start < 0 || End < 0) throw Invalid("The trace lacks a begin or end boundary.");
        if (Runtime is null) throw Invalid("No CLR event identifies the runtime.");
    }

    /// <summary>Both passes over the file must agree before stacks from the second are used.</summary>
    internal void RequireSameAs(Evidence other)
    {
        if ((Pid, Start, End, Birth, ProcessStart, Frequency) !=
            (other.Pid, other.Start, other.End, other.Birth, other.ProcessStart, other.Frequency) ||
            !Allocations.SameEvents(other.Allocations) || !Profile.SameEvents(other.Profile))
            throw Invalid("Stack conversion changed the events in the window.");
    }

    // True between the boundaries.
    private bool Observe(long tick, int eventPid)
    {
        SeeProcess(eventPid);
        if (tick < _latest) throw Invalid("The trace events are out of order.");
        _latest = tick;
        return Start >= 0 && End < 0;
    }

    private void SeeProcess(int pid)
    {
        if (_pid is { } known && known != pid) throw Invalid("The trace holds events from more than one process.");
        _pid = pid;
    }

    internal static InvalidDataException Invalid(string message) => new(message);
}

/// <summary>Named counters that are added with overflow checks.</summary>
internal sealed class Counts(string[] names)
{
    internal string[] Names { get; } = names;
    internal long[] Values { get; } = new long[names.Length];

    internal void Add(params ReadOnlySpan<long> values)
    {
        for (int i = 0; i < Values.Length; i++) Values[i] = checked(Values[i] + values[i]);
    }

    internal bool Same(Counts other) => Values.AsSpan().SequenceEqual(other.Values);
}

/// <summary>Counts per key. Every sample is added to exactly one key.</summary>
internal sealed class Group<TKey>(string[] names) where TKey : notnull
{
    private readonly Dictionary<TKey, Counts> _items = [];

    internal void Add(TKey key, params ReadOnlySpan<long> values)
    {
        if (!_items.TryGetValue(key, out var counts)) _items.Add(key, counts = new(names));
        counts.Add(values);
    }

    /// <summary>The largest entries and the sum of the rest. Ties follow the order of their text.</summary>
    internal (List<KeyValuePair<TKey, Counts>> Top, int Others, Counts Remainder) Largest(int limit, Func<TKey, string> text, params int[] order)
    {
        var sorted = _items.ToList();
        sorted.Sort((a, b) =>
        {
            foreach (int i in order)
                if (b.Value.Values[i].CompareTo(a.Value.Values[i]) is not 0 and var byCount) return byCount;
            return string.CompareOrdinal(text(a.Key), text(b.Key));
        });
        var rest = new Counts(names);
        foreach (var item in sorted.Skip(limit)) rest.Add(item.Value.Values);
        return (sorted.GetRange(0, Math.Min(limit, sorted.Count)), Math.Max(0, sorted.Count - limit), rest);
    }
}

internal readonly record struct Site(int Thread, string Type, StackPath Stack)
{
    internal string Text => $"{Thread:D10}\n{Type}\n{Stack.Key}";
}

/// <summary>What every kind of sample shares: a thread, a stack and named counters.</summary>
internal abstract class Population(string[] fields)
{
    private ulong _sequence = 14695981039346656037;

    internal long Outside { get; set; }
    internal Counts Total { get; } = new(fields);
    internal Counts Truncated { get; } = new(fields);
    internal Group<StackState> States { get; } = new(fields);
    internal Group<int> Threads { get; } = new(fields);

    protected void Count(long tick, int thread, StackPath stack, ReadOnlySpan<long> values)
    {
        Total.Add(values);
        if (stack.Truncated) Truncated.Add(values);
        States.Add(stack.State, values);
        Threads.Add(thread, values);
        Mix(tick);
        Mix(thread);
        foreach (long value in values) Mix(value);
    }

    internal bool SameEvents(Population other) =>
        Outside == other.Outside && Total.Same(other.Total) && _sequence == other._sequence;

    // Order-sensitive, so a dropped, repeated or reordered event shows even when the totals agree.
    private void Mix(long value) => _sequence = unchecked((_sequence ^ (ulong)value) * 1099511628211);
}

internal sealed class Allocations() : Population(Fields)
{
    internal static readonly string[] Fields = ["samples", "sampled_bytes", "large_samples", "large_sampled_bytes"];

    internal Counts UnknownTypes { get; } = new(Fields);
    internal Group<string> Types { get; } = new(Fields);
    internal Group<Site> Sites { get; } = new(Fields);

    internal void Add(long tick, int thread, long bytes, bool large, string? type, StackPath stack)
    {
        ReadOnlySpan<long> values = [1, bytes, large ? 1 : 0, large ? bytes : 0];
        string name = Names.Type(type);
        Count(tick, thread, stack, values);
        if (name == Names.UnknownType) UnknownTypes.Add(values);
        Types.Add(name, values);
        Sites.Add(new(thread, name, stack), values);
    }
}

/// <summary>Where the profiler found a thread. External covers native code and waiting alike.</summary>
internal enum SampleKind { Managed, External, Unknown }

internal sealed class Profile() : Population(Fields)
{
    internal static readonly string[] Fields = ["samples", "managed", "external", "unknown"];

    // One list per kind. Waiting threads are sampled too and would push running code off a shared list.
    internal Group<StackPath>[] Paths { get; } = [.. Enum.GetValues<SampleKind>().Select(_ => new Group<StackPath>(["samples"]))];

    internal void Add(long tick, int thread, SampleKind kind, StackPath stack)
    {
        Count(tick, thread, stack, [1, Is(SampleKind.Managed), Is(SampleKind.External), Is(SampleKind.Unknown)]);
        Paths[(int)kind].Add(stack, 1);
        long Is(SampleKind other) => kind == other ? 1 : 0;
    }
}
