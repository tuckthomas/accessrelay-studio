using System.Diagnostics;
using EliteScriptStudio;
using EliteScriptStudio.Core;
using EliteScriptStudio.Input;
using EliteScriptStudio.Output;
using Windows.Gaming.Input;

internal static class InputLifetimeChecks
{
    private static readonly HardwareId First = new(1, 1), Second = new(2, 2);

    public static void Run()
    {
        TestSelection();
        for (int i = 0; i < 5; i++)
        {
            TestShutdown(initializing: false, failRelease: false);
            TestShutdown(initializing: true, failRelease: false);
        }
        TestShutdown(initializing: false, failRelease: true);
        Console.WriteLine("PASS lazy fallback, HID reports, missing APIs, identity replacement, 10 repeated asynchronous shutdowns, release failure and output neutrality");
    }

    private static void TestSelection()
    {
        int created = 0;
        var reader = new Reader();
        using var slot = new GameInputFallback(() => { created++; return reader; });
        slot.Reset();
        Check(!slot.IsBound && !slot.TryRead(out _) && created == 0, "Absent controller opened GameInput");
        slot.Refresh(First, true, false, 0);
        Check(slot.WaitingForReport && created == 0, "HID got no first-packet grace");
        slot.Refresh(First, true, true, Stopwatch.Frequency);
        Check(!slot.WaitingForReport && created == 0, "Valid HID opened GameInput");
        slot.Refresh(First, true, false, 2 * Stopwatch.Frequency);
        slot.Reset();
        slot.Refresh(Second, true, false, 3 * Stopwatch.Frequency);
        Check(created == 0, "Previous identity exhausted new device grace");
        slot.Refresh(Second, true, false, 4 * Stopwatch.Frequency);
        Check(created == 1 && reader.Identity == Second && slot.TryRead(out _), "Missing HID report did not enable fallback");
        slot.Reset();
        Check(!slot.TryRead(out _) && !slot.IsBound, "Detached gamepad still readable");
        slot.Refresh(First, false, false, 5 * Stopwatch.Frequency);
        Check(reader.Identity == First && created == 1, "Replacement reused old binding or native singleton was re-created");
        slot.Refresh(First, true, true, 6 * Stopwatch.Frequency);
        Check(!slot.IsBound && !slot.TryRead(out _), "HID recovery left stale fallback input");
        slot.Dispose();
        slot.Dispose();
        Check(reader.Disposals == 1, "Final release repeated");
        int missing = 0;
        using var unavailable = new GameInputFallback(() => { missing++; return null; });
        for (int i = 0; i < 3; i++) unavailable.Refresh(First, false, false, i);
        Check(missing == 1 && !unavailable.TryRead(out _), "Unavailable API retried every scan");
    }

    private static void TestShutdown(bool initializing, bool failRelease)
    {
        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim(!initializing);
        using var draining = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var input = new Input(entered, proceed, draining, release, failRelease);
        var output = new Output();
        var runtime = new StudioRuntime(input, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
        try
        {
            Check(entered.Wait(5000), "No poll");
            runtime.Attach(output);
            var closing = runtime.DisposeAsync().AsTask();
            var repeat = runtime.DisposeAsync().AsTask();
            Check(!closing.IsCompleted && !repeat.IsCompleted, "Close returned before native drain");
            proceed.Set();
            Check(draining.Wait(5000), "No drain");
            Check(output.Neutralized == 1 && output.Disposals == 1 && !input.Reserved, "Output still active during native drain");
            int polls = input.Polls;
            Check(input.Ended == 1 && input.Disposals == 0, "Window resources released during native drain");
            release.Set();
            try { Task.WhenAll(closing, repeat).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Check(!failRelease, "Release error was swallowed"); }
            catch (InvalidOperationException error) when (failRelease && error.InnerException?.Message == "Simulated release") { }
            runtime.Dispose();
            Check(input.Polls == polls && input.Ended == 1 && input.Disposals == 1 && input.Reader.Disposals == 1, "Late read or duplicate release");
            Check(output.Neutralized == 1 && output.Disposals == 1 && !output.LateWrite, "Output reactivated after close");
        }
        finally { proceed.Set(); release.Set(); runtime.Dispose(); }
    }

    private sealed class Reader : IGameInputReader
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        public HardwareId? Identity;
        public bool IsBound => Identity.HasValue;
        public int Disposals;
        private void Owner() => Check(_owner == Environment.CurrentManagedThreadId && Disposals == 0, "Wrong thread or use after release");
        public void Bind(HardwareId? hardware) { Owner(); Identity = hardware; }
        public bool TryRead(out GamepadReading reading) { Owner(); reading = default; return IsBound; }
        public void Dispose() { Owner(); Identity = null; Disposals++; }
    }

    private sealed class Input(ManualResetEventSlim entered, ManualResetEventSlim proceed, ManualResetEventSlim draining,
        ManualResetEventSlim release, bool failRelease) : IControllerInput
    {
        private GameInputFallback? _slot;
        public Reader Reader = null!;
        public int Polls, Ended, Disposals;
        public bool Reserved;
        public ControllerSample Poll()
        {
            Polls++;
            if (_slot is null)
            {
                _slot = new(() =>
                {
                    entered.Set();
                    Check(proceed.Wait(5000), "Close blocked during creation");
                    return Reader = new();
                });
                _slot.Refresh(First, false, false, 0);
            }
            Check(_slot.TryRead(out _), "Input lost");
            return new(true, default, "Simulated", "verification", false, "", default, default, 1);
        }
        public void SelectDevice(string? id) { }
        public void SetVirtualOutputActive(bool active) => Reserved = active;
        public void EndPolling()
        {
            Ended++;
            _slot!.Reset();
            draining.Set();
            Check(release.Wait(5000), "Caller blocked during release");
            _slot.Dispose();
            if (failRelease) throw new InvalidOperationException("Simulated release");
        }
        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    private sealed class Output : IControllerOutput
    {
        public int Neutralized, Disposals;
        public bool LateWrite;
        public string Status => "Simulated";
        public bool IsAvailable => true;
        public bool TryWrite(ControllerState state) { LateWrite |= Neutralized != 0; return true; }
        public void Neutralize() => Neutralized++;
        public void Dispose() => Disposals++;
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
