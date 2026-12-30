using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.Data.Sqlite;
using static AccessRelayStudio.Desktop.RecordingCatalog;

namespace AccessRelayStudio.Desktop;

// Tick ranges, source references and provenance only. Frames, traces and targets stay beside the originals.
internal sealed record CatalogSample(string SampleId, string RecordingId, string Owner, string SourceGroup,
    string Availability, string? AttemptId, string? Media, string? Trace, long? BeginTicks, long? EndTicks,
    long? FirstFrame, long? LastFrame, string? Label, string LabelOrigin, string? Prediction,
    string Revision, string? Exclusion, string Selection, string? GameRecording = null, string? Condition = null,
    string? SourceSplit = null)
{
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static CatalogSample FromClip(string id, string? owner, string? attempt, string shot, string? video,
        JsonElement report, IReadOnlyDictionary<string, CatalogFile> files, string? gameRecording = null)
    {
        var feedback = Prop(report, "feedback");
        var meta = Prop(report, "shot");
        string? grade = Text(feedback, "timing");
        string? prediction = Text(feedback, "effectiveTiming");
        string state = video != null && files.TryGetValue(video, out var file) ? file.Availability : "missing";
        string? exclusion = video == null ? "noVideo" : report.ValueKind != JsonValueKind.Object ? "noReport"
            : Number(meta, "skippedFrames") > 0 ? "skippedFrames" : null;
        long? first = null, last = null, start = Number(report, "videoStartTicks"), end = null;
        if (Prop(report, "frames") is { ValueKind: JsonValueKind.Array } frames && frames.GetArrayLength() > 0)
        {
            first = Number(frames[0], "sequence");
            last = Number(frames[frames.GetArrayLength() - 1], "sequence");
            start ??= Number(frames[0], "captureTicks");
            end = Number(frames[frames.GetArrayLength() - 1], "captureTicks");
        }
        string? run = Text(Prop(report, "attempt"), "runId") ?? Text(feedback, "runId");
        string selection = Yes(feedback, "usedTimingBackup") || Text(feedback, "cancellationReason") is { Length: > 0 } ? "failure"
            : grade is null or "none" || !Yes(feedback, "feedbackEligible") ? "uncertain" : "observed";
        string content = report.ValueKind == JsonValueKind.Object ? report.GetRawText() : "";
        var revision = Digest($"{id}/{shot}/{attempt}/{gameRecording}/{content}");
        var condition = Digest($"{Text(feedback, "gameMode")}/{Text(feedback, "movement")}");
        return new($"clip/{id}/{shot}", id, owner ?? "", string.IsNullOrWhiteSpace(run) ? id : "run/" + run,
            state, attempt, video, shot + ".json", start, end, first, last, grade,
            grade is null ? "unlabeled" : Yes(feedback, "manualReview") ? "manual" : "observation",
            prediction, revision, exclusion, selection, gameRecording, condition);
    }

    internal static CatalogSample FromSegment(string id, string? owner, CatalogFile file, JsonElement segment,
        long firstFrame, string? trace, bool complete, long? end)
    {
        long frames = Number(segment, "frames") ?? 0;
        string revision = Digest($"{id}/{file.Name}/{file.Bytes}/{segment.GetRawText()}/{end}/{trace}");
        string? reason = !complete || !Yes(segment, "complete") ? "incomplete" : trace == null ? "missingTrace" : "needsReview";
        return new($"segment/{id}/{file.Name}", id, owner ?? "", id, file.Availability, null, file.Name,
            trace, file.StartTicks, end, firstFrame, frames > 0 ? firstFrame + frames - 1 : null,
            null, "unlabeled", null, revision, reason, "uncertain", id);
    }

    internal static IEnumerable<CatalogSample> FromTake(string folder)
    {
        if (!Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) yield break;
        string id = Path.GetFileName(folder);
        var session = ReadObject(Path.Combine(folder, "session.json"));
        if (Text(session, "sessionId") != id || Prop(session, "frames") is not { ValueKind: JsonValueKind.Array } frames
            || frames.GetArrayLength() == 0) yield break;
        var labels = ReadObject(Path.Combine(folder, "labels.json"));
        string sourceId = Text(ReadObject(Path.Combine(folder, "acquisition-session.json")), "sessionId")
            ?? Text(ReadObject(Path.Combine(folder, "source-session.json")), "sessionId") ?? id;
        if (!SafeName(sourceId)) sourceId = id;
        var shots = Prop(labels, "shots");
        int count = Text(labels, "sessionId") == id && shots.ValueKind == JsonValueKind.Array ? shots.GetArrayLength() : 0;
        var origin = Prop(session, "captureEvidence");
        string? trace = Text(origin, "controllerTraceFile");
        string? media = Text(frames[0], "file");
        string owner = Text(session, "pluginId") ?? Text(Prop(session, "shotProfile"), "pluginId") ?? "";
        bool Available(string? file) => SafeName(file) && new FileInfo(Path.Combine(folder, file!))
            is { Exists: true, Length: > 0 } info && (info.Attributes & FileAttributes.ReparsePoint) == 0;
        bool present = Available(media);
        bool traced = Available(trace);
        string revision = Digest(session.GetRawText() + (labels.ValueKind == JsonValueKind.Object ? labels.GetRawText() : ""));
        string? split = Text(labels, "sessionId") == id ? Text(labels, "split") switch
        {
            "train" => "train", "validation" => "validation", "test" or "heldOut" => "heldOut",
            "reference" => "reference", _ => null
        } : null;
        for (int i = 0; i < Math.Max(1, count); i++)
        {
            var label = count == 0 ? default : shots[i];
            long? begin = Number(label, "startTicks") ?? Number(frames[0], "captureTicks");
            long? end = Number(label, "endTicks") ?? Number(frames[frames.GetArrayLength() - 1], "captureTicks");
            var release = Number(label, "targetReleaseTicks");
            bool negative = Prop(label, "isTargetShot").ValueKind == JsonValueKind.False;
            bool reviewed = Yes(label, "reviewed") && Yes(label, "playerIdentityConfirmed") &&
                !Yes(label, "modelGenerated") && (negative || release >= begin && release <= end);
            string? value = negative ? "nonTarget" : release?.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string? inference = Yes(label, "modelGenerated") ? value : null;
            string? reason = !Yes(session, "complete") ? "incomplete" : !present ? "missingFrames" : !traced ? "missingTrace"
                : !reviewed ? "needsReview" : origin.ValueKind == JsonValueKind.Object
                    && Prop(session, "trainingConversion").ValueKind != JsonValueKind.Object ? "needsConversion" : null;
            yield return new($"take/{id}/{i}", id, owner, sourceId, present ? "local" : "missing", null, present ? media : null,
                traced ? trace : null, begin, end, Number(frames[0], "sequence"), Number(frames[frames.GetArrayLength() - 1], "sequence"),
                reviewed ? value : null, reviewed ? "manual" : inference != null ? "model" : "unlabeled",
                inference, revision, reason, reviewed ? "reviewed" : "uncertain", SourceSplit: split);
        }
    }
}

internal sealed record CatalogBenchmark(string Model, string Hash, string Provider, string Hardware, string MeasuredUtc,
    string Runtime, int Width, int Height, int InputSize, string Preprocessing, int Warmup, int Count,
    double MedianMs, double P95Ms, double? P99Ms, double? CpuMs, long? PeakWorkingSet, double? ErrorRate, int? DroppedFrames,
    string Workload, string Source);

internal sealed partial class DesktopHistoryDatabase
{
    private void SaveSample(SqliteTransaction tx, CatalogSample sample) =>
        Execute(_writer, """
            INSERT OR REPLACE INTO TrainingSamples VALUES($sample,$source,$owner,$group,$json);
            """, tx, ("$sample", sample.SampleId), ("$source", sample.RecordingId), ("$owner", sample.Owner),
            ("$group", sample.SourceGroup), ("$json", JsonSerializer.Serialize(sample, JsonSerializerOptions.Web)));

    internal void IndexTake(CatalogSample[] samples)
    {
        if (samples.Length == 0) return;
        using var tx = _writer.BeginTransaction();
        Execute(_writer, "DELETE FROM TrainingSamples WHERE recordingId=$id;", tx, ("$id", samples[0].RecordingId));
        foreach (var sample in samples) SaveSample(tx, sample);
        tx.Commit();
    }

    internal void IndexBenchmark(CatalogBenchmark sample)
    {
        Execute(_writer, """
            INSERT OR IGNORE INTO ModelBenchmarks VALUES($id,$model,$provider,$at,$json);
            """, null, ("$id", $"{sample.Hash}/{sample.Provider}/{sample.MeasuredUtc}"), ("$model", sample.Model),
            ("$provider", sample.Provider), ("$at", sample.MeasuredUtc), ("$json", JsonSerializer.Serialize(sample, JsonSerializerOptions.Web)));
    }

    internal static object Benchmarks(string path, string? provider, string? model)
    {
        using var db = Connect(path, true);
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT metadata FROM ModelBenchmarks WHERE ($provider='' OR provider=$provider)
                AND ($model='' OR model=$model) ORDER BY measuredUtc DESC,model LIMIT 250;
            """;
        query.Parameters.AddWithValue("$provider", provider ?? "");
        query.Parameters.AddWithValue("$model", model ?? "");
        using var reader = query.ExecuteReader();
        List<JsonElement> items = [];
        while (reader.Read()) items.Add(JsonSerializer.Deserialize<JsonElement>(reader.GetString(0)));
        return new { state = "ready", items };
    }

    internal static object Dataset(string path, string? owner, string? source, string? selection, int offset, int limit,
        string? expectedManifest = null)
    {
        using var db = Connect(path, true);
        using var query = db.CreateCommand();
        // Group before filtering or pagination. Known sessions connect diagnostic runs, game files and
        // tracked derivatives transitively, including when the run is missing on an individual clip.
        query.CommandText = """
            SELECT sample.metadata,
              (SELECT sessionId FROM HistoryEvents WHERE owner=sample.owner
                  AND eventId=json_extract(sample.metadata,'$.attemptId')) AS session
            FROM TrainingSamples AS sample
            """ + (owner == null ? "" : " WHERE owner=$owner") + " ORDER BY sampleId LIMIT 50001;";
        if (owner != null) query.Parameters.AddWithValue("$owner", owner);
        using var reader = query.ExecuteReader();
        List<CatalogSample> samples = [];
        Dictionary<string,string> parent = new(StringComparer.Ordinal);
        string Find(string key)
        {
            string root = key;
            while (parent.TryGetValue(root, out var next)) root = next;
            while (parent.TryGetValue(key, out var next)) { parent[key] = root; key = next; }
            return root;
        }
        void Group(string a, string? b)
        {
            if (string.IsNullOrEmpty(b)) return;
            var x = Find(a);
            var y = Find(b);
            int order = string.CompareOrdinal(x, y);
            if (order < 0) parent[y] = x;
            if (order > 0) parent[x] = y;
        }
        Dictionary<string,int> conditions = new(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (samples.Count == 50000) return new { state = "unavailable", reason = "datasetLimit" };
            var sample = JsonSerializer.Deserialize<CatalogSample>(reader.GetString(0), JsonSerializerOptions.Web)!;
            samples.Add(sample);
            Group(sample.RecordingId, sample.SourceGroup);
            Group(sample.RecordingId, sample.GameRecording);
            if (!reader.IsDBNull(1)) Group(sample.RecordingId, "session/" + reader.GetString(1));
            if (sample.Condition is string condition) conditions[condition] = conditions.GetValueOrDefault(condition) + 1;
        }
        Dictionary<string,string> pinned = new(StringComparer.Ordinal);
        foreach (var sample in samples)
        {
            if (sample.SourceSplit is not string forced) continue;
            string group = Find(sample.RecordingId);
            if (pinned.TryGetValue(group, out var prior) && prior != forced)
                return new { state = "unavailable", reason = "sourceSplitConflict" };
            pinned[group] = forced;
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { version = 1, owner, source, selection }));
        List<object> items = [];
        int total = 0, unavailable = 0, take = Math.Clamp(limit, 1, 500);
        offset = Math.Max(0, offset);
        foreach (var sample in samples)
        {
            if (!string.IsNullOrEmpty(source) && sample.RecordingId != source) continue;
            bool rare = sample.Condition is string condition && conditions[condition] < 5;
            if (!string.IsNullOrEmpty(selection) && selection != sample.Selection
                && !(selection == "underrepresented" && rare)
                && !(selection == "priority" && (rare || sample.Selection is "failure" or "uncertain"))) continue;
            string group = Find(sample.RecordingId);
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(group));
            int bucket = digest[0] % 10;
            string split = pinned.GetValueOrDefault(group) ?? (bucket < 7 ? "train" : bucket < 9 ? "validation" : "heldOut");
            bool available = sample.Availability is "local" or "archived";
            if (!available) unavailable++;
            // Availability changes never alter the membership, split or digest. A stale reader must
            // refresh if a source was relabeled, replaced, newly linked to a session or added.
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { sample.SampleId, sample.Revision, group,
                split, rare, sample.LabelOrigin, sample.Exclusion, sample.Selection }));
            if (total++ < offset || items.Count == take) continue;
            items.Add(new { split, group, sample, available, underrepresented = rare });
        }
        string manifest = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (!string.IsNullOrEmpty(expectedManifest) && manifest != expectedManifest)
            return new { state = "unavailable", reason = "manifestChanged", manifest };
        return new { state = "ready", version = 1, manifest, total, unavailable,
            reason = unavailable > 0 ? "restoreSourceAndRefresh" : null, items, next = total > offset + take ? offset + take : (int?)null };
    }
}
