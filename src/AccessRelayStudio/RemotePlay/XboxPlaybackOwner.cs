namespace AccessRelayStudio.RemotePlay;

internal interface IXboxPlayback
{
    Task Ready { get; }
    Task Completion { get; }
    bool Stopping { get; }
    void Cancel();
}

// Both surfaces issue commands on the desktop dispatcher. Only the transport's Cancel
// callback runs on a cancellation thread. Window creation and release stay with the host.
internal sealed class XboxPlaybackOwner<T> where T : class, IXboxPlayback
{
    internal T? Current { get; private set; }
    internal Task Shutdown { get; private set; } = Task.CompletedTask;
    private Action? _neutralize;
    private bool _opening;

    internal async Task ConnectAsync(Func<T> create, Action<T> present,
        Action<T> release, Action neutralize, CancellationToken cancellation)
    {
        if (_opening || Current != null || !Shutdown.IsCompleted)
            throw new InvalidOperationException("An Xbox session is still active or closing.");
        _opening = true;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var connection = create();
            Current = connection;
            _neutralize = neutralize;
            Shutdown = FinishAsync(connection, release);
            using var registration = cancellation.Register(connection.Cancel);
            try
            {
                if (Current == connection && !connection.Stopping) present(connection);
                await connection.Ready;
                cancellation.ThrowIfCancellationRequested();
                if (Current != connection || connection.Stopping)
                    throw new OperationCanceledException("Xbox playback closed.");
            }
            catch
            {
                await DisconnectAsync();
                throw;
            }
        }
        finally { _opening = false; }
    }

    // A late close callback from a previous window cannot stop its replacement.
    internal void Stop(T connection)
    {
        if (Current != connection || connection.Stopping) return;
        try { Neutralize(); }
        finally { connection.Cancel(); }
    }

    internal Task DisconnectAsync()
    {
        if (Current is { } connection) Stop(connection);
        return Shutdown;
    }

    private void Neutralize()
    {
        var stop = _neutralize;
        _neutralize = null;
        stop?.Invoke();
    }

    private async Task FinishAsync(T connection, Action<T> release)
    {
        try { await connection.Completion; }
        finally
        {
            Current = null;
            try { Neutralize(); }
            finally { release(connection); }
        }
    }
}
