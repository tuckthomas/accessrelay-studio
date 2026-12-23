using AccessRelayStudio.Core;

internal static class AutoConnectVerification
{
    internal static void Run()
    {
        // Already connected when Studio opens, then stopped by the player.
        var start = new ControllerAutoConnect();
        Equal(true, Tick(start, 0)); Equal(false, Tick(start, 250, running: true));
        Equal(false, Tick(start, 500)); Equal(false, Tick(start, 60_000));
        // Removing the virtual controller can hide the physical one briefly. That is not a new connection.
        Equal(false, Tick(start, 60_250, connected: false)); Equal(false, Tick(start, 60_500));
        Equal(false, Tick(start, 61_000, connected: false)); Equal(false, Tick(start, 62_000, connected: false));
        Equal(true, Tick(start, 62_250));
        // A failed attempt is not repeated until the next connection.
        Equal(false, Tick(start, 62_500));

        // A controller lost during play keeps its output, so its return needs nothing.
        var lost = new ControllerAutoConnect();
        Equal(true, Tick(lost, 0)); Equal(false, Tick(lost, 250, connected: false, running: true));
        Equal(false, Tick(lost, 9_000, connected: false, running: true)); Equal(false, Tick(lost, 9_250, running: true));

        // Each Xbox session is a new destination.
        var xbox = new ControllerAutoConnect();
        Equal(false, Tick(xbox, 0, destination: false)); Equal(true, Tick(xbox, 250));
        Equal(false, Tick(xbox, 500, running: true)); Equal(false, Tick(xbox, 750));
        Equal(false, Tick(xbox, 1000, destination: false)); Equal(true, Tick(xbox, 1250));

        // Turning the option on applies from the next connection. Recording postpones it.
        var later = new ControllerAutoConnect();
        Equal(false, Tick(later, 0, enabled: false)); Equal(false, Tick(later, 250));
        Equal(false, Tick(later, 500, connected: false)); Equal(false, Tick(later, 1500, connected: false));
        Equal(false, Tick(later, 1750, blocked: true)); Equal(true, Tick(later, 2000));

        string directory = Path.Combine(Path.GetTempPath(), $"AccessRelay.AutoConnect.{Guid.NewGuid():N}");
        try
        {
            var store = new ProfileStore(directory); Equal(false, store.LoadAutoConnect());
            store.SaveAutoConnect(true); Equal(true, new ProfileStore(directory).LoadAutoConnect());
            store.SaveAutoConnect(false); Equal(false, new ProfileStore(directory).LoadAutoConnect());
            File.WriteAllText(Path.Combine(directory, "controller-auto-connect.json"), "{ damaged");
            Equal(false, store.LoadAutoConnect());
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private static bool Tick(ControllerAutoConnect policy, long now, bool enabled = true, bool connected = true,
        bool destination = true, bool running = false, bool blocked = false) =>
        policy.Observe(enabled, connected, destination, running, blocked, now);
    private static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}; got {actual}."); }
}
