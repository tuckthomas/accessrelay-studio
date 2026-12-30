using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AccessRelayStudio.Desktop;

/// <summary>Studio-only projections. Bound the returned windows even for a stream that lasted overnight.</summary>
internal static class StreamComparison
{
    private static IEnumerable<SqliteDataReader> Rows(SqliteConnection db, SqliteTransaction tx, string sql,
        string? id = null, int from = 0)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        if (id != null) command.Parameters.AddWithValue("$id", id);
        if (sql.Contains("$from", StringComparison.Ordinal)) command.Parameters.AddWithValue("$from", from);
        using var reader = command.ExecuteReader();
        while (reader.Read()) yield return reader;
    }

    private static string? Text(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetString(column);
    private static double? Number(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetDouble(column);

    internal static object Read(string path, StreamRetention policy, bool permitted, string? left, string? right, int from)
    {
        using var db = DesktopHistoryDatabase.Connect(path, true);
        using var tx = db.BeginTransaction(deferred: true);
        var sessions = Rows(db, tx, """
            SELECT c.connectionId,c.startedUtc,c.endedUtc,c.endReason,c.videoSettings,s.scheduled,s.samples,s.seconds,
                s.lost,s.repaired,s.dropped,s.overruns,s.fpsSum/nullif(s.fpsN,0),s.rttSum/nullif(s.rttN,0),c.previousConnectionId
            FROM StreamSummary s JOIN Connections c USING(connectionId) ORDER BY c.startedUtc DESC LIMIT 256;
            """).Select(row => new
            {
                id = row.GetString(0), startedUtc = row.GetString(1), endedUtc = Text(row, 2), endReason = Text(row, 3),
                settings = JsonSerializer.Deserialize<JsonElement>(Text(row, 4) ?? "{}"),
                scheduled = row.GetInt64(5), samples = row.GetInt64(6), seconds = row.GetDouble(7),
                lost = Number(row, 8), repaired = Number(row, 9), dropped = Number(row, 10), overruns = Number(row, 11),
                fps = Number(row, 12), rtt = Number(row, 13), previous = Text(row, 14)
            }).ToArray();
        long bytes = (long)DesktopHistoryDatabase.Scalar(db, "SELECT ifnull(sum(bytes),0) FROM TelemetryRows;", tx)!;
        left ??= sessions.FirstOrDefault()?.id;
        right ??= sessions.FirstOrDefault(s => s.id != left)?.id;
        var comparisons = sessions.Where(s => s.id == left || s.id == right)
            .Select(s => Metrics(db, tx, s.id, s.scheduled, from)).ToArray();
        tx.Commit();
        return new { state = "ready", policy, permitted, sessions, bytes, comparisons };
    }

    private static object Metrics(SqliteConnection db, SqliteTransaction tx, string id, long scheduled, int from)
    {
        List<double> rtt = [], jitter = [], decode = [], gaps = [], handoff = [], handoff99 = [];
        long retained = 0, stale = 0, next = 0;
        List<object> missing = [], rows = [];
        static double? Rank(List<double> values, double share)
        {
            if (values.Count == 0) return null;
            values.Sort();
            return values[(int)Math.Ceiling(values.Count * share) - 1];
        }
        void Missing(long until)
        {
            if (next < until && missing.Count < 64) missing.Add(new { first = next, last = until - 1 });
        }
        foreach (var row in Rows(db, tx, """
            SELECT r.interval,r.timestampUtc,
                json_extract(h.fields,'$.rttMs'),json_extract(h.fields,'$.jitterMs'),json_extract(h.fields,'$.decodeMs'),
                json_extract(h.fields,'$.longestGapMs'),json_extract(h.fields,'$.fps'),json_extract(h.fields,'$.quality'),
                json_extract(CAST(h.payload AS TEXT),'$.stale'),json_extract(CAST(h.payload AS TEXT),'$.handoffP95Ms'),
                json_extract(CAST(h.payload AS TEXT),'$.measurementAgeMs'),json_extract(h.fields,'$.lost'),
                json_extract(CAST(h.payload AS TEXT),'$.handoffP99Ms')
            FROM TelemetryRows r JOIN HistoryEvents h USING(sequence)
            WHERE r.kind='StreamMetrics' AND r.connectionId=$id ORDER BY r.interval;
            """, id))
        {
            retained++;
            long interval = row.GetInt64(0);
            Missing(interval);
            next = interval + 1;
            bool old = !row.IsDBNull(8) && row.GetBoolean(8);
            if (old) stale++;
            if (Number(row, 2) is { } latency) rtt.Add(latency);
            if (Number(row, 3) is { } j) jitter.Add(j);
            if (Number(row, 4) is { } d) decode.Add(d);
            if (Number(row, 5) is { } gap) gaps.Add(gap);
            if (Number(row, 9) is { } ms) handoff.Add(ms);
            if (Number(row, 12) is { } p99) handoff99.Add(p99);
            if (interval >= from && interval < (long)from + 60)
                rows.Add(new { interval, utc = row.GetString(1), fps = Number(row, 6), rtt = Number(row, 2),
                    jitter = Number(row, 3), decode = Number(row, 4), gap = Number(row, 5), quality = Text(row, 7),
                    stale = old, age = Number(row, 10), lost = Number(row, 11) });
        }
        Missing(scheduled);
        var events = Rows(db, tx, """
            SELECT r.timestampUtc,json_extract(h.fields,'$.kind'),json_extract(h.fields,'$.outcome'),
                json_extract(h.fields,'$.reasonCode'),json_extract(h.fields,'$.retryCount'),json_extract(h.fields,'$.durationMs')
            FROM TelemetryRows r JOIN HistoryEvents h USING(sequence)
            WHERE r.kind='StreamEvents' AND r.connectionId=$id
                AND (json_extract(h.fields,'$.kind')<>'sessionCheck' OR json_extract(h.fields,'$.outcome')<>'ok')
            ORDER BY r.endTicks DESC LIMIT 50;
            """, id).Select(row => new { utc = row.GetString(0), kind = Text(row, 1), outcome = Text(row, 2),
                reason = Text(row, 3), retries = Number(row, 4), duration = Number(row, 5) }).ToArray();
        var shots = Rows(db, tx, """
            SELECT h.timestampUtc,h.streamJoin,h.streamInterval,
                (SELECT count(*) FROM HistoryEvidence e WHERE e.owner=h.owner AND e.eventId=h.eventId
                   AND e.availability IN ('local','archived')),
                (SELECT json_extract(v.fields,'$.executionProvider') FROM TelemetryRows w
                   JOIN HistoryEvents v ON w.sequence=v.sequence WHERE w.kind='VisionMetrics' AND v.sessionId=h.sessionId
                   AND v.clockId=h.clockId AND w.lowerTicks<h.ticks AND w.endTicks>=h.ticks LIMIT 1), h.sequence
            FROM Sessions s JOIN HistoryEvents h USING(sessionId)
            WHERE s.connectionId=$id AND h.eventId LIKE 'attempt/%'
                AND (h.streamInterval BETWEEN $from AND $from+59 OR h.streamInterval IS NULL)
            ORDER BY h.timestampUtc DESC LIMIT 100;
            """, id, from).Select(row => new { utc = row.GetString(0), join = Text(row, 1), interval = Number(row, 2),
                evidence = row.GetInt64(3), provider = Text(row, 4), sequence = row.GetInt64(5) }).ToArray();
        return new
        {
            id, retained, missing, stale, rows, events, shots, rttCount = rtt.Count,
            rttP50 = Rank(rtt, .50), rttP95 = Rank(rtt, .95), rttP99 = Rank(rtt, .99),
            jitterP95 = Rank(jitter, .95), decodeP95 = Rank(decode, .95), longestGap = Rank(gaps, 1),
            handoffWorstP95 = Rank(handoff, 1), handoffWorstP99 = Rank(handoff99, 1)
        };
    }
}
