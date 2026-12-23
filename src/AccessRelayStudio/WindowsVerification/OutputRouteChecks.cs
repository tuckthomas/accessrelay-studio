using AccessRelayStudio;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using AccessRelayStudio.Output;

internal static class OutputRouteChecks
{
    private sealed class Destination(bool available = true) : IControllerOutput
    {
        private int _reports, _open = 1;
        internal volatile bool Lost;
        internal bool Open => Volatile.Read(ref _open) != 0;
        internal int Reports => Volatile.Read(ref _reports);
        public string Status => available ? "Ready" : "Driver missing.";
        public bool IsAvailable => available;
        public bool TryWrite(ControllerState state) { if (Lost) return false; Interlocked.Increment(ref _reports); return true; }
        public void Neutralize() { }
        public void Dispose() => Volatile.Write(ref _open, 0);
    }

    internal static async Task RunAsync()
    {
        using var input = new FakeControllerInput();
        using var runtime = new StudioRuntime(input, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
        bool driver = true, consoleSelected = true;
        TaskCompletionSource? gate = null;
        Destination? computer = null, console = null, attached = null;
        string? stopped = null;
        var router = new ControllerOutputRouter(() => runtime, async _ =>
        {
            if (gate is not null) await gate.Task;
            return computer = new Destination(driver);
        })
        { Console = () => attached = console, ConsoleSelected = () => consoleSelected, Stopped = message => stopped = message };

        // No console is needed to start, and scripts follow the controller between destinations.
        await router.StartAsync();
        runtime.SetScriptsEnabled(true);
        Check(runtime.HasOutput && computer is { Open: true } && router.On, "The controller did not start without a console.");
        Reports(computer!);
        var first = computer!;
        console = new();
        router.Update(0);
        Check(!first.Open && attached is { Open: true } && runtime.HasOutput && runtime.ScriptsEnabled, "The console did not take over from the PC alone.");
        Reports(console); int before = first.Reports; Thread.Sleep(40);
        Check(first.Reports == before, "Input reached the PC and the console together.");

        // Leaving never shows the controller as stopped, even while the PC destination is still opening.
        var left = console; console = null; gate = new();
        router.LeaveConsole();
        Check(!left.Open && runtime.HasOutput && runtime.ScriptsEnabled && router.Opening, "Leaving the console stopped the controller.");
        gate.SetResult(); await router.Pending; gate = null;
        Check(computer is { Open: true } && computer != first && runtime.ScriptsEnabled, "The controller did not return to the PC.");

        // A dropped console behaves the same and is not retried at once.
        console = new(); router.Update(10); left = console; left.Lost = true;
        Wait(() => !runtime.HasOutput);
        console = new(); router.Update(20); await router.Pending; router.Update(30);
        Check(runtime.HasOutput && runtime.ScriptsEnabled && console.Reports == 0, "A failing console was rejoined immediately.");
        router.Update(20 + ControllerOutputRouter.ConsoleRetryMs);
        Reports(console);

        // Stop stays stopped with a console present, also when it arrives while the PC destination opens.
        router.Stop(); router.Update(60_000);
        Check(!runtime.HasOutput && !runtime.ScriptsEnabled && !router.On, "A stopped controller restarted.");
        console = null; gate = new();
        var start = router.StartAsync(); console = new(); gate.SetResult(); await start; gate = null;
        Check(computer is { Open: false } && attached == console && runtime.HasOutput, "A console that connected during start was missed.");

        // Without the PC driver, scripts wait for the console. Away from console play that is an error.
        router.Stop(); console = null; driver = false;
        await router.StartAsync();
        Check(runtime.HasOutput && router.On, "Scripts needed a connected console.");
        console = new(); router.Update(120_000); Reports(console);
        router.Stop(); console = null; consoleSelected = false;
        try { await router.StartAsync(); throw new Exception("A missing driver was not reported."); }
        catch (InvalidOperationException) { }
        Check(!runtime.HasOutput && !router.On, "A failed start left the controller on.");
        consoleSelected = true; await router.StartAsync(); consoleSelected = false; router.Update(180_000); await router.Pending;
        Check(!runtime.HasOutput && stopped == "Driver missing.", "The controller stopped without an explanation.");

        // Losing the virtual controller itself still stops the controller.
        driver = true; await router.StartAsync(); computer!.Lost = true;
        Wait(() => !runtime.HasOutput); router.Update(240_000);
        Check(!router.On && !runtime.HasOutput, "A failed virtual controller was reopened in a loop.");
        Console.WriteLine("PASS controller starts without a console, moves both ways with scripts running, uses one destination and respects Stop.");
    }

    private static void Reports(Destination destination) => Wait(() => destination.Reports > 2);
    private static void Wait(Func<bool> condition)
    { if (!SpinWait.SpinUntil(condition, 3000)) throw new Exception("The controller output did not change in time."); }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
