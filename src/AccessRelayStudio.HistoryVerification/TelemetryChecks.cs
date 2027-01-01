using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;
using AccessRelayStudio.Diagnostics;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

// Runs against the staged assemblies. No Studio window, capture, plugin DLL or device.
internal static class TelemetryChecks
{
    private sealed class Schema : IHistoryPlugin
    {
        public HistorySchema History => new(1, [new HistoryTable("points", [])]);
    }

    private static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
    }

    private static void Headers()
    {
        const int capacity = 262144;
        var policy = new EngineHistoryHeader { Generation = 41, Epoch = 9, Kind = 4, Token = 1, Captured = 12, At = 15, Bytes = 1024 };
        Require(Marshal.SizeOf<EngineHistoryHeader>() == 80 && policy.Valid(41, capacity)
            && (policy with { Kind = 1, Flags = HistoryDisposition.Tempo, Bytes = capacity }).Valid(41, capacity)
            && (policy with { Kind = 2 }).Valid(41, capacity)
            && new EngineHistoryHeader { Generation = 41 }.Valid(41, capacity), "Unexpected native history layout.");
        EngineHistoryHeader[] invalid =
        [
            policy with { Generation = 42 }, policy with { Kind = 3 }, policy with { Kind = 0 },
            policy with { Bytes = 1025 }, policy with { Bytes = 0 }, policy with { Token = 0 },
            policy with { Captured = 16 }, policy with { Captured = 0 }, policy with { Reserved = 1 },
            policy with { Flags = HistoryDisposition.Review }, policy with { Kind = 1, Flags = (HistoryDisposition)32 },
            policy with { Kind = 1, Bytes = capacity + 1 }, policy with { Kind = 2, Flags = HistoryDisposition.Session },
            policy with { Lost = ulong.MaxValue }
        ];
        Require(invalid.All(h => !h.Valid(41, capacity)), "A stale, reserved or malformed history header passed.");
        var loss = new RustEngineSession.HistoryLoss();
        loss.Observe(17);
        loss.Reject();
        loss.Observe(17); // first read by a replacement capture on this controller
        loss.Observe(23);
        Require(loss.Total == 24 && new RustEngineSession.HistoryLoss().Total == 0, "Loss crossed controller generations or was counted twice.");
        Console.WriteLine("PASS history ABI, malformed documents and controller-scoped loss accounting");
    }

    internal static async Task Run(string scratch)
    {
        Headers();
        var data = Path.Combine(scratch, "telemetry", "Data");
        var reports = new DiagnosticStore(Path.Combine(scratch, "telemetry", "Diagnostics"));
        var store = new DesktopHistoryStore(data, "synthetic");
        var timeout = TimeSpan.FromSeconds(10);
        var optIn = JsonSerializer.SerializeToElement(new { policy = new StreamRetention(true) }, JsonSerializerOptions.Web);
        try
        {
            await store.Ready.WaitAsync(timeout);
            Require(store.Status.State == "ready" && !store.TelemetryEnabled, "Expected an empty opt-in history store.");
            reports.Enable(true);
            await store.DiagnosticConsentAsync(true);
            await store.StreamCommandAsync("streamApply", optIn);
            Require(store.TelemetryEnabled, "The explicit telemetry opt-in was not accepted.");

            var previous = DesktopVisionService.BeginStreamHistory(store, null);
            int initial = store.TelemetryGeneration;
            using var resume = new ManualResetEventSlim();
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task blocked = store.MaintainAsync(_ =>
            {
                paused.SetResult();
                if (!resume.Wait(timeout)) throw new TimeoutException("An offer waited on the history writer.");
            });
            Task revoke;
            Task<object> oldApply;
            string first, second;
            var timing = new XboxStreamInterval(10, 60, 18, 20, 1, 3, 1200, 0, 0, 0, 0);
            void Sample(XboxStreamHistory stream)
            {
                long ticks = Stopwatch.GetTimestamp();
                stream.Sample(timing, new(ticks, 20, 1, 3, 60, 1920, 1080, 5, 0, 0, 0, "synthetic"), ticks, false);
            }
            try
            {
                await paused.Task.WaitAsync(timeout);
                previous.Start(new());
                string connection = previous.ConnectionId ?? throw new InvalidOperationException("No stream connection.");
                string run = "first";
                var channel = new PluginHistoryChannel(store, "test", () => run, store.Sessions);
                channel.Bind(new Schema());
                channel.SetActive(true);
                string Emit(long generation, long captured)
                {
                    store.Sessions.Observe(new(run, generation, "synthetic", "test", "1", "host",
                        null, null, null, ConnectionId: connection));
                    var item = new PluginHistoryEvent("points", "same-key", DateTimeOffset.UtcNow,
                        """{"score":9,"rawText":"omit"}"""u8.ToArray()) { CaptureTicks = captured };
                    Require(channel.Offer(item) == HistoryOffer.Queued, "The plugin event was rejected.");
                    return store.Sessions.CurrentId ?? throw new InvalidOperationException("No session.");
                }
                first = Emit(41, 701);
                run = "second";
                second = Emit(42, 902);
                store.Sessions.End();
                channel.SetActive(false);
                Require(first != second && channel.Offer(new("points", "retired", DateTimeOffset.UtcNow, "{}"u8.ToArray()))
                    == HistoryOffer.Unavailable, "The inactive channel remained writable.");
                for (int i = 0; i < 144; i++) Sample(previous);
                // One connect event, two sessions, two plugin events, one end and 128 retained samples.
                Require(store.Status is { Backlog: 134, DroppedSamples: 16, LostEvents: 0 },
                    "Slow writer did not preserve independent bounded lanes.");
                oldApply = store.StreamCommandAsync("streamApply", optIn);
                reports.Enable(false);
                revoke = store.DiagnosticConsentAsync(false);
                Require(!store.TelemetryEnabled && initial != store.TelemetryGeneration && previous.ConnectionId == null,
                    "Consent must stop producers even before the writer resumes.");
                reports.Enable(true);
                await store.DiagnosticConsentAsync(true);
                Require(!store.TelemetryEnabled, "A quick diagnostics toggle revived telemetry while the purge was pending.");
                previous.Event("ended", reason: "userStopped");
                Sample(previous);
                Require(store.Status is { Backlog: 134, DroppedSamples: 16 }, "Post-revocation telemetry entered a blocked queue.");
            }
            finally
            {
                resume.Set();
                await blocked.WaitAsync(timeout);
            }
            await revoke.WaitAsync(timeout);
            Require(JsonSerializer.SerializeToElement(await oldApply.WaitAsync(timeout)).GetProperty("state").GetString() == "badRequest",
                "A queued policy from the revoked generation was applied.");
            await store.MaintainAsync(_ => { }).WaitAsync(timeout);
            Require(store.Status is { Backlog: 0, Rejected: 0, FailedWrites: 0, LostEvents: 0, DroppedSamples: 16, Conflicts: 0 },
                "The writer failed to drain after consent was withdrawn.");
            using (var db = DesktopHistoryDatabase.Connect(store.FilePath, true))
            {
                Require(DesktopHistoryDatabase.Scalar(db, "SELECT count(*) FROM TelemetryRows;") is 0L
                    && DesktopHistoryDatabase.Scalar(db, "SELECT count(*) FROM Connections;") is 0L
                    && DesktopHistoryDatabase.Scalar(db, "SELECT sum(droppedSamples) FROM HistoryGaps;") is 16L,
                    "Revocation left stream data behind or erased loss counters.");
                foreach (var (id, ticks, generation) in new[] { (first, 701, 41), (second, 902, 42) })
                    Require(DesktopHistoryDatabase.Scalar(db, """
                        SELECT count(*) FROM HistoryEvents h JOIN Sessions s USING(sessionId)
                        WHERE h.owner='test' AND h.tableName='points' AND h.sessionId=$id
                          AND h.ticks=$ticks AND h.clockId=s.clockId AND s.sessionGeneration=$generation
                          AND s.connectionId IS NULL AND json_extract(CAST(h.payload AS TEXT),'$.rawText') IS NULL
                          AND json_extract(CAST(h.payload AS TEXT),'$.score')=9;
                        """, null, ("$id", id), ("$ticks", ticks), ("$generation", generation)) is 1L,
                        "Delayed plugin event changed session, capture time or redaction.");
                Require(DesktopHistoryDatabase.Scalar(db, "PRAGMA foreign_key_check;") == null,
                    "Revoking stream consent left a dangling session reference.");
            }
            Console.WriteLine("PASS blocked writer, bounded sample loss, immediate revocation, queued data removal and plugin session isolation");

            Require(!store.TelemetryEnabled, "Re-enabling diagnostics silently re-enabled telemetry.");
            await store.StreamCommandAsync("streamApply", optIn);
            previous.Start(new());
            Sample(previous);
            previous.Event("ended");
            Require(store.TelemetryEnabled && previous.ConnectionId == null, "Re-enabling consent revived an expired stream generation.");
            var replacement = DesktopVisionService.BeginStreamHistory(store, null);
            replacement.Start(new());
            Require(replacement.ConnectionId != null, "A new connection was refused after renewed consent.");
            await store.MaintainAsync(_ => { }).WaitAsync(timeout);
            Require(store.Status is { Backlog: 0, DroppedSamples: 16, LostEvents: 0 }, "Unexpected telemetry after reconnect.");
            using (var db = DesktopHistoryDatabase.Connect(store.FilePath, true))
                Require(DesktopHistoryDatabase.Scalar(db, "SELECT count(*) FROM TelemetryRows;") is 1L &&
                    DesktopHistoryDatabase.Scalar(db, "SELECT connectionId FROM Connections;") as string == replacement.ConnectionId,
                    "Only the replacement connection should remain.");
            Console.WriteLine("PASS renewed consent requires a new collector and explicit telemetry opt-in");
        }
        finally { await store.StopAsync(); }

        // Pause the next owner before it loads the saved policy. A revoke is
        // durable even if the reports switch is immediately turned back on.
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var starting = new DesktopHistoryStore(data, "synthetic", _ =>
        {
            opening.SetResult();
            if (!release.Wait(timeout)) throw new TimeoutException("Consent waited on a blocked startup.");
        });
        try
        {
            Task revoke;
            Task<object> oldApply;
            try
            {
                await opening.Task.WaitAsync(timeout);
                oldApply = starting.StreamCommandAsync("streamApply", optIn);
                reports.Enable(false);
                revoke = starting.DiagnosticConsentAsync(false);
                reports.Enable(true);
                await starting.DiagnosticConsentAsync(true);
            }
            finally { release.Set(); }
            await starting.Ready.WaitAsync(timeout);
            await revoke.WaitAsync(timeout);
            Require(JsonSerializer.SerializeToElement(await oldApply.WaitAsync(timeout)).GetProperty("state").GetString() == "badRequest",
                "An apply waiting on startup outlived revoked consent.");
            Require(starting.Status.State == "ready" && !starting.TelemetryEnabled, "Revocation during startup restored the old policy.");
        }
        finally { await starting.StopAsync(); }

        var reopened = new DesktopHistoryStore(data, "synthetic");
        try
        {
            await reopened.Ready.WaitAsync(timeout);
            using var db = DesktopHistoryDatabase.Connect(reopened.FilePath, true);
            Require(reopened.Status.State == "ready" && reports.Read().Enabled && !reopened.TelemetryEnabled
                && DesktopHistoryDatabase.Scalar(db, "SELECT json_extract(config,'$.Enabled') FROM StreamPolicy WHERE id=1;") is 0L
                && DesktopHistoryDatabase.Scalar(db, "SELECT count(*) FROM TelemetryRows;") is 0L
                && DesktopHistoryDatabase.Scalar(db, "SELECT count(*) FROM HistoryEvents WHERE owner='test';") is 2L,
                "Reopening restored revoked telemetry or removed independent plugin history.");
            Console.WriteLine("PASS diagnostics opt-in and stream opt-out survive separate store lifetimes");
        }
        finally { await reopened.StopAsync(); }
    }
}
