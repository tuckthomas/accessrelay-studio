using AccessRelayStudio.Core;

internal static class InputSchedulingVerification
{
    internal static void Run()
    {
        PluginBoundaryVerification.Run();
        AssignedControls();
        MovementHistory();
        TapActivation();
        ShotTakesOverFromScript();
        FractionalAnchor();
        LateStrokeAndActualHandoff();
        CancelledPaddleHold();
        StreamStatistics();
        PacketLossIntervals();
        VideoGapTiming();
        DecoderDelay();
        StreamDelay();
        LastingPing();
        CurvesAndVariation();
        Console.WriteLine("SUCCESS input scheduling, actual handoffs, cancellations and stream health.");
    }
    private static void AssignedControls()
    {
        var action = new VisionControllerAction { Kind = VisionActionKind.RightStickStroke, StrokeDurationMs = 40, EndHoldMs = 6 };
        foreach (var id in ControlMap.All)
        {
            uint bit = (uint)id;
            var input = new ControllerState((ushort)bit, id == ControlId.LeftTrigger ? (byte)30 : (byte)0,
                id == ControlId.RightTrigger ? (byte)30 : (byte)0, 18000, -22000, 0, 0);
            var paddles = (PaddleButtons)(bit >> 18);
            Run(action with { TriggerControl = id }, input, paddles);
        }
        foreach (var direction in Enum.GetValues<StickDirection>())
        {
            var input = direction switch
            {
                StickDirection.LeftUp => new ControllerState { LeftY = 20000 },
                StickDirection.LeftDown => new ControllerState { LeftY = -20000 },
                StickDirection.LeftLeft => new ControllerState { LeftX = -20000 },
                StickDirection.LeftRight => new ControllerState { LeftX = 20000 },
                StickDirection.RightUp => new ControllerState { RightY = 20000 },
                StickDirection.RightDown => new ControllerState { RightY = -20000 },
                StickDirection.RightLeft => new ControllerState { RightX = -20000 },
                _ => new ControllerState { RightX = 20000 }
            };
            Run(action with { TriggerDirection = direction }, input, PaddleButtons.None);
        }

        static void Run(VisionControllerAction binding, ControllerState input, PaddleButtons paddles)
        {
            binding.Validate();
            var arbiter = new ControllerOutputArbiter(1000);
            arbiter.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0, CorrectionMs = 0 }, binding);
            arbiter.BeginSession();
            arbiter.Sample(default, default, true, true, false, 1);
            Check(arbiter.SetArmed(true) && !binding.IsTriggerHeld(default, 0), "Neutral input triggered assistance.");
            var manual = binding.WithoutAssignedTrigger(input);
            Check(manual.LeftX == input.LeftX && manual.LeftY == input.LeftY, "The trigger consumed player movement.");
            if (binding.TriggerControl is { } id)
                Check(!ControlMap.IsPressed(id, manual, paddles & ~binding.ReservedPaddles), "The trigger also activated its ordinary binding.");
            Check(arbiter.Sample(input, manual, true, true, false, 20, 19, paddles).RightY == short.MinValue &&
                arbiter.Status.ShotToken != 0, "Assigned control did not open the shot.");
            arbiter.Sample(default, default, true, true, false, 101);
            Check(arbiter.LastAttempt is { Outcome: VisionActionOutcome.Cancelled, TriggerSample: { } press } &&
                press.Timestamp == 19 && press.LeftX == input.LeftX && press.LeftY == input.LeftY,
                "Release lost the original movement and press timestamp.");

            arbiter.Sample(input, manual, true, true, false, 200, 200, paddles);
            Check(arbiter.Submit(Prediction(arbiter, 1, 200, 50), 200), "Assigned trigger rejected the timing forecast.");
            bool reachedUp = false;
            for (int t = 202; t <= 302; t += 2)
            {
                var sent = arbiter.Sample(input, manual, true, true, false, t, t, paddles);
                arbiter.RecordOutputSubmitted(sent, t);
                reachedUp |= sent.RightY == short.MaxValue;
            }
            Check(reachedUp && arbiter.LastAction is { Outcome: VisionActionOutcome.Completed, TriggerSample: { Timestamp: 200 } },
                "Assigned trigger did not complete its own down-to-up stroke.");
        }
    }

    private static void MovementHistory()
    {
        var a = new ControllerOutputArbiter(1000);
        a.Configure(VisionSettings.Default, new() { Kind = VisionActionKind.RightStickStroke, TriggerPaddle = PaddleButtons.LargeRight });
        a.BeginSession();
        a.Sample(default, default, true, true, false, 1);
        Check(a.SetArmed(true), "Could not arm for movement history.");
        VisionTriggerSample logged = default;
        a.Diagnostics.Pressed += (_, p) => logged = p;
        var moving = new ControllerState { LeftX = -24000, LeftY = 12000, LeftTrigger = 27, RightTrigger = 255 };
        // Wrap the ring and stop 50 ms before the press. The host polls 1 ms before composition.
        for (int t = 2; t < 1500; t++)
            a.Sample(default, t < 1450 ? moving : default, true, true, false, t + 1, t);
        a.Sample(default, moving, true, true, false, 1500, 1499);
        a.Sample(default, default, true, true, false, 1500, 1499);
        a.Sample(new() { LeftX = 800 }, default, true, true, false, 1501, 1500, PaddleButtons.LargeRight);
        var history = logged.MovementHistory ?? throw new Exception("Missing movement at the press.");
        Check(a.TriggerSample == logged && logged.LeftX == 800 && history.Count == 501 &&
            history.Select((p, i) => p.Timestamp == 1000 + i).All(ordered => ordered) &&
            history[449] == new VisionMovementSample(1449, -24000, 12000, 27, 255) &&
            history[450] == new VisionMovementSample(1450, 0, 0, 0, 0) && history[^2].ComposedRightTrigger == 0 &&
            history[^1] == new VisionMovementSample(logged.Timestamp, 0, 0, 0, 0),
            "Movement did not use the last 500 ms of distinct composed polls through the original press.");
        for (int t = 1502; t <= 2550; t++) a.Sample(default, default, true, true, false, t);
        Check(a.LastAttempt?.TriggerSample == logged && history[449].ComposedRightTrigger == 255,
            "Later polls changed the saved press.");
        a.Sample(default, moving, true, true, false, 2551);
        a.Sample(default, default, false, true, false, 2552);
        a.Sample(default, default, true, true, false, 2553);
        a.Sample(default, default, true, true, false, 2554, heldPaddles: PaddleButtons.LargeRight);
        Check(logged.MovementHistory is { Count: 2 } reconnected && reconnected[0].Timestamp == 2553,
            "The previous controller's movement survived disconnect.");
        a.Sample(default, moving, true, true, false, 2555);
        a.BeginSession();
        a.Sample(default, default, true, true, false, 2556, heldPaddles: PaddleButtons.LargeRight);
        Check(logged.MovementHistory is { Count: 1 } restarted && restarted[0].Timestamp == 2556,
            "A new session retained the previous movement.");
    }

    private static void TapActivation()
    {
        var stroke = new VisionControllerAction { Kind = VisionActionKind.RightStickStroke, TriggerControl = ControlId.LargeRight,
            ContinueAfterTriggerRelease = true, StrokeDurationMs = 40, EndHoldMs = 6 };
        var down = new ControllerState { RightY = -20000 };
        var button = new ControllerState { Buttons = (ushort)VisionSettings.Default.ShootButton };
        foreach (var action in new[] { stroke, stroke with { TriggerControl = null, TriggerDirection = StickDirection.RightDown },
            new VisionControllerAction { Kind = VisionActionKind.ButtonRelease, ContinueAfterTriggerRelease = true } })
        {
            var a = new ControllerOutputArbiter(1000);
            a.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0 }, action);
            a.BeginSession(); a.Sample(default, default, true, true, false, 1);
            Check(a.SetArmed(true), "Cannot arm tap activation.");
            bool isButton = action.Kind == VisionActionKind.ButtonRelease;
            var input = isButton ? button : action.TriggerDirection.HasValue ? down : default;
            var paddle = action.TriggerControl.HasValue ? PaddleButtons.LargeRight : PaddleButtons.None;
            ControllerState Sample(int t, bool pressed, bool pulseOnly = false) =>
                a.Sample(pressed ? input : default, pressed ? action.WithoutAssignedTrigger(input) : default,
                    true, true, false, t, t, pressed && !pulseOnly ? paddle : 0, pressed ? paddle : 0);
            bool IsDown(ControllerState state) => isButton ? (state.Buttons & button.Buttons) != 0 : state.RightY == short.MinValue;
            Check(IsDown(Sample(20, true, pulseOnly: true)) && IsDown(Sample(22, false)), "Short tap lost virtual down.");
            long original = a.Status.ShotToken;
            Check(original > 0 && !a.Status.ShootHeld && a.HoldStartedTimestamp == 0 && a.TriggerSample?.Timestamp == 20,
                "A tap did not separate the physical release from the active shot.");
            Sample(24, true); Sample(26, false);
            Check(a.Status.ShotToken == original && a.TriggerSample?.Timestamp == 20, "A second tap replaced the active shot.");
            Check(a.Submit(Prediction(a, 1, 30, 48), 30), "A released trigger rejected its meter forecast.");
            bool reachedUp = false;
            for (int t = 32; t <= 124; t += 2)
            {
                var sent = Sample(t, false);
                a.RecordOutputSubmitted(sent, t);
                reachedUp |= isButton ? !IsDown(sent) : sent.RightY == short.MaxValue;
            }
            Check(reachedUp && a.LastAttempt is { Id: 1, EligibleForFeedback: true, TriggerSample.Timestamp: 20 }
                && a.Status.ShotToken == 0 && a.Output == default, "Tap did not finish exactly one action and return to rest.");
            Sample(130, true);
            Check(a.Status.ShotToken != 0 && a.Submit(Prediction(a, 1, 130, 48), 130), "Released tap did not rearm.");
            for (int t = 132; t <= 250; t += 2) a.RecordOutputSubmitted(Sample(t, true), t);
            Check(a.LastAttempt?.Id == 2 && a.Status.ShotToken == 0, "Sustained activation fired twice.");
            if (action.TriggerDirection.HasValue)
            {
                a.Sample(down with { RightY = -12000 }, default, true, true, false, 252);
                Sample(254, true);
                Check(a.Status.ShotToken == 0, "Wavering at the stick threshold fired a second shot.");
            }
            Sample(260, false); Sample(262, true); Sample(264, false);
            a.SetArmed(false);
            Check(a.LastAttempt is { Id: 3, Outcome: VisionActionOutcome.Cancelled } && a.Output == default, "Stop failed to cancel a tap.");
            a.SetArmed(true); Sample(270, true); Sample(272, false);
            a.Sample(default, default, false, false, false, 274);
            Check(a.LastAttempt is { Id: 4, Outcome: VisionActionOutcome.Cancelled } && a.Output == default, "Disconnected tap retained output.");
        }
    }

    private static void DecoderDelay()
    {
        static (long Deadline, double Lead) Schedule(double gain)
        {
            var a = new ControllerOutputArbiter(1000);
            var settings = VisionSettings.Default with { EstimatedVideoDelayMs = 60, EstimatedInputDelayMs = 15, CorrectionMs = -2 };
            var action = new VisionControllerAction { Kind = VisionActionKind.RightStickStroke, TriggerPaddle = PaddleButtons.LargeRight,
                StrokeDurationMs = 56, AnchorFraction = .85, EndHoldMs = 48 };
            a.Configure(settings, action);
            a.BeginSession();
            Poll(a, 1, false);
            Check(a.SetArmed(true), "Could not arm delay fixture.");
            double original = a.MinimumStrokeLeadMs;
            var sample = new DirectStreamMetrics(10, null, null, 1, 4, 60, null, null, 0, null, 2560, 1440);
            a.ObserveStreamTelemetry(sample with { RecoveredVideoDelayMs = gain });
            Poll(a, 100);
            double lead = a.MinimumStrokeLeadMs;
            a.ObserveStreamTelemetry(sample with { CaptureTimestamp = 101 });
            Check(lead == a.MinimumStrokeLeadMs && a.Submit(Prediction(a, 1, 102, 150), 102), "Mid-shot delay change affected scheduling.");
            var deadline = a.DeadlineTimestamp!.Value;
            Check(a.Settings == settings, "Decoder recovery changed the saved timing.");
            a.Configure(settings, action);
            Check(a.MinimumStrokeLeadMs == original, "A different capture source inherited a decoder offset.");
            return (deadline, lead);
        }
        var baseline = Schedule(0);
        var recovered = Schedule(13);
        Check(recovered.Deadline == baseline.Deadline + 13 && recovered.Lead == baseline.Lead - 13 &&
            Schedule(double.NaN) == baseline && Schedule(40) == baseline, "Incorrect sign, bounds or duplicate decoder compensation.");
    }

    private static void StreamDelay()
    {
        static DirectStreamMetrics Reading(int second, double video, double input = 1, double recovery = 13) =>
            new(second * 1000L, 4, "local", .1, 3, 60, 0, 5, 0, null, 2560, 1440)
            { RecoveredVideoDelayMs = recovery, Path = new(60, video, 5, 2, 3, 100, input) };
        var delay = new StreamDelayTracker(1000);
        void Feed(DirectStreamMetrics sample) => delay.Observe(sample, sample.RecoveredVideoDelayMs);
        for (int i = 1; i <= 3; i++) Feed(Reading(i, 10));
        Feed(Reading(4, 40));
        Feed(Reading(5, 10) with { RttMs = 40 });
        for (int i = 6; i <= 8; i++) Feed(Reading(i, 23, recovery: 0));
        Check(delay.At(8001) == (0, false), "A ping, transient or decoder mode transition counted twice.");
        for (int i = 9; i <= 11; i++) Feed(Reading(i, 12));
        Check(delay.At(11001) == (1, true), "Persistent extra video latency was not applied gradually.");
        Feed(Reading(12, 12));
        Feed(Reading(13, 12));
        Check(delay.At(13001) == (2, false), "A steady two-millisecond change failed to converge.");
        for (int i = 14; i <= 16; i++) Feed(Reading(i, 12, 3));
        Check(delay.At(16001) == (3, true), "Input drainage did not contribute its own delay.");
        for (int i = 17; i <= 35; i++) Feed(Reading(i, 35, 9));
        Check(delay.At(35001).Offset == 8 && delay.At(39000).Offset == 0, "Bound or expiry failed.");
        for (int i = 36; i <= 40; i++) Feed(Reading(i, 12) with { PacketLossPercent = 4 });
        Check(delay.At(40001).Offset == 0, "Unstable samples created new evidence.");

        static long Scheduled(bool enabled, double extra)
        {
            var a = new ControllerOutputArbiter(1000);
            a.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 60, EstimatedInputDelayMs = 15 },
                new() { Kind = VisionActionKind.RightStickStroke, TriggerPaddle = PaddleButtons.LargeRight,
                    StrokeDurationMs = 56, AnchorFraction = .85, AdaptStreamDelay = enabled });
            a.BeginSession(); Poll(a, 10, false); Check(a.SetArmed(true), "Arming failed.");
            for (int i = 1; i <= 8; i++) a.ObserveStreamTelemetry(Reading(i, i <= 3 ? 10 : 10 + extra));
            Poll(a, 8050);
            var lead = a.MinimumStrokeLeadMs;
            Check(a.Submit(Prediction(a, 1, 8052, 150), 8052), "Stable prediction was rejected.");
            var due = a.DeadlineTimestamp!.Value;
            a.ObserveStreamTelemetry(Reading(9, 28));
            Check(a.MinimumStrokeLeadMs == lead && a.DeadlineTimestamp == due, "Live deadline changed.");
            return due;
        }
        long baseline = Scheduled(false, 3);
        Check(Scheduled(true, 3) == baseline - 3 && Scheduled(true, -3) == baseline + 3,
            "Adaptive stream correction had the wrong sign or was applied more than once.");
    }

    // One round trip covers the video coming in and the input going out, so a lasting change
    // moves the release by the same amount. The usual level belongs to each saved timing.
    private static void LastingPing()
    {
        static DirectStreamMetrics Reading(int second, double? ping, string source = "ICE") =>
            new(second * 1000L, ping, source, .1, 3, 60, 0, 5, 0, null, 2560, 1440) { Path = new(60, 10, 5, 2, 3, 100, 1) };

        var tracker = new PingTracker(1000);
        int now = 0;
        void Feed(double? ping, int count = 1, string source = "ICE") { while (count-- > 0) tracker.Observe(Reading(++now, ping, source)); }
        Feed(8, 4);
        Check(tracker.Settled is null, "Four samples settled the usual ping.");
        Feed(9);
        Check(tracker.Settled == new StreamPing("ICE", 8) && !tracker.Changing(null), "A steady ping did not settle.");
        foreach (double ping in new[] { 10d, 7, 9, 8, 10, 7, 6, 9 }) Feed(ping);
        Check(tracker.Settled!.Ms == 8 && !tracker.Changing(null), "Ordinary ping variation moved the settled level.");
        Feed(70);
        Check(tracker.Settled!.Ms == 8 && tracker.Changing(null), "One ping spike moved the level or still allowed learning.");
        Feed(8);
        Check(tracker.Settled!.Ms == 8 && !tracker.Changing(null), "Learning did not resume after one ping spike.");
        Feed(38, 4);
        Check(tracker.Settled!.Ms == 8 && tracker.Changing(null), "A new ping was accepted before it settled.");
        Feed(38);
        Check(tracker.Settled!.Ms == 38 && !tracker.Changing(null), "A lasting ping change did not settle after five matching samples.");
        Feed(8, 5);
        Check(tracker.Settled!.Ms == 8, "The usual ping was not recognized again.");
        Feed(null, 3);
        Check(tracker.Settled!.Ms == 8 && !tracker.Changing(null), "Missing ping samples cleared the settled level.");
        Feed(4, 1, "ICMP");
        Check(tracker.Settled is null, "Two kinds of ping measurement were compared.");
        // A connection that never repeats itself still has a middle.
        double[] noise = [0, 9, -7, 4, -9, 7, -3, 8, -8, 2];
        for (int i = 0; i < 30; i++) Feed(60 + noise[i % 10], 1, "Wi-Fi");
        Check(tracker.Settled is { Ms: > 55 and < 65 }, $"A noisy connection never settled: {tracker.Settled}.");
        now += 60;
        Feed(200, 1, "Wi-Fi");
        Check(tracker.Settled is null, "A reconnection kept the old ping.");

        var action = new VisionControllerAction { Kind = VisionActionKind.RightStickStroke, TriggerPaddle = PaddleButtons.LargeRight,
            StrokeDurationMs = 56, AnchorFraction = .85, AdaptStreamDelay = true, ConfigurationKey = "mode" };
        var settings = VisionSettings.Default with { EstimatedVideoDelayMs = 60, EstimatedInputDelayMs = 15, MaximumUncertaintyMs = 12 };

        // Takes one shot after the given pings and returns its deadline relative to the press.
        static (long Due, VisionActionReceipt? Receipt, double Lead) Shot(ControllerOutputArbiter a, ref int second, params double[] pings)
        {
            foreach (double ping in pings) a.ObserveStreamTelemetry(Reading(++second, ping));
            long press = second * 1000L + 50;
            Poll(a, press);
            double lead = a.MinimumStrokeLeadMs, shift = a.StreamDelayAdjustmentMs;
            if (!a.Submit(Prediction(a, (int)press, press + 2, 240), press + 2)) return (0, null, lead);
            long due = a.DeadlineTimestamp!.Value - press;
            for (long t = press + 4; t < press + 600; t += 2)
            {
                Poll(a, t);
                if ((t - press) % 16 == 0 && t < press + 242 && a.LastAttempt?.ShotToken != a.Status.ShotToken)
                    a.Submit(Prediction(a, (int)t, t, press + 242 - t), t);
            }
            for (long t = press + 600; t < press + 700; t += 10) Poll(a, t, false);
            Check(a.LastAttempt?.StreamDelayAdjustmentMs == shift && a.StreamDelayAdjustmentMs == 0,
                $"A predictor was given a different delay change than its release used: {shift}.");
            return (due, a.LastAttempt, lead);
        }
        static ControllerOutputArbiter Start(VisionSettings settings, VisionControllerAction action)
        {
            var a = new ControllerOutputArbiter(1000);
            a.Configure(settings, action);
            a.BeginSession(); Poll(a, 10, false); Check(a.SetArmed(true), "Arming failed.");
            return a;
        }

        int time = 0;
        var arbiter = Start(settings, action);
        var usual = Shot(arbiter, ref time, 8, 8, 9, 8, 8, 8);
        Check(usual.Receipt is { Outcome: VisionActionOutcome.Completed, StreamDelayAdjustmentMs: 0, StreamDelayChanging: false } &&
            usual.Receipt.TimingPing == new StreamPing("ICE", 8), $"The first settled ping was not taken as usual: {usual.Receipt}.");
        var moving = Shot(arbiter, ref time, 16, 16);
        Check(moving.Receipt is { StreamDelayAdjustmentMs: 0, StreamDelayChanging: true }, $"Timing could be tuned while the ping was changing: {moving.Receipt?.StreamDelayChanging}, {moving.Receipt?.StreamTelemetry?.Message}.");
        var raised = Shot(arbiter, ref time, 38, 38, 38, 38, 38, 38);
        Check(raised.Due == usual.Due - 30 && raised.Lead == usual.Lead + 30, $"30 ms more ping moved the release by {raised.Due - usual.Due} ms.");
        Check(raised.Receipt is { StreamDelayAdjustmentMs: 30, StreamDelayChanging: false, StreamTelemetry.CanAdapt: true } &&
            raised.Receipt.TimingPing!.Ms == 8, $"Learning did not resume at the new ping: {raised.Receipt?.StreamTelemetry}.");
        var back = Shot(arbiter, ref time, 8, 8, 8, 8, 8, 8);
        Check(back.Due == usual.Due && back.Receipt?.StreamDelayAdjustmentMs == 0, "The usual ping did not restore the usual release.");

        // The saved level still applies after a restart, only to its own action and measurement.
        Check(ReferenceEquals(settings.RememberTimingPing("mode", moving.Receipt!), settings) &&
            ReferenceEquals(settings.RememberTimingPing("other mode", usual.Receipt!), settings) &&
            ReferenceEquals(settings.RememberTimingPing("mode", usual.Receipt! with { EligibleForFeedback = false }), settings),
            "An unsettled, unverified or unrelated shot fixed the usual ping.");
        var saved = System.Text.Json.JsonSerializer.Deserialize<VisionSettings>(
            System.Text.Json.JsonSerializer.Serialize(settings.RememberTimingPing("mode", usual.Receipt!)))!;
        saved.Validate();
        Check(saved.TimingPing("mode") == new StreamPing("ICE", 8) && ReferenceEquals(saved.RememberTimingPing("mode", raised.Receipt!), saved),
            "The usual ping was not saved once with its timing.");
        time = 0;
        var restarted = Shot(Start(saved, action), ref time, 38, 38, 38, 38, 38, 38);
        Check(restarted.Due == usual.Due - 30, "The saved usual ping was not used after a restart.");
        time = 0;
        Check(Shot(Start(saved, action), ref time, 16, 16, 16).Receipt is { StreamDelayChanging: true }, "A new session could tune before its ping settled.");
        time = 0;
        Check(Shot(Start(saved, action with { ConfigurationKey = "other mode" }), ref time, 38, 38, 38, 38, 38, 38) is var other &&
            other.Due == usual.Due && other.Receipt?.TimingPing?.Ms == 38, "Another mode used this mode's usual ping.");
        time = 0;
        Check(Shot(Start(saved, action with { AdaptStreamDelay = false }), ref time, 38, 38, 38, 38, 38, 38).Due == usual.Due,
            "Ping moved an action that does not follow stream delay.");
        time = 0;
        Check(Shot(Start(saved.WithTimingPing("mode", new("ICMP", 2)), action), ref time, 38, 38, 38, 38, 38, 38).Due == usual.Due,
            "Two kinds of ping measurement were compared.");
        Check(ReferenceEquals(saved.WithTimingPing("mode", new("ICE", 40)), saved), "A later ping replaced the level this timing was learned at.");
        foreach (var bad in new[] { new StreamPing("ICE", double.NaN), new StreamPing("ICE", -1), new StreamPing("", 5) })
            Check(Throws(() => settings.WithTimingPing("mode", bad)), $"An invalid ping was saved: {bad}.");
    }
    private static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
    }

    private static ControllerOutputArbiter Paddle(double maxDuration = 5000, int press = 100)
    {
        var arbiter = new ControllerOutputArbiter(1000);
        arbiter.Configure(VisionSettings.Default with { MinimumConfidence = .65, MaximumUncertaintyMs = 12, MaximumShotDurationMs = maxDuration },
            new() { Kind = VisionActionKind.RightStickStroke, TriggerPaddle = PaddleButtons.LargeRight, StrokeDurationMs = 56, AnchorFraction = .85, EndHoldMs = 48 });
        arbiter.BeginSession(); arbiter.Sample(default, default, true, true, false, 1);
        Check(arbiter.SetArmed(true), "Could not arm fixture.");
        Poll(arbiter, press);
        return arbiter;
    }
    private static void Poll(ControllerOutputArbiter a, long t, bool held = true)
    {
        a.Sample(default, default, true, true, false, t, heldPaddles: held ? PaddleButtons.LargeRight : PaddleButtons.None);
        a.RecordOutputSubmitted(a.Output, t + 1);
    }
    private static void ShotTakesOverFromScript()
    {
        const string combo = "output.axis('RightX', 80) output.axis('LeftX', -90) output.button('B', true) wait(400) output.clear()";
        var script = new LuaControllerScript(Guid.NewGuid(), "Combo", combo);
        var profile = StudioProfile.CreateDefault().WithLuaScript(script)
            .WithBinding(ControlId.RightBumper, new(ScriptKind.Lua, LuaScriptId: script.Id)) with { ScriptsEnabled = true };
        var move = new ControllerState { Buttons = (ushort)ControlId.RightBumper };
        foreach (var paddle in new[] { PaddleButtons.SmallLeft, PaddleButtons.SmallRight, PaddleButtons.LargeLeft, PaddleButtons.LargeRight })
        foreach (bool tap in new[] { true, false })
        {
            var action = new VisionControllerAction { Kind = VisionActionKind.RightStickStroke, TriggerPaddle = paddle,
                ContinueAfterTriggerRelease = tap, StrokeDurationMs = 40, EndHoldMs = 6 };
            var (engine, a) = Start(action);
            Play(engine, a, move, 20);
            Check(Play(engine, a, default, 22) is { RightX: > 0, LeftX: < 0, Buttons: (ushort)ControlId.B } && engine.Status.IsActive
                && a.Status.State == VisionRunState.Ready, "A running script did not play while assistance waited.");
            for (int t = 24; t < 120; t += 2) Play(engine, a, default, t);
            var shot = Play(engine, a, default, 120, tap ? PaddleButtons.None : paddle, paddle);
            Check(!engine.Status.IsActive && a.Status.ShotToken != 0 && shot == new ControllerState { RightY = short.MinValue },
                "The shot control did not stop the script and start the shot on the same sample.");
            Check(a.TriggerSample?.MovementHistory is { Count: > 40 } history && history[^2].ComposedLeftX < 0,
                "The movement before the shot was lost when the script stopped.");
            long token = a.Status.ShotToken;
            Play(engine, a, move, 124, tap ? PaddleButtons.None : paddle);
            Play(engine, a, move, 126, tap ? PaddleButtons.None : paddle);
            Check(!engine.Status.IsActive && a.Status.ShotToken == token, "A script started during a shot.");
        }
        // Pressed on one sample, the shot wins over the script.
        var button = new VisionControllerAction { Kind = VisionActionKind.ButtonRelease };
        var shoot = new ControllerState { Buttons = (ushort)VisionSettings.Default.ShootButton };
        var (both, arbiter) = Start(button);
        Play(both, arbiter, shoot with { Buttons = (ushort)(shoot.Buttons | move.Buttons) }, 20);
        Check(!both.Status.IsActive && arbiter.Status.ShotToken != 0, "A script won over a simultaneous shot.");
        Play(both, arbiter, move, 30); Play(both, arbiter, move, 32);
        Check(!both.Status.IsActive, "A script held through a shot started afterwards.");
        Play(both, arbiter, default, 34); Play(both, arbiter, move, 36);
        Check(both.Status.IsActive, "A fresh press did not start the script after the shot.");
        // Disconnecting mid-script releases everything and cannot open a shot.
        Check(Play(both, arbiter, default, 38, connected: false) == default && !both.Status.IsActive && arbiter.Status.ShotToken == 0,
            "Disconnecting during a script left controls held.");
        // With assistance off, the shot input is an ordinary control and scripts keep running.
        var (manual, off) = Start(button);
        off.SetArmed(false);
        Play(manual, off, move, 20); Play(manual, off, shoot, 22);
        Check(manual.Status.IsActive, "An unassisted button press stopped a script.");

        (MacroEngine, ControllerOutputArbiter) Start(VisionControllerAction action)
        {
            var engine = new MacroEngine(); engine.Apply(profile);
            var a = new ControllerOutputArbiter(1000);
            a.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0 }, action);
            a.BeginSession(); Play(engine, a, default, 1);
            Check(a.SetArmed(true), "Could not arm beside a script.");
            return (engine, a);
        }
        static ControllerState Play(MacroEngine engine, ControllerOutputArbiter a, ControllerState input, long now,
            PaddleButtons held = PaddleButtons.None, PaddleButtons pressed = PaddleButtons.None, bool connected = true)
        {
            var composed = engine.Tick(input, PaddleButtons.None, connected, now, yieldToShot: a.ClaimsShot(input, held, pressed));
            return a.Sample(input, composed, connected, true, false, now, now, held, pressed);
        }
    }

    private static VisionPrediction Prediction(ControllerOutputArbiter a, long seq, long t, double tau) =>
        new(a.Status.SessionGeneration, a.Status.ShotToken, seq, t, t, tau, .95, 2, true);
    private static void FractionalAnchor()
    {
        const long frequency = 10_000_000, press = 1_000_000;
        foreach (var curve in new[] { VisionStrokeCurve.Linear, VisionStrokeCurve.Smoothstep })
        foreach (var fraction in new[] { 0, .5, .85, 1 })
        foreach (var delay in new[] { 0L, 1351L })
        {
            var action = new VisionControllerAction { Kind = VisionActionKind.RightStickStroke,
                TriggerPaddle = PaddleButtons.LargeRight, StrokeDurationMs = 54, AnchorFraction = fraction,
                EndHoldMs = 6, Curve = curve };
            var a = new ControllerOutputArbiter(frequency);
            a.Configure(VisionSettings.Default with { MaximumFrameAgeMs = 200, CorrectionMs = -.125 }, action);
            a.BeginSession();
            a.Sample(default, default, true, true, false, 1);
            Check(a.SetArmed(true), "Anchor fixture did not arm.");
            a.Sample(default, default, true, true, false, press, heldPaddles: PaddleButtons.LargeRight);
            Check(a.Submit(Prediction(a, 1, press, 65), press), "Fractional deadline was rejected.");
            const long anchor = press + 648750;
            int anchorWakes = 0;
            long previous = press;
            for (int i = 0; i < 60 && a.DeadlineTimestamp is { } due; i++)
            {
                Check(due > previous, "Motion deadline did not advance.");
                if (due == anchor) anchorWakes++;
                long now = due == anchor ? due + delay : due;
                a.Sample(default, default, true, true, false, now, heldPaddles: PaddleButtons.LargeRight);
                int units = a.Output.RightY - short.MinValue;
                if (now < anchor) Check(units < fraction * ushort.MaxValue, "Anchor position submitted early.");
                if (due == anchor) Check(units >= fraction * ushort.MaxValue, "Anchor report missed its threshold.");
                a.RecordOutputSubmitted(a.Output, now + 53);
                previous = now;
            }
            Check(anchorWakes == 1 && a.LastAction is { EligibleForFeedback: true } receipt &&
                receipt.AnchorTimestamp == anchor && receipt.ActualAnchorTimestamp == anchor + delay + 53 &&
                a.Output.RightY == 0, "The anchor must get its own deadline and record the actual handoff.");
        }
    }

    private static void LateStrokeAndActualHandoff()
    {
        var late = Paddle();
        Check(!late.Submit(Prediction(late, 1, 100, 20), 100), "Late forecast still clamped the full stroke to now.");
        Check(late.LastAttempt is null && late.DeadlineTimestamp is null && late.Status.ShotToken != 0,
            "An infeasible first estimate should leave the hold pending without scheduling.");
        Check(!late.Submit(Prediction(late, 2, 100, 50) with { CompletedTimestamp = 112 }, 112)
            && late.LastAttempt is null && late.DeadlineTimestamp is null, "Time spent processing the frame was ignored.");
        Check(late.Submit(Prediction(late, 3, 114, 60), 114), "A new timely estimate could not recover the same press.");
        DropoutDuringHandoff();
        var valid = Paddle();
        Check(valid.Submit(Prediction(valid, 1, 100, 48), 100), "A full feasible stroke was rejected.");
        for (int t = 100; t <= 206; t += 2) Poll(valid, t);
        var receipt = valid.LastAction ?? throw new Exception("No valid stroke receipt.");
        Check(receipt.AnchorTimestamp == 148 && receipt.ActualAnchorTimestamp == 149 && receipt.ActualStartedTimestamp == 101
            && receipt.AnchorLatenessMs == 1 && receipt.EligibleForFeedback, "Receipt did not distinguish planned anchor from successful output handoff.");
        double previousLead = valid.MinimumStrokeLeadMs;
        Check(!valid.StageFeedbackTiming(receipt, double.NaN), "Nonfinite feedback was staged.");
        Check(valid.StageFeedbackTiming(receipt, -1020.125) && valid.MinimumStrokeLeadMs == previousLead, "Feedback moved a held shot.");
        Poll(valid, 210, false);
        Check(Math.Abs(valid.MinimumStrokeLeadMs - (previousLead + 1020.125)) < 1e-9, "The next press did not receive the full correction.");
        Poll(valid, 215); Poll(valid, 225, false);
        Check(valid.LastAttempt is { Outcome: VisionActionOutcome.Cancelled, AnchorTimestamp: 0, ActualStartedTimestamp: 0, ActualAnchorTimestamp: 0 },
            "A cancelled press inherited its predecessor's planned or actual anchor.");
        var reviewed = receipt with { CorrectionMs = -1020.125 };
        Check(!valid.StageFeedbackTiming(reviewed, 5) && !valid.StageFeedbackTiming(receipt, 5, review: true) &&
            !valid.StageFeedbackTiming(reviewed with { SessionGeneration = reviewed.SessionGeneration + 1 }, 5, review: true) &&
            valid.StageFeedbackTiming(reviewed, 5, review: true), "A review of the last shot was not limited to its own session and timing.");
        // Opening the player's controls suspends assistance and starts a new
        // session generation. The last shot can still be reviewed from there.
        Poll(valid, 226, false);
        valid.Sample(default, default, true, true, conflictingAutomation: true, 228);
        reviewed = receipt with { CorrectionMs = 5 };
        Check(valid.Status.SessionGeneration != receipt.SessionGeneration && !valid.StageFeedbackTiming(reviewed, 7) &&
            valid.StageFeedbackTiming(reviewed, 7, review: true), "The last shot could not be reviewed from the player's controls.");
        var unobserved = Paddle();
        unobserved.Submit(Prediction(unobserved, 1, 100, 48), 100);
        for (int t = 100; t <= 206; t += 2) unobserved.Sample(default, default, true, true, false, t, heldPaddles: PaddleButtons.LargeRight);
        Check(unobserved.LastAction is { EligibleForFeedback: false, ActualAnchorTimestamp: 0 }, "An unobserved output claimed successful handoff timing.");
        var withdrawn = Paddle();
        Check(withdrawn.Submit(Prediction(withdrawn, 1, 100, 90), 100), "The test stroke did not schedule.");
        Check(withdrawn.Submit(Prediction(withdrawn, 2, 116, 0) with { WithdrawPendingForecast = true }, 116),
            "A contradicted forecast could not withdraw before stroke start.");
        for (int t = 118; t < 205; t += 2) Poll(withdrawn, t);
        Check(withdrawn.DeadlineTimestamp == null && withdrawn.Output.RightY == short.MinValue && withdrawn.LastAttempt == null,
            "A withdrawn forecast produced output or released the user's hold.");
        Check(withdrawn.Submit(Prediction(withdrawn, 3, 206, 68), 206), "The same physical shot could not qualify on new evidence.");
        // Dynamic per-shot StrokeDurationMs scales the executed stroke, checks lead time, and resets on the next press.
        var scaled = Paddle();
        Check(!scaled.Submit(Prediction(scaled, 1, 100, 48) with { StrokeDurationMs = 120 }, 100),
            "A scaled stroke requiring more lead time was accepted too late.");
        Check(scaled.Submit(Prediction(scaled, 2, 100, 120) with { StrokeDurationMs = 120 }, 100),
            "A feasible dynamically scaled stroke was rejected.");
        for (int t = 100; t <= 340; t += 2) Poll(scaled, t);
        var scaledReceipt = scaled.LastAction ?? throw new Exception("No scaled stroke receipt.");
        Check(Math.Abs(scaledReceipt.StrokeDurationMs - 120) < 1e-6,
            $"Receipt lost dynamic StrokeDurationMs: {scaledReceipt.StrokeDurationMs}.");
        Poll(scaled, 344, false); Poll(scaled, 350);
        Check(scaled.Submit(Prediction(scaled, 3, 350, 100), 350), "Next shot after scaled stroke failed.");
        for (int t = 350; t <= 530; t += 2) Poll(scaled, t);
        var resetReceipt = scaled.LastAction ?? throw new Exception("No reset stroke receipt.");
        Check(Math.Abs(resetReceipt.StrokeDurationMs - scaled.Action.StrokeDurationMs) < 1e-6,
            $"Dynamic StrokeDurationMs leaked into next shot: {resetReceipt.StrokeDurationMs}.");
        // StageFeedbackTiming accepts valid tempo adjustments (combined or tempo-only) and rejects out-of-range tempo.
        Check(!scaled.StageFeedbackTiming(resetReceipt, 0, tempo: 250)
            && !scaled.StageFeedbackTiming(resetReceipt, 0, tempo: -250)
            && !scaled.StageFeedbackTiming(resetReceipt, 0, tempo: double.NaN),
            "Invalid tempo correction was staged.");
        Check(scaled.StageFeedbackTiming(resetReceipt, 3, tempo: 6), "Combined timing+tempo correction was rejected.");
        Poll(scaled, 534, false);
        Check(scaled.Settings.CorrectionMs == 3 && scaled.Settings.TempoCorrectionMs == 6,
            "Staged timing+tempo corrections did not apply on the next shot.");
        for (int t = 208; t < 350; t += 2) Poll(withdrawn, t);
        Check(withdrawn.LastAction is { Id: 1, ActualAnchorTimestamp: > 0 }, "A replacement forecast did not produce exactly one stroke.");
    }
    private static void DropoutDuringHandoff()
    {
        foreach (string mode in new[] { "moving", "pending", "down", "stale", "invalid", "released", "disarmed", "disconnected" })
        {
            var a = Paddle();
            Check(a.Submit(Prediction(a, 1, 100, 68), 100), "Failed to schedule the dropout fixture.");
            // Capture at 114, initial local handoff at 121 and forecast completion at 128.
            var loss = Prediction(a, 2, 114, 0) with { ContinueCommittedAction = true, PlayerTracked = false,
                Confidence = 0, UncertaintyMs = 1000, CompletedTimestamp = 128 };
            if (mode == "pending")
            {
                Check(!a.Submit(loss with { CompletedTimestamp = 116 }, 116) && a.DeadlineTimestamp is null,
                    "Visual dropout kept an unstarted ramp alive.");
                continue;
            }
            for (int t = 102; t <= 120; t += 2) Poll(a, t);
            if (mode == "down")
            {
                Check(a.StrokeAnchorTimestamp == 168 && a.Output.RightY == short.MinValue &&
                    !a.Submit(loss with { CompletedTimestamp = 121 }, 121) && a.DeadlineTimestamp is null,
                    "A report still at full down qualified as upward motion.");
                continue;
            }
            for (int t = 122; t <= 128; t += 2) Poll(a, t);
            long? due = a.DeadlineTimestamp;
            if (mode == "stale") loss = loss with { CaptureTimestamp = 1 };
            if (mode == "invalid") loss = loss with { TrackingFailure = "Ambiguous meter." };
            if (mode == "released") Poll(a, 129, false);
            if (mode == "disarmed") a.SetArmed(false);
            if (mode == "disconnected") a.Sample(default, default, false, false, false, 129);
            if (mode != "moving")
            {
                Check(!a.Submit(loss, 129) && a.DeadlineTimestamp is null, $"Dropout bypassed {mode}.");
                continue;
            }
            Check(a.Submit(loss, 129) && a.DeadlineTimestamp == due && a.StrokeAnchorTimestamp == 168,
                "The dropout cancelled or retimed a stroke after a successful handoff.");
            bool up = false;
            for (int t = 130; t <= 240; t += 2)
            {
                Poll(a, t);
                up |= a.Output.RightY == short.MaxValue;
            }
            Check(up && a.LastAction is { AnchorTimestamp: 168, ActualStartedTimestamp: 121 }
                && a.Status.AutomatedReleases == 1 && a.Output.RightY == 0, "Did not finish exactly one stroke.");
        }
    }
    private static void CancelledPaddleHold()
    {
        var a = Paddle(200);
        a.Submit(Prediction(a, 1, 100, 100) with { PlayerTracked = false }, 100);
        Poll(a, 120);
        Check(a.Output.RightY == short.MinValue && a.Status.HoldingCancelledPaddleShot, "Tracking failure released the still-held paddle shot.");
        Check(a.Status.CancelledAttempts == 1 && a.LastAction is null, "Cancellation was not recorded separately.");
        Check(!a.TryAdjustTiming(s => s with { CorrectionMs = 4 }), "Cancelled held input allowed tuning.");
        Poll(a, 130, false);
        Check(a.Output.RightY == 0 && !a.Status.HoldingCancelledPaddleShot, "Physical release failed to end cancelled hold.");
        var watchdog = Paddle(200);
        watchdog.Submit(Prediction(watchdog, 1, 100, 10), 100);
        Poll(watchdog, 302);
        Check(watchdog.Output.RightY == 0 && !watchdog.Status.HoldingCancelledPaddleShot, "Cancelled down hold outlived its watchdog.");
        var stopped = Paddle(); stopped.Submit(Prediction(stopped, 1, 100, 10), 100); stopped.SetArmed(false);
        Check(stopped.Output.RightY == 0, "Disarming did not override cancelled hold.");
        var moving = Paddle(); moving.Submit(Prediction(moving, 1, 100, 60), 100);
        for (int t = 102; t <= 130; t += 2) Poll(moving, t);
        Check(moving.Output.RightY != short.MinValue, "Stroke never started.");
        moving.Submit(Prediction(moving, 2, 130, 30) with { PlayerTracked = false }, 130);
        Check(moving.Output.RightY == 0 && !moving.Status.HoldingCancelledPaddleShot, "Mid-stroke cancellation reversed back down.");
    }
    private static void StreamStatistics()
    {
        var parsed = StreamTelemetryParser.Parse("FPS: 60 | Ping: 12.5 ms | Jitter: 1,2 ms | Decode: 2.5 ms | Packet loss: 0%", 1000);
        Check(parsed is { Fps: 60, PingMs: 12.5, JitterMs: 1.2, DecodeMs: 2.5, PacketLossPercent: 0 }, "Labelled overlay values failed.");
        Check(StreamTelemetryParser.Parse("60 FPS | 12 ms Ping | 1 ms Jitter | 2 ms Decode", 1000) is { Fps: 60, PingMs: 12 }, "Value-before-label overlay failed.");
        Check(StreamTelemetryParser.Parse("FPS 60 Ping 20 Jitter 1", 1000) is null, "Missing decode fabricated a measurement.");
        Check(StreamTelemetryParser.Parse("FPS 60 Ping 20 Ping 80 Jitter 1 Decode 2", 1000) is null, "Conflicting readings were accepted.");
        var window = new StreamTelemetryWindow(1000);
        Check(window.Assess(100, 100, 12, true) is { State: "unavailable", CanAdapt: false }, "Missing statistics looked healthy.");
        window.Add(parsed!);
        window.Add(parsed! with { CaptureTimestamp = 1800 });
        Check(window.Assess(1800, 2000, 12, true) is { State: "stable", CanAdapt: true }, "Stable readings could not qualify.");
        window.Add(parsed! with { CaptureTimestamp = 2600, PingMs = 80 });
        Check(window.Assess(2500, 2700, 12, true) is { State: "unstable", CanAdapt: false }, "Latency spike qualified for tuning.");
        Check(window.Assess(6000, 6000, 12, true) is { State: "unavailable", CanAdapt: false }, "Stale statistics stayed healthy.");
        var direct = new StreamTelemetryWindow(1000);
        var sample = new DirectStreamMetrics(1000, null, null, 2, 4, 60, null, null, 0, null, 1920, 1080);
        direct.Add(sample); direct.Add(sample with { CaptureTimestamp = 1800 });
        Check(direct.Assess(1800, 2100, 12, true) is { CanAdapt: true, Latest: null, Direct.RttMs: null, Direct.Width: 1920 },
            "Missing RTT hid measured native statistics or fabricated overlay evidence.");
        direct.Add(sample with { CaptureTimestamp = 2050, PacketLossPercent = 0.2 });
        Check(direct.Assess(2050, 2100, 12, true) is { State: "degraded", CanAdapt: false },
            "Minor packet loss did not enter degraded mode with adaptation paused.");
        var stalled = new StreamTelemetryWindow(1000);
        stalled.Add(sample);
        stalled.Add(sample with { CaptureTimestamp = 2000, MaxDecodeGapMs = 100 });
        Check(stalled.Assess(2000, 2000, 12, true) is { State: "unstable", CanAdapt: false }, "A freeze allowed tuning.");
        stalled.Add(sample with { CaptureTimestamp = 4000 });
        stalled.Add(sample with { CaptureTimestamp = 5000 });
        Check(stalled.Assess(5000, 5000, 12, true).CanAdapt, "Stable playback failed to recover.");
        stalled.Add(sample with { CaptureTimestamp = 6000, RecoveryRequests = 1 });
        Check(!stalled.Assess(6000, 6000, 12, true).CanAdapt, "A recovery request allowed tuning.");
        var degraded = Paddle();
        degraded.ObserveStreamTelemetry(sample with { CaptureTimestamp = 20, PacketLossPercent = 0.2 });
        degraded.ObserveStreamTelemetry(sample with { CaptureTimestamp = 80, PacketLossPercent = 0.2 });
        Check(degraded.Submit(Prediction(degraded, 1, 100, 100), 100) && degraded.Status.CancelledAttempts == 0,
            "Minor packet loss hard-cancelled a valid shot.");
        direct.Add(sample with { CaptureTimestamp = 2100, PacketLossPercent = 2 });
        Check(!direct.Assess(2100, 2200, 12, true).CanAdapt, "Native packet loss permitted adaptation.");
        direct.Add(sample with { CaptureTimestamp = 3000, DecodeMs = null });
        Check(direct.Assess(3000, 3200, 12, true).State == "unstable", "An incomplete native sample hid observed packet loss.");
        direct.Reset(); direct.Add(sample with { CaptureTimestamp = 3000, DecodeMs = null });
        Check(direct.Assess(3000, 3200, 12, true).State == "unavailable", "Missing decoder statistics permitted adaptation.");
        direct.Reset();
        direct.Add(sample with { CaptureTimestamp = 1000, Fps = 60, JitterMs = .1, DecodeMs = 17.1, PacketLossPercent = 0 });
        direct.Add(sample with { CaptureTimestamp = 2000, Fps = 59.9, JitterMs = .1, DecodeMs = 17.2, PacketLossPercent = 0 });
        Check(direct.Assess(1800, 2100, 12, true).State == "stable", "A steady pipelined Xbox decoder blocked every meter forecast.");
        direct.Add(sample with { CaptureTimestamp = 3000, Fps = 60, JitterMs = .1, DecodeMs = 45, PacketLossPercent = 0 });
        Check(direct.Assess(2900, 3200, 12, true).State == "unstable", "A stalled native decoder permitted adaptation.");
        var combined = Paddle();
        combined.ObserveStreamTelemetry(parsed! with { CaptureTimestamp = 20, JitterMs = 8 });
        combined.ObserveStreamTelemetry(parsed! with { CaptureTimestamp = 80, JitterMs = 8 });
        Check(!combined.Submit(Prediction(combined, 1, 100, 100) with { UncertaintyMs = 10 }, 100),
            "Observed jitter was not combined with model uncertainty.");
        var future = new StreamTelemetryWindow(1000); future.Add(parsed! with { CaptureTimestamp = 10000 });
        Check(future.Assess(1000, 2000, 12, true).Latest is null, "Future evidence contaminated a shot.");
    }
    private static void PacketLossIntervals()
    {
        const int press = 3000;
        var clean = new DirectStreamMetrics(2146, 4, "LAN", .12, 4.1, 59.94, 0, null, 326, null, 2560, 1440)
            { MaxDecodeGapMs = 27.51, RecentLost = 0, RecentLate = 0, RecentRepaired = 0 };
        var one = clean with { CaptureTimestamp = 3558, PacketLossPercent = 100d / 2993, PacketsLost = 327,
            RecentLost = 1, RecentLate = 1, Fps = 60.062, MaxDecodeGapMs = 36.6231 };

        // The history for shot 138 included an old warning and two clean polls.
        foreach (var old in new[] { one with { RecentLost = 3, PacketLossPercent = .2 },
            clean with { RecoveryRequests = 1 } })
        {
            var window = new StreamTelemetryWindow(1000);
            window.Add(old with { CaptureTimestamp = 1146 });
            window.Add(clean);
            window.Add(clean with { CaptureTimestamp = 3147 });
            Check(window.Assess(press, 3856, 12, true) is { State: "stable", CanAdapt: true, Direct.PacketLossPercent: 0 },
                "A pre-press packet warning persisted after clean telemetry.");
        }

        StreamTelemetryAssessment Assess(params DirectStreamMetrics[] intervals)
        {
            var window = new StreamTelemetryWindow(1000);
            window.Add(clean);
            foreach (var interval in intervals) window.Add(interval);
            return window.Assess(press, intervals[^1].CaptureTimestamp + 50, 12, true);
        }
        Check(Assess(one) is { State: "stable", CanAdapt: true, Direct.RecentLost: 1 },
            "Shot 140 lost tuning despite a single packet and steady decoder cadence.");
        Check(Assess(one, one with { CaptureTimestamp = 4558 }) is { CanAdapt: false, State: "degraded" },
            "Repeated loss was treated as an isolated packet.");
        Check(!Assess(one with { MaxDecodeGapMs = null }).CanAdapt &&
            !Assess(one with { MaxDecodeGapMs = 65 }).CanAdapt &&
            !Assess(one with { RecentLost = 2, PacketLossPercent = .067 }).CanAdapt,
            "Unverified cadence, a decode delay or multiple packets bypassed the loss check.");
        var loss = Assess(one with { PacketLossPercent = .2, RecentLost = 6 }, clean with { CaptureTimestamp = 4558 });
        Check(!loss.CanAdapt && loss.Message.Contains("0.20%") && loss.Direct?.PacketLossPercent == 0,
            "A later clean poll hid loss during the stroke or misreported the latest rate.");
        var recovery = Assess(clean with { CaptureTimestamp = 3558, RecoveryRequests = 1 });
        Check(!recovery.CanAdapt && !recovery.Message.Contains("packet", StringComparison.OrdinalIgnoreCase),
            "A recovery request was reported as packet loss.");
    }

    private static void VideoGapTiming()
    {
        var reading = new DirectStreamMetrics(1, 3, "test", .1, 4, 60, 0, null, 0, 0, 2560, 1440);
        // Reproduce the reported 137 ms and 110 ms stalls and a poll that
        // crosses the trigger. Exercise real stick output, not just admission.
        foreach (var (duration, lead, poll) in new[] { (137, 957, -239), (110, 1849, -1099), (110, 5, 10) })
        {
            const int press = 3000;
            var a = Paddle(press: press);
            var gap = new VideoFrameGap(press - lead - duration, press - lead);
            var recovery = reading with { CaptureTimestamp = press - lead, MaxDecodeGapMs = duration, VideoGap = gap };
            a.ObserveStreamTelemetry(recovery);
            a.ObserveStreamTelemetry(recovery with { CaptureTimestamp = press + poll, Fps = 53, RecentLost = 1 });
            if (poll < 0) a.ObserveStreamTelemetry(reading with { CaptureTimestamp = press - 1 });
            Poll(a, press + 10);
            Check(a.Submit(Prediction(a, 1, press + 10, 68), press + 10), "Recovered video cancelled a fresh forecast.");
            bool up = false;
            for (int t = press + 12; t <= press + 160; t += 2)
            {
                Poll(a, t);
                up |= a.Output.RightY == short.MaxValue;
            }
            Check(up && a.Status.AutomatedReleases == 1 && a.LastAction?.StreamTelemetry is
                { CanAdapt: false, ExecutionBlockReason: null, State: "degraded" } health && health.VideoGap == gap,
                "Recovered video must allow exactly one upstroke without tuning.");
        }

        var window = new StreamTelemetryWindow(1000);
        var stalled = reading with { CaptureTimestamp = 1100, MaxDecodeGapMs = 100, VideoGap = new(1000, null) };
        window.Add(stalled);
        Check(window.Assess(1100, 1100, 12, true).ExecutionBlockReason != null, "An open stall allowed execution.");
        var resumed = stalled with { CaptureTimestamp = 1123, MaxDecodeGapMs = 123, VideoGap = new(1000, 1123) };
        window.Add(resumed);
        window.Add(resumed with { CaptureTimestamp = 1900 });
        Check(window.Assess(1100, 1900, 12, true).ExecutionBlockReason != null, "A stall straddling the press was ignored.");
        Check(window.Assess(1123, 1900, 12, true) is { ExecutionBlockReason: null, CanAdapt: false },
            "The periodic summary reopened a recovered gap.");
        window.Add(reading with { CaptureTimestamp = 3000 });
        Check(window.Assess(3124, 3124, 12, true) is { CanAdapt: true, VideoGap: null },
            "A duplicate poll extended the learning hold beyond two seconds from recovery.");
        window.Reset();
        window.Add(reading with { CaptureTimestamp = 1000, MaxDecodeGapMs = 110, JitterMs = 30 });
        window.Add(reading with { CaptureTimestamp = 2000 });
        Check(window.Assess(2100, 2120, 12, true) is
            { CanAdapt: false, ExecutionBlockReason: null, AdditionalUncertaintyMs: < 1 },
            "A historical sample inflated current prediction uncertainty after recovery.");
        Check(window.Assess(900, 2120, 12, true).ExecutionBlockReason != null,
            "An interruption with missing boundaries was cleared during the same attempt.");
        Check(window.Assess(900, 2120, 12, false) is { CanAdapt: true, ExecutionBlockReason: null, VideoGap: null },
            "Disabled monitoring still applied video gap checks.");

        var interrupted = Paddle();
        interrupted.ObserveStreamTelemetry(reading with { CaptureTimestamp = 496, MaxDecodeGapMs = 123, VideoGap = new(373, 496) });
        interrupted.ObserveStreamTelemetry(reading with { CaptureTimestamp = 1000 });
        Poll(interrupted, 1073);
        Check(!interrupted.Submit(Prediction(interrupted, 1, 1073, 230), 1073)
            && interrupted.LastAttempt?.CancellationReason?.Contains("during this attempt") == true,
            "A good frame hid a stall during tracking.");

        foreach (var failure in new[] { "stale", "uncertain", "lost", "low confidence", "severe loss" })
        {
            var a = Paddle(press: 2000);
            a.ObserveStreamTelemetry(resumed);
            a.ObserveStreamTelemetry(reading with { CaptureTimestamp = 2000, PacketLossPercent = failure == "severe loss" ? 2 : 0 });
            var p = Prediction(a, 1, 2000, 230) with { Confidence = failure == "low confidence" ? .1 : .95,
                PlayerTracked = failure != "lost", UncertaintyMs = failure == "uncertain" ? 15 : 2 };
            Check(!a.Submit(p, failure == "stale" ? 2250 : 2000) && a.Status.CancelledAttempts == 1,
                $"A recovered gap bypassed {failure} protection.");
        }
    }
    private static void CurvesAndVariation()
    {
        foreach (var curve in Enum.GetValues<VisionStrokeCurve>())
        {
            var action = new VisionControllerAction
            {
                Kind = VisionActionKind.RightStickStroke,
                TriggerControl = ControlId.LargeRight,
                StrokeDurationMs = 56,
                AnchorFraction = 0.85,
                EndHoldMs = 12,
                Curve = curve,
            };
            action.Validate();
            double yAtAnchor = VisionControllerAction.EvaluateCurve(curve, action.AnchorTimeFraction);
            Check(Math.Abs(yAtAnchor - 0.85) < 0.002, $"Curve {curve} anchor inversion drifted: {yAtAnchor}.");
            var a = new ControllerOutputArbiter(1000);
            a.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0, CorrectionMs = 0 }, action);
            a.BeginSession();
            a.Sample(default, default, true, true, false, 1);
            Check(a.SetArmed(true), $"Could not arm curve {curve}.");
            a.Sample(default, default, true, true, false, 20, 20, PaddleButtons.LargeRight);
            Check(a.Submit(Prediction(a, 1, 20, 100), 20), $"Curve {curve} rejected prediction.");
            bool reachedUp = false;
            for (int t = 22; t <= 200; t += 2)
            {
                var sent = a.Sample(default, default, true, true, false, t, t, PaddleButtons.LargeRight);
                a.RecordOutputSubmitted(sent, t);
                reachedUp |= sent.RightY == short.MaxValue;
                Check(sent.RightX == 0, $"Curve {curve} without variation moved RightX.");
            }
            Check(reachedUp && a.LastAction is { Outcome: VisionActionOutcome.Completed, EligibleForFeedback: true } r && r.AppliedCurve == curve,
                $"Curve {curve} did not complete cleanly.");
        }

        // Validation guards
        foreach (var bad in new[]
        {
            new VisionStrokeVariation { Enabled = true, TimingJitterMs = -1 },
            new VisionStrokeVariation { Enabled = true, TempoJitterMs = 16 },
            new VisionStrokeVariation { Enabled = true, FatTailProbability = 0.3 },
            new VisionStrokeVariation { Enabled = true, AxisDriftMin = 0.08, AxisDriftMax = 0.04 },
            new VisionStrokeVariation { Enabled = true, AxisDriftMax = 0.25 },
            new VisionStrokeVariation { Enabled = true, MicroTremor = 0.06 },
            new VisionStrokeVariation { Enabled = true, ContextualDrift = 1.2 },
            new VisionStrokeVariation { Enabled = true, Distribution = (VisionJitterDistribution)99 },
        })
        {
            bool threw = false;
            try { bad.Validate(); } catch (InvalidDataException) { threw = true; }
            Check(threw, $"Invalid variation was accepted: {bad}.");
        }

        // Deterministic injected RNG checks: timing/tempo jitter, fat-tail outlier, X wobble, tremor, context load.
        double[] sequence = [0.5, 0.001, 0.0, 0.01, 0.5, 0.0, 0.5, 0.25, 0.2, 0.8, 0.3, 0.7, 0.4, 0.6];
        int idx = 0;
        var detAction = new VisionControllerAction
        {
            Kind = VisionActionKind.RightStickStroke,
            TriggerControl = ControlId.LargeRight,
            StrokeDurationMs = 56,
            AnchorFraction = 0.85,
            EndHoldMs = 12,
            Curve = VisionStrokeCurve.CubicBezier,
            Variation = new VisionStrokeVariation
            {
                Enabled = true,
                Distribution = VisionJitterDistribution.Gaussian,
                TimingJitterMs = 3.0,
                TempoJitterMs = 3.0,
                FatTailProbability = 0.25,
                AxisDriftMin = 0.03,
                AxisDriftMax = 0.08,
                MicroTremor = 0.015,
                ContextualDrift = 0.8,
            },
        };
        var det = new ControllerOutputArbiter(1000, () => sequence[idx++ % sequence.Length]);
        det.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0, CorrectionMs = 0 }, detAction);
        det.BeginSession();
        det.Sample(default, default, true, true, false, 1);
        Check(det.SetArmed(true), "Could not arm deterministic variation.");
        det.Sample(default, default, true, true, false, 20, 20, PaddleButtons.LargeRight);
        Check(det.Submit(Prediction(det, 1, 20, 95) with { ContextLoad = 0.9 }, 20), "Deterministic variation rejected prediction.");
        int maxAbsX = 0;
        var ySamples = new List<short>();
        for (int t = 22; t <= 250; t += 2)
        {
            var sent = det.Sample(default, default, true, true, false, t, t, PaddleButtons.LargeRight);
            det.RecordOutputSubmitted(sent, t);
            maxAbsX = Math.Max(maxAbsX, Math.Abs((int)sent.RightX));
            if (sent.RightY > short.MinValue && sent.RightY < short.MaxValue) ySamples.Add(sent.RightY);
        }
        var detReceipt = det.LastAction ?? throw new Exception("Deterministic variation produced no receipt.");
        Check(detReceipt.AppliedCurve == VisionStrokeCurve.CubicBezier &&
            detReceipt.AppliedContextLoad >= 0.89 &&
            Math.Abs(detReceipt.AppliedTimingJitterMs) > 0 &&
            detReceipt.IsJitterOutlier &&
            Math.Abs(detReceipt.AppliedAxisDrift) >= 0.03 && Math.Abs(detReceipt.AppliedAxisDrift) <= 0.08 &&
            maxAbsX >= (int)(short.MaxValue * 0.015),
            $"Deterministic variation telemetry mismatch: {detReceipt}, maxAbsX={maxAbsX}.");
        Check(ySamples.Count >= 5, "Deterministic stroke did not record intermediate samples.");

        // Real OS CSPRNG distribution check across 250 shots.
        var realAction = detAction with
        {
            Curve = VisionStrokeCurve.Smoothstep,
            Variation = detAction.Variation! with { FatTailProbability = 0.08, ContextualDrift = 0.5 },
        };
        var real = new ControllerOutputArbiter(1000);
        real.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0, CorrectionMs = 0 }, realAction);
        real.BeginSession();
        real.Sample(default, default, true, true, false, 1);
        Check(real.SetArmed(true), "Could not arm CSPRNG variation.");
        var jitters = new List<double>(250);
        int outliers = 0;
        long clock = 10;
        for (int shot = 0; shot < 250; shot++)
        {
            clock += 20;
            real.Sample(default, default, true, true, false, clock, clock, PaddleButtons.LargeRight);
            Check(real.Submit(Prediction(real, shot + 1, clock, 95) with { ContextLoad = (shot % 5) * 0.2 }, clock),
                $"CSPRNG shot {shot} rejected prediction.");
            for (int step = 0; step < 150; step++)
            {
                clock += 2;
                var sent = real.Sample(default, default, true, true, false, clock, clock, PaddleButtons.LargeRight);
                real.RecordOutputSubmitted(sent, clock);
                if (real.Status.ShotToken == 0) break;
            }
            var r = real.LastAction ?? throw new Exception($"CSPRNG shot {shot} had no receipt.");
            jitters.Add(r.AppliedTimingJitterMs);
            if (r.IsJitterOutlier) outliers++;
            clock += 10;
            real.Sample(default, default, true, true, false, clock, clock);
        }
        double mean = jitters.Average();
        double std = Math.Sqrt(jitters.Sum(x => (x - mean) * (x - mean)) / jitters.Count);
        Check(std > 0.5 && Math.Abs(mean) < 2.0 && jitters.Distinct().Count() > 200 && outliers > 0,
            $"CSPRNG distribution looked degenerate: mean={mean:F2}, std={std:F2}, unique={jitters.Distinct().Count()}, outliers={outliers}.");

        // Smooth human-like downstroke ramp (0 -> -100%) and spring-back return (+100% -> 0) check.
        var smoothAction = new VisionControllerAction
        {
            Kind = VisionActionKind.RightStickStroke,
            TriggerControl = ControlId.LargeRight,
            StrokeDurationMs = 56,
            AnchorFraction = 0.85,
            EndHoldMs = 12,
            Curve = VisionStrokeCurve.CubicBezier,
        };
        var smoothArb = new ControllerOutputArbiter(1000);
        smoothArb.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0, CorrectionMs = 0 }, smoothAction);
        smoothArb.BeginSession();
        smoothArb.Sample(default, default, true, true, false, 1);
        Check(smoothArb.SetArmed(true), "Could not arm smooth transition arbiter.");
        var downStart = smoothArb.Sample(default, default, true, true, false, 20, 20, PaddleButtons.LargeRight);
        Check(downStart.RightY > short.MinValue, $"Smooth downstroke teleported straight to MinValue on frame 0: {downStart.RightY}.");
        var downRampSamples = new List<short>();
        for (int t = 22; t <= 44; t += 2)
        {
            var s = smoothArb.Sample(default, default, true, true, false, t, t, PaddleButtons.LargeRight);
            if (s.RightY < 0 && s.RightY > short.MinValue) downRampSamples.Add(s.RightY);
        }
        Check(downRampSamples.Count >= 5 && smoothArb.Output.RightY == short.MinValue,
            $"Downstroke ramp did not smoothly reach MinValue: midSamples={downRampSamples.Count}, final={smoothArb.Output.RightY}.");
        for (int i = 1; i < downRampSamples.Count; i++)
            Check(downRampSamples[i] <= downRampSamples[i - 1], "Downstroke ramp was not monotonic.");

        Check(smoothArb.Submit(Prediction(smoothArb, 1, 44, 100), 44), "Smooth arbiter rejected prediction.");
        long completedAt = 0;
        var returnSamples = new List<short>();
        for (int t = 46; t <= 260; t += 2)
        {
            var s = smoothArb.Sample(default, default, true, true, false, t, t, PaddleButtons.LargeRight);
            smoothArb.RecordOutputSubmitted(s, t);
            if (completedAt == 0 && smoothArb.LastAction is { Outcome: VisionActionOutcome.Completed })
                completedAt = t;
            else if (completedAt > 0 && s.RightY > 0 && s.RightY < short.MaxValue)
                returnSamples.Add(s.RightY);
        }
        Check(completedAt > 0 && returnSamples.Count >= 5 && smoothArb.Output.RightY == 0,
            $"Spring-back return did not smoothly decay to center: completedAt={completedAt}, midSamples={returnSamples.Count}, final={smoothArb.Output.RightY}.");
        for (int i = 1; i < returnSamples.Count; i++)
            Check(returnSamples[i] <= returnSamples[i - 1], "Spring-back return was not monotonically decaying.");

        // 1. Validation for new organic motion fields and templates.
        foreach (var bad in new[]
        {
            new VisionStrokeVariation { Enabled = true, ControlPointJitter = -0.01 },
            new VisionStrokeVariation { Enabled = true, ControlPointJitter = 0.40 },
            new VisionStrokeVariation { Enabled = true, EndHoldMinMs = 80, EndHoldMaxMs = 40 },
            new VisionStrokeVariation { Enabled = true, EndHoldMaxMs = 350 },
            new VisionStrokeVariation { Enabled = true, EndHoldMaxMs = 1 },
            new VisionStrokeVariation { Enabled = true, EndHoldMinMs = 20, EndHoldMaxMs = 0 },
            new VisionStrokeVariation { Enabled = true, RecordedTemplates = [new VisionStrokeTemplate("", 50, 40, [new(0, 0, 0), new(0.3, 0, 0.3), new(0.7, 0, 0.7), new(1, 0, 1)])] },
            new VisionStrokeVariation { Enabled = true, RecordedTemplates = [new VisionStrokeTemplate("bad-y", 50, 40, [new(0, 0, 0.5), new(0.3, 0, 0.6), new(0.7, 0, 0.8), new(1, 0, 1)])] },
        })
        {
            bool threw = false;
            try { bad.Validate(); } catch (InvalidDataException) { threw = true; }
            Check(threw, $"Invalid organic variation was accepted: {bad}.");
        }

        // 2. Randomized 2D Bezier control points change intermediate shape across shots while honoring exact anchor timing.
        var bezierAction = new VisionControllerAction
        {
            Kind = VisionActionKind.RightStickStroke,
            TriggerControl = ControlId.LargeRight,
            StrokeDurationMs = 56,
            AnchorFraction = 0.85,
            EndHoldMs = 48,
            Curve = VisionStrokeCurve.CubicBezier,
            Variation = new VisionStrokeVariation
            {
                Enabled = true,
                Distribution = VisionJitterDistribution.Gaussian,
                ControlPointJitter = 0.25,
                EndHoldMinMs = 30,
                EndHoldMaxMs = 90,
            },
        };
        var bezArb = new ControllerOutputArbiter(1000);
        bezArb.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0, CorrectionMs = 0 }, bezierAction);
        bezArb.BeginSession();
        bezArb.Sample(default, default, true, true, false, 1);
        Check(bezArb.SetArmed(true), "Could not arm perturbed Bezier arbiter.");
        var midCurves = new List<double>();
        var holds = new List<double>();
        long bClock = 10;
        for (int shot = 0; shot < 60; shot++)
        {
            bClock += 20;
            bezArb.Sample(default, default, true, true, false, bClock, bClock, PaddleButtons.LargeRight);
            Check(bezArb.Submit(Prediction(bezArb, shot + 1, bClock, 110), bClock), $"Perturbed Bezier shot {shot} rejected.");
            var midSamples = new List<short>();
            long strokeStart = 0;
            for (int step = 0; step < 150; step++)
            {
                bClock += 2;
                var sent = bezArb.Sample(default, default, true, true, false, bClock, bClock, PaddleButtons.LargeRight);
                bezArb.RecordOutputSubmitted(sent, bClock);
                if (sent.RightY > short.MinValue && sent.RightY < short.MaxValue)
                {
                    if (strokeStart == 0) strokeStart = bClock;
                    midSamples.Add(sent.RightY);
                }
                if (bezArb.Status.ShotToken == 0) break;
            }
            var r = bezArb.LastAction ?? throw new Exception($"Perturbed Bezier shot {shot} had no receipt.");
            Check(r.Outcome == VisionActionOutcome.Completed && r.EligibleForFeedback && r.ActualAnchorTimestamp == r.AnchorTimestamp,
                $"Perturbed Bezier shot {shot} missed exact anchor alignment: {r}.");
            Check(r.AppliedEndHoldMs is >= 30 and <= 90, $"Hold spread out of bounds: {r.AppliedEndHoldMs}.");
            holds.Add(r.AppliedEndHoldMs);
            if (midSamples.Count >= 4) midCurves.Add(midSamples[midSamples.Count / 2]);
            bClock += 10;
            bezArb.Sample(default, default, true, true, false, bClock, bClock);
        }
        double holdMean = holds.Average();
        double holdStd = Math.Sqrt(holds.Sum(h => (h - holdMean) * (h - holdMean)) / holds.Count);
        double medianHold = holds.OrderBy(h => h).ElementAt(holds.Count / 2);
        Check(midCurves.Distinct().Count() >= 15, $"Control point jitter did not vary intermediate curve shapes: distinct={midCurves.Distinct().Count()}.");
        Check(holdStd > 5.0 && holds.Max() - holds.Min() > 25.0 && holdMean >= medianHold - 2.0,
            $"Independent hold spread did not vary cleanly: min={holds.Min():F1}, max={holds.Max():F1}, mean={holdMean:F1}, median={medianHold:F1}, std={holdStd:F1}.");

        // 3. Correlated OU micro-tremor has positive lag-1 autocorrelation across consecutive 2 ms ticks (unlike white noise).
        var tremorAction = new VisionControllerAction
        {
            Kind = VisionActionKind.RightStickStroke,
            TriggerControl = ControlId.LargeRight,
            StrokeDurationMs = 120,
            AnchorFraction = 0.85,
            EndHoldMs = 10,
            Curve = VisionStrokeCurve.Linear,
            Variation = new VisionStrokeVariation { Enabled = true, MicroTremor = 0.04 },
        };
        var tremorArb = new ControllerOutputArbiter(1000);
        tremorArb.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0, CorrectionMs = 0 }, tremorAction);
        tremorArb.BeginSession();
        tremorArb.Sample(default, default, true, true, false, 1);
        Check(tremorArb.SetArmed(true), "Could not arm OU tremor arbiter.");
        var tremorX = new List<double>();
        long tClock = 10;
        for (int shot = 0; shot < 10; shot++)
        {
            tClock += 20;
            tremorArb.Sample(default, default, true, true, false, tClock, tClock, PaddleButtons.LargeRight);
            Check(tremorArb.Submit(Prediction(tremorArb, shot + 1, tClock, 160), tClock), $"OU tremor shot {shot} rejected.");
            for (int step = 0; step < 150; step++)
            {
                tClock += 2;
                var sent = tremorArb.Sample(default, default, true, true, false, tClock, tClock, PaddleButtons.LargeRight);
                tremorArb.RecordOutputSubmitted(sent, tClock);
                if (sent.RightY > short.MinValue && sent.RightY < short.MaxValue) tremorX.Add(sent.RightX / (double)short.MaxValue);
                if (tremorArb.Status.ShotToken == 0) break;
            }
            tClock += 10;
            tremorArb.Sample(default, default, true, true, false, tClock, tClock);
        }
        double txMean = tremorX.Average();
        double txNum = 0, txDen = 0;
        for (int i = 0; i < tremorX.Count; i++)
        {
            double d = tremorX[i] - txMean;
            txDen += d * d;
            if (i > 0) txNum += (tremorX[i - 1] - txMean) * d;
        }
        double lag1 = txDen > 1e-12 ? txNum / txDen : 0;
        Check(tremorX.Count >= 100 && lag1 > 0.35, $"OU micro-tremor did not show smooth lag-1 correlation: count={tremorX.Count}, lag1={lag1:F3}.");

        // 4. Physical stick flick capture + time-stretched template replay.
        var recorder = new VisionStrokeCapture(1000);
        recorder.Start(10);
        recorder.Observe(new ControllerState { RightX = 0, RightY = short.MinValue }, 10);
        recorder.Observe(new ControllerState { RightX = 300, RightY = -28000 }, 16);
        for (int i = 1; i <= 10; i++)
        {
            double u = i / 10.0;
            double eased = u * u * (3 - 2 * u);
            short ry = (short)Math.Clamp((int)Math.Round(short.MinValue + eased * ushort.MaxValue), short.MinValue, short.MaxValue);
            short rx = (short)Math.Round(Math.Sin(Math.PI * u) * 2200);
            recorder.Observe(new ControllerState { RightX = rx, RightY = ry }, 16 + i * 5);
        }
        recorder.Observe(new ControllerState { RightX = 500, RightY = short.MaxValue }, 80);
        recorder.Observe(new ControllerState { RightX = 0, RightY = 10000 }, 115);
        var snapJson = System.Text.Json.JsonSerializer.SerializeToElement(recorder.Snapshot());
        var rawTemplates = snapJson.GetProperty("templates");
        Check(rawTemplates.GetArrayLength() == 1, $"Expected 1 captured flick template, got {rawTemplates.GetArrayLength()}.");
        var tplJson = rawTemplates[0];
        var tplSamples = tplJson.GetProperty("samples").EnumerateArray()
            .Select(s => new VisionStrokeSample(s.GetProperty("t").GetDouble(), s.GetProperty("x").GetDouble(), s.GetProperty("y").GetDouble()))
            .ToArray();
        var captured = new VisionStrokeTemplate(tplJson.GetProperty("id").GetString()!, tplJson.GetProperty("durationMs").GetDouble(),
            tplJson.GetProperty("endHoldMs").GetDouble(), tplSamples);
        captured.Validate();

        var replayAction = new VisionControllerAction
        {
            Kind = VisionActionKind.RightStickStroke,
            TriggerControl = ControlId.LargeRight,
            StrokeDurationMs = 56,
            AnchorFraction = 0.85,
            EndHoldMs = 20,
            Curve = VisionStrokeCurve.CubicBezier,
            Variation = new VisionStrokeVariation
            {
                Enabled = true,
                MicroTremor = 0.04,
                PreferRecordedTemplates = true,
                RecordedTemplates = [captured],
            },
        };
        var replayArb = new ControllerOutputArbiter(1000);
        replayArb.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0, CorrectionMs = 0 }, replayAction);
        replayArb.BeginSession();
        replayArb.Sample(default, default, true, true, false, 1);
        Check(replayArb.SetArmed(true), "Could not arm template replay arbiter.");
        replayArb.Sample(default, default, true, true, false, 20, 20, PaddleButtons.LargeRight);
        Check(replayArb.Submit(Prediction(replayArb, 1, 20, 140) with { StrokeDurationMs = 100 }, 20), "Template replay rejected prediction.");
        int replayMaxX = 0;
        var replayX = new List<short>();
        for (int t = 22; t <= 320; t += 2)
        {
            var sent = replayArb.Sample(default, default, true, true, false, t, t, PaddleButtons.LargeRight);
            replayArb.RecordOutputSubmitted(sent, t);
            if (sent.RightY > short.MinValue) replayX.Add(sent.RightX);
            replayMaxX = Math.Max(replayMaxX, Math.Abs((int)sent.RightX));
            if (replayArb.Status.ShotToken == 0) break;
        }
        int expectedMaxTemplateX = (int)Math.Ceiling(captured.Samples.Max(s => Math.Abs(s.X)) * short.MaxValue) + 1;
        var replayReceipt = replayArb.LastAction ?? throw new Exception($"Template replay had no receipt. Status={replayArb.Status}, LastAttempt={replayArb.LastAttempt}, tplDur={captured.DurationMs}, tplHold={captured.EndHoldMs}, s0={captured.Samples[0]}, sEnd={captured.Samples[^1]}.");
        Check(replayReceipt.AppliedTemplateId == captured.Id && Math.Abs(replayReceipt.StrokeDurationMs - 100) < 1e-6
            && replayReceipt.EligibleForFeedback && replayReceipt.ActualAnchorTimestamp == replayReceipt.AnchorTimestamp
            && replayMaxX >= 1000 && replayMaxX <= expectedMaxTemplateX,
            $"Template replay mismatch: {replayReceipt}, maxX={replayMaxX}, expectedMax={expectedMaxTemplateX}.");

        // 5. OCR-gated capture: countdown ignores stick movement, discards bad grades, completes on targetCount, isolates profiles.
        static void PushSyntheticFlick(VisionStrokeCapture cap, long start)
        {
            cap.Observe(new ControllerState { RightX = 0, RightY = short.MinValue }, start);
            cap.Observe(new ControllerState { RightX = 200, RightY = -28000 }, start + 4);
            for (int i = 1; i <= 8; i++)
            {
                double u = i / 8.0;
                short ry = (short)Math.Clamp((int)Math.Round(short.MinValue + u * u * (3 - 2 * u) * ushort.MaxValue), short.MinValue, short.MaxValue);
                cap.Observe(new ControllerState { RightX = 400, RightY = ry }, start + 4 + i * 6);
            }
            cap.Observe(new ControllerState { RightX = 200, RightY = short.MaxValue }, start + 60);
            cap.Observe(new ControllerState { RightX = 0, RightY = 10000 }, start + 95);
        }
        var gated = new VisionStrokeCapture(1000);
        gated.Start(0, requireFeedback: true, targetCount: 2, existingCount: 0, countdownSeconds: 3, profileId: "profile-a");
        Check(gated.Status(0) is { Phase: "Countdown", CountdownSeconds: 3, Active: true }, "Countdown did not start at 3.");
        PushSyntheticFlick(gated, 500);
        Check(gated.PendingStroke(1000) is null && gated.Status(1000).CountdownSeconds == 2, "Countdown accepted a stick flick before Go.");
        Check(gated.Status(3000) is { Phase: "Listening", CountdownSeconds: 0 }, "Countdown did not transition to Listening.");
        // First flick discarded (Too Fast).
        PushSyntheticFlick(gated, 3100);
        var p1 = gated.PendingStroke(3200) ?? throw new Exception("First gated flick did not await feedback.");
        var d1 = gated.ResolvePending(p1.Id, accepted: false, label: "Too Fast", now: 3500) ?? throw new Exception("Could not resolve discarded flick.");
        Check(d1 is { Count: 0, DiscardedCount: 1, Active: true, Completed: false, LastOutcome: "discarded" }, $"Unexpected discard status: {d1}.");
        // Second flick accepted -> 1 / 2 kept.
        PushSyntheticFlick(gated, 3600);
        var p2 = gated.PendingStroke(3700) ?? throw new Exception("Second gated flick did not await feedback.");
        var k1 = gated.ResolvePending(p2.Id, accepted: true, label: "Excellent Tempo", now: 4000) ?? throw new Exception("Could not resolve kept flick 1.");
        Check(k1 is { Count: 1, TotalKept: 1, Active: true, Completed: false, LastOutcome: "kept" }, $"Unexpected kept-1 status: {k1}.");
        // Third flick accepted -> 2 / 2 complete!
        PushSyntheticFlick(gated, 4100);
        var p3 = gated.PendingStroke(4200) ?? throw new Exception("Third gated flick did not await feedback.");
        var k2 = gated.ResolvePending(p3.Id, accepted: true, label: "Excellent Tempo", now: 4500) ?? throw new Exception("Could not resolve kept flick 2.");
        Check(k2 is { Count: 2, TotalKept: 2, Active: false, Completed: true, Phase: "Completed" }, $"Unexpected completed status: {k2}.");
        // Switching profileId clears previous profile's captured templates.
        gated.Start(5000, requireFeedback: true, targetCount: 2, existingCount: 0, countdownSeconds: 0, profileId: "profile-b");
        Check(gated.Status(5000) is { ProfileId: "profile-b", Count: 0, TotalKept: 0, Completed: false }, "Switching profile did not clear captured flicks.");

        // 6. Live FPS-derived minimum end-hold floor: ceil(2000 / clamp(fps, 15, 60)) + 2 ms.
        Check(ControllerOutputArbiter.MinimumEndHoldForFps(null) == 0, "Null FPS must return 0 floor.");
        Check(ControllerOutputArbiter.MinimumEndHoldForFps(60) == 36, $"60 FPS floor expected 36, got {ControllerOutputArbiter.MinimumEndHoldForFps(60)}.");
        Check(ControllerOutputArbiter.MinimumEndHoldForFps(59.4) == 36, $"59.4 FPS floor expected 36, got {ControllerOutputArbiter.MinimumEndHoldForFps(59.4)}.");
        Check(ControllerOutputArbiter.MinimumEndHoldForFps(120) == 36, $"120 FPS floor expected 36, got {ControllerOutputArbiter.MinimumEndHoldForFps(120)}.");
        Check(ControllerOutputArbiter.MinimumEndHoldForFps(30) == 69, $"30 FPS floor expected 69, got {ControllerOutputArbiter.MinimumEndHoldForFps(30)}.");

        var floorAction = new VisionControllerAction
        {
            Kind = VisionActionKind.RightStickStroke,
            TriggerControl = ControlId.LargeRight,
            StrokeDurationMs = 56,
            AnchorFraction = 0.85,
            EndHoldMs = 20,
            Curve = VisionStrokeCurve.CubicBezier,
            Variation = new VisionStrokeVariation { Enabled = true, EndHoldMinMs = 15, EndHoldMaxMs = 60 },
        };
        var floorArb = new ControllerOutputArbiter(1000);
        floorArb.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0, CorrectionMs = 0 }, floorAction);
        floorArb.BeginSession();
        floorArb.Sample(default, default, true, true, false, 1);
        Check(floorArb.SetArmed(true), "Could not arm FPS floor arbiter.");
        floorArb.ObserveStreamTelemetry(new DirectStreamMetrics(1, 5, "test", 0.1, 3, 60, 0, null, 0, 0, 2560, 1440));
        long fClock = 10;
        for (int shot = 0; shot < 20; shot++)
        {
            fClock += 20;
            floorArb.Sample(default, default, true, true, false, fClock, fClock, PaddleButtons.LargeRight);
            Check(floorArb.Submit(Prediction(floorArb, shot + 1, fClock, 110), fClock), $"FPS floor 60Hz shot {shot} rejected.");
            for (int step = 0; step < 150; step++)
            {
                fClock += 2;
                var sent = floorArb.Sample(default, default, true, true, false, fClock, fClock, PaddleButtons.LargeRight);
                floorArb.RecordOutputSubmitted(sent, fClock);
                if (floorArb.Status.ShotToken == 0) break;
            }
            var rf = floorArb.LastAction ?? throw new Exception($"FPS floor 60Hz shot {shot} had no receipt.");
            Check(rf.AppliedEndHoldMs is >= 36 and <= 60, $"60 FPS hold out of [36, 60]: {rf.AppliedEndHoldMs}.");
            fClock += 10;
            floorArb.Sample(default, default, true, true, false, fClock, fClock);
        }
        var floorArb30 = new ControllerOutputArbiter(1000);
        floorArb30.Configure(VisionSettings.Default with { EstimatedVideoDelayMs = 0, EstimatedInputDelayMs = 0, CorrectionMs = 0, StreamTelemetry = new() { Enabled = false } }, floorAction);
        floorArb30.BeginSession();
        floorArb30.Sample(default, default, true, true, false, 1);
        Check(floorArb30.SetArmed(true), "Could not arm 30 FPS floor arbiter.");
        floorArb30.ObserveStreamTelemetry(new DirectStreamMetrics(1, 5, "test", 0.1, 3, 30, 0, null, 0, 0, 2560, 1440));
        long f30Clock = 30;
        floorArb30.Sample(default, default, true, true, false, f30Clock, f30Clock, PaddleButtons.LargeRight);
        Check(floorArb30.Submit(Prediction(floorArb30, 1, f30Clock, 110), f30Clock), "FPS floor 30Hz shot rejected.");
        for (int step = 0; step < 150; step++)
        {
            f30Clock += 2;
            var sent = floorArb30.Sample(default, default, true, true, false, f30Clock, f30Clock, PaddleButtons.LargeRight);
            floorArb30.RecordOutputSubmitted(sent, f30Clock);
            if (floorArb30.Status.ShotToken == 0) break;
        }
        var rf30 = floorArb30.LastAction ?? throw new Exception("FPS floor 30Hz shot had no receipt.");
        Check(rf30.AppliedEndHoldMs >= 69, $"30 FPS hold expected >= 69, got {rf30.AppliedEndHoldMs}.");
    }
    private static void Check(bool pass, string message) { if (!pass) throw new InvalidOperationException(message); }
}
