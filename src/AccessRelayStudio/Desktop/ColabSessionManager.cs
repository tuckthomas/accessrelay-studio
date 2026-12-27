using System.Collections.Immutable;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

// Stage 4 supplies a trusted, consent-checking executor. It must stop I/O on
// cancellation and may return only locally validated, published descriptors.
internal interface IColabWorker
{
    bool Approved(ColabJob job, ColabDevice device);
    Task<ImmutableArray<ColabArtifact>> RunAsync(ColabJob job, string ownedName,
        Action<int, decimal> report, CancellationToken token);
}

internal sealed record ColabSubscription(Guid Account, decimal IncludedUnits, bool Confirmed,
    int MinimumFreeMiB, TimeSpan ReuseIdleLimit = default);

internal sealed class ColabSessionManager : IStudioColabService, IAsyncDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RefreshLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Cleanup = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Headroom = Poll + RefreshLimit + Cleanup;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _exit = new();
    private readonly TimeProvider _clock;
    private readonly ColabLedger _ledger;
    private readonly ColabSubscription _subscription;
    private readonly ColabPolicy _policy;
    private readonly IColabRuntime _cli;
    private readonly IColabWorker _worker;
    private readonly ColabSession _session;
    private CancellationTokenSource? _lifetime, _work;
    private ColabStartRequest _request = null!;
    private ColabDevice _device = null!;
    private ColabJob? _job;
    private long _started, _sample, _idle, _jobStart;
    private decimal _estimate, _integrated, _jobBase, _rate;
    private ColabAccountUsage? _usage;
    private bool _uncertain;
    private ColabFailure _lastFailure;
    private static readonly ColabStatus Unresolved = new(ColabSessionState.CleanupUnconfirmed, null, null,
        null, ColabCleanup.Unconfirmed, ColabFailure.CleanupRequired);

    internal ColabSessionManager(IColabRuntime runtime, ColabLedger ledger, ColabSubscription subscription,
        ColabPolicy policy, IColabWorker worker, TimeProvider clock)
    {
        _cli = runtime;
        _ledger = ledger;
        _subscription = subscription;
        _policy = policy;
        _worker = worker;
        _clock = clock;
        _session = new(clock);
    }

    internal string? CleanupInstructions => _ledger.Pending is { } pending &&
        _session.Status.State is not (ColabSessionState.Starting or ColabSessionState.Running or ColabSessionState.Stopping)
        ? $"Open Colab Manage sessions under the original account. Check {ColabCli.Name(pending.Id)}. " +
          "Terminate only that runtime if identified, then reconcile in Studio. Other notebooks may still be consuming units."
        : null;

    private ColabStatus Snapshot()
    {
        var state = _session.Status;
        if (_ledger.Pending != null && state.SessionId == null) return Unresolved;
        return state with { AccountUsage = _usage,
            Failure = state.Failure == ColabFailure.None ? _lastFailure : state.Failure };
    }

    public Task<ColabStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Snapshot());

    public Task<ColabJobUpdate> ObserveAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_session.Observe(sessionId, jobId));

    // Account-wide projection only. Zero at idle gives no duration estimate.
    internal decimal? EstimatedAccountHours => _usage is { UnitsPerHour: > 0 } usage &&
        Fresh(usage) ? usage.Balance / usage.UnitsPerHour : null;

    private bool Fresh(ColabAccountUsage u)
    {
        var age = _clock.GetUtcNow() - u.ObservedAt;
        return age >= TimeSpan.Zero && age <= TimeSpan.FromMinutes(1);
    }

    // Only the host can request a refresh. Plugin snapshots never start a process.
    internal async Task<ColabStatus> RefreshAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_exit.IsCancellationRequested || _ledger.Pending != null || _session.Status.SessionId != null)
                return Snapshot();
            if (!_subscription.Confirmed) return Snapshot() with { Failure = ColabFailure.NotApproved };
            _usage = null;
            _lastFailure = ColabFailure.None;
            using var refresh = CancellationTokenSource.CreateLinkedTokenSource(token, _exit.Token);
            refresh.CancelAfter(RefreshLimit);
            await Usage(false, refresh.Token);
            return _session.Connect(Access(_ledger.Remaining(_subscription.Account, _subscription.IncludedUnits)));
        }
        catch (Exception error)
        {
            _lastFailure = token.IsCancellationRequested ? ColabFailure.Cancelled : Failure(error);
            return new(ColabSessionState.Disconnected, null, null, null, ColabCleanup.None, _lastFailure);
        }
        finally { _gate.Release(); }
    }

    private async Task VerifyAccount(Guid expected, CancellationToken ct)
    {
        if (expected == Guid.Empty || await _cli.IdentityAsync(ct) != expected)
            throw new ColabException(ColabFailure.SignInRequired);
    }

    private async Task<ColabAccountUsage> Usage(bool running, CancellationToken ct)
    {
        await VerifyAccount(_subscription.Account, ct);
        var u = await _cli.UsageAsync(ct);
        if (!Fresh(u) || u.Balance < 0 || u.ActiveAssignments < 0 || u.UnitsPerHour < 0 ||
            (running || u.ActiveAssignments > 0) && (u.ActiveAssignments == 0 || u.UnitsPerHour == 0))
            throw new ColabException(ColabFailure.UsageUnknown);
        _usage = u;
        return u;
    }

    private ColabAccess Access(decimal remaining) => new(_subscription.Account,
        _subscription.Confirmed, remaining, _usage);

    private static ColabFailure Failure(Exception e) => e switch
    {
        ColabException known => known.Reason,
        OperationCanceledException => ColabFailure.TimedOut,
        _ => ColabFailure.Unavailable
    };

    private static decimal Cost(decimal rate, TimeSpan interval) =>
        rate * interval.Ticks / TimeSpan.TicksPerHour;

    public async Task<ColabStatus> StartAsync(ColabStartRequest request, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_session.Status.State is ColabSessionState.Running or ColabSessionState.Starting)
                return Snapshot() with { Failure = ColabFailure.Busy };
            if (_ledger.Pending != null) return Snapshot();
            if (_exit.IsCancellationRequested || !_subscription.Confirmed || _subscription.IncludedUnits <= 0 ||
                _subscription.MinimumFreeMiB <= 0 || _subscription.ReuseIdleLimit < TimeSpan.Zero ||
                _subscription.ReuseIdleLimit > TimeSpan.FromMinutes(10))
                return Snapshot() with { Failure = ColabFailure.NotApproved };
            if (request.Limits is not { MaxComputeUnits: > 0 } || request.Limits.MaxDuration <= TimeSpan.Zero ||
                request.Limits.MaxDuration > TimeSpan.FromDays(1) || request.ReserveUnits < 0 ||
                request.Accelerator == ColabAccelerator.Unspecified || !Enum.IsDefined(request.Accelerator))
                return Snapshot() with { Failure = ColabFailure.InvalidRequest };

            _lastFailure = ColabFailure.None;
            _usage = null;
            _uncertain = false;
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _exit.Token);
            var ct = setup.Token;
            var before = await Usage(false, ct);
            var access = Access(_ledger.Remaining(_subscription.Account, _subscription.IncludedUnits));
            var connected = _session.Connect(access);
            if (connected.Failure != ColabFailure.None) return connected;
            var prior = await _cli.SessionsAsync(ct);
            if (prior.Length != before.ActiveAssignments) throw new ColabException(ColabFailure.UsageUnknown);
            if (Cost(before.UnitsPerHour, Headroom) >= request.Limits.MaxComputeUnits)
                throw new ColabException(ColabFailure.InsufficientUnits);
            _request = request;
            _started = _sample = _clock.GetTimestamp();
            _rate = before.UnitsPerHour;
            _estimate = _integrated = 0;
            var start = _session.BeginStart(request, access);
            if (start.State != ColabSessionState.Starting) return start;
            Guid id = start.SessionId!.Value;
            string name = ColabCli.Name(id);
            if (prior.Any(s => s.Name == name)) throw new ColabException(ColabFailure.WrongSession);
            _lifetime = new CancellationTokenSource(request.Limits.MaxDuration, _clock);
            using var allocation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            ct = allocation.Token;
            await VerifyAccount(_subscription.Account, ct);
            if (!Fresh(before)) throw new ColabException(ColabFailure.UsageUnknown);
            _ledger.Reserve(new(_subscription.Account, id, request.Limits.MaxComputeUnits, before.Balance));
            await _cli.AllocateAsync(id, request.Accelerator, ct);
            await VerifyAccount(_subscription.Account, ct);
            var assigned = (await _cli.SessionsAsync(ct)).SingleOrDefault(s => s.Name == name);
            if (assigned == null || prior.Any(s => s.Endpoint == assigned.Endpoint))
                throw new ColabException(ColabFailure.WrongSession);
            _ledger.Bind(assigned.Endpoint);
            if (assigned.Hardware != request.Accelerator.ToString()) throw new ColabException(ColabFailure.AcceleratorUnavailable);
            _device = await _cli.ProbeAsync(id, ct);
            if (_device.Accelerator != request.Accelerator || _device.FreeMiB < _subscription.MinimumFreeMiB)
                throw new ColabException(ColabFailure.AcceleratorUnavailable);
            var refreshed = await CheckBudget(ct);
            ct.ThrowIfCancellationRequested();
            var ready = _session.Started(id, refreshed);
            if (ready.Failure != ColabFailure.None) throw new ColabException(ready.Failure);
            _idle = _clock.GetTimestamp();
            _ = MonitorAsync(id, _lifetime.Token);
            return Snapshot();
        }
        catch (Exception error)
        {
            _lastFailure = cancellationToken.IsCancellationRequested ? ColabFailure.Cancelled : Failure(error);
            if (_session.Status.SessionId is Guid id) return await StopLocked(id);
            return Snapshot() with { Failure = _lastFailure };
        }
        finally { _gate.Release(); }
    }

    private void Meter(ColabAccountUsage u)
    {
        long now = _clock.GetTimestamp();
        // The balance delta and the integrated rate measure overlapping consumption.
        // Combining them additively would count delayed balance changes twice.
        _integrated += Cost(Math.Max(_rate, u.UnitsPerHour), _clock.GetElapsedTime(_sample, now));
        _estimate = Math.Max(_estimate, Math.Max(_integrated, _ledger.Pending!.OpeningBalance - u.Balance));
        _rate = u.UnitsPerHour;
        _sample = now;
    }

    private async Task<ColabAccess> CheckBudget(CancellationToken ct)
    {
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(ct);
        refresh.CancelAfter(RefreshLimit);
        ct = refresh.Token;
        var owner = _ledger.Pending!;
        var u = await Usage(true, ct);
        var sessions = await _cli.SessionsAsync(ct);
        if (!Fresh(u) || sessions.Length != u.ActiveAssignments)
            throw new ColabException(ColabFailure.UsageUnknown);
        if (sessions.Count(s => s.Name == ColabCli.Name(owner.Id)) != 1 ||
            !sessions.Any(s => s.Name == ColabCli.Name(owner.Id) && s.Endpoint == owner.Endpoint &&
                s.Hardware == _request.Accelerator.ToString()))
            throw new ColabException(ColabFailure.WrongSession);
        Meter(u);
        decimal remaining = Math.Min(owner.Reserved - _estimate, u.Balance - _request.ReserveUnits);
        decimal next = Cost(_rate, Headroom);
        if (remaining <= next || _job != null && _job.Limits.MaxComputeUnits <= _estimate - _jobBase + next)
            throw new ColabException(ColabFailure.InsufficientUnits);
        if (_clock.GetElapsedTime(_started) >= _request.Limits.MaxDuration ||
            _job != null && _clock.GetElapsedTime(_jobStart) >= _job.Limits.MaxDuration)
            throw new ColabException(ColabFailure.TimedOut);
        return Access(remaining);
    }

    public async Task<ColabJobUpdate> SubmitAsync(ColabJob job, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var current = _session.Status;
            if (current.State != ColabSessionState.Running || current.SessionId != job.SessionId)
                return ColabPolicy.Reject(job, ColabFailure.WrongSession);
            if (_session.Observe(job.SessionId, job.JobId).Failure != ColabFailure.UnknownJob)
                return ColabPolicy.Reject(job, ColabFailure.Duplicate);
            if (_job != null) return ColabPolicy.Reject(job, ColabFailure.Busy);
            var validation = _policy.Validate(job, true);
            if (validation != ColabFailure.None) return ColabPolicy.Reject(job, validation);
            using var check = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime!.Token, _exit.Token);
            check.CancelAfter(RefreshLimit);
            if (IdleExpired()) throw new ColabException(ColabFailure.TimedOut);
            var access = await CheckBudget(check.Token);
            if (job.Limits.MaxComputeUnits <= Cost(_rate, Headroom))
                return ColabPolicy.Reject(job, ColabFailure.InsufficientUnits);
            // Reused kernels can have less free memory than on initial allocation.
            _device = await _cli.ProbeAsync(job.SessionId, check.Token);
            if (_device.Accelerator != _request.Accelerator || _device.FreeMiB < _subscription.MinimumFreeMiB)
                throw new ColabException(ColabFailure.AcceleratorUnavailable);
            await VerifyAccount(_subscription.Account, check.Token);
            check.Token.ThrowIfCancellationRequested();
            if (IdleExpired()) throw new ColabException(ColabFailure.TimedOut);
            var accepted = _session.Submit(job, _policy, access, _worker.Approved(job, _device));
            if (accepted.State != ColabJobState.Running) return accepted;
            _job = job;
            _jobBase = _estimate;
            _jobStart = _clock.GetTimestamp();
            _work = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken, _exit.Token);
            _ = RunJobAsync(job, _work.Token);
            return accepted;
        }
        catch (Exception e)
        {
            _lastFailure = cancellationToken.IsCancellationRequested ? ColabFailure.Cancelled : Failure(e);
            await StopLocked(job.SessionId);
            return ColabPolicy.Reject(job, _lastFailure);
        }
        finally { _gate.Release(); }
    }

    private async Task RunJobAsync(ColabJob job, CancellationToken token)
    {
        await Task.Yield();
        using var timer = new CancellationTokenSource(job.Limits.MaxDuration, _clock);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(token, timer.Token);
        var failure = ColabFailure.None;
        ImmutableArray<ColabArtifact> output = [];
        try
        {
            run.Token.ThrowIfCancellationRequested();
            output = await _worker.RunAsync(job, ColabCli.Name(job.SessionId),
                (percent, estimate) => _session.Report(job.SessionId, job.JobId, percent, estimate),
                run.Token).WaitAsync(run.Token);
        }
        catch (OperationCanceledException)
        {
            failure = timer.IsCancellationRequested ? ColabFailure.TimedOut : ColabFailure.Cancelled;
        }
        catch (ColabException error) { failure = error.Reason; }
        catch (Exception) { failure = ColabFailure.ExecutionFailed; }

        await _gate.WaitAsync();
        try
        {
            if (_job != job || _session.Status.SessionId != job.SessionId) return;
            if (failure == ColabFailure.None)
            {
                try { await CheckBudget(run.Token); }
                catch (Exception error) { failure = Failure(error); }
            }
            if (timer.IsCancellationRequested || _lifetime!.IsCancellationRequested) failure = ColabFailure.TimedOut;
            else if (token.IsCancellationRequested) failure = ColabFailure.Cancelled;
            var prior = _session.Observe(job.SessionId, job.JobId);
            if (failure == ColabFailure.Cancelled) _session.Cancel(job.SessionId, job.JobId);
            else _session.Finish(job.SessionId, job.JobId, output, prior.EstimatedJobUnits, failure);
            var result = _session.Observe(job.SessionId, job.JobId);
            _lastFailure = result.Failure;
            if (result.State != ColabJobState.Completed || _subscription.ReuseIdleLimit == TimeSpan.Zero)
                await StopLocked(job.SessionId);
            else
            {
                _idle = _clock.GetTimestamp();
                _job = null;
                _work?.Dispose();
                _work = null;
            }
        }
        finally { _gate.Release(); }
    }

    private TimeSpan IdleLimit => _subscription.ReuseIdleLimit > TimeSpan.Zero
        ? _subscription.ReuseIdleLimit : TimeSpan.FromMinutes(1);
    private bool IdleExpired() => _job == null && _clock.GetElapsedTime(_idle) >= IdleLimit;

    private async Task MonitorAsync(Guid id, CancellationToken token)
    {
        while (true)
        {
            try
            {
                var delay = Poll;
                var left = IdleLimit - _clock.GetElapsedTime(_idle);
                if (_job == null && left < delay) delay = left > TimeSpan.Zero ? left : TimeSpan.Zero;
                await Task.Delay(delay, _clock, token);
            }
            catch (OperationCanceledException) { }
            if (!await PollAsync(id)) return;
        }
    }

    internal async Task<bool> PollAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            if (_session.Status.SessionId != id || _session.Status.State != ColabSessionState.Running) return false;
            if (IdleExpired() || _lifetime!.IsCancellationRequested)
                throw new ColabException(ColabFailure.TimedOut);
            await CheckBudget(_lifetime.Token);
            return true;
        }
        catch (Exception error)
        {
            _lastFailure = Failure(error);
            _usage = null;
            _uncertain = true;
            if (_job != null) _session.Finish(id, _job.JobId, [], null, _lastFailure);
            await StopLocked(id);
            return false;
        }
        finally { _gate.Release(); }
    }

    public async Task<ColabJobUpdate> CancelAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken = default)
    {
        // The caller may already have cancelled the job token. Teardown has its own deadline.
        await _gate.WaitAsync();
        try
        {
            var update = _session.Cancel(sessionId, jobId);
            if (_job?.JobId == jobId && _job.SessionId == sessionId)
            {
                _lastFailure = ColabFailure.Cancelled;
                await StopLocked(sessionId);
            }
            return update;
        }
        finally { _gate.Release(); }
    }

    public async Task<ColabStatus> StopAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync();
        try
        {
            if (_session.Status.SessionId != sessionId) return Snapshot() with { Failure = ColabFailure.WrongSession };
            return await StopLocked(sessionId);
        }
        finally { _gate.Release(); }
    }

    private async Task<ColabStatus> StopLocked(Guid id)
    {
        _session.BeginStop(id);
        if (_lastFailure is ColabFailure.SignInRequired or ColabFailure.UsageUnknown or ColabFailure.Unavailable
            or ColabFailure.WrongSession)
        {
            _uncertain = true;
            _usage = null;
        }
        // A faulty worker cancellation callback must not prevent remote cleanup.
        try { _work?.Cancel(); }
        catch (AggregateException) { _uncertain = true; }
        _lifetime?.Cancel();
        _work?.Dispose();
        _lifetime?.Dispose();
        _lifetime = _work = null;
        _job = null;
        bool confirmed = _ledger.Pending == null || await CleanAsync(false);
        if (!confirmed)
        {
            _uncertain = true;
            _usage = null;
        }
        _session.FinishStop(id, confirmed);
        return Snapshot();
    }

    // Reconciliation never allocates. An interrupted allocation without a
    // recorded endpoint needs manual review, even if no named runtime appears.
    internal async Task<ColabStatus> ReconcileAsync(bool manualCleanupConfirmed = false)
    {
        await _gate.WaitAsync();
        try
        {
            if (_ledger.Pending == null || _session.Status.State == ColabSessionState.Running) return Snapshot();
            _uncertain = true;
            var old = _session.Status.SessionId;
            if (old is Guid id) _session.BeginStop(id);
            bool clear = await CleanAsync(manualCleanupConfirmed);
            if (old is Guid generation) _session.FinishStop(generation, clear);
            if (!clear) return Snapshot();
            _lastFailure = ColabFailure.None;
            return new(ColabSessionState.Stopped, null, null, _usage, ColabCleanup.Confirmed);
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> CleanAsync(bool manual)
    {
        using var timeout = new CancellationTokenSource(Cleanup);
        var ct = timeout.Token;
        var owned = _ledger.Pending!;
        try
        {
            await VerifyAccount(owned.Account, ct);
            var list = await _cli.SessionsAsync(ct);
            string name = ColabCli.Name(owned.Id);
            bool Present(ColabAssignment a) => a.Name == name || a.Endpoint == owned.Endpoint;
            if (owned.Endpoint == null && !manual) return false;
            if (list.Any(Present))
            {
                if (list.Count(Present) != 1 || !list.Any(a => a.Name == name && a.Endpoint == owned.Endpoint))
                    return false;
                await VerifyAccount(owned.Account, ct);
                try { await _cli.StopAsync(owned.Id, ct); }
                catch (Exception) { _uncertain = true; }
                await VerifyAccount(owned.Account, ct);
                list = await _cli.SessionsAsync(ct);
                if (list.Any(Present)) return false;
            }
            await VerifyAccount(owned.Account, ct);
            // The pinned CLI can print an empty list after an auth failure with
            // an empty local store. Corroborate absence using a separate reading.
            var u = await _cli.UsageAsync(ct);
            if (!Fresh(u) || u.ActiveAssignments != list.Length) return false;
            decimal? final = null;
            _usage = null;
            if (!_uncertain && owned.Endpoint != null && _rate > 0 && u.Balance >= 0 &&
                (u.UnitsPerHour > 0 || u is { ActiveAssignments: 0, UnitsPerHour: 0 }))
            {
                Meter(u);
                _usage = u;
                final = _estimate;
            }
            // An observed overrun must survive even when the final reading failed.
            _ledger.Close(final ?? Math.Max(owned.Reserved, _estimate));
            return true;
        }
        catch (Exception) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _exit.CancelAsync(); }
        catch (AggregateException) { _uncertain = true; }
        await _gate.WaitAsync();
        try
        {
            if (_session.Status.SessionId is Guid id) await StopLocked(id);
            _ledger.Dispose();
        }
        finally { _gate.Release(); }
    }
}
