using System.Collections.Immutable;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;

internal static class ColabRuntimeVerification
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan span) => _ticks += span.Ticks;
    }

    private sealed class Runtime(Clock clock, Guid account) : IColabRuntime, IColabWorker
    {
        internal Guid User = account;
        internal decimal Balance = 10, Rate = 2;
        internal int Allocations, Stops, Runs;
        internal bool Offline, FailStop, Stale, Hang, EmptyListing;
        internal ColabDevice Device = new(ColabAccelerator.T4, 12000);
        internal List<ColabAssignment> Sessions = [new("personal", "unrelated", "L4")];
        internal TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Guid> IdentityAsync(CancellationToken token) =>
            Offline ? throw new IOException() : Task.FromResult(User);
        public Task<ColabAccountUsage> UsageAsync(CancellationToken token) =>
            Task.FromResult(new ColabAccountUsage(Balance, Rate, Sessions.Count,
                clock.GetUtcNow().AddMinutes(Stale ? -2 : 0)));
        public Task<ColabAssignment[]> SessionsAsync(CancellationToken token) =>
            Task.FromResult(EmptyListing ? Array.Empty<ColabAssignment>() : Sessions.ToArray());
        public Task AllocateAsync(Guid id, ColabAccelerator accelerator, CancellationToken token)
        {
            Allocations++;
            Sessions.Add(new(ColabCli.Name(id), id.ToString("N"), accelerator.ToString()));
            return Task.CompletedTask;
        }
        public Task<ColabDevice> ProbeAsync(Guid id, CancellationToken token) => Task.FromResult(Device);
        public Task StopAsync(Guid id, CancellationToken token)
        {
            Stops++;
            if (FailStop) throw new IOException();
            Sessions.RemoveAll(s => s.Name == ColabCli.Name(id));
            return Task.CompletedTask;
        }
        public bool Approved(ColabJob job, ColabDevice device) => true;
        public async Task<ImmutableArray<ColabArtifact>> RunAsync(ColabJob job, string name,
            Action<int, decimal> report, CancellationToken token)
        {
            Runs++;
            Started.TrySetResult(true);
            if (Hang) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            report(75, .01m);
            return [new(Guid.NewGuid(), ColabArtifactKind.Response, 10, new string('a', 64))];
        }
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Colab runtime: " + reason);
    }

    internal static async Task RunAsync(string root, JsonElement data, ColabJob example, ColabPolicy policy)
    {
        ColabTransportVerification.Run(data);
        var clock = new Clock();
        var account = Guid.NewGuid();
        var id = Guid.NewGuid();
        var start = new ColabStartRequest(ColabAccelerator.T4, new(3, TimeSpan.FromMinutes(10)), 1);
        foreach (var fixture in data.GetProperty("cases").EnumerateArray())
        {
            if (fixture.GetProperty("command").GetString() != "usage") continue;
            string expected = fixture.GetProperty("expected").GetString()!;
            try
            {
                var usage = ColabCli.ParseUsage(fixture.GetProperty("stdout").GetString()!, clock.GetUtcNow());
                Check(expected == (usage.Balance == 0 ? "InsufficientUnits" : "ValidAccountUsage"), "usage parsing");
            }
            catch (ColabException e) when (expected == "UsageUnknown" && e.Reason == ColabFailure.UsageUnknown) { }
        }
        Check(ColabCli.ParseSessions("[colab] No active sessions found on server.").Length == 0, "empty list");
        Check(ColabCli.ParseSessions("[?] personal | Hardware: L4 | Shape: Standard | Variant: GPU\n" +
            "[ar-test] owned | Hardware: T4 | Shape: Standard | Variant: GPU").Length == 2, "session list");
        foreach (var command in Enum.GetValues<ColabCli.Command>())
        {
            var args = ColabCli.Arguments(command, id, start.Accelerator);
            Check(args[0] is "version" or "whoami" or "sessions" or "usage" or "new" or "exec" or "stop", "CLI allowlist");
            if (args[0] is "exec" or "stop" or "new")
                Check(args[1] == "--session" && args[2] == ColabCli.Name(id) && !args.Contains("--all"), "named operation");
        }

        var runtime = new Runtime(clock, account);
        ColabSessionManager Open(string subdir, int idle = 0) => new(runtime,
            new ColabLedger(Path.Combine(root, subdir)), new(account, 6, true, 4096, TimeSpan.FromSeconds(idle)),
            policy, runtime, clock);
        await using (var manager = Open("limits"))
        {
            runtime.Balance = 0;
            Check((await manager.StartAsync(start)).Failure == ColabFailure.InsufficientUnits, "zero balance");
            runtime.Balance = 3;
            Check((await manager.StartAsync(start)).Failure == ColabFailure.InsufficientUnits, "reserve");
            runtime.Balance = 10;
            runtime.Stale = true;
            Check((await manager.StartAsync(start)).Failure == ColabFailure.UsageUnknown, "stale usage");
            runtime.Stale = false;
            Check(runtime.Allocations == 0, "preflight");
            runtime.Device = new(ColabAccelerator.L4, 9000);
            Check((await manager.StartAsync(start)).Failure == ColabFailure.AcceleratorUnavailable, "silent upgrade");
            runtime.Device = new(ColabAccelerator.T4, 1024);
            Check((await manager.StartAsync(start)).Failure == ColabFailure.AcceleratorUnavailable, "low memory");
            runtime.Device = new(ColabAccelerator.T4, 9000);
            var live = await manager.StartAsync(start);
            Check(live.State == ColabSessionState.Running && manager.EstimatedAccountHours == 5, "account projection");
            runtime.Rate = 160;
            Check(!await manager.PollAsync(live.SessionId!.Value), "rate increase");
            Check((await manager.GetStatusAsync()).Failure == ColabFailure.InsufficientUnits, "cleanup headroom");
            runtime.Rate = 2;
            Check(runtime.Sessions is [{ Name: "personal" }] && runtime.Runs == 0, "personal assignment preserved");
        }
        await using (var manager = Open("request"))
        {
            var ready = await manager.RefreshAsync();
            Check(ready.State == ColabSessionState.Ready && runtime.Sessions.Count == 1, "read-only refresh");
            var live = await manager.StartAsync(start);
            runtime.Rate = 0;
            var reject = await manager.SubmitAsync(example with { SessionId = live.SessionId!.Value });
            Check(reject.Failure == ColabFailure.UsageUnknown && runtime.Runs == 0 && manager.EstimatedAccountHours == null &&
                runtime.Sessions is [{ Name: "personal" }], "unknown running rate before dispatch");
            runtime.Rate = 2;
        }
        await using (var manager = Open("vram"))
        {
            var live = await manager.StartAsync(start);
            runtime.Device = new(ColabAccelerator.T4, 512);
            var reject = await manager.SubmitAsync(example with { SessionId = live.SessionId!.Value });
            Check(reject.Failure == ColabFailure.AcceleratorUnavailable && runtime.Runs == 0 &&
                runtime.Sessions is [{ Name: "personal" }], "memory loss before upload");
            runtime.Device = new(ColabAccelerator.T4, 9000);
        }
        await using (var manager = Open("switched"))
        {
            var live = await manager.StartAsync(start);
            int stops = runtime.Stops;
            runtime.User = Guid.NewGuid();
            Check(!await manager.PollAsync(live.SessionId!.Value) && runtime.Stops == stops &&
                (await manager.GetStatusAsync()).Cleanup == ColabCleanup.Unconfirmed &&
                manager.EstimatedAccountHours == null, "account changed during work");
            runtime.User = account;
            Check((await manager.ReconcileAsync()).Cleanup == ColabCleanup.Confirmed &&
                runtime.Sessions is [{ Name: "personal" }], "restore original account to stop");
        }
        await using (var manager = Open("empty-list"))
        {
            var live = await manager.StartAsync(start);
            runtime.EmptyListing = true;
            int stops = runtime.Stops;
            Check((await manager.StopAsync(live.SessionId!.Value)).Cleanup == ColabCleanup.Unconfirmed &&
                runtime.Stops == stops, "empty listing contradicts account usage");
            runtime.EmptyListing = false;
            Check((await manager.ReconcileAsync()).Cleanup == ColabCleanup.Confirmed &&
                runtime.Sessions is [{ Name: "personal" }], "recover after empty listing");
        }
        await using (var manager = Open("exit"))
        {
            var live = await manager.StartAsync(start);
            Check(live.State == ColabSessionState.Running, "exit during owned session");
        }
        Check(runtime.Sessions is [{ Name: "personal" }], "host disposal");
        await using (var manager = Open("cancel"))
        {
            var live = await manager.StartAsync(start);
            var job = example with { SessionId = live.SessionId!.Value };
            runtime.Hang = true;
            Check((await manager.SubmitAsync(job)).State == ColabJobState.Running, "worker admission");
            await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            runtime.FailStop = true;
            int before = runtime.Stops;
            await manager.CancelAsync(job.SessionId, job.JobId, new CancellationToken(canceled: true));
            var second = await manager.CancelAsync(job.SessionId, job.JobId);
            Check(second.State == ColabJobState.Cancelled && runtime.Stops == before + 1, "duplicate cancellation");
            Check((await manager.GetStatusAsync()).State == ColabSessionState.CleanupUnconfirmed &&
                manager.CleanupInstructions != null, "failed stop");
            int count = runtime.Allocations;
            Check((await manager.StartAsync(start)).Failure == ColabFailure.CleanupRequired &&
                runtime.Allocations == count, "no replacement allocation");
            runtime.FailStop = runtime.Hang = false;
            Check((await manager.ReconcileAsync()).Cleanup == ColabCleanup.Confirmed, "manual recovery");
        }
        // A process crash can also occur before the server endpoint is known.
        using (var ledger = new ColabLedger(Path.Combine(root, "unbound")))
        {
            ledger.Reserve(new(account, Guid.NewGuid(), 4, 10));
            Check(ledger.Remaining(Guid.NewGuid(), 6) == 6, "separate allowance per account");
        }
        await using (var manager = Open("unbound"))
        {
            int stops = runtime.Stops;
            Check((await manager.ReconcileAsync()).Cleanup == ColabCleanup.Unconfirmed &&
                manager.CleanupInstructions != null, "unknown endpoint needs manual review");
            Check((await manager.ReconcileAsync(manualCleanupConfirmed: true)).Cleanup == ColabCleanup.Confirmed &&
                runtime.Stops == stops && (await manager.StartAsync(start)).Failure == ColabFailure.InsufficientUnits,
                "manually verified absence retains reservation");
        }
        // Crash after binding but before clean shutdown. No in-memory coordinator survives.
        var crashed = Guid.NewGuid();
        using (var ledger = new ColabLedger(Path.Combine(root, "restart")))
        {
            ledger.Reserve(new(account, crashed, 4, 10));
            await runtime.AllocateAsync(crashed, start.Accelerator, default);
            ledger.Bind(crashed.ToString("N"));
        }
        clock.Advance(TimeSpan.FromDays(2));
        await using (var manager = Open("restart"))
        {
            runtime.Offline = true;
            Check((await manager.ReconcileAsync()).Cleanup == ColabCleanup.Unconfirmed, "offline restart");
            runtime.Offline = false;
            runtime.User = Guid.NewGuid();
            Check((await manager.ReconcileAsync()).Cleanup == ColabCleanup.Unconfirmed, "wrong account");
            runtime.User = account;
            var owned = runtime.Sessions[1];
            runtime.Sessions[1] = owned with { Endpoint = "replacement" };
            int stops = runtime.Stops;
            Check((await manager.ReconcileAsync()).Cleanup == ColabCleanup.Unconfirmed &&
                runtime.Stops == stops, "rebound name");
            runtime.Sessions[1] = owned;
            Check((await manager.ReconcileAsync()).Cleanup == ColabCleanup.Confirmed, "recover exact runtime");
            Check((await manager.StartAsync(start)).Failure == ColabFailure.InsufficientUnits, "no date reset");
        }
        await using (var manager = Open("completion"))
        {
            var live = await manager.StartAsync(start);
            var job = example with { SessionId = live.SessionId!.Value };
            await manager.SubmitAsync(job);
            for (int i = 0; i < 100 && (await manager.GetStatusAsync()).State != ColabSessionState.Stopped; i++)
                await Task.Delay(10);
            Check((await manager.ObserveAsync(job.SessionId, job.JobId)).State == ColabJobState.Completed &&
                (await manager.GetStatusAsync()).Cleanup == ColabCleanup.Confirmed, "stop on completion");
        }
        await using (var manager = Open("reuse", 30))
        {
            var live = await manager.StartAsync(start);
            clock.Advance(TimeSpan.FromSeconds(31));
            Check(!await manager.PollAsync(live.SessionId!.Value) && runtime.Sessions is [{ Name: "personal" }],
                "idle reuse deadline");
        }
        await using (var manager = Open("absolute", 180))
        {
            var live = await manager.StartAsync(start with { Limits = new(3, TimeSpan.FromMinutes(2)) });
            clock.Advance(TimeSpan.FromMinutes(2));
            Check(!await manager.PollAsync(live.SessionId!.Value) &&
                (await manager.GetStatusAsync()).Failure == ColabFailure.TimedOut &&
                runtime.Sessions is [{ Name: "personal" }], "absolute deadline takes precedence over reuse");
        }
        await using (var manager = Open("meter"))
        {
            var live = await manager.StartAsync(start);
            clock.Advance(TimeSpan.FromSeconds(18));
            runtime.Balance -= .10m;
            Check(await manager.PollAsync(live.SessionId!.Value), "account balance change within allowance");
            clock.Advance(TimeSpan.FromSeconds(18));
            Check((await manager.StopAsync(live.SessionId.Value, new CancellationToken(canceled: true))).Cleanup ==
                ColabCleanup.Confirmed, "stop independent of caller cancellation");
        }
        using (var ledger = new ColabLedger(Path.Combine(root, "meter")))
            Check(ledger.Remaining(account, 6) == 5.90m, "account loss and rate projection overlap");
        Console.WriteLine("PASS Colab offline runtime, allowance, deadlines, session ownership and restart recovery.");
    }
}
