using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;
using Microsoft.Data.Sqlite;

if (args.Length == 0) throw new ArgumentException("Supply the isolated Windows publish directory.");
string package = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    string file = Path.Combine(package, name.Name + ".dll");
    return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
};
if (args is [_, "--restore", var backup, var destination])
{
    RecoveryChecks.Restore(backup, destination);
    Console.WriteLine("Restored and verified a new offline history directory.");
    return;
}
if (args is [_, "--child", var mode, var directory])
{
    await Checks.Child(mode, directory);
    return;
}

var scratch = Directory.CreateTempSubdirectory("AccessRelay-history-");
try
{
    if (args is [_, "--streams", var data]) await StreamChecks.Run(scratch.FullName, Path.GetFullPath(data));
    else if (args is [_, "--telemetry"]) await TelemetryChecks.Run(scratch.FullName);
    else if (args is [_, "--policy"]) PolicyChecks.Run(scratch.FullName);
    else if (args is [_, "--recovery", var edgeData, var definition, .. var packs])
        await RecoveryChecks.Run(scratch.FullName, edgeData, definition, packs);
    else if (args is [_, "--catalog"]) await CatalogChecks.Run(scratch.FullName);
    else if (args is [_, "--catalog-replay", var pluginId, var tracePath, var mediaPath, var manifestPath])
        await CatalogChecks.Replay(scratch.FullName, pluginId, tracePath, mediaPath, manifestPath);
    else if (args is [_, "--scale", var input, var schema]) await ScaleChecks.Run(scratch.FullName, input, schema);
    else if (args is [_, "--import", var fixture, var declaration, var output, ..])
        await ImportChecks.Run(scratch.FullName, fixture, declaration, args.Length > 5 ? args[5] : null, output);
    else await Checks.Run(package, scratch.FullName);
}
finally
{
    await Checks.StopAll();
    scratch.Delete(recursive: true);
}

internal static class Checks
{
    private static int _count;
    private static readonly List<DesktopHistoryStore> Started = [];
    internal static Task StopAll() => Task.WhenAll(Started.Select(store => store.StopAsync()));
    private static string Db(string root) => Path.Combine(root, "AccessRelay.db");
    private static void Check(bool result, string name)
    {
        if (!result) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS {++_count} {name}");
    }

    private static object? Sql(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static object? Read(string root, string sql)
    {
        using var db = DesktopHistoryDatabase.Connect(Db(root), true);
        return Sql(db, sql);
    }

    private static async Task Until(Func<bool> test)
    {
        var elapsed = Stopwatch.StartNew();
        while (!test())
        {
            if (elapsed.Elapsed.TotalSeconds > 10) throw new TimeoutException("History worker did not respond.");
            await Task.Delay(10);
        }
    }

    private static async Task<DesktopHistoryStore> Start(string root, Action<SqliteConnection>? configure = null)
    {
        var store = new DesktopHistoryStore(root, "test", configure);
        Started.Add(store);
        await store.Ready.WaitAsync(TimeSpan.FromSeconds(10));
        return store;
    }

    private static HistoryEvent Event(string id, HistoryLane lane = HistoryLane.Keep, string body = "{}") =>
        new(id, lane == HistoryLane.Keep ? "changes" : "metrics", null, lane, 1,
            DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), null, null, Encoding.UTF8.GetBytes(body));

    private static async Task RunChild(string package, string mode, string directory)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet")
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (string arg in new[] { package, "--child", mode, directory }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Check(child.ExitCode == 0, $"child process {mode} returned {child.ExitCode}");
    }

    internal static async Task Child(string mode, string root)
    {
        if (mode == "migrate")
        {
            using var connection = DesktopHistoryDatabase.Connect(Db(root), false);
            Sql(connection, "PRAGMA journal_mode=WAL;");
            using var tx = connection.BeginTransaction(deferred: false);
            DesktopHistoryDatabase.Migrate(connection, tx);
            Environment.Exit(0); // Interrupt real DDL before COMMIT. Bypass all finally blocks.
        }
        var store = await Start(root);
        if (mode == "second")
        {
            if (store.Status.Reason != "locked" || store.Offer(Event("collision")) != HistoryOffer.Unavailable)
                throw new InvalidOperationException(store.Status.ToString());
            await store.StopAsync();
            return;
        }
        if (mode != "abrupt" || store.Offer(Event("ack")) != HistoryOffer.Queued) throw new InvalidOperationException();
        await Until(() => store.Status.Sequence == 1);
        using var blocker = DesktopHistoryDatabase.Connect(Db(root), false);
        using var locked = blocker.BeginTransaction(deferred: false);
        if (store.Offer(Event("in-memory")) != HistoryOffer.Queued) throw new InvalidOperationException();
        Environment.Exit(0);
    }

    private sealed class Example : IHistoryPlugin
    {
        public HistorySchema History => new(3, [
            new HistoryTable("state", []) { Discard = ["privateKey"] },
            new HistoryTable("attempts", []) { Role = HistoryRole.Attempt },
            new HistoryTable("reviews", []) { Role = HistoryRole.Review }
        ]);
    }

    internal static async Task Run(string package, string scratch)
    {
        string root = Path.Combine(scratch, "fresh");
        bool configured = false;
        var store = await Start(root, db => configured = Sql(db, "PRAGMA foreign_keys;") is 1L
            && Sql(db, "PRAGMA synchronous;") is 2L && Sql(db, "PRAGMA journal_mode;") is "wal");
        Check(store.Status.State == "ready" && configured, $"fresh WAL, FULL and writer foreign keys ({store.Status.Reason ?? "ready"})");
        using (var process = Process.GetCurrentProcess())
        {
            var native = process.Modules.Cast<ProcessModule>().Single(m => string.Equals(m.ModuleName, "e_sqlite3.dll", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"SQLite native path {native.FileName}, expected package {package}");
            Check(new[] { native.FileName, typeof(SqliteConnection).Assembly.Location, typeof(DesktopHistoryStore).Assembly.Location,
                    typeof(IHistoryPlugin).Assembly.Location }.All(file => string.Equals(Path.GetDirectoryName(file),
                    Path.TrimEndingDirectorySeparator(package), StringComparison.OrdinalIgnoreCase)),
                $"published Studio, Engine, provider and native SQLite {Read(root, "SELECT sqlite_version();")}");
        }
        Check(Read(root, "PRAGMA user_version;") is long version && version == DesktopHistoryDatabase.Version && Read(root, "PRAGMA query_only;") is 1L
            && Read(root, "PRAGMA foreign_keys;") is 1L, "schema version and read-only connection settings");
        await RunChild(package, "second", root);

        var message = new PluginHistoryEvent("state", "k", DateTimeOffset.UtcNow,
            """{"x":{"rawText":"hidden","privateKey":4,"y":2},"a":1}"""u8.ToArray()) { CaptureTicks = 123 };
        Check(GamePackManifest.MaximumRuntimeContract >= 34
            && new GamePluginContext("", null).History.Offer(message) == HistoryOffer.Unavailable, "old plugin and disabled context");
        var channel = new PluginHistoryChannel(store, "verified-owner", () => "run", store.Sessions);
        channel.SetActive(true);
        Check(channel.Offer(message) == HistoryOffer.Unavailable, "no schema fallback");
        channel.Bind(new Example());
        channel.SetActive(true);
        Check(channel.Offer(message with { Table = "attempts" }) == HistoryOffer.Rejected
            && channel.Offer(message with { Table = "reviews" }) == HistoryOffer.Rejected
            && channel.Offer(message with { Table = "other" }) == HistoryOffer.Rejected, "reject host and unknown tables");
        Check(channel.Offer(message) == HistoryOffer.Queued && channel.Offer(message with
            { Payload = """{"a":1.0,"x":{"y":2}}"""u8.ToArray() }) == HistoryOffer.Queued &&
            channel.Offer(message with { Payload = "{}"u8.ToArray() }) == HistoryOffer.Queued, "plugin offers");
        channel.SetActive(false);
        Check(channel.Offer(message) == HistoryOffer.Unavailable, "retired channel");
        await Until(() => store.Status.Backlog == 0);
        var payload = await DesktopHistoryDatabase.ReadPayloadAsync(Db(root), "verified-owner", "event/run/k", default);
        Check(Encoding.UTF8.GetString(payload!) == """{"a":1,"x":{"y":2}}"""
            && await DesktopHistoryDatabase.ReadPayloadAsync(Db(root), "other", "event/run/k", default) == null
            && Read(root, "SELECT payloadVersion FROM HistoryEvents WHERE ticks=123 AND clockId IS NOT NULL;") is 3L,
            "redaction, trusted owner, schema version and clock");
        Check(store.Status is { Sequence: 1, Conflicts: 1 }, "first row retained, duplicate ignored, conflicting retry counted");
        Check(store.Offer(Event("max", body: "{}".PadLeft(65536))) == HistoryOffer.Queued
            && store.Offer(Event("oversize", body: "{}".PadLeft(65537))) == HistoryOffer.Rejected, "payload limit");
        store.Offer(Event("bad", body: "{"));
        store.Offer(Event("last"));
        await store.StopAsync();
        Check(store.Status is { Sequence: 3, Rejected: 5, LostEvents: 1, Backlog: 0 }
            && Read(root, "SELECT count(*) FROM HistoryRun;") is 0L
            && store.Offer(Event("after")) == HistoryOffer.Unavailable, "invalid JSON counted, valid events drain before clean stop");

        string interrupted = Directory.CreateDirectory(Path.Combine(scratch, "migration")).FullName;
        await RunChild(package, "migrate", interrupted);
        Check(Read(interrupted, "PRAGMA user_version;") is 0L
            && Read(interrupted, "SELECT count(*) FROM sqlite_schema;") is 0L, "interrupted upgrade rolled back entirely");
        store = await Start(interrupted);
        Check(store.Status.State == "ready" && Read(interrupted, "PRAGMA integrity_check;") is "ok", "restart completes migration");
        await store.StopAsync();
        using (var db = DesktopHistoryDatabase.Connect(Db(interrupted), false))
            Sql(db, "PRAGMA user_version=999;");
        var future = File.ReadAllBytes(Db(interrupted));
        store = await Start(interrupted);
        Check(store.Status.Reason == "newerStore" && File.ReadAllBytes(Db(interrupted)).SequenceEqual(future),
            "future database refused byte-for-byte unchanged");
        await store.StopAsync();

        File.SetAttributes(Db(root), FileAttributes.ReadOnly);
        try
        {
            store = await Start(root);
            Check(store.Status is { State: "unavailable", FailedWrites: > 0 }
                && store.Offer(Event("readonly")) == HistoryOffer.Unavailable, "read-only store fails independently");
            await store.StopAsync();
        }
        finally { File.SetAttributes(Db(root), FileAttributes.Normal); }

        await Sessions(Path.Combine(scratch, "sessions"), message);
        await Pressure(Path.Combine(scratch, "pressure"));
        await ExhaustRetries(Path.Combine(scratch, "permanent-lock"));
        await Recover(Path.Combine(scratch, "locked"), full: false);
        await PendingSession(Path.Combine(scratch, "pending-session"));
        await Recover(Path.Combine(scratch, "full"), full: true);
        await FailedJournal(Path.Combine(scratch, "no-journal"));
        var crash = Path.Combine(scratch, "crash");
        await RunChild(package, "abrupt", crash);
        store = await Start(crash);
        Check(store.Status is { Sequence: 1, Gaps: 1 } && Read(crash, "SELECT eventId FROM HistoryEvents;") is "ack"
            && Read(crash, "SELECT count(*) FROM HistoryGaps WHERE reason='interrupted' AND lostEvents IS NULL;") is 1L,
            "crash retained committed event and recorded unknown uncommitted gap");
        await store.StopAsync();
        Console.WriteLine($"SUCCESS {_count} history checks.");
    }

    private static async Task Sessions(string root, PluginHistoryEvent message)
    {
        var store = await Start(root);
        var channel = new PluginHistoryChannel(store, "owner", () => "abc", store.Sessions);
        channel.Bind(new Example());
        channel.SetActive(true);
        var first = new HistoryContext("abc", 1, "test", "owner", "1.0", "test", "p", "r", "key");
        store.Sessions.Observe(first);
        store.Sessions.Observe(first);
        Check(store.Sessions.For("other", "abc") == null && store.Sessions.For("owner", "stale") == null
            && channel.Offer(message) == HistoryOffer.Queued, "only matching owner and run get a session");
        store.Sessions.Observe(first with { Generation = 2 });
        store.Sessions.Observe(first with { ModeKey = "mode" });
        store.Sessions.Observe(first);
        store.Sessions.End();
        store.Offer(Event("bad-reference") with { SessionId = "absent" });
        store.Offer(Event("after-bad-reference"));
        await store.StopAsync();
        Check(Read(root, "SELECT sessionId FROM HistoryEvents WHERE owner='owner';") is "session/abc/1"
            && Read(root, "SELECT count(*) FROM Sessions WHERE endReason='contextChanged';") is 3L
            && Read(root, "SELECT sessionId FROM Sessions WHERE endReason='stopped';") is "session/abc/4",
            "context change, generation, unclassified mode and returning to the same profile create distinct sessions");
        Check(store.Status is { LostEvents: 1, Rejected: 1, FailedWrites: 0, Backlog: 0 }
            && Read(root, "SELECT count(*) FROM HistoryEvents WHERE eventId='after-bad-reference';") is 1L
            && Read(root, "SELECT sum(lostEvents) FROM HistoryGaps;") is 1L,
            "orphan counted once without blocking a subsequent valid event");
    }

    private static async Task PendingSession(string root)
    {
        var store = await Start(root);
        using var db = DesktopHistoryDatabase.Connect(Db(root), false);
        using var tx = db.BeginTransaction(deferred: false);
        store.Sessions.Observe(new("abc", 2, null, "owner", "1.0", "test", "p", "rev", null));
        var id = store.Sessions.For("owner", "abc");
        store.Offer(Event("review") with { SessionId = id });
        await store.StopAsync();
        tx.Rollback();
        store = await Start(root);
        Check(store.Status is { Sequence: 2, RecoveryPending: false }
            && Read(root, "SELECT sessionId FROM Sessions WHERE endedUtc IS NULL AND endReason='interrupted' AND profileRevision='rev';") is "session/abc/1"
            && Read(root, "SELECT sessionId FROM HistoryEvents WHERE eventId='review';") is "session/abc/1",
            "pending session and event replay together, interrupted end time stays unknown");
        await store.StopAsync();
    }

    private static async Task FailedJournal(string root)
    {
        var store = await Start(root, db => Sql(db, "PRAGMA max_page_count=1;"));
        using (var blocked = File.Open(Db(root) + ".pending.tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            store.Offer(Event("no-space", body: "{\"a\":\"" + new string('x', 45000) + "\"}"));
            await Until(() => store.Status.LostEvents == 1);
            await store.StopAsync();
            Check(store.Status is { FailedWrites: 2, LostEvents: 1, Backlog: 0, RecoveryPending: true },
                "unwritable journal surfaces unrecoverable loss");
        }
        store = await Start(root);
        Check(store.Status is { Gaps: 1, Sequence: 0, State: "ready" }, "unclean marker reports gap even without journal space");
        await store.StopAsync();
    }

    private static async Task Pressure(string root)
    {
        var store = await Start(root);
        using var db = DesktopHistoryDatabase.Connect(Db(root), false);
        using var tx = db.BeginTransaction(deferred: false);
        store.Offer(Event("held"));
        await Until(() => store.Status.Retries == 1);
        Check(Read(root, "SELECT count(*) FROM HistoryEvents;") is 0L, "WAL reader sees only committed data under contention");
        var sample = Event("interval", HistoryLane.Sample);
        var keep = Event("held-back");
        int overflow = 0, dropped = 0;
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 5000; i++)
        {
            if (store.Offer(sample) == HistoryOffer.SampleDropped) dropped++;
            if (store.Offer(keep with { Id = $"attempt/{i}" }) == HistoryOffer.Overflow) overflow++;
        }
        watch.Stop();
        var status = store.Status;
        Check(status is { Backlog: 385, Sequence: 0 } && overflow == 4744 && dropped == 4872
            && status.LostEvents == overflow && status.DroppedSamples == dropped,
            $"10,000 offers in {watch.Elapsed.TotalMilliseconds:F2} ms with lock held, bounded independent lanes");
        VisionVerification.Run();
        Check(store.Status is { Sequence: 0, Backlog: 385, State: "ready" },
            "controller deadlines, cancellation and release verification ran with both lanes saturated");
        tx.Rollback();
        await Until(() => store.Status.Backlog == 0);
        await store.StopAsync();
        Check(store.Status is { FailedWrites: > 0, Retries: > 0, RecoveryPending: false, DroppedSamples: 4998 }
            && Read(root, "SELECT sequence FROM HistoryEvents WHERE eventId='interval';") is 258L,
            "retry succeeded, keep before samples, repeated counters coalesced");
        Check(Read(root, "SELECT sum(lostEvents) FROM HistoryGaps;") is 4744L
            && Read(root, "SELECT sum(droppedSamples) FROM HistoryGaps;") is 4998L, "persistent gaps match counters");
    }

    private static async Task ExhaustRetries(string root)
    {
        var store = await Start(root);
        using var db = DesktopHistoryDatabase.Connect(Db(root), false);
        using var tx = db.BeginTransaction(deferred: false);
        store.Offer(Event("persistent"));
        await Until(() => store.Status.State == "unavailable");
        await store.StopAsync();
        Check(store.Status is { Reason: "locked", FailedWrites: 3, Retries: 2, RecoveryPending: true }
            && store.Offer(Event("disabled")) == HistoryOffer.Unavailable, "persistent lock stops after two retries");
        tx.Rollback();
        store = await Start(root);
        Check(store.Status is { Sequence: 1, Backlog: 0, RecoveryPending: false }, "restart after exhausted retries");
        await store.StopAsync();
    }

    private static async Task Recover(string root, bool full)
    {
        // Lower only this SQLite connection's page limit. Never fill the user's drive.
        var store = await Start(root, full ? db => Sql(db, "PRAGMA max_page_count=1;") : null);
        using var gate = full ? null : DesktopHistoryDatabase.Connect(Db(root), false);
        using var tx = gate?.BeginTransaction(deferred: false);
        var row = Event("recover", body: "{\"rawText\":\"forbidden\",\"value\":\"" + new string('x', 42000) + "\"}");
        Check(store.Offer(row) == HistoryOffer.Queued, "admission before write failure");
        if (full) await Until(() => store.Status.FailedWrites > 0);
        var elapsed = Stopwatch.StartNew();
        await store.StopAsync();
        elapsed.Stop();
        string reason = full ? "diskFull" : "locked";
        var pending = Db(root) + ".pending";
        Check(store.Status is { RecoveryPending: true, Backlog: 1, Sequence: 0, FailedWrites: > 0 }
            && store.Status.Reason == reason && File.Exists(pending) && elapsed.Elapsed.TotalSeconds <= 2,
            $"{reason} visible, pending batch retained, stop {elapsed.Elapsed.TotalMilliseconds:F0} ms");
        tx?.Rollback();
        var bytes = File.ReadAllBytes(pending);
        store = await Start(root);
        Check(store.Status is { State: "ready", RecoveryPending: false, Sequence: 1, Backlog: 0 }
            && !File.Exists(pending) && Read(root, "SELECT instr(CAST(payload AS TEXT),'forbidden') FROM HistoryEvents;") is 0L,
            $"{reason} replay restored redacted event");
        await store.StopAsync();
        File.WriteAllBytes(pending, bytes); // Crash immediately after commit but before journal removal.
        store = await Start(root);
        Check(store.Status is { Sequence: 1, Conflicts: 0 } && Read(root, "PRAGMA integrity_check;") is "ok"
            && Read(root, "PRAGMA foreign_key_check;") is null, "repeated replay idempotent, referential integrity intact");
        await store.StopAsync();
    }
}
