using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;

internal static class ScaleChecks
{
    internal static async Task Run(string scratch, string source, string declaration)
    {
        using var file = JsonDocument.Parse(File.ReadAllBytes(declaration));
        var schema = file.RootElement.GetProperty("schema").Deserialize<HistorySchema>(DesktopHistoryDatabase.SchemaJson)!;
        var table = schema.Tables.Single(t => t.Role == HistoryRole.Attempt);
        var attempt = table.Name;
        var conditions = table.Segments["graded"].All!.Select(rule =>
        {
            if (rule.Op != "in") throw new Exception("Expected a membership predicate");
            return (Field:rule.Field!, Values:rule.Value.EnumerateArray().Select(v => v.GetString()).ToHashSet());
        }).ToArray();
        var watch = Stopwatch.StartNew();
        string path = Path.Combine(scratch, "AccessRelay.db");
        string snapshot = Path.Combine(scratch, "snap.jsonl");
        File.Copy(source, snapshot);
        var store = new DesktopHistoryStore(scratch, "scale");
        try
        {
            await store.RegisterAsync("test", schema, snapshot);
            var sourceRows = File.ReadLines(snapshot).Count();
            Console.WriteLine($"Base {sourceRows} rows in {watch.ElapsedMilliseconds} ms. {Environment.ProcessorCount} logical processors.");
            var cases = new Dictionary<string, List<(string Key, DateTimeOffset Utc, int Line)>>();
            int index = 0;
            foreach (var line in File.ReadLines(snapshot))
            {
                index++;
                using var doc = JsonDocument.Parse(line);
                var row = doc.RootElement;
                string? Get(string field) => row.TryGetProperty(field, out var v) ? v.ToString() : null;
                if (Get("manualReview") == "True" || conditions.Any(c => !c.Values.Contains(Get(c.Field)))
                    || string.IsNullOrEmpty(Get("gameMode")) || HistoryIds.KeyOf(row) is not { } key) continue;
                var group = Get("profileId") + "|" + Get("gameMode");
                if (!cases.TryGetValue(group, out var list)) cases.Add(group, list = []);
                list.Add((HistoryIds.Attempt(key.RunId, key.ReceiptId), DateTimeOffset.FromUnixTimeMilliseconds(
                    row.GetProperty("timestampUtc").GetDateTimeOffset().ToUnixTimeMilliseconds()), index));
            }
            var population = cases.OrderByDescending(c => c.Value.Count).First();
            var pair = population.Key.Split('|');
            var filter = new { all = new object[] {
                new { field = "profileId", op = "eq", value = pair[0] }, new { field = "gameMode", op = "eq", value = pair[1] },
                new { segment = "graded" }
            }};
            var request = JsonSerializer.SerializeToElement(new { table = attempt, where = filter, limit = 50 });
            foreach (int scale in new[] { 1, 10 })
            {
                if (scale > 1)
                {
                    // Multiply the stored rows, retaining the same distribution and unique, tie-ordered identities.
                    // This exercises the physical indexes and data volume without re-reading a live source.
                    await store.MaintainAsync(_ =>
                    {
                        using var db = DesktopHistoryDatabase.Connect(path, false);
                        using var cmd = db.CreateCommand();
                        cmd.CommandText = """
                            INSERT INTO HistoryEvents(owner,eventId,tableName,payloadVersion,timestampUtc,ticks,
                              clockId,sessionId,payload,fields,profileId,modeKey,attemptId)
                            SELECT owner,$prefix||eventId,tableName,payloadVersion,timestampUtc,ticks,clockId,
                              sessionId,payload,fields,profileId,modeKey,attemptId FROM HistoryEvents
                            WHERE owner='test' AND eventId NOT LIKE 'scale%' ORDER BY sequence
                            """;
                        for (int i=1;i<scale;i++)
                        {
                            cmd.Parameters.Clear();
                            cmd.Parameters.AddWithValue("$prefix", $"scale{i}/");
                            cmd.ExecuteNonQuery();
                        }
                    });
                }
                using var connection = DesktopHistoryDatabase.Connect(path, true);
                using var plan = connection.CreateCommand();
                plan.CommandText = """
                    EXPLAIN QUERY PLAN SELECT eventId,fields FROM HistoryEvents
                    WHERE owner=$owner AND tableName=$table AND profileId=$profile AND modeKey=$mode
                    AND sequence<=9223372036854775807 ORDER BY timestampUtc DESC,sequence DESC LIMIT 51
                    """;
                plan.Parameters.AddWithValue("$owner","test");
                plan.Parameters.AddWithValue("$table",attempt);
                plan.Parameters.AddWithValue("$profile",pair[0]);
                plan.Parameters.AddWithValue("$mode",pair[1]);
                using var reader = plan.ExecuteReader();
                if (!reader.Read() || !reader.GetString(3).Contains("HistoryByProfileMode")) throw new Exception("Expected profile and mode index.");
                Console.WriteLine(reader.GetString(3));
                reader.Close();
                var expected = Enumerable.Range(0,scale).SelectMany(i => population.Value.Select(e =>
                    (Id: (i == 0 ? "" : $"scale{i}/") + e.Key, e.Utc, Batch: i, e.Line)))
                    .OrderByDescending(e=>e.Utc).ThenByDescending(e=>e.Batch).ThenByDescending(e=>e.Line).Take(50).Select(e=>e.Id).ToArray();
                List<double> ms = [];
                double first = 0;
                for (int i=0;i<110;i++)
                {
                    watch.Restart();
                    var response = store.Query("test","historyPage",request,default);
                    watch.Stop();
                    if (i==0) first=watch.Elapsed.TotalMilliseconds;
                    if (i>=10) ms.Add(watch.Elapsed.TotalMilliseconds);
                    var result = JsonSerializer.SerializeToElement(response);
                    var ids = result.GetProperty("items").EnumerateArray().Select(r=>r.GetProperty("id").GetString());
                    if (!ids.SequenceEqual(expected)) throw new Exception("Result keys differ.");
                }
                ms.Sort();
                List<double> fresh = [];
                for (int i = 0; i < 20; i++)
                {
                    watch.Restart();
                    var response = DesktopHistoryQuery.Run(path,"test","historyPage",request,default);
                    watch.Stop();
                    fresh.Add(watch.Elapsed.TotalMilliseconds);
                    var ids = JsonSerializer.SerializeToElement(response).GetProperty("items").EnumerateArray()
                        .Select(r => r.GetProperty("id").GetString());
                    if (!ids.SequenceEqual(expected)) throw new Exception("Fresh reader keys differ.");
                }
                fresh.Sort();
                using var process = Process.GetCurrentProcess();
                Console.WriteLine($"20 fresh connections, warm OS cache. Median {fresh[9]:F3} ms, p95 {fresh[18]:F3} ms, private bytes {process.PrivateMemorySize64}, peak working set {process.PeakWorkingSet64}.");
                long bytes = new FileInfo(path).Length + (File.Exists(path+"-wal") ? new FileInfo(path+"-wal").Length : 0);
                Console.WriteLine($"PASS {sourceRows*scale} feedback rows, 110 ordered key checks, first {first:F3} ms, warm median {ms[49]:F3}, p95 {ms[94]:F3} ms, {bytes} bytes with WAL, backlog {store.Status.Backlog}.");
            }
        }
        finally { await store.StopAsync(); }
    }
}
