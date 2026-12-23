using AccessRelayStudio.Core;

namespace AccessRelayStudio.Output;

/// <summary>Sends a running controller to one destination at a time: this PC, or a console while one is connected.</summary>
/// <remarks>Consoles come and go without stopping the controller or its scripts. Use from the window thread.</remarks>
internal sealed class ControllerOutputRouter(Func<StudioRuntime?> runtime, Func<CancellationToken, Task<IControllerOutput>> openComputer)
{
    internal const long ConsoleRetryMs = 5000;
    private enum Route { Off, Computer, Console, Waiting }
    private Route _route;
    private CancellationTokenSource? _opening;
    private Task _open = Task.CompletedTask;
    private long _consoleRetryAt;

    /// <summary>Attaches to the connected console, or returns null while there is none to attach to.</summary>
    internal Func<IControllerOutput?>? Console { get; set; }
    /// <summary>True while the player has chosen to play on a console, connected or not.</summary>
    internal Func<bool>? ConsoleSelected { get; set; }
    /// <summary>Reports a controller that stopped because it could not return to the PC.</summary>
    internal Action<string>? Stopped { get; set; }
    internal bool Opening => !_open.IsCompleted;
    internal bool On => _route != Route.Off;
    internal Task Pending => _open;

    private StudioRuntime Runtime => runtime() ?? throw new InvalidOperationException("The controller engine is not available.");

    internal Task StartAsync()
    {
        if (JoinConsole() || Runtime.HasOutput) return Task.CompletedTask;
        return Opening ? _open : Open(OpenComputerAsync);
    }

    internal void Stop()
    {
        _route = Route.Off;
        _opening?.Cancel();
        runtime()?.StopOutput(stopScripts: true);
    }

    /// <summary>Neutralizes the console and moves a running controller back to this PC.</summary>
    internal void LeaveConsole()
    {
        if (_route != Route.Console || runtime() is not { } engine) return;
        // Scripts keep running, and nothing sees the controller as stopped, while the virtual controller opens.
        engine.Attach(new WaitingOutput("Moving the controller back to this PC."));
        _route = Route.Waiting;
        if (!Opening) _ = Open(ReturnToComputerAsync);
    }

    /// <summary>Follows consoles that connect or drop. Called regularly.</summary>
    internal void Update(long nowMs)
    {
        if (_route == Route.Off || runtime() is not { } engine) return;
        if (!engine.HasOutput)
        {
            // Losing the virtual controller stops the controller. Losing a console does not.
            if (_route == Route.Console) { _consoleRetryAt = nowMs + ConsoleRetryMs; LeaveConsole(); }
            else if (!Opening) _route = Route.Off;
        }
        else if (_route != Route.Console && nowMs >= _consoleRetryAt && JoinConsole()) { }
        else if (_route == Route.Waiting && !Opening && ConsoleSelected?.Invoke() != true) _ = Open(ReturnToComputerAsync);
    }

    private bool JoinConsole()
    {
        if (_route == Route.Console && Runtime.HasOutput) return true;
        if (Console?.Invoke() is not { } console) return false;
        // Attach releases the virtual controller first, so input never reaches both.
        Runtime.Attach(console);
        _route = Route.Console;
        return true;
    }

    private Task Open(Func<CancellationToken, Task> open)
    {
        _opening?.Dispose();
        _opening = new();
        return _open = open(_opening.Token);
    }

    private async Task ReturnToComputerAsync(CancellationToken cancellation)
    {
        try { await OpenComputerAsync(cancellation); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (_route != Route.Waiting) return;
            Stop();
            Stopped?.Invoke(error.Message);
        }
    }

    private async Task OpenComputerAsync(CancellationToken cancellation)
    {
        var engine = Runtime;
        IControllerOutput? output = null;
        try
        {
            engine.ReserveVirtualOutput();
            output = await openComputer(cancellation);
            cancellation.ThrowIfCancellationRequested();
            // A console may have connected in the meantime.
            if (JoinConsole()) return;
            if (output.IsAvailable) { engine.Attach(output); output = null; _route = Route.Computer; return; }
            if (ConsoleSelected?.Invoke() != true) throw new InvalidOperationException(output.Status);
            engine.Attach(new WaitingOutput("Scripts are running, but nothing receives the controller until your console connects. " + output.Status));
            _route = Route.Waiting;
        }
        finally
        {
            output?.Dispose();
            engine.ReleaseVirtualOutputReservation();
        }
    }

    /// <summary>Keeps the controller and its scripts running while no destination is ready.</summary>
    private sealed class WaitingOutput(string status) : IControllerOutput
    {
        public string Status => status;
        public bool IsAvailable => true;
        public bool UsesVirtualDevice => false;
        public bool TryWrite(ControllerState state) => true;
        public void Neutralize() { }
        public void Dispose() { }
    }
}
