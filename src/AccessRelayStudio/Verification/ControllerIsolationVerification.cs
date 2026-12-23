using System.Collections.Immutable;
using AccessRelayStudio.Core;

internal static class ControllerIsolationVerification
{
    private const string Studio = @"\Device\HarddiskVolume3\Studio\AccessRelayStudio.exe", Other = @"\Device\HarddiskVolume3\Other.exe";

    internal static void Run()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"AccessRelay.Isolation.{Guid.NewGuid():N}");
        try { Driver(directory); }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        Policy();
    }

    private static void Driver(string directory)
    {
        string record = Path.Combine(directory, "hidden.restore");
        var driver = new FakeDriver();
        ControllerIsolation Create() => new(driver, () => Studio, record);

        // A clean driver returns to exactly how it was.
        var isolation = Create();
        isolation.Release();
        Equal(0, driver.Writes);
        isolation.Hide([@"HID\A", @"USB\A"]);
        Check(driver.State.Active && Same(driver.State.Devices, @"HID\A", @"USB\A") && Same(driver.State.Applications, Studio));
        // Another controller replaces the first.
        isolation.Hide([@"HID\B"]);
        Check(Same(driver.State.Devices, @"HID\B"));
        isolation.Release();
        Check(!driver.State.Active && driver.State.Devices.IsEmpty && driver.State.Applications.IsEmpty && !isolation.NeedsRestore);

        // A crash leaves the record, and the next start undoes it.
        Create().Hide([@"HID\A"]);
        Check(Create().NeedsRestore);
        Create().Release();
        Check(!driver.State.Active && driver.State.Devices.IsEmpty && !Create().NeedsRestore);

        // Another tool's settings stay, including a device both hide.
        driver.State = new(true, false, [@"HID\Wheel", @"hid\a"], [Other]);
        isolation.Hide([@"HID\A", @"HID\B"]);
        Check(Same(driver.State.Devices, @"HID\Wheel", @"hid\a", @"HID\B") && Same(driver.State.Applications, Other, Studio));
        isolation.Release();
        Check(driver.State.Active && Same(driver.State.Devices, @"HID\Wheel", @"hid\a"));

        // Settings that would change what other tools hide are refused untouched.
        foreach (var state in new[] { new IsolationState(false, false, [@"HID\Wheel"], []), new IsolationState(true, true, [], []) })
        {
            driver.State = state; driver.Writes = 0;
            Throws(() => isolation.Hide([@"HID\A"]));
            Check(driver.Writes == 0 && !isolation.NeedsRestore);
        }
        Throws(() => isolation.Hide([]));

        // A failure part way is undone.
        driver.State = new(false, false, [], []); driver.FailActivate = true;
        Throws(() => isolation.Hide([@"HID\A"]));
        Check(!driver.State.Active && driver.State.Devices.IsEmpty && driver.State.Applications.IsEmpty && !isolation.NeedsRestore);
        driver.FailActivate = false;

        // If undoing fails as well, the record survives.
        isolation.Hide([@"HID\A"]);
        driver.FailRead = true; Throws(isolation.Release); Check(isolation.NeedsRestore);
        driver.FailRead = false; isolation.Release(); Check(driver.State.Devices.IsEmpty);
    }

    private static void Policy()
    {
        var policy = new ControllerIsolationPolicy();
        Equal(IsolationStep.None, policy.Observe(true, false, "a", 0));
        Equal(IsolationStep.Hide, policy.Observe(true, true, "a", 250)); Equal(IsolationStep.None, policy.Observe(true, true, "a", 500));
        // Well after hiding, a controller that goes away stays hidden for its return.
        Equal(IsolationStep.None, policy.Observe(true, true, null, 20_000)); Equal(IsolationStep.None, policy.Observe(true, true, null, 40_000));
        Equal(IsolationStep.None, policy.Observe(true, true, "a", 41_000));
        Equal(IsolationStep.Hide, policy.Observe(true, true, "b", 42_000));
        // Output that moves to another destination keeps the controller hidden. Output that stops does not.
        Equal(IsolationStep.None, policy.Observe(true, false, "b", 43_000)); Equal(IsolationStep.None, policy.Observe(true, true, "b", 46_000));
        Equal(IsolationStep.None, policy.Observe(true, false, "b", 47_000)); Equal(IsolationStep.None, policy.Observe(true, false, "b", 51_999));
        Equal(IsolationStep.Release, policy.Observe(true, false, "b", 52_000)); Equal(IsolationStep.None, policy.Observe(true, false, "b", 52_250));

        // Input that vanishes right after hiding is given back, and not hidden again until the next start.
        Equal(IsolationStep.Hide, policy.Observe(true, true, "b", 60_000));
        Equal(IsolationStep.None, policy.Observe(true, true, null, 61_000));
        Equal(IsolationStep.Release, policy.Observe(true, true, null, 63_000)); Check(policy.LostInput);
        Equal(IsolationStep.None, policy.Observe(true, true, "b", 64_000)); Check(policy.LostInput);
        Equal(IsolationStep.None, policy.Observe(true, false, "b", 65_000)); Equal(IsolationStep.None, policy.Observe(true, false, "b", 70_000));
        Equal(IsolationStep.Hide, policy.Observe(true, true, "b", 71_000)); Check(!policy.LostInput);
        policy.Failed();
        Equal(IsolationStep.None, policy.Observe(true, true, "b", 72_000));
        Equal(IsolationStep.None, policy.Observe(false, true, "b", 73_000));
        Equal(IsolationStep.Hide, policy.Observe(true, true, "b", 74_000)); Equal(IsolationStep.Release, policy.Observe(false, true, "b", 75_000));
    }

    private sealed class FakeDriver : IIsolationDriver
    {
        public IsolationState State = new(false, false, [], []);
        public int Writes;
        public bool FailActivate, FailRead;
        public IsolationState Read() => FailRead ? throw new IOException("Busy") : State;
        public void SetDevices(ImmutableArray<string> devices) { Writes++; State = State with { Devices = devices }; }
        public void SetApplications(ImmutableArray<string> applications) { Writes++; State = State with { Applications = applications }; }
        public void SetActive(bool active)
        {
            if (active && FailActivate) throw new IOException("Refused");
            Writes++; State = State with { Active = active };
        }
    }

    private static bool Same(ImmutableArray<string> actual, params string[] expected) => actual.SequenceEqual(expected);
    private static void Throws(Action action)
    {
        try { action(); }
        catch (Exception) { return; }
        throw new Exception("Expected a failure.");
    }
    private static void Check(bool passed, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { if (!passed) throw new Exception("Check failed on line " + line); }
    private static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}; got {actual}."); }
}
