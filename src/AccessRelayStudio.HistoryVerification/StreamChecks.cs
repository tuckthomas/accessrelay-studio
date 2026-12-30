using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;
using Microsoft.Data.Sqlite;

// Runs against staged assemblies. The input is the synthetic, immutable revision 3 fixture directory.
internal static class StreamChecks
{
    private static void Require(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private static object? Read(string path, string sql)
    {
        using var db = DesktopHistoryDatabase.Connect(path, true);
        return DesktopHistoryDatabase.Scalar(db, sql);
    }

    internal static async Task Run(string scratch, string fixtures)
    {
        string folder = Path.Combine(scratch, "stream", "Data");
        string path = Path.Combine(folder, "AccessRelay.db");
        using var source = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixtures, "stream-timeline-4h.json")));
        var data = source.RootElement;
        string id = data.GetProperty("connections")[0].GetProperty("connectionId").GetString()!;
        string clock = data.GetProperty("clocks")[0].GetProperty("clockId").GetString()!;
        var now = data.GetProperty("connections")[0].GetProperty("endedUtc").GetDateTimeOffset();
        var enabled = new StreamRetention(true, 3650, 3650, 3650);
        static HistoryEvent Event(string key, string table, object payload, DateTimeOffset time, long? ticks, string? clock,
            string? session = null, string? owner = null) => new(key, table, owner,
            table == "StreamMetrics" ? HistoryLane.Sample : HistoryLane.Keep,
            1, time, ticks, clock, session, JsonSerializer.SerializeToUtf8Bytes(payload));
        var timeline = data.GetProperty("streamMetrics").EnumerateArray().Select(m =>
            Event($"stream/{id}/interval/{m.GetProperty("interval").GetInt32()}", "StreamMetrics", m,
                m.GetProperty("endedUtc").GetDateTimeOffset(), m.GetProperty("endTicks").GetInt64(), clock)).ToArray();
        var events = data.GetProperty("streamEvents").EnumerateArray().Select(e =>
            Event($"stream/{id}/event/{e.GetProperty("ordinal").GetInt32()}", "StreamEvents", e,
                e.GetProperty("timestampUtc").GetDateTimeOffset(), e.GetProperty("ticks").GetInt64(), clock)).ToArray();
        static void Commit(DesktopHistoryDatabase db, params HistoryEvent[] rows)
        {
            var result = db.Commit(rows, 0, 0);
            if (result != default) throw new InvalidOperationException(result.ToString());
        }
        using (var db = DesktopHistoryDatabase.Open(path, "synthetic", connection =>
        {
            foreach (var c in data.GetProperty("clocks").EnumerateArray())
                DesktopHistoryDatabase.Execute(connection, "INSERT INTO Clocks VALUES($id,$frequency,'synthetic');",
                    null, ("$id", c.GetProperty("clockId").GetString()), ("$frequency", c.GetProperty("frequency").GetInt64()));
        }))
        {
            db.ConfigureStreamPolicy(enabled, false, false, now);
            Commit(db, events[0]);
            var probes = data.GetProperty("attemptStreamJoins").EnumerateArray().ToArray();
            HistoryEvent Probe(int index)
            {
                var probe = probes[index];
                string? connection = probe.GetProperty("connectionId").GetString();
                string? sourceClock = probe.GetProperty("clockId").GetString();
                var ticks = probe.GetProperty("ticks");
                string session = $"session/probe/{index}";
                var context = new HistoryContext("probe", index, null, "owner", "1", "test", null, null, null,
                    ConnectionId: connection);
                Commit(db, Event(session + "/start", "sessionStarted", new { }, now, null, clock, session) with { SessionStart = context });
                return Event(probe.GetProperty("attemptId").GetString()!, "Attempts", new { }, now,
                    ticks.ValueKind == JsonValueKind.Number ? ticks.GetInt64() : null, sourceClock, session, "owner");
            }
            // Ensure that deferred samples can complete an earlier shot link.
            Commit(db, Probe(0));
            var watch = Stopwatch.StartNew();
            foreach (var batch in timeline.Chunk(64)) Commit(db, batch);
            watch.Stop();
            Console.WriteLine($"Replay: {timeline.Length} synthetic samples in {watch.Elapsed.TotalMilliseconds:F0} ms.");
            for (int i = 1; i < probes.Length; i++) Commit(db, Probe(i));
            foreach (var probe in probes)
            {
                var expected = probe.GetProperty("expectedInterval");
                using var reader = DesktopHistoryDatabase.Connect(path, true);
                string? actual = DesktopHistoryDatabase.Scalar(reader,
                    "SELECT streamJoin||'/'||ifnull(streamInterval,'') FROM HistoryEvents WHERE owner='owner' AND eventId=$id;",
                    null, ("$id", probe.GetProperty("attemptId").GetString())) as string;
                if (actual != probe.GetProperty("expectedJoin").GetString() + "/" + expected.ToString())
                    throw new InvalidOperationException($"Unexpected join {actual} for {probe.GetProperty("note")}");
            }
            Require(probes.Length == 7, "all seven exact interval, absent clock, absent connection and gap decisions");
            // Add a full hour of simultaneous vision samples. Use real field shapes for the storage budget.
            const string first = "session/probe/0";
            using var vision = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixtures, "vision-and-calibration.json")));
            var windows = vision.RootElement.GetProperty("visionWindows");
            var snapshots = timeline.Take(360).Select((sample, interval) =>
            {
                var payload = JsonSerializer.Deserialize<Dictionary<string, object>>(windows[interval % 2].GetProperty("expectedRow"))!;
                payload["sessionId"] = first;
                payload["interval"] = interval;
                payload["seconds"] = 10;
                payload["endedUtc"] = sample.TimestampUtc;
                return Event($"vision/{first}/{interval}", "VisionMetrics", payload, sample.TimestampUtc, sample.Ticks, clock, first);
            });
            foreach (var batch in snapshots.Chunk(64)) Commit(db, batch);
            db.LinkEvidence("owner", probes[0].GetProperty("attemptId").GetString()!, "clip/synthetic", "shotClip", "local",
                Path.Combine(scratch, "synthetic.mp4"));
            Commit(db, events[1..]);
            Commit(db, timeline[42]); // Retry must not add to the connection totals.
            var sessions = data.GetProperty("sessions").EnumerateArray().Skip(1).ToArray();
            string previous = id;
            foreach (var session in sessions)
            {
                string current = Guid.NewGuid().ToString();
                Commit(db, Event(current + "/open", "StreamEvents", new
                {
                    connectionId = current, ordinal = 0, kind = "connecting", previousConnectionId = previous,
                    videoSettings = new { resolution = "1080p" }
                }, session.GetProperty("startedUtc").GetDateTimeOffset(), 1, clock));
                string sid = session.GetProperty("sessionId").GetString()!;
                Commit(db, Event(sid, "sessionStarted", new { }, now, 3, clock, sid) with
                {
                    SessionStart = new HistoryContext("later", 1, null, null, null, "test", null, null, null, ConnectionId: current)
                });
                Commit(db, Event(current + "/end", "StreamEvents",
                    new { connectionId = current, ordinal = 1, kind = "ended", reasonCode = "userStopped" }, now, 5, clock));
                previous = current;
            }
            Require(sessions.Length == 7, "seven later sessions stored");
            db.Finish();
        }
        Console.WriteLine($"Replay database growth {new FileInfo(path).Length / 4.0 / 1024:F1} KiB per synthetic hour including schema.");
        using (var db = DesktopHistoryDatabase.Open(path, "reopened"))
        {
            Require(db.LoadStreamPolicy() == enabled, "retention choices survive restart");
            var response = JsonSerializer.SerializeToElement(StreamComparison.Read(path, enabled, true, id, null, 0));
            var connection = response.GetProperty("sessions").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);
            var comparison = response.GetProperty("comparisons").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);
            Require(connection.GetProperty("scheduled").GetInt32() == 1440 && connection.GetProperty("samples").GetInt32() == 1435
                && comparison.GetProperty("missing").GetRawText() == """[{"first":412,"last":414},{"first":1005,"last":1006}]"""
                && comparison.GetProperty("rows").GetArrayLength() == 60, "1,440 scheduled, 1,435 retained, five explicit gaps");
            Require(Read(path, "SELECT count(*) FROM TelemetryRows WHERE kind='StreamMetrics' AND interval<360;") is 360L,
                "hour one queryable after restart and seven later sessions");
            var range = JsonSerializer.SerializeToElement(StreamComparison.Read(path, enabled, true, id, null, 60)).GetProperty("comparisons");
            var linked = range.EnumerateArray().Single(s => s.GetProperty("id").GetString() == id)
                .GetProperty("shots").EnumerateArray().Single(s => s.GetProperty("interval").ToString() == "90");
            Require(range.GetArrayLength() == 2 && range.EnumerateArray().Any(x => x.GetProperty("rttP50").ValueKind == JsonValueKind.Null)
                && linked.GetProperty("provider").GetString() == "Meter geometry" && linked.GetProperty("evidence").GetInt32() == 1
                && !linked.GetRawText().Contains("synthetic.mp4"), "cross-session comparison, absent readings and shot evidence without paths");
            Require(Read(path, "SELECT count(*) FROM HistoryEvents WHERE tableName='VisionMetrics' AND json_extract(fields,'$.inferenceP95Ms') IS NULL AND json_extract(fields,'$.overBudget') IS NULL;") is 180L,
                "empty decision windows retain null inference and over-budget counts");
            long Total(string key) => (long)Read(path,
                $"SELECT sum(json_extract(fields,'$.{key}')) FROM HistoryEvents WHERE tableName='StreamMetrics';")!;
            Require(Total("packets") == 1730186 && Total("lost") == 76 && Total("late") == 62 && Total("repaired") == 50
                && Total("displayOverruns") == 15 && Math.Abs(connection.GetProperty("seconds").GetDouble() - 14344.2) < .01,
                "packet, loss, late, repaired, overrun and duration totals");
            Require(comparison.GetProperty("rttCount").GetInt32() == 1432
                && comparison.GetProperty("rttP50").GetDouble() == 22.37
                && comparison.GetProperty("rttP95").GetDouble() == 30.98
                && comparison.GetProperty("rttP99").GetDouble() == 31.73, "whole-session RTT p50, p95 and p99");
            Require(connection.GetProperty("endReason").GetString() == "connectionLost" &&
                Read(path, "SELECT count(DISTINCT json_extract(fields,'$.kind')) FROM HistoryEvents WHERE tableName='StreamEvents';") is 8L,
                "disconnect sequence, recovery and eight event categories");
            var limited = enabled with { BudgetMiB = 1 };
            var budget = db.ConfigureStreamPolicy(limited, false, true, now);
            Require(budget.Samples > 0 && Read(path, "SELECT count(*) FROM TelemetryRows WHERE kind='StreamMetrics';") is 1435L,
                "budget preview has no side effects");
            var expired = enabled with { DetailDays = 1, EventDays = 3, SummaryDays = 10 };
            var preview = db.ConfigureStreamPolicy(expired, false, true, now.AddDays(2));
            Require(preview.Samples == 1435 + 360 && preview.Events == 0 && preview.Summaries == 0 &&
                db.ConfigureStreamPolicy(expired, false, false, now.AddDays(2)) == preview,
                "sample expiry matches preview and retains summaries and events");
            Require(Read(path, "SELECT count(*) FROM HistoryEvents WHERE streamJoin='matched';") is 0L,
                "expired intervals no longer appear attached to shots");
            var clear = db.ConfigureStreamPolicy(enabled, true, false, now.AddDays(3));
            Commit(db, events[0], timeline[1]);
            Require(clear.Summaries == 8 && Read(path, "SELECT count(*) FROM TelemetryRows;") is 0L
                && Read(path, "SELECT count(*) FROM HistoryEvents WHERE owner='owner';") is 7L,
                "clear blocks replay and preserves attempts");
            db.ConfigureStreamPolicy(enabled with { Enabled = false }, false, false, now);
            Commit(db, events[0] with { TimestampUtc = now.AddDays(4) });
            Require(Read(path, "SELECT count(*) FROM Connections;") is 0L, "disabled collection discards new telemetry");
            db.Finish();
        }
        var store = new DesktopHistoryStore(folder, "consent-check");
        try
        {
            await store.Ready;
            Require(!store.TelemetryEnabled && Read(path, "SELECT count(*) FROM TelemetryRows;") is 0L &&
                Read(path, "PRAGMA foreign_key_check;") == null && Read(path, "PRAGMA integrity_check;") is "ok",
                "disabled and cleared state survives restart with integrity intact");
        }
        finally { await store.StopAsync(); }
        await StreamPressure.Run(scratch);
    }
}
