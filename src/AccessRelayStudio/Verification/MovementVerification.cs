using AccessRelayStudio.Core;
using System.Text.Json;

internal static class MovementVerification
{
    private sealed class Provider : IVisionMovementPlugin, IVisionMovementTracker
    {
        public VisionCaptureModelSet MovementModels => new("test", "", "", "");
        public IVisionMovementTracker CreateMovementTracker(JsonElement settings) => this;
        public VisionMovementDecision Analyze(in VisionSceneInput scene, ReadOnlySpan<byte> frame, int stride) =>
            new("test", .5, -1, true);
    }
    internal static void VerifyPackages(string movementManifest, string modelManifest)
    {
        var root = Path.Combine(Path.GetTempPath(), "movement-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "packs");
            var library = new GamePackLibrary(dir);
            library.Import(Path.GetFullPath(movementManifest), CancellationToken.None);
            library.Import(Path.GetFullPath(modelManifest), CancellationToken.None);
            var loader = new InstalledGamePlugins(dir, id => Path.Combine(root, id));
            var inventory = loader.Reload();
            if (loader.Errors.Length != 0 || loader.Plugins.Count != 2)
                throw new Exception(string.Join(" ", loader.Errors.Concat(inventory.Errors)));
            var provider = loader.Plugins.OfType<IVisionMovementPlugin>().Single();
            var path = loader.PoseDirectory(provider.MovementModels.PoseSha256);
            if (path == null || !File.Exists(Path.Combine(path, "pose.onnx")))
                throw new Exception("No matching shared pose model.");
            var tracker = provider.CreateMovementTracker(JsonSerializer.SerializeToElement(new
                { distance = 5, aggression = 85, smoothing = 30, prediction = 200 }));
            var result = tracker.Analyze(new(new(0, 0, 1, [], 0, "test"), new(0, 0, 1, 1), 1280, 720), [], 0);
            if (result.Tracked) throw new Exception("An empty frame produced movement.");
            Console.WriteLine("SUCCESS loaded both packages together, resolved shared pose model and verified empty-frame fallback.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    internal static void Run()
    {
        var assist = new VisionAxisAssist(.8, 105, 45, short.MaxValue, .12, true);
        Check(assist.Apply(default, true) is { LeftTrigger: 255, RightY: 32767 }, "Missing neutral support.");
        Check(assist.Apply(default, false) is { LeftTrigger: 0, RightY: 32767 }, "Hands dropped during pulse.");
        Check(assist.Apply(default(ControllerState) with { LeftX = 27000 }, true) is { LeftTrigger: 0, RightY: 0 }, "Fast stick clamped.");
        Check(assist.Apply(default(ControllerState) with { RightTrigger = 1 }, true) is { LeftTrigger: 0, RightY: 0 }, "Sprint clamped.");
        Check(assist.Apply(default(ControllerState) with { RightY = -29000 }, true).RightY == -29000, "Right stick overridden.");
        Check(VisionAxisAssist.Pressed(104, 1000, 105, 45) && !VisionAxisAssist.Pressed(105, 1000, 105, 45)
            && VisionAxisAssist.Pressed(150, 1000, 105, 45), "Pulse timing changed.");
        var arbiter = new ControllerOutputArbiter(1000);
        var movement = arbiter.Movement;
        var binding = new VisionMovement.Binding("test", ControlId.SmallLeft, new Provider(), default, "");
        var idle = new ControllerState(0x1000, 13, 87, 0, 0, 101, -400);
        var assisted = idle with { LeftX = 16384, LeftY = -32767 };
        ControllerState Poll(long t, bool held = true, short x = 0, bool connected = true, bool conflict = false)
        {
            var state = idle with { LeftX = x };
            return arbiter.Sample(state, state, connected, true, conflict, t, heldPaddles: held ? PaddleButtons.SmallLeft : 0);
        }
        static void Observe(VisionMovement.Hold hold, long t) =>
            hold.Observe(new(new(0, 0, t, [], 0, "test"), new(0, 0, 1, 1), 1, 1), [], 4);
        static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }
        Check(Poll(1) == idle && movement.Active == null, "Off must pass through.");
        movement.Configure(binding);
        Check(Poll(2) == idle && movement.Active == null, "Enabling on a held button took control.");
        Poll(3, false); Poll(4);
        var first = movement.Active!;
        Observe(first, 3);
        Check(Poll(5) == idle, "A pre-press frame was accepted.");
        Observe(first, 6);
        Check(Poll(7) == assisted, "Movement did not preserve right stick, triggers and buttons.");
        Check(Poll(8, x: -23000) == (idle with { LeftX = -23000 }), "Manual stick lost priority.");
        Observe(first, 9);
        Check(Poll(10) == idle && movement.Active == null, "Override re-engaged before release.");
        Poll(11, false); Poll(12); Observe(movement.Active!, 13);
        Check(Poll(14) == assisted && Poll(15, false) == idle, "Release failed.");
        Poll(16); var late = movement.Active!; Observe(late, 17);
        Check(Poll(18) == assisted, "Could not activate again.");
        movement.Configure(null); Observe(late, 19);
        Check(arbiter.Output == idle && Poll(20) == idle && movement.Current == null, "Off lost a race with inference.");
        movement.Configure(binding);
        Poll(21, false); Poll(22); Observe(movement.Active!, 23);
        Check(Poll(224) == idle && movement.Active == null, "Stale pose moved the stick.");
        Poll(225, false); Poll(226); Observe(movement.Active!, 227);
        Check(Poll(228, conflict: true) == idle && movement.Active == null, "Conflicting automation was ignored.");
        Poll(229, false); Poll(230); Observe(movement.Active!, 231);
        Check(Poll(232, connected: false) == default && movement.Active == null, "Disconnect retained movement.");
        Poll(233, false); Poll(234); Observe(movement.Active!, 235);
        arbiter.Invalidate("stop", sourceLost: true, disarm: true);
        Check(Poll(236) == idle && movement.Current == null, "Capture stop left movement enabled.");
        Console.WriteLine("SUCCESS movement activation, manual override, release, expiry, late result, conflict, disconnect and master off.");
    }
}
