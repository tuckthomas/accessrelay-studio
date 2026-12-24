using System.Diagnostics;
using AccessRelayStudio;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using AccessRelayStudio.Output;
using Windows.Gaming.Input;

internal static class InputLifetimeChecks
{
    private static readonly HardwareId First = new(1, 1), Second = new(2, 2);

    public static void Run()
    {
        TestSelection();
        TestCableAndBluetooth();
        TestPaddleBinding();
        TestPaddleSource();
        TestDriverPaddles();
        for (int i = 0; i < 5; i++)
        {
            TestShutdown(initializing: false, failRelease: false);
            TestShutdown(initializing: true, failRelease: false);
        }
        TestShutdown(initializing: false, failRelease: true);
        Console.WriteLine("PASS lazy fallback, HID reports, paddle binding and source selection, missing APIs, identity replacement, 10 repeated asynchronous shutdowns, release failure and output neutrality");
    }

    private static void TestCableAndBluetooth()
    {
        ControllerDevice cable = new("cable", "Xbox", 0x045E, 0x0B12, "USB", false, false),
            bluetooth = new("bluetooth", "Xbox", 0x045E, 0x0B13, "Bluetooth", false, false),
            other = new("other", "Another brand", 0x2DC8, 0x3106, "USB", false, false);
        Check(EliteInputMonitor.Choose([bluetooth], "cable") == bluetooth && EliteInputMonitor.Choose([cable], "bluetooth") == cable,
            "The chosen controller was lost when it changed connection");
        Check(EliteInputMonitor.Choose([other], "cable") == other, "A replacement controller was ignored");
        Check(EliteInputMonitor.Choose([other, cable], "cable") == cable, "A present choice was replaced");
        Check(EliteInputMonitor.Choose([other, bluetooth], "cable") is null && EliteInputMonitor.Choose([], "cable") is null,
            "Studio guessed between several controllers");
        foreach (var (instance, vendor, product) in new (string, ushort, ushort)[] {
            (@"USB\VID_2DC8&PID_3106\0123", 0x2DC8, 0x3106),
            (@"HID\{00001812-0000-1000-8000-00805F9B34FB}&DEV&VID_045E&PID_0B13&REV_0517&IG_00\9&1", 0x045E, 0x0B13),
            (@"BTHLEDEVICE\{00001812-0000-1000-8000-00805F9B34FB}_DEV_VID&02045E_PID&0B13_REV&0517\9&1", 0x045E, 0x0B13),
            (@"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6\9&1", 0x054C, 0x0CE6) })
            Check(PhysicalGamepadInventory.TryReadHardwareId(instance, out var hardware) && hardware == new HardwareId(vendor, product),
                "A controller connection was not recognized: " + instance);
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

    private static void TestPaddleBinding()
    {
        var reader = new Reader { CanReportPaddles = true };
        using var slot = new GameInputFallback(() => reader);
        for (int i = 0; i < 3; i++) slot.Refresh(First, true, true, i, wantsPaddles: true);
        Check(reader.Identity == First && reader.Binds == 1, "Valid HID dropped or repeated the paddle binding");
        slot.Refresh(First, true, true, 4);
        Check(!slot.IsBound, "A controller without paddles kept GameInput bound");

        int created = 0;
        var inbox = new Reader();
        using var unsupported = new GameInputFallback(() => { created++; return inbox; });
        for (int i = 0; i < 3; i++) unsupported.Refresh(First, true, true, i, wantsPaddles: true);
        Check(created == 1 && !unsupported.IsBound, "A runtime without paddles was bound beside valid HID");

        Check(GameInputBackground.ConvertPaddles(0x04000000) == PaddleButtons.SmallLeft
            && GameInputBackground.ConvertPaddles(0x10000000) == PaddleButtons.SmallRight
            && GameInputBackground.ConvertPaddles(0x08000000) == PaddleButtons.LargeLeft
            && GameInputBackground.ConvertPaddles(0x20000000) == PaddleButtons.LargeRight
            && GameInputBackground.ConvertPaddles(0x03FFFFFF) == PaddleButtons.None, "Paddle bits misread");
    }

    private static void TestPaddleSource()
    {
        const PaddleButtons none = PaddleButtons.None, left = PaddleButtons.SmallLeft, right = PaddleButtons.LargeRight;
        var source = new PaddleSourceSelector();
        Check(source.Sample(left, none, none) == (left, left) && source.Sample(left, none, none) == (left, none)
            && source.Sample(none, none, none) == (none, none), "Direct press did not give one edge");
        Check(source.Sample(none, none, right) == (none, right), "Keypad tap between polls was lost");

        source.Reset();
        Check(source.Sample(left, none, none) == (left, left) && source.Sample(left, left, left) == (left, none)
            && source.Sample(none, none, none) == (none, none), "One paddle reported twice started two presses");
        Check(source.Sample(left, none, none) == (none, none) && source.Sample(left, right, right) == (right, right)
            && source.Sample(none, none, none) == (none, none), "Direct paddle fired beside a different keypad mapping");
        Check(source.Sample(left, none, none).Pressed == none && source.Sample(none, none, none).Held == none
            && source.Sample(left, none, none) == (left, left), "Default profile did not take the paddles back");
    }

    // Packets captured from an Elite Series 2 on firmware 5.17 by cable.
    private static void TestDriverPaddles()
    {
        const string arrival = "7EED8B1B2D6700005E04000B050017000600000005060100010001000000000000";
        const string controls = "0000000000001BFFC803D3F335FF", clocks = "1A93718D7196718D";
        HardwareId elite = new(0x045E, 0x0B00);
        static byte[] Packet(byte command, string payload, byte flags = 0, byte device = 1)
        {
            byte[] body = Convert.FromHexString(payload), packet = new byte[20 + body.Length];
            (packet[0], packet[8], packet[9], packet[12]) = (device, command, flags, (byte)body.Length);
            body.CopyTo(packet, 20);
            return packet;
        }
        static string Report(byte paddles, byte profile = 0) =>
            controls + $"{paddles:X2}0000000000{profile:X2}" + new string('0', 36) + clocks;

        Check(Convert.FromHexString(Report(8)).Length == 47, "Captured report length changed");
        var driver = new XboxDriverPackets();
        driver.Observe(Packet(0x20, Report(8)));
        Check(!driver.TryRead(elite, out _, out _), "An unannounced controller was read");
        driver.Observe(Packet(0x02, arrival, 0x20));
        Check(driver.TryRead(elite, out var held, out _) && held == PaddleButtons.None && !driver.TryRead(First, out _, out _), "The controller was not recognized");
        foreach (var (bits, paddles) in new (byte, PaddleButtons)[] { (1, PaddleButtons.SmallRight), (2, PaddleButtons.LargeRight), (4, PaddleButtons.SmallLeft),
            (8, PaddleButtons.LargeLeft), (0x0A, PaddleButtons.LargeLeft | PaddleButtons.LargeRight), (0, PaddleButtons.None) })
        {
            driver.Observe(Packet(0x20, Report(bits)));
            Check(driver.TryRead(elite, out held, out bool profile) && held == paddles && !profile, $"Paddle bit {bits} was read as {held}");
        }
        driver.Observe(Packet(0x20, Report(2, profile: 3)));
        Check(driver.TryRead(elite, out held, out bool active) && held == PaddleButtons.None && active, "A mapped paddle was also read directly");
        driver.Observe(Packet(0x20, Report(2)));
        driver.Observe(Packet(0xE0, "0100000000000000", 0x20));
        Check(driver.TryRead(elite, out held, out _) && held == PaddleButtons.LargeRight, "Gaining focus released a paddle");
        driver.Observe(Packet(0xE0, "0000000000000000", 0x20));
        Check(driver.TryRead(elite, out held, out _) && held == PaddleButtons.None, "A paddle stayed held after focus was lost");
        driver.Observe(Packet(0x20, Report(2), flags: 1));
        driver.Observe(Packet(0x20, "00"));
        driver.Observe(Packet(0x20, Report(2))[..40]);
        driver.Observe([]);
        Check(driver.TryRead(elite, out held, out _) && held == PaddleButtons.None, "A keypad, short or cut-off packet was read as a paddle");
        driver.Observe(Packet(0x02, arrival, 0x20, device: 2));
        Check(!driver.TryRead(elite, out _, out _), "Studio guessed between two identical controllers");
        Check(!XboxDriverPaddles.Supports(First) && XboxDriverPaddles.Supports(elite), "The driver was opened for the wrong controller");
        using var closed = new XboxDriverPaddles();
        closed.Refresh(First);
        Check(!closed.TryRead(out _, out _), "An unsupported controller reported paddles");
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
        public int Disposals, Binds;
        public bool CanReportPaddles { get; init; }
        private void Owner() => Check(_owner == Environment.CurrentManagedThreadId && Disposals == 0, "Wrong thread or use after release");
        public void Bind(HardwareId? hardware) { Owner(); Identity = hardware; if (hardware.HasValue) Binds++; }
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
