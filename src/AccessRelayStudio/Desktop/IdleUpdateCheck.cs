namespace EliteScriptStudio.Desktop;

// One timer and at most one in-flight request per feed. Runs on the window dispatcher.
// Delays are passive, so a closed, busy or offline workspace never spins or blocks input.
internal sealed class IdleUpdateCheck(Func<bool> idle, Func<CancellationToken, Task> check,
    Action<Exception> failed, CancellationToken lifetime, Func<TimeSpan, CancellationToken, Task>? delay = null,
    TimeSpan? normalInterval = null)
{
    internal static readonly TimeSpan WhenBusy = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan NormalInterval = TimeSpan.FromHours(6);
    private CancellationTokenSource? _waiting, _running;
    private int _failures;
    private bool _retry, _suspended;

    internal void Start(TimeSpan first) => Schedule(first);

    internal void CheckSoon()
    {
        if (_running is null) Schedule(TimeSpan.Zero);
    }

    internal void RetryLater()
    {
        if (_running is null) Schedule(Backoff());
        else _retry = true;
    }

    internal void PauseActive() => _running?.Cancel();

    internal void SetSuspended(bool suspended)
    {
        _suspended = suspended;
        if (!suspended) { CheckSoon(); return; }
        var waiting = _waiting;
        _waiting = null;
        waiting?.Cancel();
        PauseActive();
    }

    private TimeSpan Backoff()
    {
        _failures = Math.Min(_failures + 1, 5);
        return TimeSpan.FromMinutes(1 << (_failures - 1));
    }

    private void Schedule(TimeSpan after)
    {
        if (_suspended || lifetime.IsCancellationRequested || _running is not null) return;
        _waiting?.Cancel();
        _waiting = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _ = WaitAndCheckAsync(after, _waiting);
    }

    private async Task WaitAndCheckAsync(TimeSpan after, CancellationTokenSource source)
    {
        using (source)
        {
            try
            {
                await (delay ?? Task.Delay)(after, source.Token);
                if (source.IsCancellationRequested || _waiting != source) return;
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { return; }
            _waiting = null;
            _running = source;
            _retry = false;
            var next = WhenBusy;
            try
            {
                if (!idle()) return;
                await check(source.Token);
                source.Token.ThrowIfCancellationRequested();
                _failures = 0;
                next = normalInterval ?? NormalInterval;
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { /* A foreground operation took priority. */ }
            catch (Exception error)
            {
                next = Backoff();
                failed(error);
            }
            finally
            {
                _running = null;
                if (!lifetime.IsCancellationRequested) Schedule(_retry ? WhenBusy : next);
            }
        }
    }
}
