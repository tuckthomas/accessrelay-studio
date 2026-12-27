using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using AccessRelayStudio.Core;

internal static class ColabVerification
{
    private static readonly ColabStartRequest Start = new(ColabAccelerator.T4, new(4, TimeSpan.FromMinutes(10)), 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static void Run() => Verify().GetAwaiter().GetResult();

    private static T Fixture<T>(string name)
    {
        using var stream = typeof(ColabVerification).Assembly.GetManifestResourceStream("Colab." + name)
            ?? throw new InvalidDataException(name);
        return JsonSerializer.Deserialize<T>(stream, Json)!;
    }

    private static async Task Verify()
    {
        var data = Fixture<JsonElement>("cli-fixtures.json");
        Check(data.GetProperty("synthetic").GetBoolean() && data.GetProperty("cliVersion").GetString() == "0.8.1",
            "CLI sample provenance");
        Check(data.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("scenario").GetString())
            .ToHashSet().SetEquals(["available", "idle", "empty", "malformed", "expired", "no-gpu"]), "CLI cases");
        var jobs = Fixture<ColabJob[]>("sample-jobs.json");
        Check(jobs.Length == 5 && jobs.Select(j => j.Workload).Distinct().Count() == 5, "Sample coverage");
        var policy = new ColabPolicy(jobs.ToImmutableDictionary(j => j.Workload, j => ImmutableHashSet.Create(j.RecipeId)));
        var temp = Directory.CreateTempSubdirectory("AccessRelay-colab-");
        try
        {
            await ColabRuntimeVerification.RunAsync(temp.FullName, data, jobs[0], policy);
            var settings = new AiProviderStore(temp.FullName);
            var defaults = settings.Load();
            settings.Upsert(new("paid-test", "Paid endpoint", AiProviderKind.OpenAiCompatible,
                "https://paid.invalid/v1", "paid-model"), makeActive: true);
            var configured = settings.Load();
            Check(configured.ActiveProviderId == "paid-test", "Paid provider must be the test default");
            var paid = new PaidProviderTrap(configured);
            var context = new GamePluginContext(temp.FullName, null) { Llm = paid };
            Check((await context.Colab.GetStatusAsync()).State == ColabSessionState.Disconnected, "Opt-in required");
            Check(typeof(IColabJobs).GetMethods().Select(m => m.Name).ToHashSet()
                .SetEquals(["GetStatusAsync", "SubmitAsync", "CancelAsync", "ObserveAsync"]), "Plugin surface");

            foreach (var sample in jobs) await CheckWorkload(context, policy, sample);
            await CheckRestricted(policy, jobs[0]);
            await CheckLifecycle(policy, jobs[0]);
            Check(paid.Calls == 0 && settings.Load().ActiveProviderId == "paid-test"
                && settings.Load().Providers.Contains(defaults.Providers[0]), "Unexpected global provider access or settings change");
            Console.WriteLine("PASS Colab offline: 5 workloads, workspace isolation, denied and unavailable routes, cancellation, " +
                "completion, local-only exclusions, usage limits, stale callbacks, concurrency, cleanup and zero paid calls.");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static async Task CheckWorkload(GamePluginContext host, ColabPolicy policy, ColabJob sample)
    {
        var expected = sample.Workload switch
        {
            ColabWorkload.TextGeneration => ColabLocalTarget.LocalGguf,
            ColabWorkload.ClipTranscription => ColabLocalTarget.ClipTranscriber,
            ColabWorkload.StandardSpeech => ColabLocalTarget.SpeechSynthesizer,
            ColabWorkload.VisionTraining or ColabWorkload.VisionExperiment => ColabLocalTarget.LocalWorkflow,
            _ => throw new InvalidDataException("Unreviewed sample")
        };
        var unavailable = await host.Colab.SubmitAsync(sample);
        Check(unavailable.Failure == ColabFailure.Unavailable && unavailable.LocalOffer == expected, "Unavailable");
        Check((await host.Colab.SubmitAsync(sample with { Fallback = ColabFallback.Stop })).LocalOffer == ColabLocalTarget.None,
            "Stop preference");
        Check(await host.Colab.SubmitAsync(sample with { SchemaVersion = 2 }) is
            { Failure: ColabFailure.InvalidRequest, LocalOffer: ColabLocalTarget.None }, "Unknown versions cannot fall back");
        var fake = new FakeColabService(TimeProvider.System);
        var context = host.WithColab(fake, sample.Workload);
        var peer = host.WithColab(fake, sample.Workload);
        Check(context.Colab is not IStudioColabService and not IAsyncDisposable, "Host leaked to workspace");
        Check(fake.Session.Connect(fake.Access).State == ColabSessionState.Ready, "Ready");
        var session = (await fake.StartAsync(Start)).SessionId!.Value;
        var job = sample with { SessionId = session };
        fake.Approved = job;
        Check(await context.Colab.SubmitAsync(job with { Inputs = [] }) is
            { Failure: ColabFailure.InvalidRequest, LocalOffer: ColabLocalTarget.None }, "Malformed local offer");
        var disabled = await context.Colab.SubmitAsync(job);
        Check(disabled.Failure == ColabFailure.NotEnabled && disabled.LocalOffer == expected, "Per-workload opt-in");
        fake.Policy = policy;
        Check(await host.WithColab(fake).Colab.SubmitAsync(job) is
            { Failure: ColabFailure.NotApproved, LocalOffer: ColabLocalTarget.None }, "Workspace lacks workload grant");
        Check((await context.Colab.SubmitAsync(job with { })).Failure == ColabFailure.NotApproved, "Missing host approval");
        Check((await context.Colab.SubmitAsync(job)).State == ColabJobState.Running, "Start job");
        Check((await context.Colab.SubmitAsync(job)).Failure == ColabFailure.Duplicate, "Duplicate job");
        Check((await context.Colab.GetStatusAsync()).ActiveJobId == job.JobId &&
            (await peer.Colab.GetStatusAsync()).ActiveJobId == null, "Workspace job visibility");
        Check((await peer.Colab.SubmitAsync(job)).Failure == ColabFailure.Duplicate &&
            (await peer.Colab.ObserveAsync(session, job.JobId)).Failure == ColabFailure.UnknownJob &&
            (await peer.Colab.CancelAsync(session, job.JobId)).Failure == ColabFailure.UnknownJob,
            "Duplicate submission cannot claim another workspace's job");
        Check(fake.Session.Report(session, job.JobId, 40, .1m) && !fake.Session.Report(session, job.JobId, 20, .2m),
            "Monotonic progress");
        var progress = await context.Colab.ObserveAsync(session, job.JobId);
        Check(progress.EstimatedJobUnits == .1m && (await context.Colab.GetStatusAsync()).AccountUsage?.UnitsPerHour == 2,
            "Job estimate and account rate");
        var cancelled = await context.Colab.CancelAsync(session, job.JobId);
        Check(cancelled.State == ColabJobState.Cancelled && cancelled.LocalOffer == ColabLocalTarget.None, "No replay");
        Check(!fake.Session.Finish(session, job.JobId, Outputs(job), .2m) &&
            !fake.Session.Report(session, job.JobId, 90, .2m), "Late callbacks accepted");
        var retry = job with { JobId = Guid.NewGuid() };
        fake.Approved = retry;
        Check((await context.Colab.SubmitAsync(retry)).Failure == ColabFailure.Busy, "Wait for acknowledgement");
        Check(fake.Session.AcknowledgeCancellation(session, job.JobId), "Cancellation acknowledgement");
        Check((await context.Colab.SubmitAsync(job)).Failure == ColabFailure.Duplicate, "Cancelled ID reuse");
        Check((await context.Colab.SubmitAsync(retry)).State == ColabJobState.Running, "Explicit new job");
        Check(fake.Session.Finish(session, retry.JobId, Outputs(retry), .5m), "Return valid result");
        var result = await context.Colab.ObserveAsync(session, retry.JobId);
        Check(result.State == ColabJobState.Completed && result.Percent == 100 && result.Failure == ColabFailure.None
            && result.Results.Select(r => r.Kind).SequenceEqual(job.Outputs), "Typed output");
        Check((await context.Colab.CancelAsync(session, retry.JobId)) == result, "Late cancellation");
        Check(await peer.Colab.ObserveAsync(session, retry.JobId) is
            { Failure: ColabFailure.UnknownJob, Results.Length: 0 }, "Another workspace read completed output");
        Check((await fake.StopAsync(session)).Cleanup == ColabCleanup.Confirmed, "Cleanup confirmed");
        Check((await context.Colab.ObserveAsync(session, retry.JobId)) == result, "Owner lost terminal snapshot");
    }

    private static async Task CheckRestricted(ColabPolicy policy, ColabJob sample)
    {
        var fake = new FakeColabService(TimeProvider.System) { Policy = policy };
        fake.Session.Connect(fake.Access);
        var id = (await fake.StartAsync(Start)).SessionId!.Value;
        foreach (var workload in Enum.GetValues<ColabWorkload>().Append((ColabWorkload)999))
        {
            if (policy.EnabledRecipes.ContainsKey(workload)) continue;
            var job = sample with { SessionId = id, Workload = workload };
            fake.Approved = job;
            var result = await fake.SubmitAsync(job);
            Check(result.Failure == ColabFailure.LocalOnly && result.LocalOffer == ColabLocalTarget.None, "Restricted workload");
            Check(!fake.Session.Finish(id, job.JobId, Outputs(job), .1m), "Blocked job accepted results");
        }

        var valid = sample with { SessionId = id };
        foreach (var invalid in new[]
        {
            valid with { SchemaVersion = 0 }, valid with { RecipeId = "../run.py" }, valid with { RecipeId = "unknown" },
            valid with { JobId = Guid.Empty }, valid with { Fallback = (ColabFallback)55 },
            valid with { Inputs = [] }, valid with { Inputs = [valid.Inputs[0] with { Sha256 = "bad" }] },
            valid with { Inputs = [valid.Inputs[0] with { Kind = ColabArtifactKind.AudioClip }] },
            valid with { Limits = new(0, TimeSpan.FromSeconds(1)) }, valid with { Outputs = [ColabArtifactKind.Speech] }
        })
        {
            fake.Approved = invalid;
            Check((await fake.SubmitAsync(invalid)).Failure is ColabFailure.InvalidRequest or ColabFailure.NotApproved,
                "Invalid or unreviewed job");
        }
        Check(fake.Session.Status.ActiveJobId is null, "Denied job occupied slot");
    }

    private static async Task CheckLifecycle(ColabPolicy policy, ColabJob sample)
    {
        var clock = new TestClock();
        var fake = new FakeColabService(clock) { Policy = policy };
        var gate = fake.Session;
        var access = fake.Access;
        var usage = access.Usage!;
        Check((await fake.StartAsync(Start)).Failure == ColabFailure.Unavailable, "Disconnected");
        gate.Connect(access);
        foreach (var (bad, reason) in new[]
        {
            (access with { VerifiedAccountId = Guid.NewGuid() }, ColabFailure.SignInRequired),
            (access with { IncludedAllowanceConfirmed = false }, ColabFailure.NotApproved),
            (access with { Usage = null }, ColabFailure.UsageUnknown),
            (access with { Usage = usage with { ActiveAssignments = 1, UnitsPerHour = 0 } }, ColabFailure.UsageUnknown),
            (access with { Usage = usage with { ObservedAt = usage.ObservedAt.AddMinutes(-2) } }, ColabFailure.UsageUnknown),
            (access with { Usage = usage with { Balance = 0 } }, ColabFailure.InsufficientUnits),
            (access with { Usage = usage with { Balance = 4 } }, ColabFailure.InsufficientUnits),
            (access with { RemainingIncludedUnits = 3 }, ColabFailure.InsufficientUnits)
        })
            Check(gate.BeginStart(Start, bad).Failure == reason && gate.Status.SessionId == null, "Unsafe start");

        var starting = gate.BeginStart(Start, access);
        var first = starting.SessionId!.Value;
        Check(starting.State == ColabSessionState.Starting && gate.BeginStart(Start, access).Failure == ColabFailure.Busy,
            "Concurrent start");
        Check(gate.Started(first, access).State == ColabSessionState.Stopping, "Unknown running rate");
        fake.ConfirmStop = false;
        Check((await fake.StopAsync(first)).State == ColabSessionState.CleanupUnconfirmed, "Lost stop");
        Check((await fake.StartAsync(Start)).Failure == ColabFailure.CleanupRequired && fake.Allocations == 0,
            "No allocation before cleanup");
        fake.ConfirmStop = true;
        await fake.StopAsync(first);
        var session = (await fake.StartAsync(Start)).SessionId!.Value;
        var job = sample with { SessionId = session };
        Check((await fake.StartAsync(Start)).Failure == ColabFailure.Busy && fake.Allocations == 1, "One runtime");
        Check((await fake.StopAsync(first)).Failure == ColabFailure.WrongSession && gate.Status.SessionId == session,
            "Stale stop");
        Check(gate.Submit(job, policy, fake.Access with { Usage = null }, true).Failure == ColabFailure.UsageUnknown,
            "Failed usage refresh");
        Check(gate.Submit(job, policy, fake.Access with { VerifiedAccountId = Guid.NewGuid() }, true).Failure
            == ColabFailure.SignInRequired, "Changed account");
        Check(gate.Submit(job with { Limits = new(5, job.Limits.MaxDuration) }, policy, fake.Access, true).Failure
            == ColabFailure.InsufficientUnits, "Job exceeds cap");

        var races = await Task.WhenAll(Enumerable.Range(0, 16).Select(i =>
            Task.Run(() => gate.Submit(job with { JobId = Guid.NewGuid() }, policy, fake.Access, true))));
        var winner = races.Single(x => x.State == ColabJobState.Running).JobId;
        Check(races.Count(x => x.Failure == ColabFailure.Busy) == 15, "One job");
        Check(!gate.Finish(first, winner, Outputs(job), .1m) && gate.Cancel(first, winner).Failure == ColabFailure.UnknownJob,
            "Stale callbacks");
        Check(gate.Finish(session, winner, [], .1m) && gate.Observe(session, winner).Failure == ColabFailure.TransferFailed,
            "Missing result");
        Check(gate.Submit(job, policy, fake.Access, true).State == ColabJobState.Running, "Next job");
        clock.Advance(TimeSpan.FromMinutes(3));
        Check(!gate.Report(session, job.JobId, 70, .4m), "Progress after the job deadline");
        Check(gate.Finish(session, job.JobId, Outputs(job), .5m)
            && gate.Observe(session, job.JobId) is { Failure: ColabFailure.TimedOut, Results.Length: 0 }, "Late result");
        var refreshed = fake.Access with { Usage = fake.Access.Usage! with { ObservedAt = clock.GetUtcNow() } };
        var next = job with { JobId = Guid.NewGuid() };
        Check(gate.Submit(next with { Limits = new(3, next.Limits.MaxDuration) }, policy, refreshed, true).Failure
            == ColabFailure.InsufficientUnits, "Cumulative limit");
        Check(gate.Submit(next, policy, refreshed, true).State == ColabJobState.Running, "Final job");
        await fake.StopAsync(session);
        Check(gate.Observe(session, next.JobId).State == ColabJobState.Cancelled &&
            !gate.Finish(session, next.JobId, Outputs(next), .2m), "Stop during work");
        gate.Connect(refreshed with { VerifiedAccountId = Guid.NewGuid() });
        Check(gate.Observe(session, next.JobId).Failure == ColabFailure.UnknownJob, "Previous account results");
    }

    private static ImmutableArray<ColabArtifact> Outputs(ColabJob job) =>
        job.Outputs.Select(kind => new ColabArtifact(Guid.NewGuid(), kind, 10, new string('b', 64))).ToImmutableArray();

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class TestClock : TimeProvider
    {
        private TimeSpan _elapsed;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + _elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed.Ticks;
        internal void Advance(TimeSpan elapsed) => _elapsed += elapsed;
    }

    private sealed class PaidProviderTrap(AiProviderSettings settings) : IStudioLlmService
    {
        internal int Calls { get; private set; }
        private Exception Unexpected()
        {
            Calls++;
            return new InvalidOperationException($"Unexpected global provider call to {settings.ActiveProviderId}");
        }
        public Task<LlmServiceState> GetStateAsync(CancellationToken cancellationToken) => throw Unexpected();
        public IAsyncEnumerable<LlmStreamChunk> StreamChatAsync(LlmChatRequest request, CancellationToken cancellationToken) =>
            throw Unexpected();
        public Task<LlmConnectionTestResult> TestConnectionAsync(string providerId, CancellationToken cancellationToken) =>
            throw Unexpected();
        public Task<IReadOnlyList<string>> ListModelsAsync(string providerId, CancellationToken cancellationToken) =>
            throw Unexpected();
        public Task UnloadLocalModelAsync(CancellationToken cancellationToken) => throw Unexpected();
    }
}
