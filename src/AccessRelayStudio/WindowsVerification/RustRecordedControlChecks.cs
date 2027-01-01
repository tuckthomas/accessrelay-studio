using System.Globalization;
using System.Text.Json;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

// Offline verification only. No runtime, plugin code, controller reader or live writer is opened.
internal static class RustRecordedControlChecks
{
    private const string Header = "video_ms,pc_ticks,sent_ticks,connected,sent,buttons,left_trigger,right_trigger," +
        "left_x,left_y,right_x,right_y,paddles,sent_buttons,sent_left_trigger,sent_right_trigger,sent_left_x," +
        "sent_left_y,sent_right_x,sent_right_y";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private enum EventKind { Poll, Prediction, Send }
    private readonly record struct Event(long At, EventKind Kind, int Index);
    private readonly record struct Handoff(long Sample, long Sent, ControllerState Output, bool ReusedSample);
    private readonly record struct Decision(VisionPrediction Value, bool Accepted);
    private readonly record struct Expected(ControllerState Pad, long Due, long Anchor, VisionStatusSnapshot Status, bool Changed);

    private sealed class Poll(ControllerState physical, PaddleButtons held)
    {
        internal readonly ControllerState Physical = physical;
        internal readonly PaddleButtons Held = held;
        internal bool? Virtual;
        internal long RecordedToken;
        internal int Report = -1;
    }

    private sealed class Trace
    {
        internal readonly SortedDictionary<long, Poll> Polls = [];
        internal readonly List<Handoff> Reports = [];
        internal readonly List<Decision> Decisions = [];
        internal readonly List<Event> Events = [];
        internal readonly HashSet<long> Frames = [];
        internal readonly HashSet<long> Shots = [];
        internal readonly Dictionary<long, VisionMovementSample> Movement = [];
        internal long Frequency, Start, ArmAt = long.MaxValue, Generation;
        internal uint? Bound;
        internal bool HasVirtual;
        internal int Negative, Warmup, Reused, Overlapping, Extra, VirtualFrames, Gaps, Adjusted, Randomized;
        internal int RecordedAnchors, RecordedLate, AnchorCrossings, HandoffLate;
        internal int FrameMatches, MovementMatches, ExactMovement, MissingMovementHistory;
        internal long WorstAnchorTicks, WorstHandoffTicks;
        internal double Duration;
    }

    internal static void Run(string gameFolder, string diagnosticsFolder)
    {
        // Never print a private path, identifier, settings payload, report or controller state.
        try
        {
            using var game = ReadJson(Path.Combine(gameFolder, "recording.json"));
            using var diagnostic = ReadJson(Path.Combine(diagnosticsFolder, "diagnostic.json"));
            var g = game.RootElement;
            var d = diagnostic.RootElement;
            Require(g.GetProperty("version").GetInt32() == 1 && d.GetProperty("version").GetInt32() == 2,
                "Unsupported controller or diagnostic schema.");
            Require(Flag(g, "finished") && !Flag(g, "failed") && Flag(d, "finalized") && !Flag(d, "failed"),
                "Recordings must be finalized successfully.");
            Require(Tick(g, "missedInputs") == 0 && Tick(d, "droppedFrames") == 0,
                "Lost controller changes or dropped diagnostics prevent a complete replay.");
            var trace = new Trace
            {
                Frequency = Tick(g, "stopwatchFrequency"),
                Start = Tick(g, "startTicks"),
                Duration = Number(g, "durationMs")
            };
            Require(trace.Frequency is >= 1000 and <= 1_000_000_000 && trace.Start > 0 && trace.Duration > 0 &&
                Tick(d, "stopwatchFrequency") == trace.Frequency &&
                Math.Abs((double)Tick(d, "startedTicks") - trace.Start) * 1000 / trace.Frequency < trace.Duration,
                "Game and diagnostic clocks do not overlap.");
            ReadChanges(trace, Path.Combine(gameFolder, "controller.csv"));
            var context = d.GetProperty("context");
            var settings = context.GetProperty("settings").Deserialize<VisionSettings>(Web)
                ?? throw new InvalidDataException("Missing recorded vision settings.");
            var action = context.GetProperty("predictor").GetProperty("action").Deserialize<VisionControllerAction>(Web)
                ?? throw new InvalidDataException("Missing recorded controller action.");
            foreach (var clip in d.GetProperty("clips").EnumerateArray())
            {
                string? report = clip.GetProperty("report").GetString();
                Require(report is { Length: > 0 } && report == Path.GetFileName(report) &&
                    report.StartsWith("shot-", StringComparison.Ordinal) && report.EndsWith(".json", StringComparison.Ordinal) &&
                    report.IndexOfAny(Path.GetInvalidFileNameChars()) < 0, "Invalid diagnostic report name.");
                var path = Path.Combine(diagnosticsFolder, report!);
                Require((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0,
                    "Diagnostic clip links are unsupported.");
                using var document = ReadJson(path);
                ReadClip(trace, clip, document.RootElement, settings);
            }
            Require(trace.Shots.Count > 0 && trace.Decisions.Count > 0 && trace.Frames.Count == Tick(d, "storedFrames"),
                "Missing diagnostic attempts, submitted predictions or saved frame evidence.");
            Require(action.Kind == VisionActionKind.RightStickStroke && !string.IsNullOrEmpty(action.ControllerActionPluginId)
                && action.ContinueAfterTriggerRelease && trace.Bound.HasValue && (trace.Bound != 0 || trace.HasVirtual),
                "Expected a recorded, assigned plugin tap action with an observed binding.");
            // Mirror StudioRuntime.ResolveVisionActionLocked. The manifest precedes profile resolution.
            // A virtual frame can add an active script binding to the observed physical mask.
            var resolved = action with
            {
                TriggerControlsMask = trace.Bound.GetValueOrDefault(),
                TriggerControl = null, TriggerDirection = null, TriggerPaddle = PaddleButtons.None,
                AllowVirtualTrigger = trace.HasVirtual, Variation = null
            };
            Compare(trace, settings, resolved, action.Variation?.Enabled == true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            FormatException or OverflowException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException($"Could not read the recorded timeline ({error.GetType().Name}).");
        }
    }

    private static JsonDocument ReadJson(string path)
    {
        using var input = File.OpenRead(path);
        return JsonDocument.Parse(input);
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    private static bool Flag(JsonElement value, string key) => value.GetProperty(key).GetBoolean();
    private static long Tick(JsonElement value, string key) => value.GetProperty(key).GetInt64();
    private static double Number(JsonElement value, string key)
    {
        double n = value.GetProperty(key).GetDouble();
        Require(double.IsFinite(n), "Nonfinite recorded value.");
        return n;
    }

    private static void ReadChanges(Trace t, string path)
    {
        using var input = File.OpenText(path);
        Require(input.ReadLine() == Header, "Unexpected controller change columns.");
        long prior = 0, sent = 0;
        var culture = CultureInfo.InvariantCulture;
        while (input.ReadLine() is { } line)
        {
            string[] c = line.Split(',');
            Require(c.Length == 20 && c[3] == "1" && c[4] == "1",
                "Expected a complete, connected, accepted controller trace. Disconnects and failed handoffs require a separate session boundary.");
            long at = long.Parse(c[1], culture), done = long.Parse(c[2], culture);
            double ms = double.Parse(c[0], culture);
            Require(at > 0 && at >= prior && done >= at && done >= sent &&
                Math.Abs(ms - (at - t.Start) * 1000d / t.Frequency) <= 0.000501,
                "Controller ticks are disordered or disagree with the millisecond column.");
            if (at < t.Start) t.Negative++;
            if (at < t.Start + 30 * t.Frequency) t.Warmup++;
            if (prior != 0 && at - prior > t.Frequency / 20) t.Gaps++;
            if (at < sent && at != prior) t.Overlapping++;
            ControllerState ReadPad(int i) => new(ushort.Parse(c[i], culture), byte.Parse(c[i + 1], culture),
                byte.Parse(c[i + 2], culture), short.Parse(c[i + 3], culture), short.Parse(c[i + 4], culture),
                short.Parse(c[i + 5], culture), short.Parse(c[i + 6], culture));
            var physical = ReadPad(5);
            byte paddles = byte.Parse(c[12], culture);
            Require(paddles < 16, "Invalid recorded paddle mask.");
            int index = t.Reports.Count;
            if (at != prior)
                t.Polls.Add(at, new(physical, (PaddleButtons)paddles) { Report = index });
            else
            {
                Require(t.Polls[at].Physical == physical && (byte)t.Polls[at].Held == paddles,
                    "A reused sample changed its recorded input.");
                t.Reused++;
            }
            t.Reports.Add(new(at, done, ReadPad(13), at == prior));
            t.Events.Add(new(done, EventKind.Send, index));
            prior = at;
            sent = done;
        }
        Require(t.Reports.Count > 0 && t.Reports[0].Sample < t.Reports[^1].Sample, "No recorded controller timeline.");
    }

    // GameInputLog writes changes only. Between changes the last accepted
    // output is still in effect. Preserve the file order for equal send ticks.
    private static int FirstSend(Trace t, long ticks, bool strictlyAfter)
    {
        int lo = 0, hi = t.Reports.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            long sent = t.Reports[mid].Sent;
            if (sent < ticks || (strictlyAfter && sent == ticks)) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static void ReadMovement(Trace t, JsonElement trigger, long press)
    {
        if (!trigger.TryGetProperty("movementHistory", out var history) ||
            history.ValueKind != JsonValueKind.Array || history.GetArrayLength() == 0)
        {
            t.MissingMovementHistory++;
            return;
        }
        long prior = 0;
        foreach (var item in history.EnumerateArray())
        {
            var movement = item.Deserialize<VisionMovementSample>(Web);
            long at = movement.Timestamp;
            Require(at > prior && at <= press, "Unordered trigger movement history.");
            prior = at;
            if (!t.Movement.TryAdd(at, movement))
            {
                Require(t.Movement[at] == movement, "Conflicting movement samples.");
                continue;
            }
            // A changed report is timestamped after its input sample. If no
            // change was logged for that poll, compare with the retained output.
            int index;
            if (t.Polls.TryGetValue(at, out var poll) && poll.Report >= 0)
            {
                index = poll.Report;
                t.ExactMovement++;
            }
            else index = FirstSend(t, at, strictlyAfter: true) - 1;
            if (index < 0) continue;
            var sent = t.Reports[index].Output;
            if (movement.ComposedLeftX == sent.LeftX && movement.ComposedLeftY == sent.LeftY &&
                movement.ComposedLeftTrigger == sent.LeftTrigger && movement.ComposedRightTrigger == sent.RightTrigger)
                t.MovementMatches++;
        }
        Require(prior == press, "Movement history does not reach the press.");
    }

    private static void ReadClip(Trace t, JsonElement clip, JsonElement root, VisionSettings settings)
    {
        var attempt = root.GetProperty("attempt");
        var shot = root.GetProperty("shot");
        long press = Tick(clip, "pressTicks"), token = Tick(attempt, "shotToken");
        long generation = Tick(root, "sessionGeneration");
        Require(Tick(root, "version") == 2 && Tick(root, "stopwatchFrequency") == t.Frequency &&
            Tick(clip, "number") == Tick(shot, "number") && Tick(clip, "skippedFrames") == 0 &&
            Tick(shot, "pressTicks") == press && Tick(root.GetProperty("trigger"), "timestamp") == press &&
            Tick(attempt.GetProperty("triggerSample"), "timestamp") == press && t.Polls.ContainsKey(press),
            "Missing, incomplete or misaligned diagnostic press evidence.");
        Require(generation > 0 && generation == Tick(attempt, "sessionGeneration") &&
            (t.Generation == 0 || t.Generation == generation) && token > 0 && t.Shots.Add(token) &&
            t.Polls[press].RecordedToken == 0, "Duplicate shot or mixed controller session.");
        t.Generation = generation;
        t.Polls[press].RecordedToken = token;
        ReadMovement(t, root.GetProperty("trigger"), press);
        if (Number(attempt, "correctionMs") != settings.CorrectionMs ||
            Number(attempt, "tempoCorrectionMs") != settings.TempoCorrectionMs ||
            Number(attempt, "decoderRecoveryMs") != 0 || Number(attempt, "streamDelayAdjustmentMs") != 0)
            t.Adjusted++;
        if (Number(attempt, "appliedTimingJitterMs") != 0 || Number(attempt, "appliedTempoJitterMs") != 0 ||
            Number(attempt, "appliedAxisDrift") != 0) t.Randomized++;
        long anchor = Tick(attempt, "anchorTimestamp"), actual = Tick(attempt, "actualAnchorTimestamp");
        if (actual > 0 && anchor > 0)
        {
            Require(actual >= press && actual <= Tick(attempt, "completedTimestamp"), "Invalid recorded handoff interval.");
            t.RecordedAnchors++;
            t.WorstAnchorTicks = Math.Max(t.WorstAnchorTicks, Math.Abs(actual - anchor));
            if (Math.Abs(actual - anchor) * 1000d / t.Frequency > settings.MaximumLatenessMs) t.RecordedLate++;
            // RecordOutputSubmitted timestamps the local receipt immediately
            // before GameInputLog timestamps the same handoff. The preceding
            // changed report must be below the first representable anchor.
            int index = FirstSend(t, actual, strictlyAfter: false);
            double fraction = Number(attempt, "anchorFraction");
            Require(fraction is >= 0 and <= 1, "Invalid recorded anchor fraction.");
            int threshold = short.MinValue + (int)Math.Ceiling(ushort.MaxValue * fraction);
            if (index > 0 && index < t.Reports.Count &&
                t.Reports[index].Sample <= actual && t.Reports[index - 1].Output.RightY < threshold &&
                t.Reports[index].Output.RightY >= threshold)
            {
                t.AnchorCrossings++;
                long delta = Math.Abs(t.Reports[index].Sent - anchor);
                t.WorstHandoffTicks = Math.Max(t.WorstHandoffTicks, delta);
                if (delta * 1000d / t.Frequency > settings.MaximumLatenessMs) t.HandoffLate++;
            }
        }
        var frames = root.GetProperty("frames");
        Require(frames.GetArrayLength() > 0 && Tick(shot, "videoFrames") == Tick(clip, "videoFrames"),
            "Empty diagnostic observations or mismatched clip metadata.");
        foreach (var frame in frames.EnumerateArray())
        {
            long sequence = Tick(frame, "sequence"), completed = Tick(frame, "completedTicks");
            long capture = Tick(frame, "captureTicks");
            var context = frame.GetProperty("physicalContext");
            long sample = Tick(context, "inputTimestamp");
            Require(Tick(context, "sessionGeneration") == generation && Flag(context, "armed") &&
                sample >= t.Reports[0].Sample && sample <= completed && completed <= t.Reports[^1].Sent &&
                capture > 0 && capture <= completed && sequence > 0 && t.Frames.Add(sequence),
                "Incomplete, overlapping or conflicting diagnostic timeline.");
            int previous = FirstSend(t, completed, strictlyAfter: true) - 1;
            var requested = frame.GetProperty("requestedOutput").Deserialize<ControllerState>(Web);
            if (previous >= 0 && requested == t.Reports[previous].Output) t.FrameMatches++;
            t.ArmAt = Math.Min(t.ArmAt, sample);
            var physical = context.GetProperty("physical").Deserialize<ControllerState>(Web);
            var held = (PaddleButtons)context.GetProperty("heldPaddles").GetByte();
            bool virtualHeld = Flag(context, "virtualTriggerHeld");
            uint mask = context.GetProperty("assignedTriggerMask").GetUInt32();
            if (virtualHeld)
            {
                t.HasVirtual = true;
                t.VirtualFrames++;
            }
            else
            {
                t.Bound ??= mask;
                Require(t.Bound == mask, "Physical trigger assignment changed within the recorded session.");
            }
            if (!t.Polls.TryGetValue(sample, out var poll))
            {
                // A diagnostic snapshot can attest to a poll omitted by the change-only log.
                t.Polls.Add(sample, poll = new(physical, held));
                t.Extra++;
            }
            Require(poll.Physical == physical && poll.Held == held &&
                (!poll.Virtual.HasValue || poll.Virtual == virtualHeld),
                "Conflicting observations of the same physical sample.");
            poll.Virtual = virtualHeld;
            if (!Flag(frame, "predictionSubmitted")) continue;
            Require(Tick(context, "shotToken") == token && Tick(context, "shotStartedTimestamp") == press &&
                Flag(frame, "sourceFresh") && completed >= press, "Prediction did not belong to the recorded attempt.");
            var signal = frame.GetProperty("signal").Deserialize<VisionSignalObservation>(Web)
                ?? throw new InvalidDataException("Missing submitted signal.");
            var telemetry = frame.GetProperty("streamTelemetry");
            Require(telemetry.GetProperty("executionBlockReason").ValueKind == JsonValueKind.Null,
                "Replay ABI cannot inject an execution blocker.");
            double additional = Number(telemetry, "additionalUncertaintyMs");
            double uncertainty = signal.UncertaintyMs;
            if (double.IsFinite(uncertainty) && uncertainty >= 0)
                uncertainty = Math.Sqrt(uncertainty * uncertainty + additional * additional);
            // completedTicks follows SubmitVisionPrediction. It bounds the original
            // submission from above. The exact lock-acquisition time was not stored.
            var prediction = new VisionPrediction(generation, token, sequence, capture, completed,
                signal.TimeToTargetMs ?? 0, signal.Confidence, uncertainty, signal.Acquired && !signal.InvalidateAttempt)
            {
                ContinueCommittedAction = signal.ContinueCommittedAction && !signal.InvalidateAttempt,
                WithdrawPendingForecast = signal.WithdrawPendingForecast,
                BackupAnchorTimestamp = signal.BackupAnchorTimestamp,
                TrackingFailure = signal.InvalidateAttempt ? "Recorded tracking failure" : null,
                ContextLoad = double.IsFinite(signal.ContextLoad) ? Math.Clamp(signal.ContextLoad, 0, 1) : 0,
                StrokeDurationMs = signal.StrokeDurationMs is >= 8 and <= 500 ? signal.StrokeDurationMs : null
            };
            t.Events.Add(new(completed, EventKind.Prediction, t.Decisions.Count));
            t.Decisions.Add(new(prediction, Flag(frame, "predictionAccepted")));
        }
    }

    private static void Compare(Trace trace, VisionSettings settings, VisionControllerAction action, bool variation)
    {
        // Both engines receive the same recorded physical input and immutable
        // starting configuration. Never feed sent output back as composition.
        // The per-frame uncertainty was folded into the prediction once above.
        settings = settings with { StreamTelemetry = settings.StreamTelemetry with { Enabled = false } };
        var reference = new ControllerOutputArbiter(trace.Frequency);
        reference.Configure(settings, action);
        reference.BeginSession();
        foreach (long at in trace.Polls.Keys) trace.Events.Add(new(at, EventKind.Poll, 0));
        trace.Events.Sort(static (a, b) =>
        {
            int order = a.At.CompareTo(b.At);
            if (order == 0) order = a.Kind.CompareTo(b.Kind);
            return order != 0 ? order : a.Index.CompareTo(b.Index);
        });
        int capacity = checked(trace.Events.Count + trace.Reused + 1);
        Require(capacity <= 1_000_000, "Controller timeline exceeds the single-session replay limit.");
        var events = new List<ReplayInput>(capacity);
        var expected = new List<Expected>(capacity);
        var submitted = new ControllerState[trace.Reports.Count];
        var tokens = new Dictionary<long, long>();
        bool armed = false, virtualHeld = false;
        int virtualEdges = 0, physicalEdges = 0, beforeArming = 0, accepted = 0, recordedAccepted = 0, composedPolls = 0;
        int decisionsDifferent = 0, reportsDifferent = 0, digitalDifferent = 0, leftDifferent = 0, rightDifferent = 0;
        int comparedWakes = 0, lateWakes = 0;
        long worstWake = 0, previousToken = 0;
        uint previous = 0;
        void Save(ReplayInput input, bool changed = false)
        {
            events.Add(input);
            var due = reference.ScheduledRelease;
            expected.Add(new(reference.Output, due?.Timestamp ?? 0, due?.StrokeAnchor ?? reference.StrokeAnchorTimestamp,
                reference.Status, changed));
        }

        foreach (var item in trace.Events)
        {
            long at = item.At;
            switch (item.Kind)
            {
                case EventKind.Poll:
                {
                    var poll = trace.Polls[at];
                    if (at == trace.ArmAt)
                    {
                        Require(reference.SetArmed(true), "First recorded armed observation had no eligible predecessor.");
                        Save(new() { Now = at, Action = 5 });
                        armed = true;
                    }
                    if (!armed) beforeArming++;
                    // A snapshot proves a virtual level only at the observed poll.
                    // Keep the last observation until the next explicit update.
                    bool next = poll.Virtual ?? virtualHeld;
                    if (next && !virtualHeld) virtualEdges++;
                    virtualHeld = next;
                    uint mask = ControlMap.PressedMask(poll.Physical, poll.Held) & action.TriggerControlsMask;
                    if (mask != 0 && previous == 0) physicalEdges++;
                    previous = mask;
                    var composed = armed ? action.WithoutAssignedTrigger(poll.Physical) : poll.Physical;
                    if (trace.Movement.TryGetValue(at, out var movement))
                    {
                        // Only the independently recorded pre-arbiter channels
                        // are known. Never substitute a sent report for input.
                        composed = composed with
                        {
                            LeftX = movement.ComposedLeftX, LeftY = movement.ComposedLeftY,
                            LeftTrigger = movement.ComposedLeftTrigger, RightTrigger = movement.ComposedRightTrigger
                        };
                        composedPolls++;
                    }
                    var output = reference.Sample(poll.Physical, composed, true, true, false, at,
                        at, poll.Held, PaddleButtons.None, virtualHeld);
                    Save(new()
                    {
                        Now = at, Flags = virtualHeld ? 3u : 1u, Composed = new(composed),
                        Sample = new() { At = at, Connected = 1, Pad = new(poll.Physical), Held = (byte)poll.Held }
                    }, true);
                    if (poll.Report >= 0) submitted[poll.Report] = output;
                    if (poll.RecordedToken != 0)
                    {
                        var snapshot = reference.Status;
                        Require(snapshot.ShotStartedTimestamp == at && snapshot.ShotToken > previousToken,
                            "A recorded press did not open a corresponding new attempt.");
                        previousToken = snapshot.ShotToken;
                        tokens.Add(poll.RecordedToken, snapshot.ShotToken);
                    }
                    break;
                }
                case EventKind.Prediction:
                {
                    var decision = trace.Decisions[item.Index];
                    Require(tokens.TryGetValue(decision.Value.ShotToken, out long token),
                        "Submitted prediction has no earlier press.");
                    // Bind once at the observed edge, never retarget a late result to the current attempt.
                    var prediction = decision.Value with
                    {
                        SessionGeneration = reference.Status.SessionGeneration, ShotToken = token
                    };
                    bool applied = reference.Submit(prediction, at);
                    Save(new() { Now = at, Action = 1, Prediction = Prediction.From(prediction) }, applied);
                    if (applied) accepted++;
                    if (decision.Accepted) recordedAccepted++;
                    if (applied != decision.Accepted) decisionsDifferent++;
                    break;
                }
                case EventKind.Send:
                {
                    var report = trace.Reports[item.Index];
                    // Multiple sends against the exact same physical sample are distinct
                    // output events. The recorded send tick bounds each wake from above.
                    if (report.ReusedSample)
                    {
                        if (reference.ScheduledRelease is { } due && due.Timestamp <= at)
                        {
                            comparedWakes++;
                            long late = at - due.Timestamp;
                            worstWake = Math.Max(worstWake, late);
                            if (late * 1000d / trace.Frequency > settings.MaximumLatenessMs) lateWakes++;
                        }
                        bool changed = reference.TryAdvanceDeadline(at);
                        Save(new() { Now = at, Action = 2 }, changed);
                        submitted[item.Index] = reference.Output;
                    }
                    var output = submitted[item.Index];
                    var historic = report.Output;
                    if (output != historic) reportsDifferent++;
                    if (output.Buttons != historic.Buttons || output.LeftTrigger != historic.LeftTrigger ||
                        output.RightTrigger != historic.RightTrigger) digitalDifferent++;
                    if (output.LeftX != historic.LeftX || output.LeftY != historic.LeftY) leftDifferent++;
                    if (output.RightX != historic.RightX || output.RightY != historic.RightY) rightDifferent++;
                    reference.RecordOutputSubmitted(output, at);
                    Save(new() { Now = at, Action = 3, Flags = 4, Composed = new(output) });
                    break;
                }
            }
        }
        Require(armed && tokens.Count == trace.Shots.Count, "Incomplete trigger coverage.");
        var config = ReplayConfig.From(reference.Status.SessionGeneration, trace.Frequency, settings, action);
        var actual = Replay(config, events.ToArray());
        Require(actual.Length == expected.Count, "Replay returned an incomplete timeline.");
        int pads = 0, dueErrors = 0, anchors = 0, ownership = 0, changes = 0, counters = 0;
        long worstDue = 0;
        for (int i = 0; i < actual.Length; i++)
        {
            var native = actual[i];
            var managed = expected[i];
            var status = managed.Status;
            // Arming has no report. The native arm command clears composition
            // until the next sample, while managed arm retains the prior poll.
            if (events[i].Action != 5 && native.Pad.Value != managed.Pad) pads++;
            if (native.Deadline != managed.Due)
            {
                dueErrors++;
                if (native.Deadline > 0 && managed.Due > 0)
                    worstDue = Math.Max(worstDue, Math.Abs(native.Deadline - managed.Due));
            }
            if (native.Anchor != managed.Anchor) anchors++;
            if (native.Token != (ulong)status.ShotToken) ownership++;
            if ((native.Changed != 0) != managed.Changed) changes++;
            if (native.Accepted != (ulong)status.AcceptedPredictions || native.Rejected != (ulong)status.RejectedPredictions ||
                native.Missed != (ulong)status.MissedDeadlines || native.Cancelled != (ulong)status.CancelledAttempts) counters++;
        }
        var final = reference.Status;
        Console.WriteLine($"Recorded controller changes {trace.Reports.Count}, negative offsets {trace.Negative}, " +
            $"first 30 s including pre-roll {trace.Warmup}, overlapping handoffs {trace.Overlapping}, " +
            $"change gaps over 50 ms {trace.Gaps}, clock {trace.Frequency} Hz.");
        Console.WriteLine($"Diagnostic observations {trace.Frames.Count}, extra observed polls {trace.Extra}, " +
            $"pre-arm observation polls {beforeArming}, assigned physical edges {physicalEdges}, " +
            $"virtual edges {virtualEdges} across {trace.VirtualFrames} observed levels, paired attempts {tokens.Count}.");
        Console.WriteLine($"Paired events {actual.Length}. Differences in pads {pads}, deadlines {dueErrors}, " +
            $"largest paired due delta {worstDue} ticks, anchors {anchors}, ownership {ownership}, " +
            $"change decisions {changes}, cumulative counters {counters}.");
        Console.WriteLine($"Managed releases {final.AutomatedReleases}, missed deadlines {final.MissedDeadlines}, " +
            $"cancellations {final.CancelledAttempts}. Reused sample handoffs {trace.Reused}, " +
            $"due at handoff {comparedWakes}, past lateness limit {lateWakes}, maximum elapsed past due {worstWake} ticks.");
        Console.WriteLine($"Historical predictions {trace.Decisions.Count}, originally accepted {recordedAccepted}, " +
            $"managed accepted {accepted}, decisions differing {decisionsDifferent}. Observed historical anchors " +
            $"{trace.RecordedAnchors}/{trace.Shots.Count}, outside lateness limit {trace.RecordedLate}, " +
            $"maximum absolute recorded anchor error {trace.WorstAnchorTicks} ticks.");
        Console.WriteLine($"Historical accepted reports matching managed {trace.Reports.Count - reportsDifferent}/{trace.Reports.Count}, " +
            $"different buttons or triggers {digitalDifferent}, left stick {leftDifferent}, right stick {rightDifferent}.");
        Console.WriteLine($"Independent historical checks. Requested output matching latest accepted handoff " +
            $"{trace.FrameMatches}/{trace.Frames.Count}, left stick and triggers {trace.MovementMatches}/{trace.Movement.Count}, " +
            $"exact changed sample joins {trace.ExactMovement}, observed composition used at {composedPolls} polls.");
        Console.WriteLine($"Recorded anchor threshold crossings in matching accepted handoffs " +
            $"{trace.AnchorCrossings}/{trace.RecordedAnchors}, handoffs outside lateness limit {trace.HandoffLate}, " +
            $"maximum absolute handoff error {trace.WorstHandoffTicks} ticks.");
        Console.WriteLine($"COVERAGE Change-only replay uses physical state before assigned-control consumption, " +
            $"first observed arm, sampled virtual levels, frame completion and send times as upper bounds. " +
            $"Omitted polls, original wake times, full input composition, script execution and unsaved taps are unavailable. " +
            $"Fixed starting settings, variation disabled (recorded enabled {variation}), " +
            $"attempts with timing adjustments {trace.Adjusted}, sampled variation {trace.Randomized}. " +
            "Historical differences remain outside paired scheduler parity.");
        Require(pads == 0 && dueErrors == 0 && anchors == 0 && ownership == 0 && changes == 0 && counters == 0,
            "Managed and native controller replay diverged on the observed event timeline.");
        Require(trace.FrameMatches == trace.Frames.Count && trace.MissingMovementHistory == 0 &&
            trace.MovementMatches == trace.Movement.Count && trace.RecordedAnchors == trace.Shots.Count &&
            trace.AnchorCrossings == trace.RecordedAnchors, "Historical output evidence was missing or inconsistent.");
    }
}
