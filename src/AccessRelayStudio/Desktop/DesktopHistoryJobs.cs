using System.Text.Json;
using System.Threading.Channels;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopHistoryStore
{
    private sealed record Job(Action<DesktopHistoryDatabase> Action, TaskCompletionSource Done);
    private readonly Channel<Job> _jobs = Queue<Job>(16);
    private volatile bool _importing;
    private volatile object? _import;
    private volatile object[] _recent = [];
    private readonly SemaphoreSlim _registration = new(1);
    private readonly Dictionary<string, int> _registered = [];
    internal string FilePath => _path;
    private Microsoft.Data.Sqlite.SqliteConnection? _spareReader;

    // Reuse one idle connection, never a read transaction. Concurrent queries get independent snapshots.
    internal object Query(string owner, string action, JsonElement args, CancellationToken cancellation)
    {
        var reader = Interlocked.Exchange(ref _spareReader, null);
        try
        {
            reader ??= DesktopHistoryDatabase.Connect(FilePath, true);
            return DesktopHistoryQuery.Run(FilePath, owner, action, args, cancellation, OpenEvidence, reader);
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            reader?.Dispose();
            reader = null;
            return new { state = "unavailable", reason = "missing" };
        }
        finally
        {
            if (reader?.State == System.Data.ConnectionState.Open && !_stopping)
            {
                Interlocked.Exchange(ref _spareReader, reader)?.Dispose();
                if (_stopping) Interlocked.Exchange(ref _spareReader, null)?.Dispose();
            }
            else reader?.Dispose();
        }
    }
    internal bool CompareOnly { get; init; }

    internal async Task MaintainAsync(Action<DesktopHistoryDatabase> action)
    {
        await Ready.ConfigureAwait(false);
        if (_reason != null || _stopping) throw new OperationCanceledException();
        var job = new Job(action, new(TaskCreationOptions.RunContinuationsAsynchronously));
        await _jobs.Writer.WriteAsync(job).ConfigureAwait(false);
        _wake.Writer.TryWrite(true);
        await job.Done.Task.ConfigureAwait(false);
    }

    internal async Task RegisterAsync(string owner, HistorySchema schema, string? historyPath, bool force = false)
    {
        await _registration.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!force && _registered.GetValueOrDefault(owner) == schema.Version) return;
            _importing = true;
            HistoryImportReport? status = null;
            await MaintainAsync(db =>
            {
                db.Register(owner, schema);
                status = db.ImportStatus(owner);
            }).ConfigureAwait(false);
            if (historyPath != null && File.Exists(historyPath))
            {
                using var source = new HistorySource(historyPath);
                source.Resume(status);
                if (source.Replaced || status?.Complete != true || source.Position < source.Length)
                {
                    do
                    {
                        do
                        {
                            await MaintainAsync(db => db.ImportBatch(owner, schema, source)).ConfigureAwait(false);
                            _import = new { source.Lines, source.Position, length = source.Length, complete = false };
                        } while (source.Position < source.Length);
                        await MaintainAsync(db =>
                        {
                            db.FinishImport(owner);
                            status = db.ImportStatus(owner);
                        }).ConfigureAwait(false);
                    } while (source.Position < source.Length);
                }
            }
            if (status != null) _import = status;
            _registered[owner] = schema.Version;
        }
        finally
        {
            _importing = false;
            _registration.Release();
        }
    }

    internal void StartRegistration(IReadOnlyList<IVisionGamePlugin> plugins, string path)
    {
        // An unscoped legacy file must never be copied to multiple add-ons.
        var list = plugins.Where(p => p is IHistoryPlugin).ToArray();
        if (list.Length == 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var declarations = list.Select(p => (p.Id, ((IHistoryPlugin)p).History)).ToArray();
                int claimants = declarations.Count(x => x.History.Tables.Any(t => t.Role == HistoryRole.Attempt));
                foreach (var (id, schema) in declarations)
                {
                    bool attempts = schema.Tables.Any(t => t.Role == HistoryRole.Attempt);
                    await RegisterAsync(id, schema, attempts && claimants == 1 ? path : null).ConfigureAwait(false);
                }
                if (claimants > 1) _import = new { complete = false, reason = "ambiguousOwner" };
            }
            catch (OperationCanceledException) when (_stopping || _reason != null) { }
            catch (Exception error)
            {
                Fail(error);
                _import = new { complete = false, reason = _lastFailure };
            }
        });
    }

    internal HistoryOffer Feedback(string owner, HistorySchema schema, object entry, bool review,
        string run, long receipt, long ticks, string? outcome)
    {
        var table = schema.Tables.FirstOrDefault(t => t.Role == (review ? HistoryRole.Review : HistoryRole.Attempt));
        if (table == null || !HistoryIds.IsKey(run, receipt)) return Reject();
        return Offer(new HistoryEvent(HistoryIds.Attempt(run, receipt), table.Name, owner, HistoryLane.Keep, schema.Version,
            DateTimeOffset.UtcNow, ticks > 0 ? ticks : null, null, Sessions.For(owner, run), "{}"u8.ToArray())
        { Feedback = entry, SaveOutcome = outcome, Discard = table.Discard, IsReview = review });
    }

    private static HistoryEvent PrepareFeedback(HistoryEvent item)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(item.Feedback, DesktopJson.Options);
        using var document = JsonDocument.Parse(json);
        var entry = document.RootElement;
        var role = item.IsReview ? HistoryRole.Review : HistoryRole.Attempt;
        if (HistoryIds.KeyOf(entry) is not { } key || HistoryIds.Attempt(key.RunId, key.ReceiptId) != item.Id ||
            HistoryIds.Saved(role, entry, json) is not { } id) throw new JsonException();
        return item with { Id = id, TimestampUtc = entry.GetProperty("timestampUtc").GetDateTimeOffset(), Payload = json };
    }

    private void RememberRecent(DesktopHistoryDatabase db, List<HistoryEvent> batch)
    {
        if (!batch.Any(e => e.Id.StartsWith("attempt/") || e.Id.StartsWith("review/"))) return;
        _recent = db.Recent();
    }
}

internal sealed partial class DesktopHistoryDatabase
{
    internal object[] Recent()
    {
        using var query = _writer.CreateCommand();
        query.CommandText = """
            SELECT eventId,sequence,timestampUtc,tableName,owner,fields,attemptId FROM HistoryEvents
            WHERE eventId GLOB 'attempt/*' OR eventId GLOB 'review/*'
            ORDER BY sequence DESC LIMIT 20
            """;
        using var reader = query.ExecuteReader();
        var items = new List<object>();
        while (reader.Read())
        {
            var row = JsonSerializer.Deserialize<Dictionary<string, object?>>(reader.GetString(5))!;
            row["id"] = reader.GetString(0);
            row["sequence"] = reader.GetInt64(1);
            row["timestampUtc"] = reader.GetString(2);
            row["table"] = reader.GetString(3);
            row["pluginId"] = reader.GetString(4);
            if (!reader.IsDBNull(6)) row["attemptId"] = reader.GetString(6);
            items.Add(row);
        }
        return items.ToArray();
    }

    internal void LinkEvidence(string owner, string id, string evidence, string kind, string availability, string path) =>
        Execute(_writer, "INSERT OR REPLACE INTO HistoryEvidence(owner,eventId,evidenceId,kind,availability,path) VALUES($o,$id,$e,$k,$a,$p)",
            null, ("$o", owner), ("$id", id), ("$e", evidence), ("$k", kind), ("$a", availability), ("$p", path));

    internal void Backup(string destination)
    {
        if (File.Exists(destination)) throw new IOException("Backup already exists.");
        using var target = Connect(destination, false);
        _writer.BackupDatabase(target);
        if (Scalar(target, "PRAGMA integrity_check;") as string != "ok") throw new InvalidDataException();
    }

    internal void Clear(string owner, long? expected = null)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException(nameof(owner));
        using var tx = _writer.BeginTransaction(deferred: false);
        if (expected.HasValue && (long)Scalar(_writer, "SELECT count(*) FROM HistoryEvents WHERE owner=$owner", tx, ("$owner", owner))! != expected.Value)
            throw new InvalidOperationException("History changed since preview.");
        Execute(_writer, """
            INSERT OR IGNORE INTO HistoryCleared SELECT owner,eventId FROM HistoryEvents WHERE owner=$owner;
            DELETE FROM HistoryEvidence WHERE owner=$owner;
            DELETE FROM RecommendationPolicy WHERE owner=$owner;
            DELETE FROM HistoryEvents WHERE owner=$owner;
            UPDATE HistoryLines SET disposition='cleared' WHERE owner=$owner AND eventId IS NOT NULL;
            DELETE FROM Sessions WHERE pluginId=$owner AND endReason IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM HistoryEvents WHERE sessionId=Sessions.sessionId);
            """, tx, ("$owner", owner));
        tx.Commit();
    }
}
