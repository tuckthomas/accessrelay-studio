using System.Text.Json;
using System.Text.Json.Serialization;
using AccessRelayStudio.Core;
using Microsoft.Data.Sqlite;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopHistoryDatabase
{
    static partial void MigrateTelemetry(SqliteConnection db, SqliteTransaction tx);
    static partial void MigrateCatalog(SqliteConnection db, SqliteTransaction tx);
    partial void WriteTelemetry(SqliteTransaction tx, HistoryEvent item);
    partial void WriteCatalog(SqliteTransaction tx, HistoryEvent item);

    private const string HistoryIndex = """
        ALTER TABLE HistoryEvents ADD COLUMN fields TEXT NOT NULL DEFAULT '{}';
        ALTER TABLE HistoryEvents ADD COLUMN profileId TEXT;
        ALTER TABLE HistoryEvents ADD COLUMN modeKey TEXT;
        ALTER TABLE HistoryEvents ADD COLUMN attemptId TEXT;
        ALTER TABLE HistoryEvents ADD COLUMN streamJoin TEXT;
        ALTER TABLE HistoryEvents ADD COLUMN streamInterval INTEGER;
        CREATE INDEX HistoryByProfileMode ON HistoryEvents(owner,tableName,profileId,modeKey,timestampUtc DESC,sequence DESC);
        CREATE INDEX HistoryByProfile ON HistoryEvents(owner,tableName,profileId,timestampUtc DESC,sequence DESC);
        CREATE INDEX HistoryByMode ON HistoryEvents(owner,tableName,modeKey,timestampUtc DESC,sequence DESC);
        CREATE INDEX HistoryByAttempt ON HistoryEvents(owner,attemptId,sequence) WHERE attemptId IS NOT NULL;
        CREATE INDEX HistoryBySessionTime ON HistoryEvents(owner,tableName,sessionId,timestampUtc DESC,sequence DESC);
        CREATE TABLE HistorySchemas(owner TEXT,version INTEGER,declaration TEXT NOT NULL,PRIMARY KEY(owner,version)) STRICT;
        CREATE TABLE HistoryEvidence(owner TEXT,eventId TEXT,evidenceId TEXT,kind TEXT,availability TEXT,offsetMs INTEGER,
          bytes INTEGER,path TEXT,PRIMARY KEY(owner,eventId,evidenceId)) STRICT;
        CREATE INDEX EvidenceByOwner ON HistoryEvidence(owner,evidenceId);
        CREATE TABLE HistoryImports(owner TEXT PRIMARY KEY, position INTEGER NOT NULL, fingerprint TEXT NOT NULL,
          lines INTEGER NOT NULL, complete INTEGER NOT NULL, sourceLength INTEGER NOT NULL) STRICT;
        CREATE TABLE HistoryLines(owner TEXT,line INTEGER,eventId TEXT,disposition TEXT NOT NULL,PRIMARY KEY(owner,line)) STRICT;
        CREATE INDEX HistoryLineEvent ON HistoryLines(owner,eventId);
        CREATE TABLE HistoryCleared(owner TEXT,eventId TEXT,PRIMARY KEY(owner,eventId)) STRICT;
        """;

    internal static readonly JsonSerializerOptions SchemaJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };

    private readonly Dictionary<(string, int), HistorySchema> _schemas = [];
    internal void ReadSchemas()
    {
        using var query = _writer.CreateCommand();
        query.CommandText = "SELECT owner,version,declaration FROM HistorySchemas";
        using var reader = query.ExecuteReader();
        while (reader.Read())
            _schemas[(reader.GetString(0), reader.GetInt32(1))] = JsonSerializer.Deserialize<HistorySchema>(reader.GetString(2), SchemaJson)!;
    }

    internal void Register(string owner, HistorySchema schema)
    {
        if (string.IsNullOrWhiteSpace(owner) || schema.Version <= 0 || schema.Tables.Count == 0 ||
            schema.Tables.Select(t => t.Name).Distinct().Count() != schema.Tables.Count ||
            schema.Tables.Any(t => string.IsNullOrWhiteSpace(t.Name) || Host.ContainsKey(t.Name) ||
                t.Fields.Any(f => Envelope.ContainsKey(f.Name) || string.IsNullOrWhiteSpace(f.Name)) ||
                t.Fields.Select(f => f.Name).Distinct().Count() != t.Fields.Count))
            throw new InvalidDataException("Invalid history declaration.");
        var json = JsonSerializer.Serialize(schema, SchemaJson);
        var saved = Scalar(_writer, "SELECT declaration FROM HistorySchemas WHERE owner=$owner AND version=$v",
            null, ("$owner", owner), ("$v", schema.Version)) as string;
        if (saved != null && !JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(saved), JsonSerializer.Deserialize<JsonElement>(json)))
            throw new InvalidDataException("Changed history declaration needs a new version.");
        if (saved == null)
            Execute(_writer, "INSERT INTO HistorySchemas VALUES($owner,$v,$json)", null,
                ("$owner", owner), ("$v", schema.Version), ("$json", json));
        _schemas[(owner, schema.Version)] = JsonSerializer.Deserialize<HistorySchema>(json, SchemaJson)!;
    }

    internal static HistoryField F(string name, HistoryFieldType type, bool filter = false) => new(name, type, [name]) { Filter = filter };
    internal static readonly Dictionary<string, HistoryField> Envelope = new[]
    {
        F("id", HistoryFieldType.Text), F("sequence", HistoryFieldType.Integer),
        F("timestampUtc", HistoryFieldType.Utc, true), F("ticks", HistoryFieldType.Ticks),
        F("clockId", HistoryFieldType.Text), F("sessionId", HistoryFieldType.Text, true),
        F("payloadVersion", HistoryFieldType.Integer), F("streamJoin", HistoryFieldType.Text, true),
        F("streamInterval", HistoryFieldType.Integer)
    }.ToDictionary(f => f.Name);

    // Contract revision 3. The allowlist deliberately omits storage and move paths.
    internal static readonly Dictionary<string, HistoryTable> Host = new(StringComparer.Ordinal)
    {
        ["Clocks"] = new("Clocks", [
            F("clockId", HistoryFieldType.Text),
            F("frequency", HistoryFieldType.Integer),
            F("hostBuild", HistoryFieldType.Text)
        ]),
        ["ClockAnchors"] = new("ClockAnchors", [
            F("clockId", HistoryFieldType.Text, true),
            F("anchorTicks", HistoryFieldType.Ticks),
            F("anchorUtc", HistoryFieldType.Utc),
            F("wallShiftMs", HistoryFieldType.Real)
        ]),
        ["Connections"] = new("Connections", [
            F("connectionId", HistoryFieldType.Text),
            F("clockId", HistoryFieldType.Text),
            F("startedUtc", HistoryFieldType.Utc, true),
            F("endedUtc", HistoryFieldType.Utc),
            F("endReason", HistoryFieldType.Text, true),
            F("previousConnectionId", HistoryFieldType.Text),
            F("videoSettings", HistoryFieldType.Json)
        ]),
        ["Sessions"] = new("Sessions", [
            F("sessionId", HistoryFieldType.Text, true),
            F("connectionId", HistoryFieldType.Text, true),
            F("clockId", HistoryFieldType.Text),
            F("runId", HistoryFieldType.Text, true),
            F("sessionGeneration", HistoryFieldType.Integer),
            F("game", HistoryFieldType.Text, true),
            F("pluginId", HistoryFieldType.Text, true),
            F("pluginVersion", HistoryFieldType.Text),
            F("hostBuild", HistoryFieldType.Text),
            F("profileId", HistoryFieldType.Text, true),
            F("profileRevision", HistoryFieldType.Text),
            F("modeKey", HistoryFieldType.Text, true),
            F("configurationKey", HistoryFieldType.Text, true),
            F("startedUtc", HistoryFieldType.Utc, true),
            F("endedUtc", HistoryFieldType.Utc),
            F("endReason", HistoryFieldType.Text)
        ]),
        ["StreamMetrics"] = new("StreamMetrics", [
            F("connectionId", HistoryFieldType.Text, true),
            F("interval", HistoryFieldType.Integer),
            F("endedUtc", HistoryFieldType.Utc, true),
            F("endTicks", HistoryFieldType.Ticks),
            F("quality", HistoryFieldType.Text, true),
            F("seconds", HistoryFieldType.Real),
            F("fps", HistoryFieldType.Real),
            F("longestGapMs", HistoryFieldType.Real),
            F("rttMs", HistoryFieldType.Real),
            F("rttSource", HistoryFieldType.Text),
            F("jitterMs", HistoryFieldType.Real),
            F("jitterBufferMs", HistoryFieldType.Real),
            F("decodeMs", HistoryFieldType.Real),
            F("packets", HistoryFieldType.Integer),
            F("lost", HistoryFieldType.Integer),
            F("late", HistoryFieldType.Integer),
            F("repaired", HistoryFieldType.Integer),
            F("displayOverruns", HistoryFieldType.Integer)
        ]),
        ["StreamEvents"] = new("StreamEvents", [
            F("connectionId", HistoryFieldType.Text, true),
            F("ordinal", HistoryFieldType.Integer),
            F("timestampUtc", HistoryFieldType.Utc, true),
            F("ticks", HistoryFieldType.Ticks),
            F("kind", HistoryFieldType.Text, true),
            F("outcome", HistoryFieldType.Text),
            F("retryCount", HistoryFieldType.Integer),
            F("durationMs", HistoryFieldType.Real),
            F("reasonCode", HistoryFieldType.Text)
        ]),
        ["VisionMetrics"] = new("VisionMetrics", [
            F("sessionId", HistoryFieldType.Text, true),
            F("interval", HistoryFieldType.Integer),
            F("endedUtc", HistoryFieldType.Utc, true),
            F("seconds", HistoryFieldType.Real),
            F("executionProvider", HistoryFieldType.Text, true),
            F("modelHash", HistoryFieldType.Text),
            F("frames", HistoryFieldType.Integer),
            F("decisions", HistoryFieldType.Integer),
            F("frameAgeP50Ms", HistoryFieldType.Real),
            F("processingP50Ms", HistoryFieldType.Real),
            F("inferenceP50Ms", HistoryFieldType.Real),
            F("frameAgeP95Ms", HistoryFieldType.Real),
            F("processingP95Ms", HistoryFieldType.Real),
            F("inferenceP95Ms", HistoryFieldType.Real),
            F("frameAgeP99Ms", HistoryFieldType.Real),
            F("processingP99Ms", HistoryFieldType.Real),
            F("inferenceP99Ms", HistoryFieldType.Real),
            F("confidenceP50", HistoryFieldType.Real),
            F("confidenceSamples", HistoryFieldType.Integer),
            F("replacedFrames", HistoryFieldType.Integer),
            F("missedDeadlines", HistoryFieldType.Integer),
            F("overBudget", HistoryFieldType.Integer)
        ]),
        ["GameEvents"] = new("GameEvents", [
            F("eventId", HistoryFieldType.Text),
            F("sessionId", HistoryFieldType.Text, true),
            F("kind", HistoryFieldType.Text, true),
            F("timestampUtc", HistoryFieldType.Utc, true),
            F("payloadVersion", HistoryFieldType.Integer),
            F("evidenceId", HistoryFieldType.Text)
        ]),
        ["CalibrationHistory"] = new("CalibrationHistory", [
            F("changeId", HistoryFieldType.Text),
            F("sourceId", HistoryFieldType.Text),
            F("sessionId", HistoryFieldType.Text, true),
            F("profileId", HistoryFieldType.Text, true),
            F("modeKey", HistoryFieldType.Text, true),
            F("configurationKey", HistoryFieldType.Text, true),
            F("setting", HistoryFieldType.Text, true),
            F("appliedValueMs", HistoryFieldType.Real),
            F("oldValueMs", HistoryFieldType.Real),
            F("newValueMs", HistoryFieldType.Real),
            F("saveOutcome", HistoryFieldType.Text, true),
            F("actor", HistoryFieldType.Text, true),
            F("reason", HistoryFieldType.Text),
            F("reversesId", HistoryFieldType.Text)
        ]),
        ["Recordings"] = new("Recordings", [
            F("recordingId", HistoryFieldType.Text),
            F("kind", HistoryFieldType.Text, true),
            F("sessionId", HistoryFieldType.Text, true),
            F("clockId", HistoryFieldType.Text),
            F("startedUtc", HistoryFieldType.Utc, true),
            F("startTicks", HistoryFieldType.Ticks),
            F("frequency", HistoryFieldType.Integer),
            F("durationMs", HistoryFieldType.Real),
            F("finished", HistoryFieldType.Boolean, true)
        ]),
        ["RecordingFiles"] = new("RecordingFiles", [
            F("recordingId", HistoryFieldType.Text, true),
            F("name", HistoryFieldType.Text),
            F("bytes", HistoryFieldType.Integer),
            F("sha256", HistoryFieldType.Text),
            F("availability", HistoryFieldType.Text, true),
            F("startTicks", HistoryFieldType.Ticks),
            F("offsetMs", HistoryFieldType.Real)
        ]),
        ["MoveJobs"] = new("MoveJobs", [
            F("recordingId", HistoryFieldType.Text, true),
            F("state", HistoryFieldType.Text, true),
            F("committed", HistoryFieldType.Boolean),
            F("onThisPc", HistoryFieldType.Boolean),
            F("message", HistoryFieldType.Text)
        ])
    };

    internal static JsonElement At(JsonElement row, string path)
    {
        foreach (var part in path.Split('.'))
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(part, out row)) return default;
        return row;
    }

    internal static string? Text(JsonElement row, string name) =>
        At(row, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static object? Value(JsonElement value, HistoryFieldType type) => type switch
    {
        HistoryFieldType.Boolean when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
        HistoryFieldType.Real when value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && double.IsFinite(d) => d,
        HistoryFieldType.Integer or HistoryFieldType.Ticks when value.ValueKind == JsonValueKind.Number &&
            value.TryGetDecimal(out var n) && n == decimal.Truncate(n) && n is >= long.MinValue and <= long.MaxValue => (long)n,
        HistoryFieldType.Utc or HistoryFieldType.Text when value.ValueKind == JsonValueKind.String => value.GetString(),
        HistoryFieldType.Json when value.ValueKind != JsonValueKind.Undefined => value.Clone(),
        _ => null
    };

    internal sealed record View(string Fields, string? Profile, string? Mode, string? Attempt);
    internal View Project(HistoryEvent e)
    {
        var table = Host.GetValueOrDefault(e.Table) ?? _schemas.GetValueOrDefault((e.PluginId ?? "", e.PayloadVersion))?
            .Tables.FirstOrDefault(t => t.Name == e.Table);
        if (table == null) return new("{}", null, null, null);
        using var doc = JsonDocument.Parse(e.Payload);
        var row = doc.RootElement;
        var fields = new Dictionary<string, object?>();
        foreach (var f in table.Fields)
        {
            foreach (var path in f.From)
            {
                var v = At(row, path);
                if (v.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
                fields[f.Name] = Value(v, f.Type);
                break;
            }
        }
        string? attempt = table.Role == HistoryRole.Review && HistoryIds.KeyOf(row) is { } key
            ? HistoryIds.Attempt(key.RunId, key.ReceiptId) : null;
        return new(JsonSerializer.Serialize(fields), fields.GetValueOrDefault("profileId") as string,
            (fields.GetValueOrDefault("gameMode") ?? fields.GetValueOrDefault("modeKey")) as string, attempt);
    }

    private void WriteChanges(SqliteTransaction tx, HistoryEvent e, View view)
    {
        using var doc = JsonDocument.Parse(e.Payload);
        var row = doc.RootElement;
        var method = Text(row, "adjustmentMethod");
        foreach (string setting in new[] { "timing", "tempo" })
        {
            string suffix = setting == "timing" ? "CorrectionMs" : "TempoCorrectionMs";
            var old = Value(At(row, "previous" + suffix), HistoryFieldType.Real);
            var proposed = Value(At(row, "proposed" + suffix), HistoryFieldType.Real);
            var applied = Value(At(row, "next" + suffix), HistoryFieldType.Real);
            if (proposed == null && (old == null || applied == null || Equals(old, applied))) continue;
            string id = HistoryIds.Change(e.Id, setting);
            string? outcome = e.SaveOutcome ?? Text(row, "saveOutcome");
            var fields = JsonSerializer.Serialize(new
            {
                changeId = id, sourceId = e.Id, profileId = view.Profile, modeKey = view.Mode,
                configurationKey = Text(row, "configurationKey"), setting, oldValueMs = old,
                newValueMs = proposed ?? applied, appliedValueMs = applied, saveOutcome = outcome,
                actor = method == "rollback" ? "rollback" : e.Id.StartsWith("review/") ? "review" : "autoTune",
                reason = Text(row, "message")
            });
            Execute(_writer, """
                INSERT INTO HistoryEvents(owner,eventId,tableName,payloadVersion,timestampUtc,clockId,sessionId,
                    payload,fields,profileId,modeKey,attemptId)
                VALUES($owner,$id,'CalibrationHistory',1,$utc,$clock,$session,CAST($fields AS BLOB),$fields,$profile,$mode,$source);
                """, tx, ("$owner", e.PluginId), ("$id", id), ("$utc", HistoryIds.Utc(e.TimestampUtc)),
                ("$clock", e.ClockId), ("$session", e.SessionId), ("$fields", fields), ("$profile", view.Profile),
                ("$mode", view.Mode), ("$source", e.Id));
        }
    }
}
