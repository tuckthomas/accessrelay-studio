using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.Data.Sqlite;

namespace AccessRelayStudio.Desktop;

/// <summary>Only the worker owns the write connection. The lease also covers migration and pending-batch replay.</summary>
internal sealed partial class DesktopHistoryDatabase : IDisposable
{
    internal const int Version = 3;
    private const int ApplicationId = 0x41524853; // ARHS
    private readonly FileStream _lease;
    private readonly SqliteConnection _writer;
    private HistoryClockAnchor _anchor;
    internal string PathName { get; }
    internal string ClockId => _anchor.Clock.ClockId;
    internal long Sequence { get; private set; }
    internal long Gaps { get; private set; }

    private DesktopHistoryDatabase(string path, FileStream lease, SqliteConnection writer)
    {
        PathName = path;
        _lease = lease;
        _writer = writer;
        _anchor = new(new(Guid.NewGuid().ToString("N"), Stopwatch.Frequency),
            Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow);
    }

    internal sealed class NewerStoreException : Exception { }
    internal sealed class BusyStoreException : Exception { }

    internal static DesktopHistoryDatabase Open(string path, string build, Action<SqliteConnection>? configure = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        FileStream lease;
        try { lease = new(path + ".writer", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { throw new BusyStoreException(); }
        SqliteConnection? writer = null;
        try
        {
            // Never change journal mode or take a write connection to a future schema.
            if (File.Exists(path))
            {
                using var probe = Connect(path, readOnly: true);
                CheckVersion(probe);
            }
            writer = Connect(path, readOnly: false);
            CheckVersion(writer);
            if (!string.Equals(Scalar(writer, "PRAGMA journal_mode=WAL;") as string, "wal", StringComparison.OrdinalIgnoreCase))
                throw new IOException("History requires WAL.");
            Execute(writer, "PRAGMA synchronous=FULL; PRAGMA wal_autocheckpoint=1000;");
            var database = new DesktopHistoryDatabase(path, lease, writer);
            database.Initialize(build);
            configure?.Invoke(writer);
            return database;
        }
        catch
        {
            writer?.Dispose();
            lease.Dispose();
            throw;
        }
    }

    internal static SqliteConnection Connect(string path, bool readOnly)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private, Pooling = false, ForeignKeys = true,
            DefaultTimeout = 1 // Microsoft.Data.Sqlite uses zero for an unlimited busy retry.
        }.ToString());
        try
        {
            db.Open();
            if (readOnly) Execute(db, "PRAGMA query_only=ON;");
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static long CheckVersion(SqliteConnection db, SqliteTransaction? tx = null)
    {
        long version = (long)Scalar(db, "PRAGMA user_version;", tx)!;
        if (version > Version) throw new NewerStoreException();
        long application = (long)Scalar(db, "PRAGMA application_id;", tx)!;
        if (version < 0 || (version > 0 ? application != ApplicationId :
            application != 0 || (long)Scalar(db, "SELECT count(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%';", tx)! != 0))
            throw new InvalidDataException("Unrecognized history database.");
        return version;
    }

    // The recovery tool only writes to a new directory. Do not open, rename or
    // replace the active database or its sidecars while Studio might be running.
    internal static void RestoreCopy(string backup, string directory)
    {
        using var source = Connect(Path.GetFullPath(backup), true);
        if (CheckVersion(source) < 1 || Scalar(source, "PRAGMA integrity_check;") as string != "ok" ||
            Scalar(source, "PRAGMA foreign_key_check;") != null) throw new InvalidDataException("Invalid history backup.");
        var target = Path.GetFullPath(directory);
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("Choose a new restore folder.");
        string staging = target + ".restoring-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            string copy = Path.Combine(staging, "AccessRelay.db");
            using (var db = Connect(copy, false)) source.BackupDatabase(db);
            using (var db = Open(copy, "restore-check"))
            {
                if (Scalar(db._writer, "PRAGMA integrity_check;") as string != "ok" ||
                    Scalar(db._writer, "PRAGMA foreign_key_check;") != null)
                    throw new InvalidDataException("Invalid history copy.");
                db.Finish();
            }
            Directory.Move(staging, target);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
    }

    internal static void Migrate(SqliteConnection writer, SqliteTransaction tx)
    {
        long version = CheckVersion(writer, tx);
        if (version == 0)
        {
            Execute(writer, Schema, tx);
        }
        if (version < 2)
        {
            Execute(writer, HistoryIndex, tx);
            MigrateTelemetry(writer, tx);
            MigrateCatalog(writer, tx);
        }
        if (version < 3)
        {
            Execute(writer, """
                ALTER TABLE Sessions ADD COLUMN gameBuild TEXT;
                ALTER TABLE Sessions ADD COLUMN modelHash TEXT;
                CREATE TABLE RecommendationPolicy(owner TEXT, scope TEXT, policy TEXT NOT NULL,
                    PRIMARY KEY(owner,scope)) STRICT;
                """, tx);
            Execute(writer, $"PRAGMA application_id={ApplicationId}; PRAGMA user_version={Version};", tx);
        }
    }

    private void Initialize(string build)
    {
        using var tx = _writer.BeginTransaction(deferred: false);
        Migrate(_writer, tx);
        // Closing a clean run deletes its marker. A crash gives an unknown-sized gap,
        // never an invented number of lost or recovered entries.
        Execute(_writer, """
            INSERT INTO HistoryGaps(occurredUtc, reason, lostEvents, droppedSamples)
                SELECT $now, 'interrupted', NULL, NULL FROM HistoryRun;
            UPDATE Sessions SET endReason='interrupted' WHERE endedUtc IS NULL AND endReason IS NULL;
            UPDATE Connections SET endReason='interrupted' WHERE endedUtc IS NULL AND endReason IS NULL;
            DELETE FROM HistoryRun;
            INSERT INTO Clocks(clockId, frequency, hostBuild) VALUES($clock, $frequency, $build);
            INSERT INTO HistoryRun(clockId) VALUES($clock);
            """, tx, ("$now", HistoryIds.Utc(_anchor.Utc)), ("$clock", ClockId),
            ("$frequency", _anchor.Clock.Frequency), ("$build", build));
        WriteAnchor(tx, _anchor, null);
        Sequence = LastSequence(tx);
        Gaps = (long)Scalar(_writer, "SELECT count(*) FROM HistoryGaps;", tx)!;
        tx.Commit();
    }

    private void WriteAnchor(SqliteTransaction tx, HistoryClockAnchor anchor, double? shift) =>
        Execute(_writer, """
            INSERT INTO ClockAnchors(clockId, anchorTicks, anchorUtc, wallShiftMs) VALUES($clock,$ticks,$utc,$shift);
            """, tx, ("$clock", ClockId), ("$ticks", anchor.Ticks), ("$utc", HistoryIds.Utc(anchor.Utc)), ("$shift", shift));

    private long LastSequence(SqliteTransaction tx) =>
        (long)Scalar(_writer, "SELECT coalesce((SELECT seq FROM sqlite_sequence WHERE name='HistoryEvents'),0);", tx)!;

    private void SessionTransition(SqliteTransaction tx, HistoryEvent row)
    {
        if (row.SessionStart is { } context)
        {
            Execute(_writer, """
                INSERT INTO Sessions(sessionId,connectionId,clockId,runId,sessionGeneration,game,pluginId,
                    pluginVersion,hostBuild,profileId,profileRevision,modeKey,configurationKey,startedUtc,endReason,gameBuild,modelHash)
                VALUES($id,(SELECT connectionId FROM Connections WHERE connectionId=$connection AND clockId=$clock),
                    $clock,$run,$generation,$game,$owner,$version,$build,$profile,
                    $revision,$mode,$key,$utc,$interrupted,$gameBuild,$modelHash) ON CONFLICT(sessionId) DO NOTHING;
                """, tx, ("$id", row.SessionId), ("$connection", context.ConnectionId), ("$clock", row.ClockId),
                ("$run", context.RunId), ("$generation", context.Generation), ("$game", context.Game),
                ("$owner", context.PluginId), ("$version", context.PluginVersion), ("$build", context.HostBuild),
                ("$profile", context.ProfileId), ("$revision", context.ProfileRevision), ("$mode", context.ModeKey),
                ("$gameBuild", context.GameBuild), ("$modelHash", context.ModelHash),
                ("$key", context.ConfigurationKey), ("$utc", HistoryIds.Utc(row.TimestampUtc)),
                ("$interrupted", row.ClockId == ClockId ? null : "interrupted"));
            Execute(_writer, """
                UPDATE Sessions SET endedUtc=$utc,endReason='contextChanged'
                WHERE clockId=$clock AND sessionId<>$id AND endReason IS NULL;
                """, tx, ("$utc", HistoryIds.Utc(row.TimestampUtc)), ("$clock", row.ClockId), ("$id", row.SessionId));
        }
        else if (row.SessionEnd is { } reason)
            Execute(_writer, """
                UPDATE Sessions SET endedUtc=$utc,endReason=$reason WHERE sessionId=$id AND endedUtc IS NULL;
                """, tx, ("$id", row.SessionId), ("$reason", reason), ("$utc", HistoryIds.Utc(row.TimestampUtc)));
    }

    private bool Matches(SqliteTransaction tx, HistoryEvent row)
    {
        if (Scalar(_writer, "SELECT payload FROM HistoryEvents WHERE owner=$owner AND eventId=$id AND tableName=$table;",
                tx, ("$owner", row.PluginId ?? ""), ("$id", row.Id), ("$table", row.Table)) is not byte[] saved)
            return false;
        if (saved.AsSpan().SequenceEqual(row.Payload)) return true;
        // JSON numbers such as 3 and 3.0 describe the same event. Preserve the first representation.
        using var left = JsonDocument.Parse(saved);
        using var right = JsonDocument.Parse(row.Payload);
        return JsonElement.DeepEquals(left.RootElement, right.RootElement);
    }

    internal readonly record struct Result(int Conflicts, int InvalidKeep, int InvalidSamples);

    internal Result Commit(IReadOnlyList<HistoryEvent> events, long lost, long dropped,
        Action<SqliteTransaction>? checkpoint = null, Action<HistoryEvent, string>? disposition = null)
    {
        using var tx = _writer.BeginTransaction(deferred: false);
        int conflicts = 0, invalidKeep = 0, invalidSamples = 0;
        long ticks = Stopwatch.GetTimestamp();
        var utc = DateTimeOffset.UtcNow;
        var next = _anchor;
        if (_anchor.IsOutdated(ticks, utc))
        {
            next = new(_anchor.Clock, ticks, utc);
            double shift = _anchor.WallShiftMs(ticks, utc);
            WriteAnchor(tx, next, shift);
            Execute(_writer, """
                INSERT INTO HistoryEvents(owner,eventId,tableName,payloadVersion,timestampUtc,ticks,clockId,payload)
                VALUES('',$id,'clockStep',1,$utc,$ticks,$clock,$data);
                """, tx, ("$id", $"clockStep/{ClockId}/{ticks}"), ("$utc", HistoryIds.Utc(utc)),
                ("$ticks", ticks), ("$clock", ClockId),
                ("$data", JsonSerializer.SerializeToUtf8Bytes(new { wallShiftMs = shift })));
        }
        using var insert = _writer.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO HistoryEvents(owner,eventId,tableName,payloadVersion,timestampUtc,ticks,clockId,sessionId,payload,fields,profileId,modeKey,attemptId)
            SELECT $owner,$id,$table,$version,$utc,$ticks,$clock,$session,$data,$fields,$profile,$mode,$attempt
            WHERE NOT EXISTS(SELECT 1 FROM HistoryEvents WHERE owner=$owner AND eventId=$id);
            """;
        foreach (var e in events)
        {
            if (e.PluginId != null && Scalar(_writer,
                "SELECT 1 FROM HistoryCleared WHERE owner=$owner AND eventId=$id", tx, ("$owner", e.PluginId), ("$id", e.Id)) != null)
            {
                disposition?.Invoke(e, "cleared");
                continue;
            }
            var view = Project(e);
            insert.Parameters.Clear();
            insert.Parameters.AddWithValue("$fields", view.Fields);
            insert.Parameters.AddWithValue("$profile", (object?)view.Profile ?? DBNull.Value);
            insert.Parameters.AddWithValue("$mode", (object?)view.Mode ?? DBNull.Value);
            insert.Parameters.AddWithValue("$attempt", (object?)view.Attempt ?? DBNull.Value);
            insert.Parameters.AddWithValue("$owner", e.PluginId ?? "");
            insert.Parameters.AddWithValue("$id", e.Id);
            insert.Parameters.AddWithValue("$table", e.Table);
            insert.Parameters.AddWithValue("$version", e.PayloadVersion);
            insert.Parameters.AddWithValue("$utc", HistoryIds.Utc(e.TimestampUtc));
            insert.Parameters.AddWithValue("$ticks", (object?)e.Ticks ?? DBNull.Value);
            insert.Parameters.AddWithValue("$clock", (object?)e.ClockId ?? DBNull.Value);
            insert.Parameters.AddWithValue("$session", (object?)e.SessionId ?? DBNull.Value);
            insert.Parameters.AddWithValue("$data", e.Payload);
            try
            {
                SessionTransition(tx, e);
                if (insert.ExecuteNonQuery() != 0)
                {
                    WriteTelemetry(tx, e);
                    WriteCatalog(tx, e);
                    if (e.PluginId != null && (e.Id.StartsWith("attempt/") || e.Id.StartsWith("review/")))
                        WriteChanges(tx, e, view);
                    disposition?.Invoke(e, "inserted");
                }
                else if (Matches(tx, e)) disposition?.Invoke(e, "duplicate");
                else { conflicts++; disposition?.Invoke(e, "conflict"); }
            }
            catch (SqliteException error) when (error.SqliteExtendedErrorCode == 787) // SQLITE_CONSTRAINT_FOREIGNKEY
            {
                // Reject the orphan without stranding valid events behind it on every restart.
                if (e.Lane == HistoryLane.Keep) invalidKeep++;
                else invalidSamples++;
            }
        }
        lost += invalidKeep;
        dropped += invalidSamples;
        if (lost != 0 || dropped != 0)
            Execute(_writer, "INSERT INTO HistoryGaps(occurredUtc,reason,lostEvents,droppedSamples) VALUES($utc,'loss',$lost,$dropped);",
                tx, ("$utc", HistoryIds.Utc(utc)), ("$lost", lost), ("$dropped", dropped));
        checkpoint?.Invoke(tx);
        long sequence = LastSequence(tx);
        tx.Commit();
        Sequence = sequence;
        _anchor = next;
        if (lost != 0 || dropped != 0) Gaps++;
        return new(conflicts, invalidKeep, invalidSamples);
    }

    internal void Finish()
    {
        using (var tx = _writer.BeginTransaction(deferred: false))
        {
            Execute(_writer, """
                UPDATE Sessions SET endedUtc=$utc,endReason='stopped' WHERE clockId=$clock AND endReason IS NULL;
                DELETE FROM HistoryRun;
                """, tx, ("$utc", HistoryIds.Utc(DateTimeOffset.UtcNow)), ("$clock", ClockId));
            tx.Commit();
        }
        Execute(_writer, "PRAGMA wal_checkpoint(PASSIVE);");
    }

    // One indexed row and one short-lived read-only connection. No live reader escapes the worker.
    internal static Task<byte[]?> ReadPayloadAsync(string path, string? pluginId, string id, CancellationToken token) =>
        Task.Run(() =>
        {
            using var reader = Connect(path, readOnly: true);
            CheckVersion(reader);
            return Scalar(reader, "SELECT payload FROM HistoryEvents WHERE owner=$owner AND eventId=$id LIMIT 1;",
                null, ("$owner", pluginId ?? ""), ("$id", id)) as byte[];
        }, token);

    internal static object? Scalar(SqliteConnection db, string sql, SqliteTransaction? tx = null,
        params (string Key, object? Value)[] values)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command.ExecuteScalar();
    }

    internal static void Execute(SqliteConnection db, string sql, SqliteTransaction? tx = null,
        params (string Key, object? Value)[] values)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        try { _writer.Dispose(); }
        finally { _lease.Dispose(); }
    }

    private const string Schema = """
        CREATE TABLE Clocks(
          clockId TEXT PRIMARY KEY, frequency INTEGER NOT NULL CHECK(frequency>0), hostBuild TEXT NOT NULL
        ) STRICT;
        CREATE TABLE ClockAnchors(
          clockId TEXT NOT NULL REFERENCES Clocks, anchorTicks INTEGER NOT NULL,
          anchorUtc TEXT NOT NULL, wallShiftMs REAL, PRIMARY KEY(clockId,anchorTicks)
        ) STRICT;
        CREATE TABLE Connections(
          connectionId TEXT PRIMARY KEY, clockId TEXT NOT NULL REFERENCES Clocks,
          startedUtc TEXT NOT NULL, endedUtc TEXT, endReason TEXT,
          previousConnectionId TEXT REFERENCES Connections, videoSettings TEXT
        ) STRICT;
        CREATE TABLE Sessions(
          sessionId TEXT PRIMARY KEY, connectionId TEXT REFERENCES Connections, clockId TEXT REFERENCES Clocks,
          runId TEXT, sessionGeneration INTEGER, game TEXT, pluginId TEXT, pluginVersion TEXT, hostBuild TEXT,
          profileId TEXT, profileRevision TEXT, modeKey TEXT, configurationKey TEXT,
          startedUtc TEXT NOT NULL, endedUtc TEXT, endReason TEXT
        ) STRICT;
        CREATE INDEX SessionsByRun ON Sessions(runId,startedUtc);
        CREATE INDEX OpenSessions ON Sessions(clockId) WHERE endReason IS NULL;
        CREATE TABLE HistoryRun(clockId TEXT PRIMARY KEY REFERENCES Clocks) STRICT;
        CREATE TABLE HistoryGaps(
          gapId INTEGER PRIMARY KEY, occurredUtc TEXT NOT NULL, reason TEXT NOT NULL,
          lostEvents INTEGER, droppedSamples INTEGER
        ) STRICT;
        CREATE TABLE HistoryEvents(
          sequence INTEGER PRIMARY KEY AUTOINCREMENT, owner TEXT NOT NULL, eventId TEXT NOT NULL,
          tableName TEXT NOT NULL, payloadVersion INTEGER NOT NULL CHECK(payloadVersion>0),
          timestampUtc TEXT NOT NULL, ticks INTEGER, clockId TEXT REFERENCES Clocks,
          sessionId TEXT REFERENCES Sessions, payload BLOB NOT NULL,
          UNIQUE(owner,eventId)
        ) STRICT;
        CREATE INDEX HistoryByTime ON HistoryEvents(owner,tableName,timestampUtc DESC,sequence DESC);
        CREATE INDEX HistoryBySession ON HistoryEvents(owner,sessionId,sequence);
        """;
}
