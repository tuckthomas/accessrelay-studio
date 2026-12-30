using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;

internal static class CatalogChecks
{
    // Explicit offline inputs only. The trace supplies no path to open. A second run verifies an
    // existing manifest byte for byte and fails closed if the recording or labels have changed.
    internal static async Task Replay(string scratch, string owner, string trace, string movie, string manifest)
    {
        static string Digest(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Restore the input and retry with the same manifest.");
            using var input = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(input));
        }
        if (owner.Length is 0 or > 80 || owner.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new InvalidDataException("Supply a single add-on ID.");
        var original = RecordingCatalog.ReadObject(trace);
        string mediaHash = Digest(movie), traceHash = Digest(trace);
        string id = "replay-" + mediaHash;
        var ticks = original.GetProperty("ticks");
        if (ticks.GetArrayLength() != original.GetProperty("tickCount").GetInt32()
            || ticks.GetArrayLength() is < 1 or > 50000 || !Path.GetExtension(movie).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(original.GetProperty("gameMp4").GetString())!.Equals(Path.GetFileName(movie), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The trace must identify the supplied movie and every replay tick.");
        var rows = new List<CatalogSample>();
        long Timestamp(int index) => (long)Math.Round(ticks[index].GetProperty("sec").GetDouble() * TimeSpan.TicksPerSecond);
        for (int i = 0; i < ticks.GetArrayLength(); i++)
        {
            long begin = Timestamp(i);
            long? end = i + 1 < ticks.GetArrayLength() ? Timestamp(i + 1) : null;
            if (begin < 0 || end <= begin) throw new InvalidDataException("Non-increasing replay times.");
            string action = ticks[i].GetProperty("action").GetString()!;
            if (action.Length > 64 || !action.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new InvalidDataException("Unexpected action code.");
            string? phase = RecordingCatalog.Text(ticks[i], "phase");
            var condition = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{phase}/{action}")));
            rows.Add(new($"step/{id}/{i:D5}", id, owner, id, "local", null, Path.GetFileName(movie),
                Path.GetFileName(trace), begin, end, null, null, null, "model", action, traceHash,
                "needsReview", "uncertain", Condition: condition));
        }
        var store = new DesktopHistoryStore(Path.Combine(scratch, "replay"), "test");
        try
        {
            await store.Ready.WaitAsync(TimeSpan.FromSeconds(30));
            await store.MaintainAsync(db => db.IndexTake([.. rows]));
            var seen = new HashSet<string>();
            var members = new List<JsonElement>();
            string? pin = null;
            int offset = 0;
            string? split = null;
            do
            {
                var page = JsonSerializer.SerializeToElement(
                    DesktopHistoryDatabase.Dataset(store.FilePath, owner, null, null, offset, 500, pin), JsonSerializerOptions.Web);
                pin ??= page.GetProperty("manifest").GetString();
                foreach (var entry in page.GetProperty("items").EnumerateArray())
                {
                    var sample = entry.GetProperty("sample");
                    split ??= entry.GetProperty("split").GetString();
                    if (split != entry.GetProperty("split").GetString() || !seen.Add(sample.GetProperty("sampleId").GetString()!)
                        || sample.GetProperty("labelOrigin").GetString() != "model"
                        || sample.GetProperty("prediction").GetString() != rows[members.Count].Prediction)
                        throw new InvalidDataException("Duplicate, split leakage or changed predictions in replay.");
                    members.Add(entry);
                }
                offset = page.GetProperty("next").ValueKind == JsonValueKind.Null ? -1 : page.GetProperty("next").GetInt32();
            } while (offset >= 0);
            if (seen.Count != rows.Count) throw new InvalidDataException("Incomplete replay.");
            byte[] content = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, manifest = pin, mediaHash, traceHash,
                ticksPerSecond = TimeSpan.TicksPerSecond, items = members });
            if (File.Exists(manifest))
            {
                if (!File.ReadAllBytes(manifest).AsSpan().SequenceEqual(content))
                    throw new InvalidDataException("Manifest changed. Check the source version before creating a new dataset.");
            }
            else
            {
                using var output = new FileStream(manifest, FileMode.CreateNew, FileAccess.Write);
                output.Write(content);
            }
            Console.WriteLine($"PASS catalog replay {seen.Count} steps, one source in {split}, model predictions only, manifest {pin}");
        }
        finally { await store.StopAsync(); }
    }

    internal static async Task Run(string scratch)
    {
        static void Require(bool condition, string reason)
        {
            if (!condition) throw new InvalidDataException(reason);
            Console.WriteLine("PASS catalog " + reason);
        }
        static JsonElement AsJson(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
        string root = Path.Combine(scratch, "catalog");
        const string owner = "alpha";
        string id = "diagnostic-20261229-130000-11111111", game = "game-20261229-130000-222222";
        string directory = Directory.CreateDirectory(Path.Combine(root, "clips", id)).FullName;
        string gameFolder = Directory.CreateDirectory(Path.Combine(root, "videos", game)).FullName;
        File.WriteAllText(Path.Combine(gameFolder, "recording.json"), JsonSerializer.Serialize(new
        {
            id = game, startedUtc = DateTimeOffset.UnixEpoch, finished = true, stopwatchFrequency = 1000,
            segments = new[] { new { file = "game.mp4", startTicks = 1500, startMs = 1250 } }
        }));
        File.WriteAllBytes(Path.Combine(gameFolder, "game.mp4"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(directory, "diagnostic.json"), JsonSerializer.Serialize(new
        {
            createdAtUtc = DateTimeOffset.UnixEpoch, finalized = true, stopwatchFrequency = 1000,
            context = new { selection = new { pluginId = owner, game = "Frost" } },
            clips = new[] { new { report = "shot-00001.json", video = "shot-00001.mp4" }, new { report = "shot-00002.json", video = "shot-00002.mp4" },
                new { report = "../bogus.json", video = "../bogus.mp4" } }
        }));
        for (int number = 1; number <= 2; number++)
        {
            File.WriteAllText(Path.Combine(directory, $"shot-{number:D5}.json"), JsonSerializer.Serialize(new
            {
                attempt = new { runId = "run", id = number },
                feedback = new { timing = "observed", effectiveTiming = "predicted", feedbackEligible = false },
                frames = new[] { new { captureTicks = 12, sequence = 3 }, new { captureTicks = 80, sequence = 8 } }
            }));
            File.WriteAllBytes(Path.Combine(directory, $"shot-{number:D5}.mp4"), [1, 2, 3]);
        }
        var store = new DesktopHistoryStore(Path.Combine(root, "database"), "test");
        try
        {
            await store.Ready.WaitAsync(TimeSpan.FromSeconds(15));
            void Index(DesktopHistoryDatabase db, CatalogItem item) => db.IndexRecording(item);
            var video = RecordingCatalog.Inspect(new(game, "recordings", gameFolder));
            Require(video.Links.Single().OffsetMs == 1250, "full recording segment offsets");
            var source = new CatalogSource(id, "diagnostics", directory);
            var clips = RecordingCatalog.Inspect(source);
            Require(clips.Links.Count == 9 && clips.Links.Count(x => x.Owner == "alpha" && x.Event == "attempt/run/1") == 2,
                "link only verified run and receipt, refuse traversal, allow standalone clips");
            string fingerprint = RecordingCatalog.Stamp(source);
            await store.MaintainAsync(db => { Index(db, video); Index(db, clips); db.IndexRecording(clips, fingerprint); });
            Require(DesktopHistoryDatabase.CatalogStamps(store.FilePath)[id] == fingerprint
                && fingerprint.Length == 64, "incremental restart stores a fingerprint without a source path");
            var results = AsJson(DesktopHistoryDatabase.Recordings(store.FilePath, "diagnostics", "local", "frost", 12));
            Require(results.GetProperty("items").GetArrayLength() == 1 && !results.GetRawText().Contains(directory),
                "case insensitive bounded search without paths or duplicate recordings");
            using var reader = DesktopHistoryDatabase.Connect(store.FilePath, readOnly: true);
            object? Value(string query) => DesktopHistoryDatabase.Scalar(reader, query);
            Require(Value("SELECT count(*) FROM HistoryEvidence WHERE owner='alpha'") is 4L
                && Value("SELECT count(*) FROM HistoryEvidence WHERE owner='other'") is 0L, "evidence belongs to its owner");
            var first = AsJson(DesktopHistoryDatabase.Dataset(store.FilePath, "alpha", null, "uncertain", 0, 25));
            var samples = first.GetProperty("items");
            string manifest = first.GetProperty("manifest").GetString()!;
            var replay = AsJson(DesktopHistoryDatabase.Dataset(store.FilePath, "alpha", null, "uncertain", 0, 25, manifest));
            var second = AsJson(DesktopHistoryDatabase.Dataset(store.FilePath, "alpha", null, "uncertain", 1, 1, manifest));
            Require(first.GetRawText() == replay.GetRawText() &&
                second.GetProperty("items")[0].GetRawText() == samples[1].GetRawText()
                && samples.EnumerateArray().Select(s => s.GetProperty("sample").GetProperty("sampleId").GetString()).Distinct().Count() == 2,
                "manifest replay and pagination reproduce exact members without duplicate clips");
            Require(AsJson(DesktopHistoryDatabase.Dataset(store.FilePath, "other", null, null, 0, 10)).GetProperty("total").GetInt32() == 0
                && AsJson(DesktopHistoryDatabase.Dataset(store.FilePath, "alpha", null, "priority", 0, 10)).GetProperty("total").GetInt32() == 2,
                "priority sample and owner filters");
            Require(samples.GetArrayLength() == 2 && samples[0].GetProperty("split").GetString() == samples[1].GetProperty("split").GetString()
                && samples[0].GetProperty("sample").GetProperty("labelOrigin").GetString() == "observation"
                && samples[0].GetProperty("sample").GetProperty("prediction").GetString() == "predicted",
                "overlapping clips stay together and predictions remain separate");
            var moved = Directory.CreateDirectory(Path.Combine(root, "archive")).FullName;
            string target = Path.Combine(moved, "renamed");
            Directory.Move(directory, target);
            var job = new CatalogMove(id, "diagnostics", directory, target, "Moved", true, false, DateTimeOffset.UnixEpoch, "", []);
            var archived = RecordingCatalog.Inspect(source with { Move = job });
            await store.MaintainAsync(db => Index(db, archived));
            Require(Value("SELECT count(*) FROM HistoryEvidence WHERE availability='archived' AND owner='alpha'") is 4L
                && AsJson(DesktopHistoryDatabase.Dataset(store.FilePath, "alpha", null, "uncertain", 0, 25))
                    .GetProperty("items")[0].GetProperty("sample").GetProperty("revision").GetString() ==
                    samples[0].GetProperty("sample").GetProperty("revision").GetString(), "stable clip revisions across archive relocation");
            var disconnected = RecordingCatalog.Inspect(source with { Move = job with { Target = Path.Combine(root, "offline", "renamed") } });
            await store.MaintainAsync(db => Index(db, disconnected));
            Require(Value("SELECT count(*) FROM HistoryEvidence WHERE availability='offline' AND path IS NULL AND owner='alpha'") is 4L,
                "offline archive preserves links but removes open paths");
            var retry = AsJson(DesktopHistoryDatabase.Dataset(store.FilePath, "alpha", null, "uncertain", 0, 25, manifest));
            Require(retry.GetProperty("manifest").GetString() == manifest && retry.GetProperty("unavailable").GetInt32() == 2 &&
                retry.GetProperty("total").GetInt32() == 2 && retry.GetProperty("reason").GetString() == "restoreSourceAndRefresh",
                "missing sources preserve the pinned manifest and explain recovery");
            await store.MaintainAsync(db => Index(db, archived));
            var old = clips.Samples[0];
            var sameGame = old with { SourceGroup = "foreign", SampleId = "clip/other/standalone", RecordingId = "other", GameRecording = game };
            var linked = old with { SampleId = "clip/another/derived", RecordingId = "another", GameRecording = game };
            await store.MaintainAsync(db => { db.IndexTake([sameGame]); db.IndexTake([linked]); });
            var changed = AsJson(DesktopHistoryDatabase.Dataset(store.FilePath, "alpha", null, "uncertain", 0, 25, manifest));
            var combined = AsJson(DesktopHistoryDatabase.Dataset(store.FilePath, "alpha", null, "uncertain", 0, 25));
            Require(changed.GetProperty("reason").GetString() == "manifestChanged" &&
                combined.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("group").GetString()).Distinct().Count() == 1,
                "refuse a changed manifest and keep connected sources together across runs");
            var benchmark = new CatalogBenchmark("model-a", "hash-a", "Cpu", "test", "2026-12-29T10:00:00.000Z",
                "runtime", 1280, 720, 640, "resize", 10, 40, 5, 8, 9, 12, 4096, null, null, "isolatedInference", "fixture");
            await store.MaintainAsync(db => { db.IndexBenchmark(benchmark); db.IndexBenchmark(benchmark with { Model = "model-b", Hash = "hash-b", P95Ms = 10 }); });
            var bench = AsJson(DesktopHistoryDatabase.Benchmarks(store.FilePath, "Cpu", null)).GetProperty("items");
            Require(bench.GetArrayLength() == 2 && bench[0].GetProperty("p95Ms").GetDouble() == 8 &&
                bench[1].GetProperty("p95Ms").GetDouble() == 10, "two model records match benchmark inputs");
            var take = Directory.CreateDirectory(Path.Combine(root, "take-test")).FullName;
            File.WriteAllText(Path.Combine(take, "session.json"),
                """{"sessionId":"take-test","complete":true,"captureEvidence":{"controllerTraceFile":"controller-trace.json"},"frames":[{"file":"frames.bgra","captureTicks":10,"sequence":1},{"file":"frames.bgra","captureTicks":100,"sequence":12}]}""");
            File.WriteAllText(Path.Combine(take, "labels.json"),
                """{"sessionId":"take-test","split":"validation","shots":[{"startTicks":10,"endTicks":90,"reviewed":true,"playerIdentityConfirmed":true,"targetReleaseTicks":50}]}""");
            File.WriteAllBytes(Path.Combine(take, "frames.bgra"), [1, 2]);
            File.WriteAllText(Path.Combine(take, "controller-trace.json"), "{}");
            var reviewed = CatalogSample.FromTake(take).Single();
            Require(reviewed.LabelOrigin == "manual" && reviewed.Label == "50" && reviewed.Exclusion == "needsConversion",
                "reviewed labels retained while enriched evidence still requires conversion");
            await store.MaintainAsync(db => db.IndexTake([reviewed]));
            Require(AsJson(DesktopHistoryDatabase.Dataset(store.FilePath, null, "take-test", null, 0, 10))
                .GetProperty("items")[0].GetProperty("split").GetString() == "validation", "preserve reviewed training split");
            File.WriteAllText(Path.Combine(take, "labels.json"),
                """{"sessionId":"take-test","shots":[{"startTicks":10,"endTicks":90,"reviewed":true,"modelGenerated":true,"playerIdentityConfirmed":true,"targetReleaseTicks":50}]}""");
            var model = CatalogSample.FromTake(take).Single();
            Require(model.Label == null && model.LabelOrigin == "model" && model.Prediction == "50" && model.Revision != reviewed.Revision,
                "a model prediction cannot become manual ground truth");
            File.Delete(Path.Combine(take, "frames.bgra"));
            Require(CatalogSample.FromTake(take).Single().Exclusion == "missingFrames", "unavailable training input explicitly excluded");
            await store.MaintainAsync(db => db.ForgetRecording(game));
            Require(Value("SELECT count(*) FROM HistoryEvidence WHERE kind='gameRecording' AND path IS NULL AND availability='missing'") is 1L,
                "delete invalidates paths without deleting archive evidence");
        }
        finally { await store.StopAsync(); }
    }
}
