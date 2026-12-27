using AccessRelayStudio.Core;

// For verification projects only. No process, network, billing, storage or model dependencies.
internal sealed class FakeColabService(TimeProvider clock) : IStudioColabService
{
    internal ColabSession Session { get; } = new(clock);
    internal ColabPolicy Policy { get; set; } = ColabPolicy.LocalOnly;
    internal ColabAccess Access { get; set; } = new(Guid.NewGuid(), true, 8,
        new ColabAccountUsage(12, 0, 0, clock.GetUtcNow()));
    internal ColabJob? Approved { get; set; }
    internal bool ConfirmStop { get; set; } = true;
    internal int Allocations { get; private set; }

    public Task<ColabStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Session.Status);
    }

    public Task<ColabStatus> StartAsync(ColabStartRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = Session.BeginStart(request, Access);
        if (start.Failure != ColabFailure.None || start.State != ColabSessionState.Starting)
            return Task.FromResult(start);
        Allocations++;
        Access = Access with { Usage = new(Access.Usage!.Balance, 2, 1, clock.GetUtcNow()) };
        return Task.FromResult(Session.Started(start.SessionId!.Value, Access));
    }

    public Task<ColabJobUpdate> SubmitAsync(ColabJob job, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Session.Submit(job, Policy, Access, ReferenceEquals(job, Approved)));
    }

    public Task<ColabJobUpdate> ObserveAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Session.Observe(sessionId, jobId));
    }

    public Task<ColabJobUpdate> CancelAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Session.Cancel(sessionId, jobId));
    }

    public Task<ColabStatus> StopAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stop = Session.BeginStop(sessionId);
        if (stop.State != ColabSessionState.Stopping || stop.SessionId != sessionId) return Task.FromResult(stop);
        return Task.FromResult(Session.FinishStop(sessionId, ConfirmStop));
    }
}
