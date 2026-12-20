using System.IO;
using EliteScriptStudio.Core;

internal static class VisionVerification
{
    internal static void Run()
    {
        SettingsValidation();
        DeadlineAndLatch();
        ManualCancellationAndGeneration();
        PredictionRejectionAndFreshness();
        CommittedStrokeSurvivesLaterForecasts();
        PaddleTriggeredRightStickStroke();
        LiveTimingAdjustmentPreservesArmedSession();
        InvalidationsAndOwnership();
        TrainingInhibitsAuthoritativeOutput();
        SchedulerTimerAdapter();
    }

    private static void SettingsValidation()
    {
        VisionSettings.Default.Validate();
        (VisionSettings.Default with { CorrectionMs = -20 }).Validate();
        foreach (var settings in new[]
        {
            VisionSettings.Default with { Crop = new(double.NaN, 0, 1, 1) },
            VisionSettings.Default with { Crop = new(.5, 0, .6, 1) },
            VisionSettings.Default with { Crop = new(0, 0, 0, 1) },
            VisionSettings.Default with { ShootButton = ControlId.LeftTrigger },
            VisionSettings.Default with { ShootButton = ControlId.SmallLeft },
            VisionSettings.Default with { MinimumConfidence = double.NaN },
            VisionSettings.Default with { MaximumFrameAgeMs = 0 },
            VisionSettings.Default with { EstimatedInputDelayMs = -1 },
            VisionSettings.Default with { MaximumLatenessMs = double.PositiveInfinity },
            VisionSettings.Default with { ModelManifestPath = "bad\npath" }
        }) Expect<InvalidDataException>(settings.Validate);
    }

    private static void DeadlineAndLatch()
    {
        var clock = new FakeClock();
        var settings = VisionSettings.Default with { EstimatedVideoDelayMs = 25, EstimatedInputDelayMs = 5, CorrectionMs = 3 };
        var arbiter = Prepare(clock, settings);
        var physical = new ControllerState((ushort)(ControlId.X | ControlId.B), 21, 94, 100, -200, 300, -400);
        clock.Now = 100;
        Equal(physical, Sample(arbiter, clock, physical));
        var prediction = Predict(arbiter, 1, 105, 108, 100);
        clock.Now = 110;
        Check(arbiter.Submit(prediction, clock.Now), "A current prediction schedules a release.");
        Equal(178L, arbiter.DeadlineTimestamp!.Value); // Capture 105 + H 100 - V 25 - U 5 + C 3.
        clock.Now = 150;
        Sample(arbiter, clock, physical);
        Check(!arbiter.TryAdvanceDeadline(177), "A release cannot fire early.");
        Check(arbiter.TryAdvanceDeadline(178), "A due release can wake independently of the next input sample.");
        var released = physical with { Buttons = (ushort)ControlId.B };
        Equal(released, arbiter.Output);
        Equal(1L, arbiter.Status.AutomatedReleases);
        Check(!arbiter.TryAdvanceDeadline(178), "The same deadline cannot release twice.");
        clock.Now = 180;
        Equal(released, Sample(arbiter, clock, physical));
        Equal(VisionRunState.ReleasedLatched, arbiter.Status.State);
        // Configuration changes cannot reassert a physical hold that has already been released.
        arbiter.Configure(settings with { ShootButton = ControlId.Y });
        Equal(released, Sample(arbiter, clock, physical));
        clock.Now = 181;
        Equal(default(ControllerState), Sample(arbiter, clock, default));
        Equal(0L, arbiter.Status.ShotToken);
    }

    private static void ManualCancellationAndGeneration()
    {
        var clock = new FakeClock();
        var arbiter = Prepare(clock);
        var held = default(ControllerState) with { Buttons = (ushort)ControlId.X };
        clock.Now = 100;
        Sample(arbiter, clock, held);
        var old = Predict(arbiter, 1, 100, 100, 30);
        Check(arbiter.Submit(old, clock.Now), "Shot schedules.");
        clock.Now = 110;
        Equal(default(ControllerState), Sample(arbiter, clock, default));
        Check(arbiter.DeadlineTimestamp is null && !arbiter.TryAdvanceDeadline(130), "Early manual release cancels scheduling.");
        clock.Now = 120;
        Sample(arbiter, clock, held);
        Check(arbiter.Status.ShotToken != old.ShotToken, "Fresh physical press has a new shot token.");
        Check(!arbiter.Submit(old, clock.Now), "Old shot observations cannot affect the new shot.");
        var newer = Predict(arbiter, 2, 120, 120, 30);
        arbiter.Invalidate("Profile changed.", disarm: true);
        arbiter.BeginSession();
        Check(arbiter.SetArmed(true), "Ready source can rearm.");
        Sample(arbiter, clock, held);
        Equal(0L, arbiter.Status.ShotToken);
        Check(!arbiter.Submit(newer, clock.Now), "Session/profile invalidation rejects pending old observations.");
        clock.Now = 125;
        Sample(arbiter, clock, default);
        clock.Now = 126;
        Sample(arbiter, clock, held);
        Check(arbiter.Status.ShotToken != 0, "Releasing and pressing creates a fresh eligible attempt.");
    }

    private static void PredictionRejectionAndFreshness()
    {
        foreach (var mutate in new Func<VisionPrediction, VisionPrediction>[]
        {
            p => p with { Confidence = double.NaN }, p => p with { Confidence = .1 },
            p => p with { UncertaintyMs = 50 }, p => p with { UncertaintyMs = -1 },
            p => p with { PlayerTracked = false }, p => p with { TimeToReleaseMs = double.PositiveInfinity },
            p => p with { CaptureTimestamp = 99 }, p => p with { CompletedTimestamp = 101 }
        })
        {
            var clock = new FakeClock();
            var arbiter = Prepare(clock);
            clock.Now = 100;
            Sample(arbiter, clock, Held);
            Check(!arbiter.Submit(mutate(Predict(arbiter, 1, 100, 100, 20)), 100), "Invalid prediction is rejected.");
            Check(arbiter.DeadlineTimestamp is null && arbiter.Status.ShotToken == 0, "Invalid current-shot prediction cancels the attempt.");
            Equal(Held, arbiter.Output);
        }
        var time = new FakeClock();
        var ordering = Prepare(time);
        time.Now = 100;
        Sample(ordering, time, Held);
        var valid = Predict(ordering, 2, 100, 100, 20);
        Check(ordering.Submit(valid, 100), "Current sequence accepted.");
        Check(!ordering.Submit(valid with { FrameSequence = 1 }, 101), "Out-of-order frame rejected.");
        Equal(120L, ordering.DeadlineTimestamp!.Value);
        Check(!ordering.TryAdvanceDeadline(126), "Late scheduler wake-up does not fire an obsolete release.");
        Equal(1L, ordering.Status.MissedDeadlines);
        Equal(Held, ordering.Output);

        var stale = Prepare(time);
        time.Now = 200;
        Sample(stale, time, Held);
        Check(!stale.Submit(Predict(stale, 1, 200, 290, 200), 290), "Stale captured image cancels assistance.");
        var expired = Prepare(time);
        time.Now = 300;
        Sample(expired, time, Held);
        Check(!expired.Submit(Predict(expired, 1, 300, 320, 1), 320), "Already missed prediction is rejected.");
        Equal(1L, expired.Status.MissedDeadlines);

        var sampleStall = Prepare(time);
        time.Now = 400;
        Sample(sampleStall, time, Held);
        Check(sampleStall.Submit(Predict(sampleStall, 1, 400, 400, 60), 400), "Future prediction accepted.");
        Check(!sampleStall.TryAdvanceDeadline(460), "Release is skipped when physical input sampling stalled.");

        var frameStall = Prepare(time, VisionSettings.Default with { MaximumFrameAgeMs = 20 });
        time.Now = 500;
        Sample(frameStall, time, Held);
        Check(frameStall.Submit(Predict(frameStall, 1, 500, 500, 30), 500), "A near-future deadline can be scheduled.");
        time.Now = 525;
        Sample(frameStall, time, Held);
        Check(!frameStall.TryAdvanceDeadline(530), "A frozen video source cannot fire a deadline using an expired observation.");

        var slightlyLate = Prepare(time);
        time.Now = 600;
        Sample(slightlyLate, time, Held);
        Check(slightlyLate.Submit(Predict(slightlyLate, 1, 600, 605, 3), 605), "A bounded slightly-late prediction can be accepted.");
        Equal(603L, slightlyLate.DeadlineTimestamp!.Value);
        Check(slightlyLate.TryAdvanceDeadline(605), "Accepted original deadline is retained for lateness accounting.");

        var overflow = new ControllerOutputArbiter(long.MaxValue);
        overflow.Sample(default, default, true, true, false, 0);
        overflow.BeginSession();
        Check(overflow.SetArmed(true), "Large-frequency clock route can arm.");
        overflow.Sample(Held, Held, true, true, false, 1);
        Check(!overflow.Submit(Predict(overflow, 1, 1, 1, 5000), 1), "Unrepresentable absolute deadline is rejected without integer overflow.");
    }

    private static void InvalidationsAndOwnership()
    {
        foreach (string reason in new[] { "Profile changed", "Controller changed", "Output stopped", "Stop all", "Recording started" })
        {
            var clock = new FakeClock();
            var arbiter = Prepare(clock);
            clock.Now = 100;
            Sample(arbiter, clock, Held);
            var pending = Predict(arbiter, 1, 100, 100, 20);
            Check(arbiter.Submit(pending, 100), "Attempt prepared.");
            arbiter.Invalidate(reason, disarm: true);
            Check(!arbiter.TryAdvanceDeadline(120) && !arbiter.Submit(pending, 120), "Invalidated work cannot send output.");
        }
        var time = new FakeClock();
        var blocked = Prepare(time);
        time.Now = 100;
        blocked.Sample(Held, Held, true, true, true, time.Now);
        Check(blocked.Status.ShotToken == 0 && blocked.Status.State == VisionRunState.Suspended,
            "Conflicting automation suspends assistance.");
        Check(!blocked.SetArmed(true), "Cannot arm through an active conflict.");
        time.Now = 101;
        blocked.Sample(Held, Held, true, true, false, time.Now);
        Equal(0L, blocked.Status.ShotToken);
        time.Now = 102;
        blocked.Sample(default, default, true, true, false, time.Now);
        Check(blocked.SetArmed(true), "Can arm after conflict clears.");
        time.Now = 103;
        Sample(blocked, time, Held);
        Check(blocked.Status.ShotToken != 0, "Only a new physical press starts the attempt.");
        Equal(default(ControllerState), blocked.Sample(Held, Held, false, true, false, 104));
        Check(!blocked.TryAdvanceDeadline(200), "Disconnected controller cannot release later.");
    }

    private static ControllerState Held => default(ControllerState) with { Buttons = (ushort)ControlId.X };

    private static void SchedulerTimerAdapter()
    {
        foreach (bool failTimer in new[] { false, true })
        {
            var clock = new SchedulerClock { Now = 100, Deadline = 120 };
            var timer = new FakeDeadlineTimer { FailScheduling = failTimer };
            using var delivered = new ManualResetEventSlim();
            int releases = 0;
            long deliveredAt = -1;
            using (var scheduler = new ReleaseScheduler(
                () => Volatile.Read(ref clock.Deadline) is long deadline && deadline >= 0 ? new(deadline) : null,
                now =>
                {
                    Interlocked.Exchange(ref clock.Deadline, -1);
                    Interlocked.Exchange(ref deliveredAt, now);
                    Interlocked.Increment(ref releases);
                    delivered.Set();
                }, timer, () => Volatile.Read(ref clock.Now), 1000))
            {
                Check(timer.Scheduled.WaitOne(5000), "A future deadline schedules the optional timer.");
                if (!failTimer)
                {
                    Volatile.Write(ref clock.Now, 110);
                    timer.Pulse.Set(); // Deliberately early timer signal.
                    Check(timer.Scheduled.WaitOne(5000), "An early wake rechecks the injected clock and reschedules.");
                    Equal(0, Volatile.Read(ref releases));
                }
                Volatile.Write(ref clock.Now, 120);
                if (failTimer) scheduler.Signal(); else timer.Pulse.Set();
                Check(delivered.Wait(5000), "Timer/fallback wake reaches the due callback.");
                Equal(120L, Interlocked.Read(ref deliveredAt));
                Equal(1, Volatile.Read(ref releases));
            }
            Check(timer.Disposed, "Scheduler disposes its adapter after joining the worker.");
        }

        var cancelledClock = new SchedulerClock { Now = 200, Deadline = 220 };
        var cancelledTimer = new FakeDeadlineTimer();
        int cancelledReleases = 0;
        using (var scheduler = new ReleaseScheduler(
            () => Volatile.Read(ref cancelledClock.Deadline) is long deadline && deadline >= 0 ? new(deadline) : null,
            _ => Interlocked.Increment(ref cancelledReleases), cancelledTimer,
            () => Volatile.Read(ref cancelledClock.Now), 1000))
        {
            Check(cancelledTimer.Scheduled.WaitOne(5000), "Cancellation fixture schedules once.");
            Volatile.Write(ref cancelledClock.Deadline, -1);
            scheduler.Signal();
            Check(cancelledTimer.Cancelled.WaitOne(5000), "Removing a deadline cancels the optional timer.");
            Volatile.Write(ref cancelledClock.Now, 220);
            cancelledTimer.Pulse.Set();
        }
        Equal(0, Volatile.Read(ref cancelledReleases));
        Check(cancelledTimer.Disposed, "Cancelled adapter is released on shutdown.");

        var precise = new SchedulerClock { Now = 100_000, Deadline = 120_000 };
        var adapter = new FakeDeadlineTimer();
        using var finished = new ManualResetEventSlim();
        long observed = 0;
        using (var scheduler = new ReleaseScheduler(
            () => Volatile.Read(ref precise.Deadline) is long due && due >= 0 ? new(due, due) : null,
            now =>
            {
                Interlocked.Exchange(ref precise.Deadline, -1);
                Interlocked.Exchange(ref observed, now);
                finished.Set();
            }, adapter, () => Volatile.Read(ref precise.Now), 1_000_000))
        {
            Check(adapter.Scheduled.WaitOne(5000), "A stroke reserves a precision wait.");
            Equal(119_200L, adapter.Wake);
            Volatile.Write(ref precise.Now, 119_500);
            adapter.Pulse.Set();
            Check(!finished.Wait(5), "A precision wake must not submit an early report.");
            Volatile.Write(ref precise.Deadline, 140_000);
            scheduler.Signal();
            Check(adapter.Scheduled.WaitOne(5000), "A replacement interrupts the precision wait.");
            Equal(139_200L, adapter.Wake);
            Volatile.Write(ref precise.Now, 139_600);
            adapter.Pulse.Set();
            Check(!finished.Wait(5), "Replaced anchor was submitted prematurely.");
            Volatile.Write(ref precise.Now, 140_000);
            Check(finished.Wait(5000), "Anchor was not delivered.");
            Equal(140_000L, Interlocked.Read(ref observed));
        }
    }

    private sealed class SchedulerClock { internal long Now, Deadline; }
    private sealed class FakeDeadlineTimer : IReleaseDeadlineTimer
    {
        internal readonly AutoResetEvent Pulse = new(false), Scheduled = new(false), Cancelled = new(false);
        internal bool FailScheduling, Disposed;
        public WaitHandle WaitHandle => Pulse;
        public long Wake;
        public bool TrySchedule(long deadlineTimestamp) { Wake = deadlineTimestamp; Scheduled.Set(); return !FailScheduling; }
        public void Cancel() => Cancelled.Set();
        public void Dispose() { Disposed = true; Pulse.Dispose(); Scheduled.Dispose(); Cancelled.Dispose(); }
    }

    private static void TrainingInhibitsAuthoritativeOutput()
    {
        var clock = new FakeClock();
        var arbiter = Prepare(clock);
        clock.Now = 100;
        Sample(arbiter, clock, Held);
        var beforeTraining = Predict(arbiter, 1, 100, 100, 20);
        Check(arbiter.Submit(beforeTraining, 100), "Release scheduled before training.");
        long generation = arbiter.Status.SessionGeneration;
        arbiter.SetTrainingRecording(true); // No new physical input sample has occurred.
        Check(!arbiter.Status.Armed && arbiter.DeadlineTimestamp is null, "Training start immediately cancels and disarms pending output.");
        Check(arbiter.Status.SessionGeneration != generation, "Training invalidates in-flight prediction tokens.");
        Check(!arbiter.TryAdvanceDeadline(120), "An already queued deadline cannot release during recording.");
        Check(!arbiter.SetArmed(false) && !arbiter.SetArmed(true), "UI toggle attempts cannot rearm during recording.");
        Check(!arbiter.Submit(beforeTraining, 100), "An in-flight inference result is rejected before another physical poll.");
        arbiter.BeginSession(); // Model/source readiness must not bypass the training inhibition.
        Check(!arbiter.SetArmed(true), "Fresh model readiness cannot bypass active training.");
        clock.Now = 110;
        Equal(Held, Sample(arbiter, clock, Held));
        clock.Now = 111;
        Sample(arbiter, clock, default);
        clock.Now = 112;
        Sample(arbiter, clock, Held);
        Check(arbiter.Status.ShotToken == 0, "Physical edges cannot create assisted shots during recording.");
        arbiter.SetTrainingRecording(false);
        Check(!arbiter.Status.Armed && arbiter.DeadlineTimestamp is null, "Training completion never restores the previous armed state.");
        clock.Now = 113;
        Sample(arbiter, clock, Held);
        Check(arbiter.SetArmed(true), "Explicit arming is accepted after recording stops and the route is eligible.");
        clock.Now = 114;
        Sample(arbiter, clock, Held);
        Check(arbiter.Status.ShotToken == 0, "A held button from training cannot become a new assisted shot.");
        clock.Now = 115;
        Sample(arbiter, clock, default);
        clock.Now = 116;
        Sample(arbiter, clock, Held);
        Check(arbiter.Status.ShotToken != 0, "Explicit arm plus physical release/new press permits a fresh attempt.");
        Check(!arbiter.Submit(beforeTraining, 116), "Pre-training tokens stay invalid after rearming.");
    }
    private static void CommittedStrokeSurvivesLaterForecasts()
    {
        // Settings from the failing saved-result attempts. At 260 ms, the new
        // forecast's adjusted deadline is in the past, but the ramp began at 248 ms.
        var settings = VisionSettings.Default with { EstimatedVideoDelayMs = 60,
            EstimatedInputDelayMs = 15, CorrectionMs = -80 };
        var action = new VisionControllerAction { Kind = VisionActionKind.RightStickStroke,
            StrokeDurationMs = 56, AnchorFraction = .85, EndHoldMs = 48, ConfigurationKey = "trial" };
        var down = new ControllerState { RightY = short.MinValue };
        foreach (string failure in new[] { "none", "stale", "untracked", "uncertain", "manual" })
        {
            var arbiter = new ControllerOutputArbiter(1000);
            arbiter.Configure(settings, action); arbiter.BeginSession();
            arbiter.Sample(default, default, true, true, false, 1);
            Check(arbiter.SetArmed(true), "Practice shot can arm.");
            for (int attempt = 0; attempt < (failure == "none" ? 2 : 1); attempt++)
            {
                long offset = attempt * 500;
                arbiter.Sample(down, down, true, true, false, offset + 200);
                Check(arbiter.Submit(Predict(arbiter, 1, offset + 200, offset + 200, 250), offset + 200), "Initial forecast schedules ramp.");
                arbiter.Sample(down, down, true, true, false, offset + 248);
                Check(arbiter.StrokeAnchorTimestamp == offset + 295, "Committed anchor is exposed.");
                for (long at = offset + 250; at <= offset + 260; at += 2)
                    arbiter.Sample(down, down, true, true, false, at);
                var update = Predict(arbiter, 2, offset + 260, offset + 260, 140);
                if (failure == "manual") arbiter.Sample(default, default, true, true, false, offset + 260);
                update = failure switch
                {
                    "stale" => update with { CaptureTimestamp = offset + 170 },
                    "untracked" => update with { PlayerTracked = false },
                    "uncertain" => update with { UncertaintyMs = settings.MaximumUncertaintyMs + 1 },
                    _ => update
                };
                bool accepted = arbiter.Submit(update, offset + 260);
                if (failure != "none")
                {
                    Check(!accepted && arbiter.DeadlineTimestamp is null && arbiter.LastAction is null,
                        $"A committed ramp still cancels on {failure} failure.");
                    continue;
                }
                Check(accepted, "A fresh forecast cannot cancel an already started ramp because its revised start deadline passed.");
                Equal(offset + 295, arbiter.StrokeAnchorTimestamp);
                bool sentUp = false;
                for (long at = offset + 262; at <= offset + 360; at += 2)
                {
                    arbiter.Sample(down, down, true, true, false, at);
                    sentUp |= arbiter.Output.RightY == short.MaxValue;
                    if ((at - offset) % 20 == 0 && arbiter.Status.ShotToken != 0)
                        Check(arbiter.Submit(Predict(arbiter, at, at, at, 100), at), "Fresh post-start forecasts retain the committed action.");
                }
                Check(sentUp && arbiter.LastAction?.Id == attempt + 1,
                    "The up endpoint and hold must complete and produce a new receipt on each attempt.");
                arbiter.SetArmed(false);
                arbiter.Sample(default, default, true, true, false, offset + 370);
                Check(arbiter.SetArmed(true), "The next practice trial can arm after neutral.");
            }
        }
    }

    private static void PaddleTriggeredRightStickStroke()
    {
        var settings = VisionSettings.Default with { EstimatedVideoDelayMs = 60, EstimatedInputDelayMs = 15, CorrectionMs = 0 };
        var action = new VisionControllerAction
        {
            Kind = VisionActionKind.RightStickStroke,
            TriggerPaddle = PaddleButtons.LargeRight,
            HoldQualificationMs = 70,
            StrokeDurationMs = 56,
            AnchorFraction = .85,
            EndHoldMs = 48,
            ConfigurationKey = "paddle-trial"
        };
        action.Validate();
        Expect<InvalidDataException>(() => (action with { Kind = VisionActionKind.ButtonRelease }).Validate());
        Expect<InvalidDataException>(() => (action with { TriggerPaddle = (PaddleButtons)0x40 }).Validate());

        var arbiter = new ControllerOutputArbiter(1000);
        arbiter.Configure(settings, action);
        arbiter.BeginSession();
        arbiter.Sample(default, default, true, true, false, 1);
        Check(arbiter.SetArmed(true), "Paddle-triggered shot can arm.");

        // Quick tap below HoldQualificationMs holds virtual down immediately and clears cleanly on release.
        arbiter.Sample(default, default, true, true, false, 10, heldPaddles: PaddleButtons.LargeRight);
        Equal(short.MinValue, arbiter.Output.RightY);
        Equal(0L, arbiter.Status.ShotToken);
        arbiter.Sample(default, default, true, true, false, 40, heldPaddles: PaddleButtons.None);
        Equal((short)0, arbiter.Output.RightY);

        // Full paddle hold with physical right stick centered (0) opens a shot, schedules ramp, completes stroke, and latches until release.
        arbiter.Sample(default, default, true, true, false, 100, heldPaddles: PaddleButtons.LargeRight);
        Equal(short.MinValue, arbiter.Output.RightY);
        arbiter.Sample(default, default, true, true, false, 170, heldPaddles: PaddleButtons.LargeRight);
        Check(arbiter.Status.ShotToken > 0, "Hold qualification opens a shot from paddle press.");
        Check(arbiter.Submit(Predict(arbiter, 1, 200, 200, 220), 200), "Initial forecast schedules paddle-triggered stroke.");
        bool sentUp = false;
        long seq = 2;
        for (long at = 202; at <= 460; at += 2)
        {
            arbiter.Sample(default, default, true, true, false, at, heldPaddles: PaddleButtons.LargeRight);
            sentUp |= arbiter.Output.RightY == short.MaxValue;
            if (at % 30 == 0 && arbiter.Status.ShotToken != 0 && at < 330)
                Check(arbiter.Submit(Predict(arbiter, seq++, at, at, Math.Max(20, 420 - at)), at),
                    "Fresh video frames retain the paddle-triggered forecast.");
        }
        Check(sentUp && arbiter.LastAction?.Id == 1, "Paddle-triggered stroke completes the up hold.");
        Equal((short)0, arbiter.Output.RightY);

        // Holding the paddle after stroke completion must remain latched (even though physical stick is neutral).
        arbiter.Sample(default, default, true, true, false, 470, heldPaddles: PaddleButtons.LargeRight);
        Equal((short)0, arbiter.Output.RightY);
        Equal(0L, arbiter.Status.ShotToken);

        // Releasing the paddle clears the latch and allows another shot.
        arbiter.Sample(default, default, true, true, false, 480, heldPaddles: PaddleButtons.None);
        arbiter.Sample(default, default, true, true, false, 500, heldPaddles: PaddleButtons.LargeRight);
        Equal(short.MinValue, arbiter.Output.RightY);
    }

    private static void LiveTimingAdjustmentPreservesArmedSession()
    {
        var clock = new FakeClock { Now = 100 };
        var arbiter = Prepare(clock, VisionSettings.Default with { CorrectionMs = 2 });
        // Updating correctionMs while idle between shots preserves armed state and sourceReady.
        Check(arbiter.TryAdjustTiming(s => s with { CorrectionMs = 6.5 }), "Idle correction adjustment was rejected.");
        Equal(6.5, arbiter.Settings.CorrectionMs);
        Check(arbiter.Status.Armed && arbiter.Status.SourceReady, "Idle live timing adjustment disarmed assistance.");

        // Updating timing mid-shot must be safely rejected without invalidating the active shot.
        var down = new ControllerState { Buttons = (ushort)ControlId.X };
        Sample(arbiter, clock, down);
        Check(arbiter.Status.ShotToken != 0, "Shot did not open.");
        Check(!arbiter.TryAdjustTiming(s => s with { CorrectionMs = 10 }), "Active shot allowed mid-shot timing mutation.");
        Equal(6.5, arbiter.Settings.CorrectionMs);
    }

    private static ControllerOutputArbiter Prepare(FakeClock clock, VisionSettings? settings = null)
    {
        var arbiter = new ControllerOutputArbiter(clock.Frequency);
        arbiter.Configure(settings ?? VisionSettings.Default);
        Sample(arbiter, clock, default);
        arbiter.BeginSession();
        Check(arbiter.SetArmed(true), "Validated source and connected route can arm.");
        Sample(arbiter, clock, default);
        return arbiter;
    }
    private static ControllerState Sample(ControllerOutputArbiter arbiter, FakeClock clock, ControllerState state) =>
        arbiter.Sample(state, state, true, true, false, clock.Now);
    private static VisionPrediction Predict(ControllerOutputArbiter arbiter, long sequence, long captured, long completed, double horizon) =>
        new(arbiter.Status.SessionGeneration, arbiter.Status.ShotToken, sequence, captured, completed, horizon, .99, 1, true);
    private sealed class FakeClock { public long Now; public long Frequency => 1000; }
    private static void Equal<T>(T expected, T actual) => Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}, got {actual}.");
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
