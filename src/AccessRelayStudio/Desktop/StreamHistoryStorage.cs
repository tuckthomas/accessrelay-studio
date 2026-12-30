using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.Data.Sqlite;

namespace AccessRelayStudio.Desktop;

internal sealed record StreamRetention(bool Enabled = false, int DetailDays = 30, int SummaryDays = 365,
    int EventDays = 90, int BudgetMiB = 128)
{
    internal bool Valid => DetailDays is >= 1 and <= 3650 && SummaryDays is >= 1 and <= 3650 &&
        EventDays is >= 1 and <= 3650 && SummaryDays >= Math.Max(DetailDays, EventDays) && BudgetMiB is >= 1 and <= 4096;
}

internal sealed record StreamExpiry(long Samples, long Events, long Summaries, long Bytes);

internal sealed partial class DesktopHistoryDatabase
{
    private StreamRetention _retention = new();
    private string _clearedUtc = "";
    private long _nextExpiry;
    internal bool HasStreamPolicy => Scalar(_writer, "SELECT 1 FROM StreamPolicy WHERE id=1;") is 1L;

    static partial void MigrateTelemetry(SqliteConnection db, SqliteTransaction tx) =>
        Execute(db, """
            CREATE TABLE StreamPolicy(id INTEGER PRIMARY KEY CHECK(id=1), config TEXT NOT NULL, clearedUtc TEXT NOT NULL) STRICT;
            CREATE TABLE StreamSummary(
                connectionId TEXT PRIMARY KEY REFERENCES Connections ON DELETE CASCADE,
                scheduled INTEGER NOT NULL DEFAULT 0, samples INTEGER NOT NULL DEFAULT 0, seconds REAL NOT NULL DEFAULT 0,
                lost INTEGER, repaired INTEGER, dropped INTEGER, overruns INTEGER, fpsSum REAL, fpsN INTEGER NOT NULL DEFAULT 0,
                rttSum REAL, rttN INTEGER NOT NULL DEFAULT 0
            ) STRICT;
            CREATE TABLE TelemetryRows(
                sequence INTEGER PRIMARY KEY REFERENCES HistoryEvents ON DELETE CASCADE,
                connectionId TEXT REFERENCES Connections ON DELETE SET NULL,
                kind TEXT NOT NULL, interval INTEGER, lowerTicks INTEGER, endTicks INTEGER,
                timestampUtc TEXT NOT NULL, bytes INTEGER NOT NULL
            ) STRICT;
            CREATE INDEX TelemetryByTime ON TelemetryRows(timestampUtc,sequence);
            CREATE INDEX TelemetryByConnection ON TelemetryRows(connectionId,kind,endTicks);
            CREATE INDEX TelemetryByInterval ON TelemetryRows(connectionId,interval);
            CREATE INDEX SessionsByConnection ON Sessions(connectionId,clockId);
            CREATE INDEX AttemptByTicks ON HistoryEvents(sessionId,clockId,ticks) WHERE eventId LIKE 'attempt/%';
            """, tx);

    internal StreamRetention LoadStreamPolicy()
    {
        if (Scalar(_writer, "SELECT config FROM StreamPolicy WHERE id=1") is string config)
        {
            try
            {
                if (JsonSerializer.Deserialize<StreamRetention>(config) is { Valid: true } policy) _retention = policy;
            }
            catch (JsonException) { _retention = new(); }
        }
        _clearedUtc = Scalar(_writer, "SELECT clearedUtc FROM StreamPolicy WHERE id=1") as string ?? "";
        return _retention;
    }

    partial void WriteTelemetry(SqliteTransaction tx, HistoryEvent item)
    {
        if (item.PluginId != null)
        {
            if (item.SessionId != null && item.Id.StartsWith("attempt/", StringComparison.Ordinal))
                LinkAttempt(tx, item);
            return;
        }
        if (item.Table is not ("StreamMetrics" or "StreamEvents" or "VisionMetrics")) return;
        string stamp = HistoryIds.Utc(item.TimestampUtc);
        if (!_retention.Enabled || string.CompareOrdinal(stamp, _clearedUtc) <= 0)
        {
            Execute(_writer, "DELETE FROM HistoryEvents WHERE owner='' AND eventId=$id;", tx, ("$id", item.Id));
            return;
        }

        using var document = JsonDocument.Parse(item.Payload);
        var root = document.RootElement;
        string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        long? Count(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long i) ? i : null;
        double? Number(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d) ? d : null;
        string? connection = Text("connectionId");
        var kind = Text("kind");
        long? interval = Count("interval");
        long? end = Count("endTicks") ?? item.Ticks;
        long? lower = null;
        if (item.Table == "StreamEvents" && connection != null && kind == "connecting")
        {
            string? settings = root.TryGetProperty("videoSettings", out var video) ? video.GetRawText() : null;
            Execute(_writer, """
                INSERT OR IGNORE INTO Connections(connectionId,clockId,startedUtc,previousConnectionId,videoSettings,endReason)
                VALUES($id,$clock,$utc,(SELECT connectionId FROM Connections WHERE connectionId=$previous),$settings,$endReason);
                INSERT OR IGNORE INTO StreamSummary(connectionId) VALUES($id);
                """, tx, ("$id", connection), ("$clock", item.ClockId), ("$utc", stamp), ("$previous", Text("previousConnectionId")),
                ("$settings", settings), ("$endReason", item.ClockId == ClockId ? null : "interrupted"));
        }
        else if (item.Table == "StreamEvents" && connection != null && kind == "ended")
        {
            Execute(_writer, """
                UPDATE Connections SET endedUtc=$utc,endReason=$reason WHERE connectionId=$id AND clockId=$clock;
                UPDATE StreamSummary SET scheduled=max(scheduled,$scheduled) WHERE connectionId=$id;
                UPDATE Sessions SET endedUtc=$utc,endReason='connectionEnded'
                    WHERE connectionId=$id AND endedUtc IS NULL AND endReason IS NULL;
                """, tx, ("$id", connection), ("$clock", item.ClockId), ("$utc", stamp),
                ("$reason", Text("reasonCode")), ("$scheduled", Count("scheduledIntervals") ?? 0));
        }
        else if (item.Table == "VisionMetrics" && item.SessionId != null)
        {
            connection = Scalar(_writer, "SELECT connectionId FROM Sessions WHERE sessionId=$id;", tx, ("$id", item.SessionId)) as string;
            var frequency = (long?)Scalar(_writer, "SELECT frequency FROM Clocks WHERE clockId=$clock;", tx, ("$clock", item.ClockId));
            lower = end - (long?)Math.Round((Number("seconds") ?? 0) * (frequency ?? 0));
        }
        else if (item.Table == "StreamMetrics" && connection != null && interval != null && end != null &&
            Number("seconds") is double seconds && seconds > 0)
        {
            var frequency = (long?)Scalar(_writer, "SELECT frequency FROM Clocks WHERE clockId=$clock;", tx, ("$clock", item.ClockId));
            lower = end - (long?)Math.Round(seconds * (frequency ?? 0));
            Execute(_writer, """
                UPDATE StreamSummary SET scheduled=max(scheduled,$scheduled),samples=samples+1,seconds=seconds+$seconds,
                    lost=CASE WHEN $lost IS NULL THEN lost ELSE ifnull(lost,0)+$lost END,
                    repaired=CASE WHEN $repaired IS NULL THEN repaired ELSE ifnull(repaired,0)+$repaired END,
                    dropped=CASE WHEN $drops IS NULL THEN dropped ELSE ifnull(dropped,0)+$drops END,
                    overruns=CASE WHEN $overruns IS NULL THEN overruns ELSE ifnull(overruns,0)+$overruns END,
                    fpsSum=ifnull(fpsSum,0)+ifnull($fps,0),fpsN=fpsN+($fps IS NOT NULL),
                    rttSum=ifnull(rttSum,0)+ifnull($rtt,0),rttN=rttN+($rtt IS NOT NULL)
                    WHERE connectionId=$id;
                UPDATE HistoryEvents SET streamJoin='matched',streamInterval=$interval
                    WHERE sessionId IN (SELECT sessionId FROM Sessions WHERE connectionId=$id)
                    AND clockId=$clock AND eventId LIKE 'attempt/%' AND ticks>$lo AND ticks<=$hi;
                """, tx, ("$id", connection), ("$scheduled", interval + 1), ("$interval", interval), ("$seconds", seconds),
                ("$lost", Count("lost")), ("$repaired", Count("repaired")), ("$drops", Count("droppedFrames")),
                ("$overruns", Count("displayOverruns")), ("$fps", Number("fps")), ("$rtt", Number("rttMs")),
                ("$clock", item.ClockId), ("$lo", lower), ("$hi", end));
        }
        Execute(_writer, """
            INSERT INTO TelemetryRows(sequence,connectionId,kind,interval,lowerTicks,endTicks,timestampUtc,bytes)
                SELECT sequence,(SELECT connectionId FROM Connections WHERE connectionId=$connection),tableName,$interval,$lo,$hi,timestampUtc,
                    length(payload)+ifnull(length(CAST(fields AS BLOB)),0)
                FROM HistoryEvents WHERE owner='' AND eventId=$id;
            """, tx, ("$connection", connection), ("$interval", interval), ("$lo", lower), ("$hi", end), ("$id", item.Id));

        // Throttle automatic maintenance on the writer. A restart always checks the existing rows.
        long now = Environment.TickCount64;
        if (now >= _nextExpiry)
        {
            _nextExpiry = now + 300_000;
            Expire(tx, _retention, clear: false, DateTimeOffset.UtcNow);
        }
    }

    private void LinkAttempt(SqliteTransaction tx, HistoryEvent item)
    {
        string? connection = Scalar(_writer, "SELECT connectionId FROM Sessions WHERE sessionId=$session;", tx, ("$session", item.SessionId)) as string;
        long? interval = connection != null && item.ClockId != null && item.Ticks > 0
            ? (long?)Scalar(_writer, """
                SELECT r.interval FROM TelemetryRows r JOIN Connections c ON c.connectionId=r.connectionId
                JOIN HistoryEvents h ON h.sequence=r.sequence
                WHERE r.connectionId=$connection AND r.kind='StreamMetrics' AND c.clockId=$clock AND h.clockId=$clock
                    AND r.lowerTicks<$ticks AND r.endTicks>=$ticks ORDER BY r.endTicks LIMIT 1;
                """, tx, ("$connection", connection), ("$clock", item.ClockId), ("$ticks", item.Ticks)) : null;
        Execute(_writer, "UPDATE HistoryEvents SET streamJoin=$link,streamInterval=$n WHERE owner=$owner AND eventId=$id;",
            tx, ("$owner", item.PluginId), ("$id", item.Id), ("$n", interval),
            ("$link", connection == null ? "noConnection" : interval == null ? "gap" : "matched"));
    }

    internal StreamExpiry ConfigureStreamPolicy(StreamRetention policy, bool clear, bool preview, DateTimeOffset now)
    {
        if (!policy.Valid) throw new ArgumentException("Choose a valid duration and storage limit.");
        using var tx = _writer.BeginTransaction(deferred: false);
        var result = Expire(tx, policy, clear, now, preview);
        if (preview) { tx.Rollback(); return result; }
        string cutoff = clear ? HistoryIds.Utc(now) : _clearedUtc;
        Execute(_writer, """
            INSERT OR REPLACE INTO StreamPolicy(id,config,clearedUtc) VALUES(1,$config,$cut);
            """, tx, ("$config", JsonSerializer.Serialize(policy)), ("$cut", cutoff));
        tx.Commit();
        _retention = policy;
        _clearedUtc = cutoff;
        _nextExpiry = Environment.TickCount64 + 300_000;
        return result;
    }

    private StreamExpiry Expire(SqliteTransaction tx, StreamRetention policy, bool clear, DateTimeOffset now, bool preview = false)
    {
        Execute(_writer, """
            CREATE TEMP TABLE IF NOT EXISTS ExpiredStreamRows(sequence INTEGER PRIMARY KEY);
            CREATE TEMP TABLE IF NOT EXISTS ExpiredSummaries(id TEXT PRIMARY KEY);
            DELETE FROM ExpiredStreamRows;
            DELETE FROM ExpiredSummaries;
            INSERT INTO ExpiredStreamRows
                SELECT sequence FROM TelemetryRows
                WHERE $clear OR timestampUtc < CASE WHEN kind='StreamEvents' THEN $eventCut ELSE $sampleCut END;
            INSERT INTO ExpiredStreamRows
                SELECT sequence FROM (
                    SELECT sequence, sum(bytes) OVER (ORDER BY timestampUtc DESC,sequence DESC) AS running
                    FROM TelemetryRows WHERE sequence NOT IN (SELECT sequence FROM ExpiredStreamRows)
                ) WHERE running>$budget;
            INSERT INTO ExpiredSummaries
                SELECT connectionId FROM Connections WHERE $clear OR
                    (endReason IS NOT NULL AND ifnull(endedUtc,startedUtc)<$summaryCut AND
                     NOT EXISTS (SELECT 1 FROM TelemetryRows r WHERE r.connectionId=Connections.connectionId
                        AND r.sequence NOT IN (SELECT sequence FROM ExpiredStreamRows)));
            """, tx, ("$clear", clear), ("$eventCut", HistoryIds.Utc(now.AddDays(-policy.EventDays))),
            ("$sampleCut", HistoryIds.Utc(now.AddDays(-policy.DetailDays))), ("$summaryCut", HistoryIds.Utc(now.AddDays(-policy.SummaryDays))),
            ("$budget", policy.BudgetMiB * 1024L * 1024L));

        long Count(string sql) => (long)Scalar(_writer, sql, tx)!;
        var expiry = new StreamExpiry(
            Count("SELECT count(*) FROM TelemetryRows JOIN ExpiredStreamRows USING(sequence) WHERE kind<>'StreamEvents';"),
            Count("SELECT count(*) FROM TelemetryRows JOIN ExpiredStreamRows USING(sequence) WHERE kind='StreamEvents';"),
            Count("SELECT count(*) FROM ExpiredSummaries;"),
            Count("SELECT ifnull(sum(bytes),0) FROM TelemetryRows JOIN ExpiredStreamRows USING(sequence);"));
        if (preview) return expiry;
        if (expiry.Samples + expiry.Events > 0)
            Execute(_writer, """
                UPDATE HistoryEvents SET streamJoin='gap',streamInterval=NULL WHERE streamJoin='matched'
                    AND (sessionId,streamInterval) IN (
                       SELECT s.sessionId,r.interval FROM ExpiredStreamRows x JOIN TelemetryRows r USING(sequence)
                       JOIN Sessions s ON s.connectionId=r.connectionId WHERE r.kind='StreamMetrics');
                DELETE FROM HistoryEvents WHERE sequence IN (SELECT sequence FROM ExpiredStreamRows);
                """, tx);
        if (expiry.Summaries > 0)
            Execute(_writer, """
                UPDATE Sessions SET connectionId=NULL WHERE connectionId IN (SELECT id FROM ExpiredSummaries);
                UPDATE Connections SET previousConnectionId=NULL WHERE previousConnectionId IN (SELECT id FROM ExpiredSummaries);
                DELETE FROM Connections WHERE connectionId IN (SELECT id FROM ExpiredSummaries);
                """, tx);
        return expiry;
    }
}
