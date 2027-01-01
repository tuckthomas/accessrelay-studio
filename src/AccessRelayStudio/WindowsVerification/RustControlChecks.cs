using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

// All timestamps are synthetic. Both implementations get the same ordered events.
// The replay boundary has no destination and no handle to a running controller.
internal static class RustControlChecks
{
    private static readonly ControllerState X = new() { Buttons = (ushort)ControlId.X };
    private static readonly VisionControllerAction Stroke = new()
    {
        Kind = VisionActionKind.RightStickStroke, StrokeDurationMs = 40, EndHoldMs = 6
    };

    internal static void Run()
    {
        foreach (var curve in Enum.GetValues<VisionStrokeCurve>())
            TimedRelease(Stroke with { TriggerControl = ControlId.X, StrokeDurationMs = 48, EndHoldMs = 4, Curve = curve }, 0);
        TimedRelease(new(), 0);
        TimedRelease(new(), 7);
        AssignedControls();
        ShortTaps();
        RejectionAndFreshness();
        OwnershipAndCancellation();
        RustLuaParityChecks.RunWithControlChecks();
    }

    private sealed class Comparison
    {
        private readonly string _name;
        private readonly VisionControllerAction _action;
        private readonly ControllerOutputArbiter _reference;
        private readonly ReplayConfig _config;
        private readonly List<ReplayInput> _events = [];
        private readonly List<(ControllerState Pad, long Due, VisionStatusSnapshot Status, bool? Accepted)> _expected = [];

        internal Comparison(string name, VisionControllerAction? action = null, VisionSettings? settings = null, long hz = 1000)
        {
            _name = name;
            _action = action ?? new();
            settings ??= VisionSettings.Default;
            _reference = new(hz);
            _reference.Configure(settings, _action);
            _reference.BeginSession();
            _reference.Sample(default, default, true, true, false, 1);
            Require(_reference.SetArmed(true), "Reference failed to arm.");
            _config = ReplayConfig.From(_reference.Status.SessionGeneration, hz, settings, _action);
            Capture(new() { Now = 1, Action = 5 });
            Poll(2);
        }

        internal long Due => _reference.ScheduledRelease?.Timestamp ?? 0;
        internal VisionStatusSnapshot Status => _reference.Status;

        internal void Require(bool condition, string detail)
        {
            if (!condition) throw new InvalidDataException($"{_name}, event {_events.Count}. {detail} {Status.Message}");
        }

        private void Capture(ReplayInput input, bool? accepted = null)
        {
            _events.Add(input);
            _expected.Add((_reference.Output, Due, Status, accepted));
        }

        internal ControllerState Poll(long now, ControllerState physical = default, PaddleButtons held = 0,
            PaddleButtons taps = 0, long? sampled = null, bool connected = true, bool virtualHold = false)
        {
            var composed = _action.WithoutAssignedTrigger(physical);
            var output = _reference.Sample(physical, composed, connected, true, false, now,
                sampled ?? now, held, taps, virtualHold);
            Capture(new()
            {
                Now = now, Flags = virtualHold ? 3u : 1u, Composed = new(composed),
                Sample = new() { At = sampled ?? now, Connected = connected ? (byte)1 : (byte)0,
                    Pad = new(physical), Held = (byte)held, Taps = (byte)taps }
            });
            return output;
        }

        internal VisionPrediction PredictionAt(long capture, double delay = 30, long sequence = 1) =>
            new(Status.SessionGeneration, Status.ShotToken, sequence, capture, capture, delay, 1, 0, true);

        internal void Submit(long now, VisionPrediction prediction, bool accept = true)
        {
            bool accepted = _reference.Submit(prediction, now);
            Require(accept == accepted, "Unexpected reference prediction decision.");
            Capture(new() { Now = now, Action = 1, Prediction = Prediction.From(prediction) }, accepted);
        }

        internal void Wake(long now)
        {
            _reference.TryAdvanceDeadline(now);
            Capture(new() { Now = now, Action = 2 });
        }

        internal void Sent(long now)
        {
            var pad = _reference.Output;
            _reference.RecordOutputSubmitted(pad, now);
            Capture(new() { Now = now, Action = 3, Flags = 4, Composed = new(pad) });
        }

        internal void Compare()
        {
            var rows = Replay(_config, _events.ToArray());
            for (int i = 0; i < rows.Length; i++)
            {
                var (pad, due, s, accepted) = _expected[i];
                var r = rows[i];
                if (r.Pad.Value == pad && r.Deadline == due && r.Token == (ulong)s.ShotToken &&
                    r.Accepted == (ulong)s.AcceptedPredictions && r.Rejected == (ulong)s.RejectedPredictions &&
                    r.Missed == (ulong)s.MissedDeadlines && r.Cancelled == (ulong)s.CancelledAttempts &&
                    (!accepted.HasValue || (r.Changed != 0) == accepted.Value)) continue;
                throw new InvalidDataException($"{_name}, event {i} at {_events[i].Now}. " +
                    $"Managed {pad}, due {due}, shot {s.ShotToken}, accepted/rejected/missed/cancelled " +
                    $"{s.AcceptedPredictions}/{s.RejectedPredictions}/{s.MissedDeadlines}/{s.CancelledAttempts}, decision {accepted}. " +
                    $"Rust {r.Pad.Value}, due {r.Deadline}, shot {r.Token}, " +
                    $"{r.Accepted}/{r.Rejected}/{r.Missed}/{r.Cancelled}, changed {r.Changed}.");
            }
        }
    }

    private static void TimedRelease(VisionControllerAction action, int late)
    {
        const long hz = 10_000_000, ms = hz / 1000;
        var c = new Comparison($"{action.Kind}/{action.Curve}, late {late} ms", action, hz: hz);
        c.Poll(2 * ms);
        c.Poll(10 * ms, X);
        c.Submit(12 * ms, c.PredictionAt(11 * ms, 55) with { CompletedTimestamp = 12 * ms });
        long nextPoll = 14 * ms;
        for (int i = 0; i < 300 && nextPoll < 160 * ms; i++)
        {
            if (c.Due > 0 && c.Due <= nextPoll)
            {
                long wake = c.Due + late * ms;
                c.Wake(wake);
                c.Sent(wake);
                nextPoll = Math.Max(nextPoll, wake);
            }
            else { c.Poll(nextPoll, nextPoll < 130 * ms ? X : default); nextPoll += 4 * ms; }
        }
        c.Require(nextPoll >= 160 * ms && c.Status.ShotToken == 0, "Release did not settle.");
        c.Require(c.Status.MissedDeadlines == (late > 0 ? 1 : 0), "Incorrect late wake accounting.");
        c.Compare();
    }

    // Matches InputSchedulingVerification.AssignedControls. The activation edge
    // is one tick older than the poll. Its cancellation must precede the next shot.
    private static void AssignedControls()
    {
        foreach (var id in ControlMap.All)
        {
            uint bit = (uint)id;
            var physical = new ControllerState((ushort)bit, id == ControlId.LeftTrigger ? (byte)30 : (byte)0,
                id == ControlId.RightTrigger ? (byte)30 : (byte)0, 18000, -22000, 0, 0);
            CompareAssignment(id.ToString(), Stroke with { TriggerControl = id }, physical, (PaddleButtons)(bit >> 18));
        }
        foreach (var direction in Enum.GetValues<StickDirection>())
        {
            ControllerState physical = direction switch
            {
                StickDirection.LeftUp => new() { LeftY = 20000 },
                StickDirection.LeftDown => new() { LeftY = -20000 },
                StickDirection.LeftLeft => new() { LeftX = -20000 },
                StickDirection.LeftRight => new() { LeftX = 20000 },
                StickDirection.RightUp => new() { RightY = 20000 },
                StickDirection.RightDown => new() { RightY = -20000 },
                StickDirection.RightLeft => new() { RightX = -20000 },
                StickDirection.RightRight => new() { RightX = 20000 },
                _ => throw new InvalidDataException("Missing stick direction fixture.")
            };
            CompareAssignment(direction.ToString(), Stroke with { TriggerDirection = direction }, physical, 0);
        }

        static void CompareAssignment(string label, VisionControllerAction action, ControllerState physical, PaddleButtons paddle)
        {
            var c = new Comparison(label, action);
            var down = c.Poll(20, physical, paddle, sampled: 19);
            c.Require(down.RightY == short.MinValue && down.LeftX == physical.LeftX && down.LeftY == physical.LeftY
                && c.Status.ShotToken != 0, "Trigger failed to preserve movement.");
            c.Poll(28);
            c.Require(c.Status.CancelledAttempts == 1, "Manual release did not cancel the attempt.");
            c.Poll(40, physical, paddle);
            c.Submit(40, c.PredictionAt(40, 50));
            bool reachedUp = false;
            for (int ms = 42; ms <= 142; ms += 2)
            {
                reachedUp |= c.Poll(ms, physical, paddle).RightY == short.MaxValue;
                c.Sent(ms);
            }
            c.Require(reachedUp && c.Status.ShotToken == 0, "Stroke did not complete.");
            c.Compare();
        }
    }

    private static void ShortTaps()
    {
        foreach (var action in new[]
        {
            Stroke with { TriggerControl = ControlId.LargeRight, ContinueAfterTriggerRelease = true },
            Stroke with { TriggerDirection = StickDirection.RightDown, ContinueAfterTriggerRelease = true },
            new VisionControllerAction { ContinueAfterTriggerRelease = true }
        })
        {
            var c = new Comparison($"Short tap {action.Kind} {action.TriggerControl} {action.TriggerDirection}", action);
            var paddle = action.TriggerControl.HasValue ? PaddleButtons.LargeRight : PaddleButtons.None;
            var input = action.Kind == VisionActionKind.ButtonRelease ? X :
                action.TriggerDirection.HasValue ? new ControllerState { RightY = -20000 } : default;
            c.Poll(20, input, taps: paddle);
            long token = c.Status.ShotToken;
            var latched = c.Poll(22);
            c.Require(token > 0 && !c.Status.ShootHeld && (latched == X || latched.RightY == short.MinValue),
                "Short tap did not retain the action.");
            c.Poll(24, input, paddle, paddle);
            c.Poll(26);
            c.Require(c.Status.ShotToken == token, "A second tap replaced the pending action.");
            c.Submit(30, c.PredictionAt(30, 48));
            for (int ms = 32; ms <= 124; ms += 2) { c.Poll(ms); c.Sent(ms); }
            c.Require(c.Status.ShotToken == 0 && c.Status.AutomatedReleases == 1 && c.Poll(126) == default,
                "Short tap should complete once before returning to rest.");
            c.Poll(130, input, paddle, paddle);
            c.Require(c.Status.ShotToken > token, "Release did not rearm the tap.");
            c.Poll(132);
            c.Poll(134, connected: false);
            c.Require(c.Status.ShotToken == 0 && c.Status.CancelledAttempts == 1, "Disconnect left a pending tap.");
            c.Compare();
        }
    }

    private static void RejectionAndFreshness()
    {
        (string Name, Func<VisionPrediction, VisionPrediction> Change)[] invalid =
        [
            ("NaN confidence", p => p with { Confidence = double.NaN }),
            ("Low confidence", p => p with { Confidence = .1 }),
            ("Excess uncertainty", p => p with { UncertaintyMs = 50 }),
            ("Negative uncertainty", p => p with { UncertaintyMs = -1 }),
            ("Tracking lost", p => p with { PlayerTracked = false }),
            ("Infinite delay", p => p with { TimeToReleaseMs = double.PositiveInfinity }),
            ("Before press", p => p with { CaptureTimestamp = 99 }),
            ("Future completion", p => p with { CompletedTimestamp = 101 })
        ];
        foreach (var (name, change) in invalid)
        {
            var c = new Comparison(name);
            c.Poll(100, X);
            c.Submit(100, change(c.PredictionAt(100)), accept: false);
            c.Require(c.Due == 0 && c.Status.ShotToken == 0 && c.Poll(104, X) == X, "Rejected forecast changed manual input.");
            c.Compare();
        }

        var staleInput = new Comparison("Input stalled at deadline");
        staleInput.Poll(100, X);
        staleInput.Submit(100, staleInput.PredictionAt(100, 60));
        staleInput.Wake(160);
        staleInput.Require(staleInput.Status.MissedDeadlines == 1, "Stale physical input permitted a release.");
        staleInput.Compare();

        var frozen = new Comparison("Video frozen at deadline", settings: VisionSettings.Default with { MaximumFrameAgeMs = 20 });
        frozen.Poll(100, X);
        frozen.Submit(100, frozen.PredictionAt(100));
        frozen.Poll(125, X);
        frozen.Wake(130);
        frozen.Require(frozen.Status.MissedDeadlines == 1, "Fresh input masked a stale frame.");
        frozen.Compare();
    }

    private static void OwnershipAndCancellation()
    {
        var c = new Comparison("Manual release, replacement shot and stale forecasts");
        c.Poll(100, X);
        var old = c.PredictionAt(100);
        c.Submit(100, old);
        c.Poll(110);
        c.Require(c.Due == 0 && c.Status.CancelledAttempts == 1, "Manual release did not cancel the forecast.");
        c.Poll(120, X);
        var next = c.PredictionAt(120, sequence: 2);
        c.Require(next.ShotToken != old.ShotToken, "Reused a shot token.");
        c.Submit(120, old, accept: false);
        c.Submit(120, next with { SessionGeneration = next.SessionGeneration + 1 }, accept: false);
        c.Submit(120, next);
        c.Submit(121, next with { FrameSequence = 1 }, accept: false);
        c.Wake(130);
        c.Require(c.Due == 150, "A retired wake or old prediction replaced the deadline.");
        c.Wake(150);
        c.Sent(150);
        c.Require(c.Poll(154, X) == default && c.Status.AutomatedReleases == 1, "Release latch was lost.");
        c.Compare();

        var virtualPress = new Comparison("Virtual trigger release", Stroke with { AllowVirtualTrigger = true });
        virtualPress.Poll(20, virtualHold: true);
        virtualPress.Submit(22, virtualPress.PredictionAt(22, 55));
        virtualPress.Poll(24);
        virtualPress.Require(virtualPress.Due == 0 && virtualPress.Status.CancelledAttempts == 1,
            "Revoked virtual trigger retained an action.");
        virtualPress.Compare();
    }
}
