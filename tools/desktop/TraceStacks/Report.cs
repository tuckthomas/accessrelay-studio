using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Builds the bounded JSON report and checks that every list still adds up to its total.</summary>
internal static class Report
{
    internal const int MaxThreads = 64, MaxTypes = 50, MaxSites = 50, MaxPaths = 50;

    internal static byte[] Write(Evidence evidence) => JsonSerializer.SerializeToUtf8Bytes(Build(evidence),
        new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    internal static JsonObject Build(Evidence e) => new()
    {
        ["schema"] = "accessrelay-trace-stacks/1",
        ["pid"] = e.Pid, ["process_start"] = e.ProcessStart, ["process_start_filetime"] = e.Birth,
        ["frequency"] = e.Frequency, ["start"] = e.Start, ["end"] = e.End,
        ["clock_read_ticks"] = e.ClockReadTicks, ["runtime_instance"] = e.Runtime, ["lost_events"] = 0,
        ["allocations"] = Describe(e.Allocations), ["profiler"] = Describe(e.Profile)
    };

    private static JsonObject Describe(Allocations a)
    {
        var section = Coverage(a);
        section["unknown_types"] = Values(a.UnknownTypes);
        section["threads"] = List(a.Threads, a.Total, MaxThreads, t => t.ToString("D10"), t => new() { ["thread"] = t }, 1, 0);
        section["types"] = List(a.Types, a.Total, MaxTypes, t => t, t => new() { ["type"] = t }, 1, 0);
        section["sites"] = List(a.Sites, a.Total, MaxSites, s => s.Text,
            s => Stack(new() { ["thread"] = s.Thread, ["type"] = s.Type }, s.Stack), 1, 0);
        return section;
    }

    private static JsonObject Describe(Profile p)
    {
        var section = Coverage(p);
        // Most threads only wait, so list the ones seen in managed code first.
        section["threads"] = List(p.Threads, p.Total, MaxThreads, t => t.ToString("D10"), t => new() { ["thread"] = t }, 1, 0);
        foreach (var kind in Enum.GetValues<SampleKind>())
        {
            string name = kind.ToString().ToLowerInvariant();
            var total = new Counts(["samples"]);
            total.Add(p.Total.Values[Array.IndexOf(p.Total.Names, name)]);
            section[name + "_paths"] = List(p.Paths[(int)kind], total, MaxPaths, s => s.Key, s => Stack([], s), 0);
        }
        return section;
    }

    private static JsonObject Coverage(Population population)
    {
        var total = population.Total;
        var byState = population.States.Largest(int.MaxValue, s => s.ToString()).Top.ToDictionary(s => s.Key, s => s.Value);
        long samples = total.Values[0];
        long Of(StackState state) => byState.TryGetValue(state, out var counts) ? counts.Values[0] : 0;
        string coverage = samples == 0 ? "missing" : Of(StackState.Resolved) == samples ? "usable"
            : Of(StackState.Resolved) + Of(StackState.Partial) == 0 ? "unresolved" : "partial";
        var stacks = new JsonObject();
        var sum = new Counts(total.Names);
        foreach (var state in Enum.GetValues<StackState>())
        {
            var counts = byState.GetValueOrDefault(state) ?? new(total.Names);
            sum.Add(counts.Values);
            stacks[state.ToString().ToLowerInvariant()] = Values(counts);
        }
        Conserve(sum, total);
        return new()
        {
            ["coverage"] = coverage, ["samples_outside_window"] = population.Outside, ["total"] = Values(total),
            ["stacks"] = stacks, ["truncated_stacks"] = Values(population.Truncated)
        };
    }

    private static JsonObject List<TKey>(Group<TKey> group, Counts total, int limit, Func<TKey, string> text,
        Func<TKey, JsonObject> describe, params int[] order) where TKey : notnull
    {
        var (top, others, rest) = group.Largest(limit, text, order);
        var sum = new Counts(total.Names);
        var items = new JsonArray();
        foreach (var (key, counts) in top)
        {
            sum.Add(counts.Values);
            items.Add((JsonNode)Values(counts, describe(key)));
        }
        sum.Add(rest.Values);
        Conserve(sum, total);
        return new() { ["top"] = items, ["remainder"] = Values(rest, new() { ["entries"] = others }) };
    }

    private static JsonObject Stack(JsonObject item, StackPath stack)
    {
        item["stack"] = stack.State.ToString().ToLowerInvariant();
        item["truncated"] = stack.Truncated;
        item["frames"] = new JsonArray([.. stack.Frames.Select(frame => (JsonNode)frame)]);
        return item;
    }

    private static JsonObject Values(Counts counts, JsonObject? item = null)
    {
        item ??= [];
        for (int i = 0; i < counts.Names.Length; i++) item[counts.Names[i]] = counts.Values[i];
        return item;
    }

    private static void Conserve(Counts sum, Counts total)
    {
        if (!sum.Same(total)) throw new InvalidOperationException("The report does not add up to its total.");
    }
}
