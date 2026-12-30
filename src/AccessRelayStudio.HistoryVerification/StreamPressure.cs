using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;
using AccessRelayStudio.Output;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;

// An accelerated mixed producer/SQLite test. This does not launch a player, acquire a device or send any input.
// It measures the local no-op channel and simulated frames only. It cannot qualify live Xbox or capture latency.
internal static class StreamPressure
{
    private sealed class Loopback : IXboxInputChannel
    {
        public bool IsOpen => true;
        public bool TrySend(ReadOnlySpan<byte> report) => report.Length is 15 or 38;
        public void Dispose() { }
    }

    internal static async Task Run(string scratch)
    {
        var ranked = XboxTransportStats.Handoff(100, 0, Enumerable.Range(1, 100).Reverse().Select(i => (double)i).ToArray());
        if (ranked is not { Samples: 100, MedianMs: 50, P95Ms: 95, P99Ms: 99 } ||
            XboxTransportStats.Handoff(0, 0, []) != null)
            throw new InvalidOperationException("Unexpected local handoff quantiles.");
        var buffer = new VisionPerformanceBuffer(1000, () => 1);
        for (int i = 1; i <= 100; i++)
            buffer.Record(new(i, i * 10, i * 10 + 2, i * 10 + 4, i % 5 == 0, 0, 0, 0, 0, 0, 0, false,
                SignalConfidence: i / 100d));
        var first = buffer.Snapshot(afterTicks: 1, throughTicks: 504);
        var second = buffer.Snapshot(afterTicks: 504, throughTicks: 1004);
        var empty = buffer.Snapshot(afterTicks: 1004, throughTicks: 2004);
        if (first is not { TotalFrames: 50, TotalDecisions: 10, ConfidenceSamples: 50, ConfidenceMedian: .25 } ||
            second is not { TotalFrames: 50, TotalDecisions: 10, ConfidenceSamples: 50, ConfidenceMedian: .75 } ||
            empty.TotalFrames != 0 || empty.FrameAge.P95Ms != null || empty.ConfidenceMedian != null ||
            buffer.Snapshot().TotalFrames != 100)
            throw new InvalidOperationException("Vision windows overlap or changed the live buffer.");
        Console.WriteLine("PASS non-overlapping vision snapshots, empty confidence and both peer handoff p95/p99");
        Console.WriteLine("SYNTHETIC accelerated, 216000 frames and fake local sends per arm. No GPU, network, recording or game.");
        // Warm the JIT and provider in a separate directory, then reverse the arm order on the second pair.
        await Arm(scratch, 0, true, 12);
        for (int pair = 1; pair <= 3; pair++)
        {
            await Arm(scratch, pair, pair % 2 == 0, 360);
            await Arm(scratch, pair, pair % 2 != 0, 360);
        }
    }

    private static async Task Arm(string scratch, int pair, bool on, int intervals)
    {
        var directory = Path.Combine(scratch, $"pressure-{pair}-{on}", "Data");
        var store = new DesktopHistoryStore(directory, "pressure", db =>
            DesktopHistoryDatabase.Execute(db, "PRAGMA wal_autocheckpoint=16;"));
        try
        {
            await store.Ready;
            var request = JsonSerializer.SerializeToElement(new { policy = new StreamRetention(on) }, JsonSerializerOptions.Web);
            if (on && JsonSerializer.SerializeToElement(await store.StreamCommandAsync("streamApply", request))
                    .GetProperty("state").GetString() != "badRequest")
                throw new InvalidOperationException("Telemetry enabled without diagnostic consent.");
            await store.DiagnosticConsentAsync(true);
            await store.StreamCommandAsync("streamApply", request);
            if (store.TelemetryEnabled != on) throw new InvalidOperationException("Wrong collection state.");
            var collector = new XboxStreamHistory(store, () => store.TelemetryEnabled, null);
            collector.Start(new());
            store.Sessions.Observe(new("pressure", 1, "synthetic", null, null, "test", null, null, null, ConnectionId: collector.ConnectionId));
            string session = store.Sessions.CurrentId ?? throw new InvalidOperationException("Missing session.");
            using var channel = new XboxStreamControllerOutput(new Loopback());
            using var process = Process.GetCurrentProcess();
            var frames = new VisionPerformanceBuffer();
            int total = intervals * 600, sample = 0, highWater = 0;
            var age = new double[total];
            var send = new double[total];
            var work = new double[total];
            var timing = new XboxStreamInterval(10, 60, 18, 20, 1, 3, 1200, 0, 0, 0, 0);
            var handoff = new ControllerHandoffStats(100, 0, 100, .002, .003) { P99Ms = .005 };
            long allocations = GC.GetTotalAllocatedBytes(true);
            var cpu = process.TotalProcessorTime;
            long began = Stopwatch.GetTimestamp(), lower = began;
            for (int n = 0; n < intervals; n++)
            {
                for (int i = 0; i < 600; i++, sample++)
                {
                    long captured = Stopwatch.GetTimestamp();
                    long sending = Stopwatch.GetTimestamp();
                    if (!channel.TryWrite(default)) throw new InvalidOperationException("Loopback rejected the report.");
                    long processing = Stopwatch.GetTimestamp();
                    send[sample] = Stopwatch.GetElapsedTime(sending, processing).TotalMilliseconds;
                    age[sample] = Stopwatch.GetElapsedTime(captured, processing).TotalMilliseconds;
                    long completed = Stopwatch.GetTimestamp();
                    if (!frames.Record(new(sample, captured, processing, completed, true, 0, 0, 0, 0, 0, 0, false, SignalConfidence: .85)))
                        throw new InvalidOperationException("Invalid synthetic frame.");
                    work[sample] = Stopwatch.GetElapsedTime(processing).TotalMilliseconds;
                }
                long upper = Stopwatch.GetTimestamp();
                if (on)
                {
                    var stats = new XboxTransportStats(upper, 20, 1, 3, 60, 1920, 1080, 5, 0, 0, 0, "synthetic")
                        { ControllerWrites = handoff };
                    collector.Sample(timing, stats, upper, reset: n == 2);
                    var reading = frames.Snapshot(afterTicks: lower, throughTicks: upper);
                    if (reading.TotalFrames != 600 || reading.TotalDecisions != 600) throw new InvalidOperationException("Lost synthetic frames.");
                    store.Offer(new HistoryEvent($"vision/{session}/{n}", "VisionMetrics", null, HistoryLane.Sample, 1,
                        reading.CapturedAtUtc, upper, null, session, "{}"u8.ToArray())
                        { DeferredPayload = VisionSummary.Create(session, n, upper, reading, 0, 0) });
                }
                lower = upper;
                highWater = Math.Max(highWater, store.Status.Backlog);
                // Pace the accelerated fixture between intervals only. No waits within a frame or send.
                if ((n + 1) % 30 == 0) await store.MaintainAsync(_ => { });
            }
            collector.Event("ended", reason: "userStopped");
            store.Sessions.End();
            await store.MaintainAsync(_ => { });
            double elapsed = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
            double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            long allocated = GC.GetTotalAllocatedBytes(true) - allocations;
            var status = store.Status;
            if (status is not { Backlog: 0, LostEvents: 0, DroppedSamples: 0, Rejected: 0, Conflicts: 0, FailedWrites: 0 })
                throw new InvalidOperationException($"Pressure status {status}");
            using (var db = DesktopHistoryDatabase.Connect(store.FilePath, true))
            {
                if ((long)DesktopHistoryDatabase.Scalar(db, "SELECT count(*) FROM TelemetryRows;")! != (on ? intervals * 2 + 2 : 0))
                    throw new InvalidOperationException("Synthetic observations missing.");
                if (on && DesktopHistoryDatabase.Scalar(db, """
                    SELECT count(*) FROM HistoryEvents WHERE tableName='StreamMetrics'
                      AND json_extract(fields,'$.quality')='counterReset' AND json_extract(fields,'$.lost') IS NULL
                      AND json_extract(CAST(payload AS TEXT),'$.handoffP99Ms')=.005;
                    """) is not 1L)
                    throw new InvalidOperationException("Counter reset misreported as loss or handoff tail missing.");
            }
            static string Ranks(double[] data)
            {
                Array.Sort(data);
                return $"{data[(int)Math.Ceiling(data.Length * .95) - 1]:F6}/{data[(int)Math.Ceiling(data.Length * .99) - 1]:F6}";
            }
            if (pair == 0)
            {
                await store.DiagnosticConsentAsync(false);
                using var db = DesktopHistoryDatabase.Connect(store.FilePath, true);
                if (store.TelemetryEnabled || DesktopHistoryDatabase.Scalar(db, "SELECT count(*) FROM TelemetryRows;") is not 0L)
                    throw new InvalidOperationException("Diagnostic consent revocation retained telemetry.");
                Console.WriteLine("PASS diagnostics gate and consent revocation, deferred payload, counter reset and p99 persisted");
                return;
            }
            Console.WriteLine($"pair={pair} enabled={on} p95/p99ms frameAge={Ranks(age)} processing={Ranks(work)} handoff={Ranks(send)} " +
                $"CPUms={cpuMs:F1} elapsedMs={elapsed:F1} allocatedMiB={allocated / 1048576d:F2} " +
                $"backlogPeakObserved={highWater} remaining={status.Backlog} dropped={status.DroppedSamples} lost={status.LostEvents}");
        }
        finally { await store.StopAsync(); }
    }
}
