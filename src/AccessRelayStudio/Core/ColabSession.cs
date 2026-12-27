using System.Collections.Immutable;

namespace AccessRelayStudio.Core;

/// <summary>
/// Account checks and remaining included allowance come from the host ledger, never a plugin.
/// A balance is pooled and cannot prove eligibility. Use null usage on a failed refresh.
/// </summary>
internal sealed record ColabAccess(Guid VerifiedAccountId, bool IncludedAllowanceConfirmed,
    decimal RemainingIncludedUnits, ColabAccountUsage? Usage)
{
    internal ColabFailure Check(DateTimeOffset now, decimal ceiling, decimal reserve, bool running)
    {
        if (VerifiedAccountId == Guid.Empty) return ColabFailure.SignInRequired;
        if (!IncludedAllowanceConfirmed) return ColabFailure.NotApproved;
        if (Usage is not { Balance: >= 0, UnitsPerHour: >= 0, ActiveAssignments: >= 0 }
            || Usage.ObservedAt > now || now - Usage.ObservedAt > TimeSpan.FromMinutes(1)
            || (running && Usage.ActiveAssignments == 0)
            || (Usage.ActiveAssignments > 0 && Usage.UnitsPerHour == 0))
            return ColabFailure.UsageUnknown;
        return RemainingIncludedUnits <= 0 || Usage.Balance <= reserve ||
            ceiling > RemainingIncludedUnits || ceiling > Usage.Balance - reserve
            ? ColabFailure.InsufficientUnits : ColabFailure.None;
    }
}

/// <summary>
/// One instance per host. Serialize transitions, never CLI or file I/O. Stage 3 owns transport,
/// reconciliation after process restart, continuous metering and physical teardown.
/// </summary>
internal sealed class ColabSession(TimeProvider clock)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ColabJobUpdate> _updates = [];
    private Guid _accountId;
    private Guid _generation;
    private ColabStatus _status = new(ColabSessionState.Disconnected, null, null, null, ColabCleanup.None);
    private ColabStartRequest? _start;
    private ColabJob? _active;
    private long _startedAt;
    private long _submittedAt;
    private decimal _chargedEstimate;

    internal ColabStatus Status { get { lock (_gate) return _status; } }

    internal ColabStatus Connect(ColabAccess access)
    {
        lock (_gate)
        {
            if (_status.SessionId != null) return _status with { Failure = ColabFailure.Busy };
            var failure = access.Check(clock.GetUtcNow(), 0, 0, false);
            _updates.Clear();
            _generation = Guid.Empty;
            _accountId = access.VerifiedAccountId;
            return _status = new(failure == ColabFailure.None ? ColabSessionState.Ready : ColabSessionState.Disconnected,
                null, null, access.Usage, ColabCleanup.None, failure);
        }
    }

    internal ColabStatus BeginStart(ColabStartRequest request, ColabAccess access)
    {
        lock (_gate)
        {
            if (_status.State == ColabSessionState.CleanupUnconfirmed) return _status;
            if (_status.State is not (ColabSessionState.Ready or ColabSessionState.Stopped))
                return _status with { Failure = _status.SessionId == null ? ColabFailure.Unavailable : ColabFailure.Busy };
            if (request.Limits is not { MaxComputeUnits: > 0 } || request.Limits.MaxDuration <= TimeSpan.Zero
                || request.ReserveUnits < 0 || !Enum.IsDefined(request.Accelerator)
                || request.Accelerator == ColabAccelerator.Unspecified)
                return _status with { Failure = ColabFailure.InvalidRequest };
            if (access.VerifiedAccountId != _accountId) return _status with { Failure = ColabFailure.SignInRequired };
            var failure = access.Check(clock.GetUtcNow(), request.Limits.MaxComputeUnits, request.ReserveUnits, false);
            if (failure != ColabFailure.None) return _status with { Failure = failure, AccountUsage = access.Usage };

            _updates.Clear();
            _chargedEstimate = 0;
            _start = request;
            _startedAt = clock.GetTimestamp();
            _generation = Guid.NewGuid();
            return _status = new(ColabSessionState.Starting, _generation, null, access.Usage, ColabCleanup.Pending);
        }
    }

    // Generation checks prevent stale stop, allocation and result callbacks from touching a new session.
    internal ColabStatus Started(Guid sessionId, ColabAccess access)
    {
        lock (_gate)
        {
            if (_status.SessionId != sessionId || _status.State != ColabSessionState.Starting)
                return _status with { Failure = ColabFailure.WrongSession };
            var failure = access.Check(clock.GetUtcNow(), 0, _start!.ReserveUnits, true);
            if (access.VerifiedAccountId != _accountId) failure = ColabFailure.SignInRequired;
            if (clock.GetElapsedTime(_startedAt) >= _start.Limits.MaxDuration) failure = ColabFailure.TimedOut;
            return _status = _status with
            {
                State = failure == ColabFailure.None ? ColabSessionState.Running : ColabSessionState.Stopping,
                AccountUsage = access.Usage, Failure = failure
            };
        }
    }

    internal ColabJobUpdate Submit(ColabJob job, ColabPolicy policy, ColabAccess access, bool manifestApproved)
    {
        lock (_gate)
        {
            if (_status.SessionId != job.SessionId) return ColabJobUpdate.Reject(job.JobId, ColabFailure.WrongSession);
            if (_updates.ContainsKey(job.JobId)) return ColabJobUpdate.Reject(job.JobId, ColabFailure.Duplicate);
            if (_active != null) return ColabJobUpdate.Reject(job.JobId, ColabFailure.Busy);
            if (_status.State != ColabSessionState.Running) return ColabPolicy.Reject(job, ColabFailure.Unavailable);
            var failure = policy.Validate(job, manifestApproved);
            if (failure != ColabFailure.None) return ColabPolicy.Reject(job, failure);
            var limits = _start!.Limits;
            if (access.VerifiedAccountId != _accountId) return ColabPolicy.Reject(job, ColabFailure.SignInRequired);
            failure = access.Check(clock.GetUtcNow(), job.Limits.MaxComputeUnits, _start.ReserveUnits, true);
            _status = _status with { AccountUsage = access.Usage };
            if (failure != ColabFailure.None) return ColabPolicy.Reject(job, failure);
            if (job.Limits.MaxComputeUnits > limits.MaxComputeUnits - _chargedEstimate)
                return ColabPolicy.Reject(job, ColabFailure.InsufficientUnits);
            if (job.Limits.MaxDuration > limits.MaxDuration - clock.GetElapsedTime(_startedAt))
                return ColabJobUpdate.Reject(job.JobId, ColabFailure.TimedOut);

            _submittedAt = clock.GetTimestamp();
            _active = job;
            _status = _status with { ActiveJobId = job.JobId };
            return _updates[job.JobId] = new(job.JobId, ColabJobState.Running, ColabFailure.None, 0, null, []);
        }
    }

    internal ColabJobUpdate Observe(Guid sessionId, Guid jobId)
    {
        lock (_gate) return _generation == sessionId && _updates.TryGetValue(jobId, out var update)
            ? update : ColabJobUpdate.Reject(jobId, ColabFailure.UnknownJob);
    }

    internal bool Report(Guid sessionId, Guid jobId, int percent, decimal estimatedUnits)
    {
        lock (_gate)
        {
            if (!IsRunning(sessionId, jobId) || DeadlineExpired() || percent is < 0 or >= 100
                || estimatedUnits > _active!.Limits.MaxComputeUnits) return false;
            var old = _updates[jobId];
            if (percent < old.Percent || estimatedUnits < old.EstimatedJobUnits.GetValueOrDefault()) return false;
            _updates[jobId] = old with { Percent = percent, EstimatedJobUnits = estimatedUnits };
            return true;
        }
    }

    internal ColabJobUpdate Cancel(Guid sessionId, Guid jobId)
    {
        lock (_gate)
        {
            var update = Observe(sessionId, jobId);
            if (update.State != ColabJobState.Running) return update;
            // Keep the slot reserved until the worker acknowledges cancellation or teardown completes.
            return _updates[jobId] = update with { State = ColabJobState.Cancelled, Failure = ColabFailure.Cancelled };
        }
    }

    internal bool AcknowledgeCancellation(Guid sessionId, Guid jobId)
    {
        lock (_gate)
        {
            if (_status.SessionId != sessionId || _active?.JobId != jobId ||
                _updates[jobId].State != ColabJobState.Cancelled) return false;
            ReleaseJob();
            return true;
        }
    }

    internal bool Finish(Guid sessionId, Guid jobId, ImmutableArray<ColabArtifact> results,
        decimal? estimatedUnits, ColabFailure failure = ColabFailure.None)
    {
        lock (_gate)
        {
            if (!IsRunning(sessionId, jobId)) return false;
            var old = _updates[jobId];
            var job = _active!;
            if (estimatedUnits < old.EstimatedJobUnits.GetValueOrDefault() || estimatedUnits > job.Limits.MaxComputeUnits)
                failure = ColabFailure.UsageUnknown;
            if (DeadlineExpired()) failure = ColabFailure.TimedOut;
            if (failure == ColabFailure.None && (!ColabPolicy.ValidArtifacts(results)
                || !results.Select(a => a.Kind).SequenceEqual(job.Outputs)
                || results.Any(a => job.Inputs.Any(input => input.Id == a.Id))))
                failure = ColabFailure.TransferFailed;
            bool ok = failure == ColabFailure.None;
            _updates[jobId] = old with
            {
                State = ok ? ColabJobState.Completed : ColabJobState.Failed, Failure = failure,
                Results = ok ? results : [], Percent = ok ? 100 : old.Percent,
                EstimatedJobUnits = failure == ColabFailure.UsageUnknown ? null : estimatedUnits
            };
            ReleaseJob();
            return true;
        }
    }

    private bool IsRunning(Guid sessionId, Guid jobId) => _status.SessionId == sessionId &&
        _status.State == ColabSessionState.Running && _active?.JobId == jobId && _updates[jobId].State == ColabJobState.Running;

    private bool DeadlineExpired() => clock.GetElapsedTime(_submittedAt) >= _active!.Limits.MaxDuration ||
        clock.GetElapsedTime(_startedAt) >= _start!.Limits.MaxDuration;

    private void ReleaseJob()
    {
        // Without a final estimate, reserve the full job ceiling for admission purposes.
        var update = _updates[_active!.JobId];
        _chargedEstimate += update.State == ColabJobState.Completed && update.EstimatedJobUnits is decimal units
            ? units : _active.Limits.MaxComputeUnits;
        _active = null;
        _status = _status with { ActiveJobId = null };
    }

    internal ColabStatus BeginStop(Guid sessionId)
    {
        lock (_gate)
        {
            if (_status.SessionId != sessionId) return _status with { Failure = ColabFailure.WrongSession };
            if (_active != null) Cancel(sessionId, _active.JobId);
            return _status = _status with { State = ColabSessionState.Stopping, Cleanup = ColabCleanup.Pending };
        }
    }

    internal ColabStatus FinishStop(Guid sessionId, bool confirmed)
    {
        lock (_gate)
        {
            if (_status.SessionId != sessionId || _status.State != ColabSessionState.Stopping)
                return _status with { Failure = ColabFailure.WrongSession };
            if (!confirmed)
                return _status = _status with { State = ColabSessionState.CleanupUnconfirmed,
                    Cleanup = ColabCleanup.Unconfirmed, Failure = ColabFailure.CleanupRequired };
            _active = null;
            _start = null;
            return _status = new(ColabSessionState.Stopped, null, null, null, ColabCleanup.Confirmed);
        }
    }
}
