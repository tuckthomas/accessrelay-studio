using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.Data.Sqlite;
using static AccessRelayStudio.Desktop.DesktopHistoryDatabase;

namespace AccessRelayStudio.Desktop;

/// <summary>Each request has a short-lived read transaction. User values and JSON paths are bound parameters.</summary>
internal sealed partial class DesktopHistoryQuery : IDisposable
{
    private sealed class Invalid(string reason, string state = "badRequest") : Exception(reason)
    {
        internal readonly string State = state;
    }
    private sealed record Cursor(int Revision, string Query, long AsOf, string Time, long Sequence);
    private readonly SqliteConnection _db;
    private readonly bool _ownsConnection;
    private readonly SqliteTransaction _tx;
    private readonly JsonElement _args;
    private readonly string _owner, _name;
    private readonly CancellationToken _token;
    private readonly Dictionary<string, HistoryField> _fields = new(Envelope);
    private readonly List<object?> _values = [];
    private readonly Dictionary<string, string> _columns = [];
    private HistoryTable _table = null!;
    private long _asOf;
    private int _nodes;
    private const int Revision = HistoryEvent.Revision;
    private const string Header = "eventId,sequence,timestampUtc";

    private DesktopHistoryQuery(string path, string owner, JsonElement args, CancellationToken token, SqliteConnection? reader)
    {
        _owner = owner;
        _name = args.Text("table");
        _args = args;
        _token = token;
        _ownsConnection = reader == null;
        _db = reader ?? Connect(path, true);
        try
        {
            _tx = _db.BeginTransaction(deferred: true);
            _asOf = (long)Scalar(_db, "SELECT coalesce((SELECT seq FROM sqlite_sequence WHERE name='HistoryEvents'),0)", _tx)!;
        }
        catch { _db.Dispose(); throw; }
    }

    public void Dispose() { _tx.Dispose(); if (_ownsConnection) _db.Dispose(); }

    internal static object Run(string path, string owner, string action, JsonElement args, CancellationToken token,
        Action<string, bool>? open = null, SqliteConnection? reader = null)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var q = new DesktopHistoryQuery(path, owner, args, token, reader);
            if (action is "historyEvidence" or "historyEvidenceOpen") return q.Evidence(action, open);
            if (action == "historySessionContext") return q.Context();
            q.SelectTable(q._name);
            return action switch
            {
                "historyPage" => q.Page(false),
                "historyExport" => q.Page(true),
                "historyDetail" => q.Detail(),
                "historyAggregate" => q.Aggregate(),
                _ => throw new Invalid("action")
            };
        }
        catch (Invalid error) { return new { state = error.State, reason = error.Message }; }
        catch (OperationCanceledException) { return new { state = "superseded", reason = "group" }; }
        catch (SqliteException e)
        {
            return new { state = "unavailable", reason = e.SqliteErrorCode switch
                { 5 or 6 => "locked", 11 or 26 => "corrupt", 13 => "diskFull", _ => "missing" } };
        }
        catch (Exception e) when (e is ArgumentException or JsonException or FormatException or InvalidOperationException or OverflowException)
        { return new { state = "badRequest", reason = "request" }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return new { state = "unavailable", reason = "missing" }; }
    }

    private void SelectTable(string name)
    {
        if (Host.TryGetValue(name, out var host))
        {
            if ((_owner.Length > 0) != (name is "CalibrationHistory" or "GameEvents")) throw new Invalid(name);
            _table = host;
        }
        else
        {
            var json = Scalar(_db, "SELECT declaration FROM HistorySchemas WHERE owner=$owner ORDER BY version DESC LIMIT 1",
                _tx, ("$owner", _owner)) as string;
            if (json == null) throw new Invalid(name);
            var schema = JsonSerializer.Deserialize<HistorySchema>(json, SchemaJson)!;
            _table = schema.Tables.FirstOrDefault(t => t.Name == name) ?? throw new Invalid(name);
        }
        foreach (var f in _table.Fields) _fields[f.Name] = f;
        if (_table.Role == HistoryRole.Review) _fields["attemptId"] = F("attemptId", HistoryFieldType.Text, true);
    }

    private string Bind(object? value)
    {
        _values.Add(value);
        return "$p" + _values.Count;
    }

    private SqliteCommand Command(string sql)
    {
        var cmd = _db.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        for (int i = 0; i < _values.Count; i++) cmd.Parameters.AddWithValue("$p" + (i + 1), _values[i] ?? DBNull.Value);
        return cmd;
    }

    private string Column(string name, bool filter = false)
    {
        if (!_fields.TryGetValue(name, out var field) || (filter && !field.Filter)) throw new Invalid(name);
        if (_columns.TryGetValue(name, out string? saved)) return saved;
        return _columns[name] = name switch
        {
            "id" => "eventId", "gameMode" => "modeKey",
            "profileId" or "modeKey" or "attemptId" or "sessionId" or "timestampUtc" or "sequence" or "ticks"
                or "clockId" or "payloadVersion" or "streamJoin" or "streamInterval" => name,
            _ => "json_extract(fields," + Bind("$." + JsonSerializer.Serialize(name)) + ")"
        };
    }

    private string Rule(HistoryRule rule, bool trusted = false, int depth = 0)
    {
        if (depth > 20 || ++_nodes > 512) throw new Invalid("where");
        if ((rule.All ?? rule.Any) is { } parts)
            return parts.Count == 0 ? (rule.All != null ? "1" : "0") :
                "(" + string.Join(rule.All != null ? " AND " : " OR ", parts.Select(r => Rule(r, trusted, depth + 1))) + ")";
        if (rule.Segment is { } segment)
            return _table.Segments.TryGetValue(segment, out var declared) ? Rule(declared, true, depth + 1) : throw new Invalid(segment);
        string name = rule.Field ?? throw new Invalid("field");
        string column = Column(name, !trusted);
        string Literal(JsonElement v)
        {
            if (v.ValueKind == JsonValueKind.Null) return "NULL";
            object value = Value(v, _fields[name].Type) ?? throw new Invalid(name);
            if (_fields[name].Type == HistoryFieldType.Utc)
                value = v.TryGetDateTimeOffset(out var time) ? HistoryIds.Utc(time) : throw new Invalid(name);
            return Bind(value);
        }
        if (rule.Op == "in")
        {
            var values = rule.Value.EnumerateArray().ToArray();
            if (values.Length > 500) throw new Invalid(name);
            return values.Length == 0 ? "0" : "(" + string.Join(" OR ", values.Select(v => column + " IS " + Literal(v))) + ")";
        }
        return rule.Op switch
        {
            "isNull" => column + " IS NULL", "notNull" => column + " IS NOT NULL",
            "ne" => column + " IS NOT " + Literal(rule.Value),
            "eq" => column + " = " + Literal(rule.Value),
            "lt" => column + " < " + Literal(rule.Value),
            "gte" => column + " >= " + Literal(rule.Value),
            _ => throw new Invalid("op")
        };
    }

    private string Where()
    {
        string where = $"owner={Bind(_owner)} AND tableName={Bind(_name)} AND sequence<={Bind(_asOf)}";
        if (_args.TryGetProperty("where", out var clause) && clause.ValueKind != JsonValueKind.Null)
            where += " AND (" + Rule(clause.Deserialize<HistoryRule>(SchemaJson) ?? throw new Invalid("where")) + ")";
        if (_args.TryGetProperty("sessionFilter", out var context) && context.ValueKind != JsonValueKind.Null)
        {
            var match = new List<string> { "s.pluginId=" + Bind(_owner) };
            foreach (var field in context.EnumerateObject())
            {
                if (field.Name is not ("game" or "gameBuild" or "hostBuild" or "pluginVersion" or "modelHash"
                    or "configurationKey" or "profileRevision") || field.Value.ValueKind != JsonValueKind.String ||
                    field.Value.GetString() is not { Length: > 0 and <= 256 } value || match.Count > 7) throw new Invalid("sessionFilter");
                match.Add("s." + field.Name + "=" + Bind(value));
            }
            if (match.Count > 1)
                where += " AND sessionId IN (SELECT s.sessionId FROM Sessions s WHERE " + string.Join(" AND ", match) + ")";
        }
        return where;
    }

    private object? Read(SqliteDataReader r, int i, string field)
    {
        if (r.IsDBNull(i)) return null;
        return _fields[field].Type switch
        {
            HistoryFieldType.Boolean => r.GetBoolean(i),
            HistoryFieldType.Json when r.GetValue(i) is string text => JsonSerializer.Deserialize<JsonElement>(text),
            _ => r.GetValue(i)
        };
    }

    private Dictionary<string, object?> Row(SqliteDataReader r, string[] names)
    {
        var row = new Dictionary<string, object?> { ["id"] = r.GetString(0), ["sequence"] = r.GetInt64(1), ["timestampUtc"] = r.GetString(2) };
        for (int i = 0; i < names.Length; i++) row[names[i]] = Read(r, i + 3, names[i]);
        return row;
    }

    private object Page(bool export)
    {
        var question = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { owner = _owner, table = _name, where = _args.TryGetProperty("where", out var w) ? w.GetRawText() : null,
          sessionFilter = _args.TryGetProperty("sessionFilter", out var s) ? s.GetRawText() : null })));
        Cursor? after = null;
        if (!export && _args.TryGetProperty("after", out var cursor) && cursor.ValueKind != JsonValueKind.Null)
        {
            try
            {
                after = JsonSerializer.Deserialize<Cursor>(Convert.FromBase64String(cursor.GetString()!));
                if (after == null || after.Revision != Revision || after.Query != question || after.AsOf > _asOf ||
                    after.Sequence > after.AsOf || after.Sequence <= 0 || string.IsNullOrEmpty(after.Time)) throw new FormatException();
                _asOf = after.AsOf;
            }
            catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or ArgumentException)
            { throw new Invalid("after", "badCursor"); }
        }
        string where = Where();
        long? total = null;
        if (_args.Flag("withTotal"))
        {
            using var count = Command("SELECT count(*) FROM HistoryEvents WHERE " + where);
            total = (long)count.ExecuteScalar()!;
        }
        string[] names = _args.TryGetProperty("fields", out var fields)
            ? fields.EnumerateArray().Select(f => f.GetString() ?? throw new Invalid("fields")).Distinct().ToArray()
            : !export && _table.Summary.Count != 0 ? _table.Summary.ToArray() : _fields.Keys.ToArray();
        if (names.Length > 128) throw new Invalid("fields");
        if (after != null) where += $" AND (timestampUtc,sequence)<({Bind(after.Time)},{Bind(after.Sequence)})";
        int limit = Math.Clamp(_args.Number("limit", 50), 1, 500);
        string sql = "SELECT " + Header + string.Concat(names.Select(n => "," + Column(n))) +
            " FROM HistoryEvents WHERE " + where + " ORDER BY timestampUtc DESC,sequence DESC" +
            (export ? "" : " LIMIT " + Bind(limit + 1));
        using var cmd = Command(sql);
        using var reader = cmd.ExecuteReader();
        if (export)
        {
            string dir = Path.Combine(Path.GetDirectoryName(_db.DataSource)!, "Exports");
            Directory.CreateDirectory(dir);
            string fileName = $"History-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl";
            string file = Path.Combine(dir, fileName);
            int count = 0;
            try
            {
                using (var output = new StreamWriter(file + ".tmp"))
                    while (reader.Read())
                    {
                        _token.ThrowIfCancellationRequested();
                        output.WriteLine(JsonSerializer.Serialize(Row(reader, names)));
                        count++;
                    }
                File.Move(file + ".tmp", file);
            }
            finally { File.Delete(file + ".tmp"); }
            return new { state = "ready", count, fileName };
        }
        var items = new List<Dictionary<string, object?>>();
        string? next = null;
        while (reader.Read())
        {
            _token.ThrowIfCancellationRequested();
            if (items.Count == limit)
            {
                var last = items[^1];
                next = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                    new Cursor(Revision, question, _asOf, (string)last["timestampUtc"]!, (long)last["sequence"]!)));
                break;
            }
            items.Add(Row(reader, names));
        }
        return new { state = "ready", revision = Revision, asOf = _asOf, items, next, total };
    }

    private object Detail()
    {
        string id = _args.Text("id");
        var names = _fields.Keys.ToArray();
        Dictionary<string, object?> row;
        using (var cmd = Command("SELECT " + Header + string.Concat(names.Select(n => "," + Column(n))) +
            $" FROM HistoryEvents WHERE owner={Bind(_owner)} AND tableName={Bind(_name)} AND eventId={Bind(id)}"))
        using (var read = cmd.ExecuteReader())
        {
            if (!read.Read()) throw new Invalid("id");
            row = Row(read, names);
        }
        var reviews = new List<Dictionary<string, object?>>();
        if (_table.Role == HistoryRole.Attempt)
        {
            var json = (string)Scalar(_db, "SELECT declaration FROM HistorySchemas WHERE owner=$owner ORDER BY version DESC LIMIT 1",
                _tx, ("$owner", _owner))!;
            var review = JsonSerializer.Deserialize<HistorySchema>(json, SchemaJson)!.Tables.FirstOrDefault(t => t.Role == HistoryRole.Review);
            if (review != null)
            {
                _fields.Clear();
                foreach (var (key, field) in Envelope) _fields.Add(key, field);
                SelectTable(review.Name);
                names = _fields.Keys.ToArray();
                using var cmd = Command("SELECT " + Header + string.Concat(names.Select(n => "," + Column(n))) +
                    $" FROM HistoryEvents WHERE owner={Bind(_owner)} AND tableName={Bind(review.Name)} AND attemptId={Bind(id)} ORDER BY sequence");
                using var read = cmd.ExecuteReader();
                while (read.Read()) reviews.Add(Row(read, names));
            }
        }
        return new { state = "ready", revision = Revision, row, reviews };
    }

    private object Context()
    {
        using var cmd = Command("SELECT hostBuild,pluginVersion,profileRevision,game,modeKey,gameBuild,modelHash,endedUtc FROM Sessions " +
            $"WHERE pluginId={Bind(_owner)} AND sessionId={Bind(_args.Text("sessionId"))}");
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new Invalid("sessionId");
        string? Field(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        return new { state = "ready", hostBuild = Field(0), pluginVersion = Field(1),
            profileRevision = Field(2), game = Field(3), modeKey = Field(4), gameBuild = Field(5), modelHash = Field(6), ended = !r.IsDBNull(7) };
    }

    private object Evidence(string action, Action<string, bool>? open)
    {
        bool opening = action == "historyEvidenceOpen";
        string target = opening ? "evidenceId" : "id";
        using var cmd = Command("""
            SELECT l.evidenceId,l.kind,l.availability,l.offsetMs,l.bytes,l.path
            FROM HistoryEvidence l JOIN HistoryEvents e ON e.owner=l.owner AND e.eventId=l.eventId
            WHERE l.owner=
            """ + Bind(_owner) + (opening ? " AND l.evidenceId=" : " AND l.eventId=") + Bind(_args.Text(target)));
        using var reader = cmd.ExecuteReader();
        List<object> items = [];
        while (reader.Read())
        {
            var availability = reader.GetString(2);
            if (opening)
            {
                var mode = _args.Text("as");
                if (mode is not ("player" or "folder")) throw new Invalid("as");
                bool opened = false;
                if (availability is "local" or "archived")
                {
                    string path = reader.IsDBNull(5) ? "" : reader.GetString(5);
                    bool folder = mode == "folder";
                    if (!Path.IsPathFullyQualified(path) || (!File.Exists(path) && !Directory.Exists(path))) availability = "missing";
                    else if (open != null)
                    {
                        if (!folder && Path.GetExtension(path).ToLowerInvariant() is not (".mp4" or ".mkv" or ".webm" or ".json" or ".html"))
                            throw new Invalid("evidenceId");
                        open(path, folder);
                        opened = true;
                    }
                }
                return new { state = "ready", opened, availability };
            }
            items.Add(new { evidenceId = reader.GetString(0), kind = reader.GetString(1), availability,
                offsetMs = reader.IsDBNull(3) ? (double?)null : reader.GetDouble(3),
                bytes = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(4) });
        }
        if (opening) throw new Invalid("evidenceId");
        return new { state = "ready", revision = Revision, items };
    }

    private sealed record Measure(string Name, string Op, string Expression);
    private sealed class Bucket(int count)
    {
        internal string First = "", Last = "";
        internal string? ProfileName;
        internal int Rows;
        internal List<double>[] Values = Enumerable.Range(0, count).Select(_ => new List<double>()).ToArray();
        internal double? Compute(int i, string op)
        {
            var v = Values[i];
            if (op == "count") return v.Sum();
            if (op == "share") return v.Sum() / Rows;
            if (v.Count == 0) return null;
            if (op == "mean") return v.Average();
            if (op == "min") return v.Min();
            if (op == "max") return v.Max();
            if (op == "stdev")
            {
                double mean = v.Average();
                return v.Count < 2 ? null : Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / v.Count);
            }
            v.Sort();
            return v[(int)Math.Ceiling(v.Count * int.Parse(op.AsSpan(1)) / 100d) - 1];
        }
    }

    private object Aggregate()
    {
        string where = Where();
        string by = _args.Text("groupBy");
        string grouping = by == "" ? "NULL" : Column(by);
        var measures = new List<Measure>();
        if (!_args.TryGetProperty("measures", out var requests) || requests.GetArrayLength() is < 1 or > 32)
            throw new Invalid("measures");
        foreach (var m in requests.EnumerateArray())
        {
            string name = m.Text("name"), op = m.Text("op"), field = m.Text("field"), segment = m.Text("segment");
            if (name.Length == 0 || measures.Any(other => other.Name == name)) throw new Invalid("name");
            string expression;
            if (op is "count" or "share")
            {
                if (segment == "" && op == "share") throw new Invalid("segment");
                expression = segment == "" ? "1" : "CASE WHEN " + Rule(new() { Segment = segment }) + " THEN 1 ELSE 0 END";
            }
            else
            {
                if (op is not ("mean" or "stdev" or "min" or "max" or "p50" or "p95" or "p99")) throw new Invalid("op");
                if (!_fields.TryGetValue(field, out var f) || f.Type is not (HistoryFieldType.Real or HistoryFieldType.Integer))
                    throw new Invalid(field);
                expression = Column(field);
            }
            measures.Add(new(name, op, expression));
        }
        string unit = "";
        TimeZoneInfo? zone = null;
        if (_args.TryGetProperty("bucket", out var b))
        {
            unit = b.Text("unit");
            if (unit is not ("day" or "week" or "month")) throw new Invalid("unit");
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(b.Text("timeZone"), out zone)) throw new Invalid("timeZone");
        }
        (string?, string?) Period(string time)
        {
            if (zone == null) return (null, null);
            var day = TimeZoneInfo.ConvertTime(DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture), zone).Date;
            if (unit == "week") day = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
            if (unit == "month") day = day.AddDays(1 - day.Day);
            string Start(DateTime t)
            {
                while (zone.IsInvalidTime(t)) t = t.AddMinutes(1);
                return HistoryIds.Utc(TimeZoneInfo.ConvertTimeToUtc(t, zone));
            }
            return (Start(day), Start(unit == "month" ? day.AddMonths(1) : day.AddDays(unit == "week" ? 7 : 1)));
        }
        bool profile = by == "profileId" && _fields.ContainsKey("profileName");
        var groups = new Dictionary<(string? Start, string? End, object? Group), Bucket>();
        using var cmd = Command($"SELECT timestampUtc,{grouping}," + (profile ? Column("profileName") : "NULL")
            + string.Concat(measures.Select(m => "," + m.Expression)) + " FROM HistoryEvents WHERE " + where
            + " ORDER BY timestampUtc,sequence");
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            _token.ThrowIfCancellationRequested();
            var time = reader.GetString(0);
            var (start, end) = Period(time);
            var key = (start, end, by == "" ? null : Read(reader, 1, by));
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = new(measures.Count) { First = time };
            group.Last = time;
            group.Rows++;
            if (!reader.IsDBNull(2)) group.ProfileName = reader.GetString(2);
            for (int i = 0; i < measures.Count; i++)
                if (!reader.IsDBNull(i + 3)) group.Values[i].Add(reader.GetDouble(i + 3));
        }
        var buckets = groups.OrderBy(x => x.Key.Start, StringComparer.Ordinal).ThenBy(x => x.Value.First, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Group?.ToString(), StringComparer.Ordinal).Select(x => new
            {
                startUtc = x.Key.Start, endUtc = x.Key.End, firstUtc = x.Value.First, lastUtc = x.Value.Last,
                group = x.Key.Group, profileName = x.Value.ProfileName,
                values = measures.Select((m, i) => (m.Name, Value: x.Value.Compute(i, m.Op))).ToDictionary(v => v.Name, v => v.Value)
            }).ToArray();
        return new { state = "ready", revision = Revision, asOf = _asOf, buckets };
    }
}
