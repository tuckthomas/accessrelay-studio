using System.Diagnostics;

namespace AccessRelayStudio.Core;

/// <summary>Host-only context. A missing value is part of the identity, including an unclassified mode.</summary>
internal sealed record HistoryContext(string RunId, long Generation, string? Game, string? PluginId,
    string? PluginVersion, string HostBuild, string? ProfileId, string? ProfileRevision,
    string? ConfigurationKey, string? ModeKey = null, string? ConnectionId = null,
    string? GameBuild = null, string? ModelHash = null);

/// <summary>The capture lifecycle publishes an immutable session. Plugin calls only read it.</summary>
internal sealed class HistorySessions(IHistoryWriter writer)
{
    private sealed record Active(string Id, HistoryContext Context);
    private volatile Active? _active;
    internal string? CurrentId => _active?.Id;
    private int _index;
    private static readonly byte[] Empty = "{}"u8.ToArray();

    internal string? For(string plugin, string run) =>
        _active is { } current && current.Context.PluginId == plugin && current.Context.RunId == run
            ? current.Id : null;

    // Called on the desktop lifecycle thread, never from the poller.
    internal void Observe(HistoryContext context)
    {
        if (_active?.Context == context) return;
        _active = null;
        var id = HistoryIds.Session(context.RunId, _index + 1);
        var start = new HistoryEvent(id + "/start", "sessionStarted", null, HistoryLane.Keep,
            1, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), null, id, Empty) { SessionStart = context };
        if (writer.Offer(start) != HistoryOffer.Queued) return;
        _index++;
        _active = new(id, context);
    }

    internal void End(string reason = "stopped")
    {
        if (_active is not { } current) return;
        _active = null;
        writer.Offer(new HistoryEvent(current.Id + "/end", "sessionEnded", null, HistoryLane.Keep,
            1, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), null, current.Id, Empty) { SessionEnd = reason });
    }
}
