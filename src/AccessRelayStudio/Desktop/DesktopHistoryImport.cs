using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.Data.Sqlite;

namespace AccessRelayStudio.Desktop;

internal sealed record HistoryImportReport(long Lines, long Position, string Fingerprint,
    IReadOnlyDictionary<string, long> Dispositions, long Unclassified, long Orphans, long Sessions, bool Complete);

/// <summary>The source is shared read-only with the running version. Byte offsets include CR/LF, fallback IDs do not.</summary>
internal sealed class HistorySource : IDisposable
{
    private readonly FileStream _input;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    internal long Lines { get; private set; }
    internal long Position => _input.Position;
    internal long Length => _input.Length;
    internal string Fingerprint => Convert.ToHexStringLower(_hash.GetCurrentHash());
    internal bool Replaced { get; private set; }

    internal HistorySource(string path)
    {
        _input = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
    }

    internal void Resume(HistoryImportReport? checkpoint)
    {
        if (checkpoint == null) return;
        byte[] chunk = new byte[65536];
        while (Position < checkpoint.Position)
        {
            int n = _input.Read(chunk, 0, (int)Math.Min(chunk.Length, checkpoint.Position - Position));
            if (n == 0) break;
            _hash.AppendData(chunk, 0, n);
        }
        // A writer may have been midway through the final JSON object. Re-evaluate
        // that line when the file grows, retaining every previously accepted ID.
        bool boundary = true;
        if (Position > 0 && Position < Length)
        {
            _input.Position--;
            boundary = _input.ReadByte() == 10;
        }
        if (boundary && Position == checkpoint.Position && checkpoint.Fingerprint == Fingerprint)
            Lines = checkpoint.Lines;
        else
        {
            _input.Position = 0;
            _hash.GetHashAndReset();
            Replaced = true;
        }
    }

    internal List<(long Line, byte[]? Bytes)> Read(int limit)
    {
        var result = new List<(long, byte[]?)>();
        using var line = new MemoryStream();
        long end = Length;
        while (Position < end && result.Count < limit)
        {
            line.SetLength(0);
            long start = Position;
            int b;
            while ((b = _input.ReadByte()) >= 0 && b != 10)
            {
                if (line.Length <= HistoryEvent.MaximumPayloadBytes + 4) line.WriteByte((byte)b);
            }
            if (b < 0 && Position == start) break;
            if (line.Length > HistoryEvent.MaximumPayloadBytes + 4)
            {
                long next = Position;
                _input.Position = start;
                byte[] buffer = new byte[65536];
                while (Position < next)
                {
                    int count = _input.Read(buffer, 0, (int)Math.Min(next - Position, buffer.Length));
                    if (count == 0) throw new EndOfStreamException();
                    _hash.AppendData(buffer, 0, count);
                }
                result.Add((++Lines, null));
                continue;
            }
            var raw = line.GetBuffer().AsSpan(0, (int)line.Length);
            _hash.AppendData(raw);
            if (b == 10) _hash.AppendData("\n"u8);
            if (raw.Length > 0 && raw[^1] == 13) raw = raw[..^1];
            if (start == 0 && raw.StartsWith("\uFEFF"u8)) raw = raw[3..];
            result.Add((++Lines, raw.ToArray()));
        }
        return result;
    }
    public void Dispose() { _input.Dispose(); _hash.Dispose(); }
}

internal sealed partial class DesktopHistoryDatabase
{
    internal HistoryImportReport? ImportStatus(string owner)
    {
        using var cmd = _writer.CreateCommand();
        cmd.CommandText = "SELECT lines,position,fingerprint,complete FROM HistoryImports WHERE owner=$owner";
        cmd.Parameters.AddWithValue("$owner", owner);
        using var read = cmd.ExecuteReader();
        if (!read.Read()) return null;
        long lines = read.GetInt64(0), position = read.GetInt64(1);
        string fingerprint = read.GetString(2);
        bool complete = read.GetBoolean(3);
        read.Close();
        cmd.CommandText = "SELECT disposition,count(*) FROM HistoryLines WHERE owner=$owner GROUP BY disposition";
        using var counts = cmd.ExecuteReader();
        Dictionary<string, long> totals = [];
        while (counts.Read()) totals[counts.GetString(0)] = counts.GetInt64(1);
        counts.Close();
        long Count(string sql) => (long)Scalar(_writer, sql, null, ("$owner", owner))!;
        return new(lines, position, fingerprint, totals,
            Count("SELECT count(*) FROM HistoryEvents WHERE owner=$owner AND eventId GLOB 'attempt/*' AND modeKey IS NULL"),
            Count("""
                SELECT count(*) FROM HistoryEvents r WHERE r.owner=$owner AND r.eventId GLOB 'review/*'
                AND NOT EXISTS(SELECT 1 FROM HistoryEvents a WHERE a.owner=r.owner AND a.eventId=r.attemptId)
                """),
            Count("SELECT count(*) FROM Sessions WHERE pluginId=$owner AND clockId IS NULL"), complete);
    }

    internal void ImportBatch(string owner, HistorySchema schema, HistorySource source, int limit = 128)
    {
        var attempt = schema.Tables.Single(t => t.Role == HistoryRole.Attempt);
        var review = schema.Tables.SingleOrDefault(t => t.Role == HistoryRole.Review);
        var events = new List<HistoryEvent>();
        var lines = source.Read(limit);
        List<(long Line, string? Id, string Status)> outcomes = [];
        var numbers = new Queue<long>();
        foreach (var (line, bytes) in lines)
        {
            if (bytes == null || bytes.Length > HistoryEvent.MaximumPayloadBytes)
            {
                outcomes.Add((line, null, "oversize"));
                continue;
            }
            try
            {
                if (bytes.All(b => b is 9 or 10 or 13 or 32))
                {
                    outcomes.Add((line, null, "blank"));
                    continue;
                }
                using var document = JsonDocument.Parse(bytes);
                var row = document.RootElement;
                var table = review?.Marker is { } marker && At(row, marker).ValueKind == JsonValueKind.True ? review : attempt;
                var id = HistoryIds.Saved(table.Role, row, bytes);
                if (id == null) throw new JsonException();
                using var buffer = new MemoryStream();
                using (var json = new Utf8JsonWriter(buffer, new()
                    { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                    DesktopHistoryStore.WriteValue(json, row, table.Discard);
                var ticks = Value(At(row, "actualStartedTimestamp"), HistoryFieldType.Ticks) as long?;
                events.Add(new(id, table.Name, owner, HistoryLane.Keep, schema.Version, row.GetProperty("timestampUtc").GetDateTimeOffset(),
                    ticks > 0 ? ticks : null, null, null, buffer.ToArray()));
                numbers.Enqueue(line);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or ArgumentException)
            {
                outcomes.Add((line, null, "malformed"));
            }
        }
        Commit(events, 0, 0, tx =>
        {
            if (source.Replaced && lines.Count == source.Lines)
                Execute(_writer, "DELETE FROM HistoryLines WHERE owner=$owner", tx, ("$owner", owner));
            using var insert = _writer.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT OR REPLACE INTO HistoryLines VALUES($owner,$line,$id,$status)";
            insert.Parameters.AddWithValue("$owner", owner);
            var number = insert.Parameters.Add("$line", SqliteType.Integer);
            var id = insert.Parameters.Add("$id", SqliteType.Text);
            var status = insert.Parameters.Add("$status", SqliteType.Text);
            foreach (var result in outcomes)
            {
                number.Value = result.Line;
                id.Value = (object?)result.Id ?? DBNull.Value;
                status.Value = result.Status;
                insert.ExecuteNonQuery();
            }
            Execute(_writer, "INSERT OR REPLACE INTO HistoryImports VALUES($owner,$position,$hash,$lines,0,$length)",
                tx, ("$owner", owner), ("$position", source.Position), ("$hash", source.Fingerprint),
                ("$lines", source.Lines), ("$length", source.Length));
        }, (row, result) => outcomes.Add((numbers.Dequeue(), row.Id, result)));
    }

    // Late attempts may precede an already imported review or split a previous session.
    // Rebuild just the imported links in receipt order, atomically with the completion flag.
    internal void FinishImport(string owner)
    {
        using var tx = _writer.BeginTransaction(deferred: false);
        Execute(_writer, """
            DROP TABLE IF EXISTS temp.ImportGroups;
            CREATE TEMP TABLE ImportGroups AS
            WITH raw AS (
              SELECT eventId,timestampUtc,profileId,modeKey,
                json_extract(fields,'$.runId') AS run,
                json_extract(fields,'$.receiptId') AS receipt,
                json_extract(fields,'$.sessionGeneration') AS generation,
                json_extract(fields,'$.configurationKey') AS config,
                json_extract(CAST(payload AS TEXT),'$.pluginVersion') AS pluginVersion,
                json_extract(CAST(payload AS TEXT),'$.profileRevision') AS revision,
                json_extract(CAST(payload AS TEXT),'$.hostBuild') AS build
              FROM HistoryEvents WHERE owner=$owner AND clockId IS NULL
                AND eventId GLOB 'attempt/*' AND eventId = 'attempt/' || json_extract(fields,'$.runId') || '/' || json_extract(fields,'$.receiptId')
            ), keyed AS (
              SELECT *,json_array(generation,pluginVersion,build,profileId,revision,modeKey,config) AS context FROM raw
            ), boundaries AS (
              SELECT *, context IS NOT lag(context) OVER (PARTITION BY run ORDER BY receipt) AS changed FROM keyed
            )
            SELECT *, 'session/'||run||'/i'||(sum(changed) OVER (PARTITION BY run ORDER BY receipt)-1) AS sid FROM boundaries;
            CREATE UNIQUE INDEX temp.ImportGroupsId ON ImportGroups(eventId);
            INSERT INTO Sessions(sessionId,runId,sessionGeneration,pluginId,pluginVersion,hostBuild,
                profileId,profileRevision,modeKey,configurationKey,startedUtc,endedUtc,endReason)
                SELECT sid,run,generation,$owner,pluginVersion,build,profileId,revision,modeKey,config,
                    min(timestampUtc),max(timestampUtc),'stopped' FROM ImportGroups GROUP BY sid
                ON CONFLICT(sessionId) DO UPDATE SET sessionGeneration=excluded.sessionGeneration,
                    pluginVersion=excluded.pluginVersion,hostBuild=excluded.hostBuild,profileId=excluded.profileId,
                    profileRevision=excluded.profileRevision,modeKey=excluded.modeKey,configurationKey=excluded.configurationKey,
                    startedUtc=excluded.startedUtc,endedUtc=excluded.endedUtc
                    WHERE Sessions.pluginId=excluded.pluginId AND Sessions.clockId IS NULL;
            UPDATE HistoryEvents AS e SET sessionId=g.sid FROM ImportGroups AS g
                WHERE e.owner=$owner AND e.eventId=g.eventId AND e.clockId IS NULL;
            UPDATE HistoryEvents AS e SET sessionId=a.sessionId FROM HistoryEvents AS a
                WHERE e.owner=$owner AND e.clockId IS NULL AND e.attemptId=a.eventId
                  AND a.owner=e.owner AND e.eventId GLOB 'review/*';
            UPDATE HistoryEvents AS e SET sessionId=a.sessionId FROM HistoryEvents AS a
                WHERE e.owner=$owner AND e.clockId IS NULL AND e.attemptId=a.eventId
                  AND a.owner=e.owner AND e.tableName='CalibrationHistory';
            DELETE FROM Sessions WHERE pluginId=$owner AND clockId IS NULL AND sessionId NOT IN (SELECT sid FROM ImportGroups)
                AND NOT EXISTS(SELECT 1 FROM HistoryEvents WHERE sessionId=Sessions.sessionId);
            UPDATE HistoryImports SET complete=1 WHERE owner=$owner;
            DROP TABLE temp.ImportGroups;
            """, tx, ("$owner", owner));
        tx.Commit();
    }
}
