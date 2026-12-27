using System.Text.Json;
using AccessRelayStudio.Core;

internal static class AutopilotVerification
{
    private sealed class FakePlugin : IVisionAutopilotPlugin
    {
        public VisionCaptureModelSet AutopilotModels => new("test", "", "", "");
        public IVisionAutopilotSession CreateAutopilotSession(JsonElement settings) => new FakeSession();
        public JsonElement ExportAutopilotState() => JsonSerializer.SerializeToElement(new { });
        public JsonElement UpdateAutopilotSettings(JsonElement settings) => settings;
        public JsonElement ResetAutopilotProgress(JsonElement request) => JsonSerializer.SerializeToElement(new { });
    }

    private sealed class FakeSession : IVisionAutopilotSession, IAutopilotActionSession
    {
        public IEnumerable<AutopilotActionSpec> RequestedActions =>
            [new("move", "test", "move", new Dictionary<string, double> { ["side"] = -1 })];
        public void SetAvailableActions(IReadOnlySet<string> keys) { }
        public void ActionFinished(AutopilotActionResult result) => Finished = result;
        public AutopilotActionResult? Finished;
        public string? AbortReason { get; set; }
        public bool CancelPendingAction { get; set; }
        public IReadOnlyList<VisionAutopilotHudCrop> HudCrops => [];
        public void ObserveHud(in VisionAutopilotHudSample hud) { }
        public VisionAutopilotDecision Analyze(in VisionSceneInput scene, ReadOnlySpan<byte> frame, int stride) => new("ok");
        public JsonElement ExportStatus() => JsonSerializer.SerializeToElement(new { phase = "test" });
    }

    private sealed class Installed(LuaControllerScript script) : IVisionGamePlugin
    {
        public string Id => "test";
        public string Name => Id;
        public string OutputContract => "none";
        public IReadOnlyList<PluginControllerAction> ControllerActions =>
            [new("move", "Move", PluginControllerActionKind.LuaScript, script)];
        public IReadOnlyList<string> CameraViews => [];
        public IReadOnlyList<IVisionCaptureProfile> Profiles => [];
        public IVisionCaptureProfile? SelectedProfile => null;
        public void SelectProfile(Guid id) => throw new NotSupportedException();
        public IVisionCaptureProfile SaveProfile(JsonElement profile, string expectedFingerprint) => throw new NotSupportedException();
        public IVisionCaptureProfile DuplicateProfile(Guid id, string name) => throw new NotSupportedException();
        public void DeleteProfile(Guid id) => throw new NotSupportedException();
    }

    internal static void Run()
    {
        var arbiter = new ControllerOutputArbiter(1000);
        arbiter.Configure(VisionSettings.Default, new VisionControllerAction
        {
            Kind = VisionActionKind.RightStickStroke,
            AllowVirtualTrigger = true,
            StrokeDurationMs = 80,
            AnchorFraction = 0.65,
        });
        arbiter.BeginSession();
        arbiter.Sample(default, default, connected: true, outputAvailable: true, conflictingAutomation: false, now: 0);
        Check(arbiter.SetArmed(true), "Failed to arm arbiter for autopilot trigger test.");
        // Clear _needsPhysicalRelease after arming.
        arbiter.Sample(default, default, connected: true, outputAvailable: true, conflictingAutomation: false, now: 1);
        var autopilot = arbiter.Autopilot;
        var binding = new VisionAutopilot.Binding("test", new FakePlugin(), default, "", new("test", "", "", ""));

        static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }

        ControllerState Poll(long t, ControllerState? physical = null, PaddleButtons held = 0, PaddleButtons pressed = 0,
            bool connected = true, bool output = true, bool conflict = false)
        {
            var p = physical ?? default;
            return arbiter.Sample(p, p, connected, output, conflict, t, heldPaddles: held, pressedPaddles: pressed);
        }

        void Feed(long t, VisionAutopilotDecision decision) =>
            autopilot.Active!.Latest = new(t, decision);

        var script = new LuaControllerScript(Guid.NewGuid(), "Test", """
            output.axis("RightX", input.axis("LeftX") * tuning.get("side"))
            output.axis("RightTrigger", 100)
            wait(tuning.get("length"))
            """) { Tuning = System.Collections.Immutable.ImmutableDictionary<string, double>.Empty.Add("side", 1).Add("length", 10) };
        var profile = new StudioProfile().WithLuaScript(script with { Source = "wait(1)", Tuning = script.Tuning.SetItem("length", 70) });
        var request = new VisionAutopilotDecision("move", TriggerVisionAction: true) { ActionRequest = new(1, "move", 1) };
        foreach (var mode in new[] { "finish", "manual", "F9", "stale", "online", "loss", "hud", "possession", "missing" })
        {
            var session = new FakeSession();
            var bank = AutopilotActions.Prepare(session, profile, mode == "missing" ? [] : [new Installed(script)])!;
            autopilot.Start(binding with { Actions = bank }, session, 1);
            Feed(2, request);
            var start = Poll(3);
            if (mode == "missing")
            {
                Check(start == default && bank.Result?.Outcome == AutopilotActionOutcome.Unavailable, "Missing action.");
                continue;
            }
            Check(start is { RightX: -32767, RightTrigger: 255, LeftX: 0 } && !autopilot.VirtualTriggerHeld &&
                Poll(72).RightTrigger == 255, "Installed action, direction, tuning or shot exclusion failed.");
            if (mode == "finish")
            {
                Check(Poll(73) == default && Poll(74) == default && bank.Result?.Outcome == AutopilotActionOutcome.Completed,
                    "Script repeated or held output after completion.");
                continue;
            }
            if (mode == "F9") autopilot.Stop("F9");
            if (mode == "online") Feed(73, request with { OfflineEligible = false });
            if (mode == "loss") Feed(73, new("Possession lost"));
            if (mode == "possession") { session.CancelPendingAction = true; autopilot.Active!.ObserveHud(new(73, new Dictionary<string, VisionTextRegion[]>())); }
            if (mode == "hud") { session.AbortReason = "Online"; autopilot.Active!.ObserveHud(new(73, new Dictionary<string, VisionTextRegion[]>())); }
            var after = Poll(mode == "stale" ? 205 : 73, mode == "manual" ? default(ControllerState) with { LeftX = 9000 } : null);
            Check(after.RightX == 0 && after.RightTrigger == 0 && !autopilot.VirtualTriggerHeld &&
                bank.Result?.Outcome == AutopilotActionOutcome.Cancelled, $"Action cancellation failed: {mode}");
        }

        // 1. Hands-free steering and discrete button tap pulse.
        autopilot.Start(binding, new FakeSession(), 1);
        Feed(2, new("Moving", X: 0.5, Y: -1.0, Active: true, TapButton: ControlId.A, TapDurationMs: 60));
        var steered = Poll(10);
        Check(steered.LeftX == 16384 && steered.LeftY == -32767 && steered.Buttons == (ushort)ControlId.A,
            $"Hands-free steer/tap mismatch: {steered}");
        // Tap clears after 60 ms without repeating on the same observation tick.
        var afterTap = Poll(75);
        Check(afterTap.Buttons == 0 && afterTap.LeftX == 16384,
            $"Tap did not clear cleanly after pulse duration: {afterTap}");

        Feed(76, new("Sprint", Y: 1, Active: true, TapButton: ControlId.A) { Sprint = true });
        Check(Poll(77) is { RightTrigger: 255, LeftY: 32767 } sprint && sprint.Buttons == (ushort)ControlId.A,
            "Sprint must coexist with movement and a pass call.");
        Feed(78, new("Wait"));
        Check(Poll(79).RightTrigger == 0, "Sprint remained held after a neutral decision.");
        // 2. Virtual trigger handoff for vision action: suppresses movement while shot runs.
        Feed(80, new("Shooting", X: 0.75, Y: 0.5, Active: true, TriggerVisionAction: true));
        var triggerStart = Poll(85);
        Check(autopilot.VirtualTriggerHeld, "Expected VirtualTriggerHeld to engage.");
        Check(triggerStart.LeftX == 0 && triggerStart.LeftY == 0,
            $"Movement was not suppressed during virtual shot trigger: {triggerStart}");
        Check(arbiter.Status.State is VisionRunState.TrackingShot or VisionRunState.Ready,
            $"Expected armed arbiter to observe virtual shot trigger, got {arbiter.Status.State}.");
        // Verify held trigger releases when max duration expires (clamped to 3000 ms) and enforces cooldown.
        var afterShot = Poll(3200);
        Check(!autopilot.VirtualTriggerHeld, "VirtualTriggerHeld did not release after timeout.");
        Check(afterShot.LeftX == 0 && afterShot.LeftY == 0, "Stale sample moved stick after shot ended.");

        // 3. Physical-input kill-switch on every input channel.
        void CheckKillSwitch(string label, ControllerState physical, PaddleButtons held = 0, PaddleButtons pressed = 0)
        {
            autopilot.Start(binding, new FakeSession(), 3000);
            Feed(3005, new("Moving", X: 1, Y: 0, Active: true));
            var before = Poll(3010);
            Check(before.LeftX == short.MaxValue, $"{label}: autopilot did not engage before kill test.");
            var after = Poll(3015, physical, held, pressed);
            Check(autopilot.Active == null && after.LeftX == physical.LeftX && after.Buttons == physical.Buttons,
                $"{label}: physical input did not immediately stop autopilot and pass through.");
        }
        CheckKillSwitch("LeftStick", default(ControllerState) with { LeftX = -20000 });
        CheckKillSwitch("RightStick", default(ControllerState) with { RightY = -20000 });
        CheckKillSwitch("Button", default(ControllerState) with { Buttons = (ushort)ControlId.B });
        CheckKillSwitch("LeftTrigger", default(ControllerState) with { LeftTrigger = 128 });
        CheckKillSwitch("RightTrigger", default(ControllerState) with { RightTrigger = 128 });
        CheckKillSwitch("PaddleHeld", default, held: PaddleButtons.SmallLeft);
        CheckKillSwitch("PaddlePressed", default, pressed: PaddleButtons.LargeRight);

        // 4. Staleness guard (> 200 ms neutralizes, > 2000 ms stops).
        autopilot.Start(binding, new FakeSession(), 4000);
        Feed(4005, new("Moving", X: 1, Y: 0, Active: true));
        Check(Poll(4010).LeftX == short.MaxValue, "Expected active steering.");
        Check(Poll(4210).LeftX == 0 && autopilot.Active != null, "Expected neutral output past 200 ms stale threshold.");
        Check(Poll(6010).LeftX == 0 && autopilot.Active == null, "Expected stop past 2000 ms timeout.");

        // 5. Offline-mode rejection and StopRequired.
        autopilot.Start(binding, new FakeSession(), 7000);
        Feed(7005, new("Online detected", X: 1, Y: 0, Active: true, OfflineEligible: false));
        Check(Poll(7010).LeftX == 0 && autopilot.Active == null, "OfflineEligible=false did not stop autopilot.");

        autopilot.Start(binding, new FakeSession(), 7100);
        Feed(7105, new("Goals done", X: 1, Y: 0, Active: true, StopRequired: true));
        Check(Poll(7110).LeftX == 0 && autopilot.Active == null, "StopRequired=true did not stop autopilot.");

        // 6. Disconnect, conflict, training recording, and source loss stop autopilot.
        autopilot.Start(binding, new FakeSession(), 7200);
        Feed(7205, new("Moving", X: 1, Y: 0, Active: true));
        Check(Poll(7210, connected: false) == default && autopilot.Active == null, "Disconnect did not stop autopilot.");

        autopilot.Start(binding, new FakeSession(), 7300);
        Feed(7305, new("Moving", X: 1, Y: 0, Active: true));
        Check(Poll(7310, conflict: true).LeftX == 0 && autopilot.Active == null, "Conflict did not stop autopilot.");

        autopilot.Start(binding, new FakeSession(), 7311);
        Feed(7312, new("Pulse", X: .2, Active: true)
            { LeftTrigger = 255, RightY = 32767, TriggerPressMs = 3, TriggerRestMs = 2 });
        Check(Poll(7313).LeftTrigger == 255 && Poll(7316) is { LeftTrigger: 0, RightY: 32767 }
            && Poll(7318).LeftTrigger == 255, "Timed trigger pulse interrupted the independent right stick.");
        autopilot.Start(binding, new FakeSession(), 7320);
        Feed(7321, new("Axes", X: .2, Active: true) { LeftTrigger = 255, RightX = -9000, RightY = 32767 });
        Check(Poll(7322) is { LeftTrigger: 255, RightX: -9000, RightY: 32767 } && !autopilot.VirtualTriggerHeld,
            "Secondary axes were lost or triggered a shot.");
        Feed(7323, new("Run", Y: 1, Active: true, TapButton: ControlId.A) { Sprint = true, RepeatTap = true });
        for (int i = 0; i < 170; i++)
        {
            var report = Poll(7323 + i);
            Check(report is { LeftTrigger: 0, RightTrigger: 255, LeftY: 32767, RightX: 0, RightY: 0 } &&
                report.Buttons == (i < 70 || i is >= 90 and < 160 ? (ushort)ControlId.A : 0),
                $"Unexpected simultaneous controller output at {i} ms.");
        }
        autopilot.Start(binding, new FakeSession(), 7495);
        arbiter.SetTrainingRecording(true);
        Check(autopilot.Active == null, "Training recording did not stop autopilot.");
        arbiter.SetTrainingRecording(false);

        autopilot.Start(binding, new FakeSession(), 7500);
        arbiter.Invalidate("source lost", sourceLost: true, disarm: true);
        Check(autopilot.Active == null, "Source loss did not stop autopilot.");

        Console.WriteLine("SUCCESS autopilot hands-free steering, tap pulse, virtual trigger handoff, kill-switch, staleness, offline guard, and lifecycle stops.");
    }
}
