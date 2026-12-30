using System.Text.Json;
using System.Threading.Channels;
using AccessRelayStudio.Core;
using Microsoft.Data.Sqlite;

namespace AccessRelayStudio.Desktop;

/// <summary>One worker owns the database, the pending file and all serialization.</summary>
internal sealed partial class DesktopHistoryStore : IHistoryWriter
{
    private const int BatchSize = 64, KeepCapacity = 256, SampleCapacity = 128;
    private readonly Channel<HistoryEvent> _keep = Queue<HistoryEvent>(KeepCapacity);
    private readonly Channel<HistoryEvent> _samples = Queue<HistoryEvent>(SampleCapacity);
    private readonly Channel<bool> _wake = Queue<bool>(1);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _worker;
    private readonly string _path;
    private volatile string? _reason = "missing", _lastFailure;
    private volatile bool _stopping, _recovery;
    private int _backlog;
    private long _sequence, _dropped, _lost, _rejected, _failures, _conflicts, _gaps, _retries;
    private long _reportedLost, _reportedDropped;

    internal static DesktopHistoryStore? Create(string? mode, Func<string> directory, string build) =>
        mode == "0" ? null : new DesktopHistoryStore(directory(), build) { CompareOnly = mode == "compare" };

    internal DesktopHistoryStore(string directory, string build, Action<SqliteConnection>? configure = null)
    {
        _path = Path.Combine(directory, "AccessRelay.db");
        Sessions = new(this);
        _worker = Task.Run(() => RunAsync(build, configure));
    }

    private static Channel<T> Queue<T>(int capacity) => Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
    {
        SingleReader = true, AllowSynchronousContinuations = false, FullMode = BoundedChannelFullMode.Wait
    });

    internal Task Ready => _ready.Task;
    internal HistorySessions Sessions { get; }
    private string Pending => _path + ".pending";

    public HistoryStatus Status
    {
        get
        {
            string? reason = _reason;
            return new(reason == null ? (_importing ? "importing" : "ready") : "unavailable", reason, Volatile.Read(ref _sequence),
                Volatile.Read(ref _backlog), Volatile.Read(ref _dropped), Volatile.Read(ref _lost),
                Volatile.Read(ref _rejected), Volatile.Read(ref _failures), Volatile.Read(ref _conflicts))
            {
                Gaps = Volatile.Read(ref _gaps), RecoveryPending = _recovery, LastFailure = _lastFailure,
                Retries = Volatile.Read(ref _retries), Import = _import, Recent = _recent
            };
        }
    }

    public HistoryOffer Reject()
    {
        Interlocked.Increment(ref _rejected);
        return HistoryOffer.Rejected;
    }

    public HistoryOffer Offer(HistoryEvent item)
    {
        if (_reason != null || _stopping) return HistoryOffer.Unavailable;
        if (item == null || item.Payload is not { Length: > 0 and <= HistoryEvent.MaximumPayloadBytes }
            || item.PayloadVersion < 1 || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Table)
            || item.Lane is not (HistoryLane.Keep or HistoryLane.Sample))
            return Reject();
        bool keep = item.Lane == HistoryLane.Keep;
        Interlocked.Increment(ref _backlog);
        if ((keep ? _keep : _samples).Writer.TryWrite(item))
        {
            _wake.Writer.TryWrite(true);
            return HistoryOffer.Queued;
        }
        Interlocked.Decrement(ref _backlog);
        if (_stopping || _reason != null) return HistoryOffer.Unavailable;
        if (keep) Interlocked.Increment(ref _lost);
        else Interlocked.Increment(ref _dropped);
        _wake.Writer.TryWrite(true);
        return keep ? HistoryOffer.Overflow : HistoryOffer.SampleDropped;
    }

    private void CloseInput()
    {
        _jobs.Writer.TryComplete();
        _keep.Writer.TryComplete();
        _samples.Writer.TryComplete();
        _wake.Writer.TryWrite(true);
    }

    internal async Task StopAsync()
    {
        _stopping = true;
        CloseInput();
        try { await _worker.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            _recovery = true;
            _lastFailure = _reason = "locked"; // The open run marker survives an interrupted drain.
        }
    }

    private async Task RunAsync(string build, Action<SqliteConnection>? configure)
    {
        try
        {
            _recovery = File.Exists(Pending);
            using var db = DesktopHistoryDatabase.Open(_path, build, configure);
            db.ReadSchemas();
            LoadTelemetry(db);
            if (_recovery) Replay(db);
            Refresh(db);
            _reason = null;
            _ready.TrySetResult();
            var batch = new List<HistoryEvent>(BatchSize);
            var positions = new Dictionary<(string? Owner, string Table, string Id), int>();
            while (true)
            {
                await _wake.Reader.ReadAsync().ConfigureAwait(false);
                do
                {
                    batch.Clear();
                    positions.Clear();
                    for (int i = 0; i < BatchSize; i++)
                    {
                        if (!_keep.Reader.TryRead(out var item) && !_samples.Reader.TryRead(out item)) break;
                        if (Prepare(item, db.ClockId) is not { } row) continue;
                        if (item.Lane == HistoryLane.Sample)
                        {
                            var key = (item.PluginId, item.Table, item.Id);
                            if (positions.TryGetValue(key, out int index))
                            {
                                batch[index] = row;
                                Interlocked.Increment(ref _dropped);
                                Interlocked.Decrement(ref _backlog);
                                continue;
                            }
                            positions.Add(key, batch.Count);
                        }
                        batch.Add(row);
                    }
                    long lost = Volatile.Read(ref _lost), dropped = Volatile.Read(ref _dropped);
                    if (batch.Count == 0 && lost == _reportedLost && dropped == _reportedDropped) break;
                    if (!await WriteAsync(db, batch, lost, dropped).ConfigureAwait(false)) return;
                } while (true);
                if (_jobs.Reader.TryRead(out var job))
                {
                    try { job.Action(db); Refresh(db); job.Done.TrySetResult(); }
                    catch (Exception error) { job.Done.TrySetException(error); }
                    if (_jobs.Reader.TryPeek(out _)) _wake.Writer.TryWrite(true);
                }
                if (_keep.Reader.Completion.IsCompleted && _samples.Reader.Completion.IsCompleted && _jobs.Reader.Completion.IsCompleted) break;
            }
            db.Finish();
        }
        catch (Exception error)
        {
            Fail(error);
            _reason = _lastFailure;
        }
        finally
        {
            Interlocked.Exchange(ref _spareReader, null)?.Dispose();
            CloseInput();
            while (_jobs.Reader.TryRead(out var job)) job.Done.TrySetCanceled();
            _ready.TrySetResult();
        }
    }

    private async Task<bool> WriteAsync(DesktopHistoryDatabase db, List<HistoryEvent> batch, long lost, long dropped)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Commit(db, batch, lost, dropped);
                try { RememberRecent(db, batch); }
                catch (Exception error) when (error is System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
                { _recent = []; }
                Refresh(db);
                Interlocked.Add(ref _backlog, -batch.Count);
                _recovery = false;
                return true;
            }
            catch (Exception error)
            {
                Fail(error);
                _recovery = true;
                if (_lastFailure == "locked" && !_stopping && attempt < 2)
                {
                    Interlocked.Increment(ref _retries);
                    await Task.Delay(50 << attempt).ConfigureAwait(false);
                    continue;
                }
                _reason = _lastFailure;
                CloseInput();
                Preserve(db, batch);
                return false;
            }
        }
    }

    private void Commit(DesktopHistoryDatabase db, List<HistoryEvent> batch, long lost, long dropped)
    {
        var result = db.Commit(batch, lost - _reportedLost, dropped - _reportedDropped);
        _reportedLost = lost + result.InvalidKeep;
        _reportedDropped = dropped + result.InvalidSamples;
        Interlocked.Add(ref _lost, result.InvalidKeep);
        Interlocked.Add(ref _dropped, result.InvalidSamples);
        Interlocked.Add(ref _rejected, result.InvalidKeep + result.InvalidSamples);
        Interlocked.Add(ref _conflicts, result.Conflicts);
    }

    private void Refresh(DesktopHistoryDatabase db)
    {
        Volatile.Write(ref _sequence, db.Sequence);
        Volatile.Write(ref _gaps, db.Gaps);
    }

    private void Fail(Exception error)
    {
        Interlocked.Increment(ref _failures);
        _lastFailure = error switch
        {
            DesktopHistoryDatabase.NewerStoreException => "newerStore",
            DesktopHistoryDatabase.BusyStoreException or UnauthorizedAccessException
                or SqliteException { SqliteErrorCode: 5 or 6 or 8 } => "locked",
            SqliteException { SqliteErrorCode: 13 } => "diskFull",
            IOException io when (io.HResult & 0xffff) is 39 or 112 => "diskFull",
            InvalidDataException or JsonException or SqliteException { SqliteErrorCode: 1 or 11 or 26 } => "corrupt",
            _ => "missing"
        };
    }

    // Never save plugin data until the same redaction used for normal commits has run.
    private void Preserve(DesktopHistoryDatabase db, List<HistoryEvent> batch)
    {
        int discarded = batch.RemoveAll(item => item.Lane == HistoryLane.Sample);
        while (_samples.Reader.TryRead(out _)) discarded++;
        Interlocked.Add(ref _dropped, discarded);
        Interlocked.Add(ref _backlog, -discarded);
        while (_keep.Reader.TryRead(out var item))
            if (Prepare(item, db.ClockId) is { } row) batch.Add(row);
        if (batch.Count == 0) return;
        try
        {
            // A pending file is never replaced. Replay must succeed before accepting new events.
            using (var stream = new FileStream(Pending + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, batch);
                stream.Flush(flushToDisk: true);
            }
            File.Move(Pending + ".tmp", Pending);
        }
        catch (Exception error)
        {
            Interlocked.Add(ref _lost, batch.Count);
            Interlocked.Add(ref _backlog, -batch.Count);
            Fail(error); // Even a completely full drive leaves the unclean run marker.
        }
    }

    private void Replay(DesktopHistoryDatabase db)
    {
        List<HistoryEvent> rows;
        using (var stream = File.OpenRead(Pending))
        {
            if (stream.Length > 64 * 1024 * 1024) throw new InvalidDataException();
            rows = JsonSerializer.Deserialize<List<HistoryEvent>>(stream) ?? throw new InvalidDataException();
        }
        if (rows.Count > KeepCapacity + BatchSize || rows.Any(row => row is null || row.Lane != HistoryLane.Keep
            || row.Payload is not { Length: > 0 and <= HistoryEvent.MaximumPayloadBytes } || row.PayloadVersion < 1
            || string.IsNullOrWhiteSpace(row.Id) || string.IsNullOrWhiteSpace(row.Table))) throw new InvalidDataException();
        _backlog = rows.Count;
        Commit(db, rows, 0, 0);
        _backlog = 0;
        File.Delete(Pending);
        _recovery = false;
    }

    private HistoryEvent? Prepare(HistoryEvent item, string clockId)
    {
        try
        {
            if (item.Feedback != null) item = PrepareFeedback(item);
            if (item.DeferredPayload != null)
                item = item with { Payload = JsonSerializer.SerializeToUtf8Bytes(item.DeferredPayload, JsonSerializerOptions.Web), DeferredPayload = null };
            if (item.Payload.Length > HistoryEvent.MaximumPayloadBytes) throw new JsonException();
            using var document = JsonDocument.Parse(item.Payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            using var buffer = new MemoryStream(item.Payload.Length);
            using (var json = new Utf8JsonWriter(buffer, new()
                { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                WriteValue(json, document.RootElement, item.Discard);
            if (buffer.Length > HistoryEvent.MaximumPayloadBytes) throw new JsonException();
            return item with
            {
                ClockId = item.ClockId ?? (item.Ticks.HasValue ? clockId : null),
                Payload = buffer.ToArray(), Discard = [], Feedback = null
            };
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            Interlocked.Increment(ref _rejected);
            Interlocked.Decrement(ref _backlog);
            if (item.Lane == HistoryLane.Keep) Interlocked.Increment(ref _lost);
            else Interlocked.Increment(ref _dropped);
            return null;
        }
    }

    internal static void WriteValue(Utf8JsonWriter writer, JsonElement value, IReadOnlyList<string> discard)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (property.NameEquals("rawText") || discard.Contains(property.Name, StringComparer.Ordinal)) continue;
                    writer.WritePropertyName(property.Name);
                    WriteValue(writer, property.Value, discard);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var child in value.EnumerateArray()) WriteValue(writer, child, discard);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
