using System.Collections.Immutable;

namespace AccessRelayStudio.Core;

// One instance per trusted workspace. Sharing the host object through the
// narrower interface would still expose its runtime type and other jobs.
internal sealed class ColabWorkspaceJobs(IStudioColabService host, ImmutableHashSet<ColabWorkload> workloads)
    : IColabJobs
{
    private readonly HashSet<Guid> _owned = [];
    private Guid _generation;

    private bool Owns(Guid sessionId, Guid jobId)
    {
        lock (_owned) return _generation == sessionId && _owned.Contains(jobId);
    }

    public async Task<ColabStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var status = await host.GetStatusAsync(cancellationToken);
        return status is { SessionId: Guid session, ActiveJobId: Guid job } && Owns(session, job)
            ? status : status with { ActiveJobId = null };
    }

    public async Task<ColabJobUpdate> SubmitAsync(ColabJob job, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!workloads.Contains(job.Workload))
            return ColabJobUpdate.Reject(job.JobId, ColabFailure.NotApproved);

        var update = await host.SubmitAsync(job, cancellationToken);
        // A duplicate, denied or busy submission never grants access to its ID.
        if (update.State == ColabJobState.Running && update.JobId == job.JobId)
        {
            lock (_owned)
            {
                if (_generation != job.SessionId) _owned.Clear();
                _generation = job.SessionId;
                _owned.Add(job.JobId);
            }
        }
        return update;
    }

    public Task<ColabJobUpdate> ObserveAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken = default) =>
        Owns(sessionId, jobId) ? host.ObserveAsync(sessionId, jobId, cancellationToken) : Unknown(jobId);

    public Task<ColabJobUpdate> CancelAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken = default) =>
        Owns(sessionId, jobId) ? host.CancelAsync(sessionId, jobId, cancellationToken) : Unknown(jobId);

    private static Task<ColabJobUpdate> Unknown(Guid jobId) =>
        Task.FromResult(ColabJobUpdate.Reject(jobId, ColabFailure.UnknownJob));
}
