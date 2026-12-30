using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.Data.Sqlite;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopHistoryDatabase
{
    static partial void MigrateCatalog(SqliteConnection db, SqliteTransaction tx) =>
        Execute(db, """
            CREATE TABLE RecordingIndex(
              recordingId TEXT PRIMARY KEY,kind TEXT NOT NULL,title TEXT NOT NULL,startedUtc TEXT NOT NULL,
              availability TEXT NOT NULL,bytes INTEGER NOT NULL,clips INTEGER NOT NULL,finished INTEGER NOT NULL
            ) STRICT;
            CREATE INDEX RecordingSearch ON RecordingIndex(kind,availability,startedUtc DESC);
            CREATE TABLE RecordingStamps(recordingId TEXT PRIMARY KEY, fingerprint TEXT NOT NULL) STRICT;
            CREATE TABLE RecordingLinks(
              recordingId TEXT,owner TEXT,eventId TEXT,evidenceId TEXT,
              PRIMARY KEY(recordingId,owner,eventId,evidenceId)
            ) STRICT;
            CREATE INDEX RecordingByAttempt ON RecordingLinks(owner,eventId);
            CREATE TABLE TrainingSamples(sampleId TEXT PRIMARY KEY,recordingId TEXT NOT NULL,
              owner TEXT NOT NULL,sourceGroup TEXT NOT NULL,metadata TEXT NOT NULL) STRICT;
            CREATE INDEX TrainingBySource ON TrainingSamples(recordingId);
            CREATE INDEX TrainingByOwner ON TrainingSamples(owner,sourceGroup,sampleId);
            CREATE TABLE ModelBenchmarks(runId TEXT PRIMARY KEY,model TEXT NOT NULL,provider TEXT NOT NULL,
              measuredUtc TEXT NOT NULL,metadata TEXT NOT NULL) STRICT;
            CREATE INDEX BenchmarkByModel ON ModelBenchmarks(model,provider,measuredUtc DESC);
            """, tx);

    // A link may arrive before its attempt. Attach the session only when its owner and identity agree.
    partial void WriteCatalog(SqliteTransaction tx, HistoryEvent item)
    {
        if (item.SessionId == null || item.PluginId == null || !item.Id.StartsWith("attempt/", StringComparison.Ordinal)) return;
        Execute(_writer, """
            UPDATE HistoryEvents SET sessionId=(
              SELECT CASE WHEN count(DISTINCT shot.sessionId)=1 THEN min(shot.sessionId) END
              FROM RecordingLinks AS link JOIN HistoryEvents AS shot ON shot.owner=link.owner AND shot.eventId=link.eventId
              WHERE link.recordingId=substr(HistoryEvents.eventId,11) AND link.owner<>'')
            WHERE owner='' AND tableName='Recordings' AND eventId IN (
              SELECT 'recording/'||recordingId FROM RecordingLinks WHERE owner=$owner AND eventId=$event);
            """, tx, ("$owner", item.PluginId), ("$event", item.Id));
    }

    private void CatalogRow(SqliteTransaction tx, string id, string table, string utc, object values)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(values, JsonSerializerOptions.Web);
        Execute(_writer, """
            INSERT INTO HistoryEvents(owner,eventId,tableName,payloadVersion,timestampUtc,payload,fields)
            VALUES('',$id,$table,1,$utc,$payload,$fields)
            ON CONFLICT(owner,eventId) DO UPDATE SET timestampUtc=excluded.timestampUtc,payload=excluded.payload,fields=excluded.fields
            WHERE HistoryEvents.tableName=excluded.tableName AND HistoryEvents.payload<>excluded.payload;
            """, tx, ("$id", id), ("$table", table), ("$utc", utc), ("$payload", payload), ("$fields", Encoding.UTF8.GetString(payload)));
    }

    internal static Dictionary<string,string> CatalogStamps(string path)
    {
        using var db = Connect(path, true);
        using var query = db.CreateCommand();
        query.CommandText = "SELECT recordingId,fingerprint FROM RecordingStamps;";
        using var reader = query.ExecuteReader();
        Dictionary<string,string> stamps = new(StringComparer.Ordinal);
        while (reader.Read()) stamps[reader.GetString(0)] = reader.GetString(1);
        return stamps;
    }

    internal void IndexRecording(CatalogItem item, string? fingerprint = null)
    {
        // All file inspection is complete before entering SQLite. No worker sleeps on the archive.
        using var tx = _writer.BeginTransaction(deferred: false);
        string id = item.Id, utc = HistoryIds.Utc(item.Started);
        bool inaccessible = item.Folder.Length == 0;
        if (fingerprint != null)
            Execute(_writer, "INSERT OR REPLACE INTO RecordingStamps VALUES($id,$fingerprint);", tx,
                ("$id", id), ("$fingerprint", fingerprint));
        Execute(_writer, """
            INSERT INTO RecordingIndex VALUES($id,$kind,$title,$utc,$status,$bytes,$clips,$finished)
            ON CONFLICT(recordingId) DO UPDATE SET availability=$status,bytes=CASE WHEN $absent THEN bytes ELSE $bytes END,
              title=CASE WHEN $absent THEN title ELSE $title END,startedUtc=CASE WHEN $absent THEN startedUtc ELSE $utc END,
              clips=CASE WHEN $absent THEN clips ELSE $clips END,finished=CASE WHEN $absent THEN finished ELSE $finished END;
            """, tx, ("$id", id), ("$kind", item.Kind), ("$title", item.Title), ("$utc", utc), ("$status", item.Availability),
            ("$bytes", item.Files.Sum(f => f.Bytes)), ("$clips", item.Kind == "diagnostics" ? item.Samples.Count : 0),
            ("$finished", item.Finished), ("$absent", inaccessible));
        if (item.Move is { } move)
            CatalogRow(tx, "move/" + id, "MoveJobs", utc, new { recordingId = id, state = move.State.ToLowerInvariant(), move.Committed,
                onThisPc = item.Availability == "local" || move.OnThisPc && item.Availability == "partial" && !inaccessible });
        if (inaccessible)
        {
            MarkUnavailable(tx, id, item.Availability);
            if (Scalar(_writer, "SELECT 1 FROM HistoryEvents WHERE owner='' AND eventId=$id;", tx, ("$id", "recording/" + id)) != null)
            {
                long last = LastSequence(tx);
                tx.Commit();
                Sequence = last;
                return;
            }
        }
        CatalogRow(tx, "recording/" + id, "Recordings", utc, new { recordingId = id, item.Kind, startedUtc = utc,
            startTicks = item.Start, item.Frequency, durationMs = item.Duration, item.Finished });
        if (!inaccessible)
        {
            Execute(_writer, """
                DELETE FROM HistoryEvidence WHERE (owner,eventId,evidenceId) IN
                    (SELECT owner,eventId,evidenceId FROM RecordingLinks WHERE recordingId=$id);
                DELETE FROM RecordingLinks WHERE recordingId=$id;
                DELETE FROM TrainingSamples WHERE recordingId=$id;
                DELETE FROM HistoryEvents WHERE owner='' AND tableName='RecordingFiles' AND eventId GLOB 'file/'||$id||'/*';
                """, tx, ("$id", id));
        }
        var files = item.Files.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Values)
            CatalogRow(tx, $"file/{id}/{file.Name}", "RecordingFiles", utc,
                new { recordingId = id, file.Name, file.Bytes, file.Sha256, file.Availability, file.StartTicks, file.OffsetMs });
        foreach (var link in item.Links)
        {
            if (!files.TryGetValue(link.Name, out var file) || !RecordingCatalog.SafeName(file.Name)) continue;
            string? path = file.Availability is "local" or "archived" && !inaccessible ? Path.Combine(item.Folder, file.Name) : null;
            Execute(_writer, """
                INSERT OR IGNORE INTO RecordingLinks VALUES($recording,$owner,$event,$evidence);
                INSERT OR REPLACE INTO HistoryEvidence(owner,eventId,evidenceId,kind,availability,offsetMs,bytes,path)
                    VALUES($owner,$event,$evidence,$kind,$status,$offset,$bytes,$path);
                """, tx, ("$recording", id), ("$owner", link.Owner), ("$event", link.Event), ("$evidence", link.Id),
                ("$kind", link.Kind), ("$status", file.Availability), ("$offset", link.OffsetMs), ("$bytes", file.Bytes), ("$path", path));
        }
        Execute(_writer, """
            UPDATE HistoryEvents SET sessionId=(
              SELECT CASE WHEN count(DISTINCT shot.sessionId)=1 THEN min(shot.sessionId) END
              FROM RecordingLinks AS link JOIN HistoryEvents AS shot ON shot.owner=link.owner AND shot.eventId=link.eventId
              WHERE link.recordingId=$id AND link.owner<>'')
            WHERE owner='' AND eventId='recording/'||$id;
            """, tx, ("$id", id));
        foreach (var sample in item.Samples) SaveSample(tx, sample);
        long sequence = LastSequence(tx);
        tx.Commit();
        Sequence = sequence;
    }

    private void MarkUnavailable(SqliteTransaction tx, string id, string status)
    {
        Execute(_writer, """
            UPDATE HistoryEvidence SET availability=$status,path=NULL WHERE (owner,eventId,evidenceId) IN
                (SELECT owner,eventId,evidenceId FROM RecordingLinks WHERE recordingId=$id);
            UPDATE HistoryEvents SET fields=json_set(fields,'$.availability',$status),
              payload=CAST(json_set(fields,'$.availability',$status) AS BLOB)
              WHERE owner='' AND tableName='RecordingFiles' AND eventId GLOB 'file/'||$id||'/*';
            UPDATE TrainingSamples SET metadata=json_set(metadata,'$.availability',$status) WHERE recordingId=$id;
            """, tx, ("$status", status), ("$id", id));
    }

    internal void ForgetRecording(string id)
    {
        using var tx = _writer.BeginTransaction(deferred: false);
        Execute(_writer, "UPDATE RecordingIndex SET availability='missing' WHERE recordingId=$id AND availability<>'archived';", tx, ("$id", id));
        Execute(_writer, "DELETE FROM RecordingStamps WHERE recordingId=$id;", tx, ("$id", id));
        if (Scalar(_writer, "SELECT availability FROM RecordingIndex WHERE recordingId=$id;", tx, ("$id", id)) is "missing")
            MarkUnavailable(tx, id, "missing");
        tx.Commit();
    }

    internal static object Recordings(string path, string? kind, string? state, string? search, int limit)
    {
        using var db = Connect(path, true);
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT recordingId,kind,title,startedUtc,availability,bytes,clips,finished
            FROM RecordingIndex WHERE ($kind='' OR kind=$kind) AND ($state='' OR availability=$state)
              AND ($q='' OR instr(lower(title||' '||recordingId||' '||startedUtc),lower($q))>0)
            ORDER BY startedUtc DESC,recordingId LIMIT $limit;
            """;
        query.Parameters.AddWithValue("$kind", kind ?? "");
        query.Parameters.AddWithValue("$state", state ?? "");
        query.Parameters.AddWithValue("$q", search?.Trim() ?? "");
        query.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        using var reader = query.ExecuteReader();
        var rows = new List<object>();
        while (reader.Read()) rows.Add(new { id = reader.GetString(0), kind = reader.GetString(1), title = reader.GetString(2),
            startedUtc = reader.GetString(3), availability = reader.GetString(4), bytes = reader.GetInt64(5),
            clips = reader.GetInt32(6), finished = reader.GetBoolean(7) });
        return new { state = "ready", revision = HistoryEvent.Revision, items = rows };
    }
}
