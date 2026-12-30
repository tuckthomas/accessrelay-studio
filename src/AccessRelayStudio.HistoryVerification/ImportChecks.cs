using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;
using Microsoft.Data.Sqlite;

internal static class ImportChecks
{
    private const string Owner = "fixture";
    private static readonly JsonSerializerOptions Options = DesktopHistoryDatabase.SchemaJson;
    private static int _passed;

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS {++_passed} {name}");
    }

    internal static async Task Run(string scratch, string data, string declaration, string? saved = null, string? output = null)
    {
        using var file = JsonDocument.Parse(File.ReadAllBytes(declaration));
        var schema = file.RootElement.GetProperty("schema").Deserialize<HistorySchema>(Options)!;
        var attempt = schema.Tables.Single(t => t.Role == HistoryRole.Attempt).Name;
        var review = schema.Tables.Single(t => t.Role == HistoryRole.Review).Name;
        string root = Path.Combine(scratch, "history");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "AccessRelay.db");
        var source = Path.Combine(root, "source.jsonl");
        File.Copy(saved ?? Path.Combine(data, "shot-feedback-history.jsonl"), source);
        var timer = Stopwatch.StartNew();
        using (var db = DesktopHistoryDatabase.Open(path, "test"))
        {
            db.Register(Owner, schema);
            using var input = new HistorySource(source);
            db.ImportBatch(Owner, schema, input, 117);
            Check(db.ImportStatus(Owner) is { Lines: 117, Complete: false }, "atomic interrupted checkpoint");
        }
        using (var db = DesktopHistoryDatabase.Open(path, "test"))
        {
            db.ReadSchemas();
            using var input = new HistorySource(source);
            input.Resume(db.ImportStatus(Owner));
            Check(!input.Replaced && input.Lines == 117 && input.Position > 0, "fingerprint and resume");
            while (input.Position < input.Length) db.ImportBatch(Owner, schema, input);
            db.FinishImport(Owner);
            var status = db.ImportStatus(Owner)!;
            Console.WriteLine($"Import ms={timer.Elapsed.TotalMilliseconds:F0} {JsonSerializer.Serialize(status)}");
            Check(status.Complete && status.Lines == status.Dispositions.Values.Sum(), "every line accounted for");
            if (saved == null) Check(status is { Sessions: 222, Lines: 5407, Orphans: 1, Unclassified: 979 }, "fixture sessions and orphan review");
            db.Finish();
        }
        var store = new DesktopHistoryStore(root, "test");
        await store.Ready;
        object? Sql(string sql)
        {
            using var db = DesktopHistoryDatabase.Connect(path, true);
            return DesktopHistoryDatabase.Scalar(db, sql);
        }
        JsonElement Call(string action, object args, string owner = Owner, Action<string, bool>? open = null)
        {
            var value = DesktopHistoryQuery.Run(path, owner, action, JsonSerializer.SerializeToElement(args), default, open);
            return JsonSerializer.SerializeToElement(value);
        }
        JsonElement Page(object args, string owner = Owner) => Call("historyPage", args, owner);
        try
        {
            long sequence = store.Status.Sequence;
            for (int i = 0; i < 2; i++)
            {
                await store.RegisterAsync(Owner, schema, source, force: true);
                Check(sequence == store.Status.Sequence, "unchanged import adds no rows");
            }
            Check(Sql("SELECT count(*) FROM HistoryEvents WHERE instr(CAST(payload AS TEXT),'rawText')>0") is 0L, "raw screen text removed");
            var counts = Call("historyAggregate", new { table = attempt,
                measures = new[] { "graded", "green", "clean" }.Select(name => new { name, op = "count", segment = name }) });
            Console.WriteLine(counts);
            var metrics = counts.GetProperty("buckets")[0].GetProperty("values");
            if (saved == null)
                Check(metrics.GetProperty("graded").GetInt32() == 4908 && metrics.GetProperty("green").GetInt32() == 1225 &&
                    metrics.GetProperty("clean").GetInt32() == 2941, "approved graded, green and clean predicates");
            var filter = new { segment = "graded" };
            var first = Page(new { table = attempt, where = filter, limit = 50, withTotal = true });
            var after = first.GetProperty("next").GetString();
            var next = Page(new { table = attempt, where = filter, limit = 50, after });
            Check(first.GetProperty("items").GetArrayLength() == 50 && next.GetProperty("items").GetArrayLength() == 50
                && first.GetProperty("items").EnumerateArray().Concat(next.GetProperty("items").EnumerateArray())
                    .Select(r => r.GetProperty("id").GetString()).Distinct().Count() == 100, "scoped cursor with no overlapping rows");
            Check(Page(new { table = attempt, sessionFilter = new { hostBuild = "absent-host-build" } }).GetProperty("items").GetArrayLength() == 0 &&
                Page(new { table = attempt, sessionFilter = new { sql = "x" } }).GetProperty("state").GetString() == "badRequest" &&
                Page(new { table = attempt, after, where = filter, sessionFilter = new { game = "changed" } }).GetProperty("state").GetString() == "badCursor",
                "session filter, unknown property and mismatched cursor");
            Check(Page(new { table = review, after }).GetProperty("state").GetString() == "badCursor", "cross-table cursor refused");
            Check(Page(new { table = attempt, fields = new[] { "rawText" } }).GetProperty("state").GetString() == "badRequest"
                && Page(new { table = attempt }, "other").GetProperty("state").GetString() == "badRequest"
                && Page(new { table = attempt, where = new { field = "runId' OR 1", op = "eq", value = "x" } }).GetProperty("state").GetString() == "badRequest",
                "field, owner and filter isolation");
            var r = Page(new { table = review, limit = 50 }).GetProperty("items").EnumerateArray().First(item =>
                Call("historyDetail", new {table=attempt, id=item.GetProperty("attemptId").GetString()}).GetProperty("state").GetString()=="ready");
            var id = r.GetProperty("attemptId").GetString()!;
            var detail = Call("historyDetail", new { table = attempt, id });
            Check(detail.GetProperty("reviews").GetArrayLength() >= 1 && !detail.GetProperty("row").TryGetProperty("payload", out _)
                && Call("historyDetail", new { table = attempt, id }, "other").GetProperty("state").GetString() == "badRequest", "detail and linked reviews");
            var export = Call("historyExport", new { table = attempt, where = filter });
            var exported = Path.Combine(root, "Exports", export.GetProperty("fileName").GetString()!);
            Check(File.ReadLines(exported).Count() == first.GetProperty("total").GetInt64() &&
                !File.ReadLines(exported).Any(line => line.Contains("rawText")), "complete filtered JSONL export");
            var backup = Path.Combine(root, "backup.db");
            await store.MaintainAsync(db => db.Backup(backup));
            var restoredFolder = Path.Combine(root, "offline");
            DesktopHistoryDatabase.RestoreCopy(backup, restoredFolder);
            try { DesktopHistoryDatabase.RestoreCopy(backup, restoredFolder); throw new InvalidOperationException("overwrite"); }
            catch (IOException) { Check(true, "restore refuses to overwrite existing files"); }
            using (var restored = DesktopHistoryDatabase.Open(Path.Combine(restoredFolder, "AccessRelay.db"), "restored"))
            {
                Check(restored.Sequence == sequence, "WAL backup opens with every committed event");
                restored.Finish();
            }
            if (output != null)
            {
                Directory.CreateDirectory(output);
                using var read = DesktopHistoryDatabase.Connect(path, true);
                using var cmd = read.CreateCommand();
                cmd.CommandText = """
                    SELECT l.line,l.eventId,l.disposition,e.sessionId,e.attemptId,e.modeKey,e.timestampUtc,e.profileId
                    FROM HistoryLines l LEFT JOIN HistoryEvents e ON e.owner=l.owner AND e.eventId=l.eventId
                    WHERE l.owner='fixture' ORDER BY line
                    """;
                using var results = cmd.ExecuteReader();
                using var writer = new StreamWriter(Path.Combine(output, "results.jsonl"));
                while (results.Read())
                    writer.WriteLine(JsonSerializer.Serialize(Enumerable.Range(0, results.FieldCount)
                        .ToDictionary(i => results.GetName(i), i => results.IsDBNull(i) ? null : results.GetValue(i))));
                File.WriteAllText(Path.Combine(output, "page.json"), first.GetRawText());
                File.WriteAllText(Path.Combine(output, "counts.json"), metrics.GetRawText());
            }

            var clip = Path.Combine(root, "test.mp4");
            File.WriteAllBytes(clip, [1]);
            await store.MaintainAsync(db => db.LinkEvidence(Owner, id, "test", "shotClip", "local", clip));
            bool opened = false;
            object open = new { evidenceId = "test", @as = "player" };
            Check(Call("historyEvidenceOpen", open, "other").GetProperty("state").GetString() == "badRequest"
                && Call("historyEvidenceOpen", open, Owner, (path, _) => opened = path == clip).GetProperty("opened").GetBoolean() && opened,
                "only a verified owner can open linked evidence");
            if (saved == null)
            {
                string extra = File.ReadLines(source).First().Replace("\"runId\":\"", "\"runId\":\"extra");
                File.AppendAllText(source, extra + "\n");
                await store.RegisterAsync(Owner, schema, source, true);
                Check(store.Status.Sequence > sequence, "appended rows incorporated");
                try { await store.MaintainAsync(db => db.Clear(Owner, 1)); throw new Exception("stale preview"); }
                catch (InvalidOperationException) { Check(true, "stale clear preview refused"); }
                await store.MaintainAsync(db => db.Clear(Owner));
                await store.RegisterAsync(Owner, schema, source, true);
                Check(Sql("SELECT count(*) FROM HistoryEvents WHERE owner='fixture'") is 0L &&
                    Call("historyEvidenceOpen", open).GetProperty("state").GetString() == "badRequest", "clear prevents resurrection and invalidates old links");
            }
        }
        finally { await store.StopAsync(); }
        Console.WriteLine($"SUCCESS {_passed} import checks");
    }
}
