namespace AccessRelayStudio.Core;

/// <summary>Bound after manifest verification. The producer never calls back into plugin metadata.</summary>
internal sealed class PluginHistoryChannel(IHistoryWriter writer, string pluginId, Func<string?> runId,
    HistorySessions sessions) : IPluginHistory
{
    private readonly Dictionary<string, string[]> _tables = new(StringComparer.Ordinal);
    private int _version;
    private volatile bool _active;

    internal void Bind(IHistoryPlugin plugin)
    {
        try
        {
            var schema = plugin.History;
            if (schema.Version <= 0) return;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var table in schema.Tables)
            {
                if (string.IsNullOrWhiteSpace(table.Name) || !names.Add(table.Name)) return;
                if (table.Role == HistoryRole.Event) _tables.Add(table.Name, table.Discard.ToArray());
            }
            _version = schema.Version;
        }
        catch (Exception)
        {
            // An optional schema cannot prevent the installed controller from loading.
            _version = 0;
        }
    }

    internal void SetActive(bool active) => _active = active && _version > 0;

    public HistoryOffer Offer(PluginHistoryEvent item)
    {
        if (!_active || runId() is not { Length: > 0 } run) return HistoryOffer.Unavailable;
        if (item == null || string.IsNullOrWhiteSpace(item.Key) || item.Table == null
            || !_tables.TryGetValue(item.Table, out var discard)) return writer.Reject();
        return writer.Offer(new(HistoryIds.PluginEvent(run, item.Key), item.Table, pluginId, HistoryLane.Keep,
            _version, item.TimestampUtc, item.CaptureTicks, null, sessions.For(pluginId, run), item.Payload) { Discard = discard });
    }
}
