using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;

internal static class RecoveryChecks
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static void Restore(string source, string target) => DesktopHistoryDatabase.RestoreCopy(source, target);

    internal static async Task Run(string root, string data, string declaration, string[] packs)
    {
        int passed = 0;
        void Check(bool ok, string reason)
        {
            if (!ok) throw new Exception(reason);
            Console.WriteLine($"PASS {++passed} {reason}");
        }
        var format = DesktopHistoryDatabase.SchemaJson;
        using var file = JsonDocument.Parse(File.ReadAllBytes(declaration));
        var schema = file.RootElement.GetProperty("schema").Deserialize<HistorySchema>(format)!;
        var library = Path.Combine(root, "library");
        var loader = new InstalledGamePlugins(library, component => Path.Combine(root, "data", component));
        loader.Reload();
        Check(loader.Plugins.Count == 0, "no package installed");
        foreach (string pack in packs) new GamePackLibrary(library).Import(Path.GetFullPath(pack), default);
        if (packs.Length != 0)
        {
            loader.Reload();
            var all = loader.Plugins.OfType<IHistoryPlugin>().ToArray();
            Check(all.Length == packs.Length, "isolated package load with history SDK");
            var mapping = all.Single(p => p.History.Tables.Any(t => t.Role == HistoryRole.Attempt));
            var actual = JsonSerializer.SerializeToElement(mapping.History,format);
            // The fixture explicitly writes null for unset structural properties.
            // Keep null comparison operands intact, including values inside membership lists.
            HistoryRule Normalize(HistoryRule r) => r with
            {
                All = r.All?.Select(Normalize).ToArray(), Any = r.Any?.Select(Normalize).ToArray(),
                Value = r.Op is null or "isNull" or "notNull" && r.Value.ValueKind == JsonValueKind.Null ? default : r.Value
            };
            var normalized = schema with
            {
                Tables = schema.Tables.Select(t => t with
                    { Segments = t.Segments.ToDictionary(p => p.Key, p => Normalize(p.Value)) }).ToArray()
            };
            var approved = JsonSerializer.SerializeToElement(normalized,format);
            if (!JsonElement.DeepEquals(actual, approved))
            {
                var a = actual.GetRawText();
                var b = approved.GetRawText();
                int diff = a.Zip(b).TakeWhile(t => t.First == t.Second).Count();
                Console.WriteLine($"Declaration difference at {diff}: " + string.Concat(a.Skip(Math.Max(0,diff-55)).Take(160)));
                Console.WriteLine("Expected " + string.Concat(b.Skip(Math.Max(0,diff-55)).Take(160)));
            }
            Check(JsonElement.DeepEquals(actual, approved),
                "published declaration matches independent schema");
            schema = mapping.History;
            using var packaged = DesktopHistoryDatabase.Open(Path.Combine(root,"installed.db"), "test");
            foreach (var plugin in loader.Plugins)
            {
                packaged.Register(plugin.Id, ((IHistoryPlugin)plugin).History);
                Console.WriteLine($"Verified {plugin.Id} {loader.VersionOf(plugin)}");
            }
            packaged.Finish();
        }
        Check(DesktopHistoryStore.Create("0", () => throw new Exception("created folder"), "test") == null, "off does not open data directory");
        var compare = DesktopHistoryStore.Create("compare", () => Path.Combine(root, "compare"), "test")!;
        await compare.Ready;
        await compare.StopAsync();
        Check(compare.CompareOnly, "temporary comparison switch");
        string path = Path.Combine(root, "AccessRelay.db");
        File.WriteAllText(path, "damaged copy".PadRight(4096));
        var damaged = DesktopHistoryStore.Create(null, () => root, "test")!;
        await damaged.Ready;
        await damaged.StopAsync();
        Check(!damaged.CompareOnly && damaged.Status.Reason == "corrupt" && File.ReadAllText(path).StartsWith("damaged copy"),
            "default cutover leaves corrupt file untouched");
        using var expected = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data,"expected-results.json")));
        foreach (var rev3 in new[] { false, true })
        {
            string suffix = rev3 ? "rev3" : "edges";
            string filename = Path.Combine(data, $"shot-feedback-import-{suffix}.jsonl");
            using var db = DesktopHistoryDatabase.Open(Path.Combine(root, suffix+".db"), "edge-test");
            const string owner = "fixture";
            db.Register(owner, schema);
            using var source = new HistorySource(filename);
            while (source.Position < source.Length) db.ImportBatch(owner, schema, source, 5);
            db.FinishImport(owner);
            var report = db.ImportStatus(owner)!;
            using var read = DesktopHistoryDatabase.Connect(db.PathName,true);
            object? Sql(string sql) => DesktopHistoryDatabase.Scalar(read, sql);
            Console.WriteLine(JsonSerializer.Serialize(report));
            Check(report.Lines == (rev3 ? 34 : 16) && report.Dispositions.Values.Sum() == report.Lines &&
                report.Dispositions.GetValueOrDefault("conflict") == (rev3 ? 0 : 1) &&
                report.Dispositions.GetValueOrDefault("duplicate") == (rev3 ? 2 : 3), suffix+" duplicate, conflict and line reconciliation");
            Check(Sql("SELECT count(*) FROM HistoryEvents WHERE eventId GLOB 'attempt/*'") is long attempts && attempts == (rev3 ? 17 : 7) &&
                Sql("SELECT count(*) FROM HistoryEvents WHERE eventId GLOB 'review/*'") is long reviews && reviews == (rev3 ? 12 : 2),suffix+" distinct counts");
            if (rev3)
            {
                var oracle = expected.RootElement.GetProperty("revision3Cases").GetProperty("importRev3");
                foreach (var entry in oracle.GetProperty("fallbackEntries").EnumerateArray())
                {
                    var line = entry.GetProperty("line").GetInt32();
                    if ((string?)Sql($"SELECT eventId FROM HistoryLines WHERE line={line}") != entry.GetProperty("id").GetString())
                        throw new Exception($"Wrong fallback ID at {line}");
                }
                Check(report.Sessions == 1 && report.Dispositions["malformed"] == 3 &&
                    Sql("SELECT count(*) FROM HistoryEvents WHERE eventId GLOB 'review/import/*' AND attemptId IS NULL AND sessionId IS NULL") is 11L &&
                    Sql("SELECT count(*) FROM HistoryEvents WHERE eventId GLOB 'attempt/import/*' AND sessionId IS NULL") is 13L,
                    "all fallback hashes, rejected dates and missing links");
                Check(Sql("SELECT attemptId FROM HistoryEvents WHERE eventId GLOB 'review/r*'") as string ==
                    "attempt/r3000000000000000000000000000001/3", "numeric receipt 3.0 links to 3");
            }
            db.Finish();
        }
        var temp = Path.Combine(root,"append");
        Directory.CreateDirectory(temp);
        string input = Path.Combine(temp, "fixture.jsonl");
        string first = File.ReadLines(Path.Combine(data,"shot-feedback-import-rev3.jsonl")).First();
        File.WriteAllText(input, first[..80]);
        var store = new DesktopHistoryStore(temp,"test");
        try
        {
            await store.RegisterAsync("fixture",schema,input);
            File.AppendAllText(input,first[80..]+"\n");
            await store.RegisterAsync("fixture",schema,input,true);
            Check(store.Status.Import is HistoryImportReport { Lines:1, Sessions:1, Complete:true } report &&
                report.Dispositions.GetValueOrDefault("inserted")==1, "resume partial final line without invented IDs");
            var answer = store.Query("fixture", "historyPage", JsonSerializer.SerializeToElement(new
                { table = schema.Tables.First(t=>t.Role==HistoryRole.Attempt).Name }), new CancellationToken(true));
            Check(JsonSerializer.SerializeToElement(answer).GetProperty("state").GetString()=="superseded","cancelled read");
            var time = DateTimeOffset.UtcNow;
            for (int i=0;i<2;i++)
            {
                var row = new { timestampUtc=time, runId="audit", receiptId=i+1, profileId="fixture", previousCorrectionMs=1.5,
                    proposedCorrectionMs=1.5, nextCorrectionMs=1.5, adjustmentMethod="rollback", saveOutcome="rejected" };
                Check(store.Feedback("fixture", schema,row,false,"audit",i+1,0,i==0 ? "saveFailed" : "persisted")==HistoryOffer.Queued, "live feedback admitted");
            }
            for (int i=0;i<500 && store.Status.Backlog>0;i++) await Task.Delay(10);
            using var r = DesktopHistoryDatabase.Connect(store.FilePath,true);
            Check(DesktopHistoryDatabase.Scalar(r, """
                SELECT count(DISTINCT json_extract(fields,'$.saveOutcome')) FROM HistoryEvents
                WHERE tableName='CalibrationHistory' AND json_extract(fields,'$.actor')='rollback'
                AND json_extract(fields,'$.saveOutcome') IN ('saveFailed','persisted')
                AND json_extract(fields,'$.oldValueMs')=json_extract(fields,'$.appliedValueMs')
                """) is 2L, "equal-value retry, host outcome and rollback actor retained");
        }
        finally { await store.StopAsync(); }
        Console.WriteLine($"SUCCESS {passed} recovery and edge checks");
    }
}
