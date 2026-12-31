using System.Text.Json;

namespace AccessRelayStudio.Core;

public enum VisionActionKind { ButtonRelease, RightStickStroke }
public enum StickDirection { LeftUp, LeftDown, LeftLeft, LeftRight, RightUp, RightDown, RightLeft, RightRight }
public enum VisionStrokeCurve { Linear = 0, Smoothstep = 1, CubicEaseInOut = 2, CubicBezier = 3, Smootherstep = 4 }
public enum VisionJitterDistribution { Gaussian = 0, Uniform = 1 }

public readonly record struct VisionStrokeSample(double T, double X, double Y);

/// <summary>Normalized physical stick-stroke template recorded from a real controller and stretched to target duration.</summary>
public sealed record VisionStrokeTemplate(string Id, double DurationMs, double EndHoldMs, VisionStrokeSample[] Samples)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 64 || Id.Any(char.IsControl)
            || !double.IsFinite(DurationMs) || DurationMs is < 12 or > 400
            || !double.IsFinite(EndHoldMs) || EndHoldMs is < 0 or > 300
            || Samples is null || Samples.Length is < 4 or > 128)
            throw new InvalidDataException("A recorded stroke template is invalid.");
        double prevT = -1;
        for (int i = 0; i < Samples.Length; i++)
        {
            var s = Samples[i];
            if (!double.IsFinite(s.T) || !double.IsFinite(s.X) || !double.IsFinite(s.Y)
                || s.T < 0 || s.T > 1 || s.T < prevT
                || s.X is < -1 or > 1 || s.Y is < 0 or > 1)
                throw new InvalidDataException("A recorded stroke template contains out-of-range samples.");
            prevT = s.T;
        }
        if (Samples[0].T != 0 || Samples[^1].T != 1 || Samples[0].Y > 0.25 || Samples[^1].Y < 0.85)
            throw new InvalidDataException("A recorded stroke template must span normalized time 0 to 1 from down to up.");
    }

    public (double X, double Y) Evaluate(double u)
    {
        double t = Math.Clamp(u, 0, 1);
        if (t <= Samples[0].T) return (Samples[0].X, Samples[0].Y);
        if (t >= Samples[^1].T) return (Samples[^1].X, Samples[^1].Y);
        for (int i = 1; i < Samples.Length; i++)
        {
            var b = Samples[i];
            if (t <= b.T)
            {
                var a = Samples[i - 1];
                double span = b.T - a.T;
                double f = span > 1e-9 ? (t - a.T) / span : 1;
                return (a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f);
            }
        }
        return (Samples[^1].X, Samples[^1].Y);
    }

    public double InvertY(double targetY)
    {
        double target = Math.Clamp(targetY, 0, 1);
        if (Samples[0].Y >= target) return 0;
        for (int i = 1; i < Samples.Length; i++)
        {
            var b = Samples[i];
            if (b.Y >= target)
            {
                var a = Samples[i - 1];
                double span = b.Y - a.Y;
                double f = span > 1e-9 ? (target - a.Y) / span : 1;
                return Math.Clamp(a.T + (b.T - a.T) * f, 0, 1);
            }
        }
        return 1;
    }
}

/// <summary>Game-neutral variation settings applied per stroke action by the host.</summary>
public sealed record VisionStrokeVariation
{
    public bool Enabled { get; init; }
    public VisionJitterDistribution Distribution { get; init; } = VisionJitterDistribution.Gaussian;
    public double TimingJitterMs { get; init; }
    public double TempoJitterMs { get; init; }
    public double FatTailProbability { get; init; }
    public double AxisDriftMin { get; init; }
    public double AxisDriftMax { get; init; }
    public double MicroTremor { get; init; }
    public double ContextualDrift { get; init; }
    public double ControlPointJitter { get; init; }
    public double EndHoldMinMs { get; init; }
    public double EndHoldMaxMs { get; init; }
    public bool PreferRecordedTemplates { get; init; }
    public IReadOnlyList<VisionStrokeTemplate>? RecordedTemplates { get; init; }

    public void Validate()
    {
        if (!Enum.IsDefined(Distribution)
            || !double.IsFinite(TimingJitterMs) || TimingJitterMs is < 0 or > 15
            || !double.IsFinite(TempoJitterMs) || TempoJitterMs is < 0 or > 15
            || !double.IsFinite(FatTailProbability) || FatTailProbability is < 0 or > 0.25
            || !double.IsFinite(AxisDriftMin) || AxisDriftMin is < 0 or > 0.20
            || !double.IsFinite(AxisDriftMax) || AxisDriftMax is < 0 or > 0.20
            || AxisDriftMin > AxisDriftMax
            || !double.IsFinite(MicroTremor) || MicroTremor is < 0 or > 0.05
            || !double.IsFinite(ContextualDrift) || ContextualDrift is < 0 or > 1.0
            || !double.IsFinite(ControlPointJitter) || ControlPointJitter is < 0 or > 0.35
            || !double.IsFinite(EndHoldMinMs) || EndHoldMinMs is < 0 or > 250
            || !double.IsFinite(EndHoldMaxMs) || EndHoldMaxMs is < 0 or > 300
            || (EndHoldMaxMs > 0 && (EndHoldMinMs > EndHoldMaxMs || EndHoldMaxMs < 2))
            || (EndHoldMinMs > 0 && EndHoldMaxMs < EndHoldMinMs)
            || RecordedTemplates is { Count: > 32 })
            throw new InvalidDataException("The add-on's stroke variation settings are invalid.");
        if (RecordedTemplates is { } templates)
        {
            for (int i = 0; i < templates.Count; i++)
            {
                if (templates[i] is null) throw new InvalidDataException("A recorded stroke template is missing.");
                templates[i].Validate();
            }
        }
    }
}

/// <summary>Game-neutral output description. The host alone writes controller reports.</summary>
public sealed record VisionControllerAction
{
    private const PaddleButtons SupportedPaddles = PaddleButtons.SmallLeft | PaddleButtons.SmallRight | PaddleButtons.LargeLeft | PaddleButtons.LargeRight;
    public VisionActionKind Kind { get; init; }
    // Retained for existing plugins and stored actions.
    public PaddleButtons TriggerPaddle { get; init; }
    public ControlId? TriggerControl { get; init; }
    public uint TriggerControlsMask { get; init; }
    public bool AllowVirtualTrigger { get; init; }
    public string? ControllerActionPluginId { get; init; }
    public string? ControllerActionId { get; init; }
    public StickDirection? TriggerDirection { get; init; }
    public bool ContinueAfterTriggerRelease { get; init; }
    public bool AdaptStreamDelay { get; init; }
    public bool HasAssignedTrigger => TriggerControlsMask != 0 || TriggerControl.HasValue || TriggerDirection.HasValue || TriggerPaddle != PaddleButtons.None;
    public bool UsesAssignedTrigger => HasAssignedTrigger || AllowVirtualTrigger || !string.IsNullOrEmpty(ControllerActionPluginId);
    internal PaddleButtons ReservedPaddles => TriggerPaddle | (PaddleButtons)((((uint)(TriggerControl ?? 0) | TriggerControlsMask) >> 18) & 15);

    public bool IsTriggerHeld(ControllerState state, PaddleButtons paddles)
    {
        if (TriggerControlsMask != 0) return (ControlMap.PressedMask(state, paddles) & TriggerControlsMask) != 0;
        if (!string.IsNullOrEmpty(ControllerActionPluginId)) return false;
        if (TriggerControl is { } control) return ControlMap.IsPressed(control, state, paddles);
        if (TriggerDirection is { } direction) return Deflection(state, direction) >= AxisThreshold;
        if (TriggerPaddle != PaddleButtons.None) return (paddles & TriggerPaddle) == TriggerPaddle;
        return state.RightY <= -AxisThreshold && Math.Abs((int)state.RightX) < AxisThreshold;
    }

    internal bool IsTriggerStillHeld(ControllerState state, PaddleButtons paddles, bool previouslyHeld) =>
        ContinueAfterTriggerRelease && previouslyHeld && TriggerDirection is { } direction
            ? Deflection(state, direction) >= 4000 : IsTriggerHeld(state, paddles);

    internal ControllerState WithoutAssignedTrigger(ControllerState state)
    {
        if (TriggerControlsMask != 0) return ControlMap.Consume(state, TriggerControlsMask);
        if (TriggerControl is { } control) return ControlMap.Consume(state, (uint)control);
        if (TriggerDirection is not { } direction || Deflection(state, direction) <= 0) return state;
        return direction switch
        {
            // A movement direction used as the trigger must still steer the player.
            StickDirection.LeftUp or StickDirection.LeftDown or StickDirection.LeftLeft or StickDirection.LeftRight => state,
            StickDirection.RightUp or StickDirection.RightDown => state with { RightY = 0 },
            _ => state with { RightX = 0 }
        };
    }

    private static int Deflection(ControllerState s, StickDirection direction) => direction switch
    {
        StickDirection.LeftUp => s.LeftY, StickDirection.LeftDown => -s.LeftY,
        StickDirection.LeftLeft => -s.LeftX, StickDirection.LeftRight => s.LeftX,
        StickDirection.RightUp => s.RightY, StickDirection.RightDown => -s.RightY,
        StickDirection.RightLeft => -s.RightX, StickDirection.RightRight => s.RightX,
        _ => 0
    };
    public double HoldQualificationMs { get; init; }
    public int AxisThreshold { get; init; } = 16000;
    public double StrokeDurationMs { get; init; } = 80;
    public double AnchorFraction { get; init; } = .5;
    public double EndHoldMs { get; init; } = 48;
    public VisionStrokeCurve Curve { get; init; }
    public VisionStrokeVariation? Variation { get; init; }
    public string ConfigurationKey { get; init; } = "";
    public void Validate()
    {
        Variation?.Validate();
        uint allControlsMask = ControlMap.All.Aggregate(0u, (acc, id) => acc | (uint)id);
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(Curve)
            || (TriggerPaddle & ~SupportedPaddles) != 0 || (HasAssignedTrigger && Kind != VisionActionKind.RightStickStroke)
            || (TriggerControlsMask & ~allControlsMask) != 0
            || (TriggerControl is { } control && !Enum.IsDefined(control))
            || (TriggerDirection is { } direction && !Enum.IsDefined(direction))
            || (TriggerControl.HasValue && TriggerDirection.HasValue)
            || (TriggerControlsMask != 0 && (TriggerControl.HasValue || TriggerDirection.HasValue || TriggerPaddle != PaddleButtons.None))
            || ((ControllerActionPluginId is not null || ControllerActionId is not null)
                && (!GamePackManifest.Identifier(ControllerActionPluginId, 60) || !GamePackManifest.Identifier(ControllerActionId, 60)))
            || (ContinueAfterTriggerRelease && Kind == VisionActionKind.RightStickStroke && !UsesAssignedTrigger)
            || (TriggerPaddle != PaddleButtons.None && (TriggerControl.HasValue || TriggerDirection.HasValue))
            || !double.IsFinite(HoldQualificationMs)
            || HoldQualificationMs is < 0 or > 500 || AxisThreshold is < 4000 or > 30000
            || !double.IsFinite(StrokeDurationMs) || StrokeDurationMs is < 8 or > 500
            || !double.IsFinite(AnchorFraction) || AnchorFraction is < 0 or > 1
            || !double.IsFinite(EndHoldMs) || EndHoldMs is < 0 or > 500
            || ConfigurationKey.Length > 128 || ConfigurationKey.Any(char.IsControl))
            throw new InvalidDataException("The add-on's controller action is invalid.");
    }
    public const double DefaultDownRampMs = 20;
    public const double DefaultReturnDecayMs = 24;

    public static (double P1X, double P1Y, double P2X, double P2Y) CanonicalBezier(VisionStrokeCurve curve) => curve switch
    {
        VisionStrokeCurve.CubicBezier => (0.42, 0.0, 0.22, 1.0),
        VisionStrokeCurve.Smoothstep => (0.33, 0.0, 0.67, 1.0),
        VisionStrokeCurve.CubicEaseInOut => (0.65, 0.0, 0.35, 1.0),
        VisionStrokeCurve.Smootherstep => (0.45, 0.0, 0.55, 1.0),
        _ => (0.33, 0.33, 0.67, 0.67),
    };

    public static double EvaluateCurve(VisionStrokeCurve curve, double t, double bezierP1X = 0.42, double bezierP2X = 0.22,
        double bezierP1Y = 0.0, double bezierP2Y = 1.0)
    {
        double u = Math.Clamp(t, 0, 1);
        if (u <= 0) return 0;
        if (u >= 1) return 1;
        return curve switch
        {
            VisionStrokeCurve.Linear => u,
            VisionStrokeCurve.Smoothstep => u * u * (3 - 2 * u),
            VisionStrokeCurve.Smootherstep => u * u * u * (u * (u * 6 - 15) + 10),
            VisionStrokeCurve.CubicEaseInOut => u < 0.5 ? 4 * u * u * u : 1 - Math.Pow(-2 * u + 2, 3) / 2,
            VisionStrokeCurve.CubicBezier => EvalCubicBezier(u, bezierP1X, bezierP1Y, bezierP2X, bezierP2Y),
            _ => u,
        };
    }

    /// <summary>Critically damped analog-stick spring return from 1 (released rim) to 0 (centered).</summary>
    public static double EvaluateReturnDecay(double t)
    {
        double u = Math.Clamp(t, 0, 1);
        if (u <= 0) return 1;
        if (u >= 1) return 0;
        const double k = 6.0;
        double e = Math.Exp(-k * u);
        double end = (1 + k) * Math.Exp(-k);
        return Math.Clamp(((1 + k * u) * e - end) / (1 - end), 0, 1);
    }

    public static double InvertCurve(VisionStrokeCurve curve, double y, double bezierP1X = 0.42, double bezierP2X = 0.22,
        double bezierP1Y = 0.0, double bezierP2Y = 1.0)
    {
        double target = Math.Clamp(y, 0, 1);
        if (curve == VisionStrokeCurve.Linear || target is 0 or 1) return target;
        double lo = 0, hi = 1;
        for (int i = 0; i < 28; i++)
        {
            double mid = (lo + hi) * 0.5;
            if (EvaluateCurve(curve, mid, bezierP1X, bezierP2X, bezierP1Y, bezierP2Y) < target) lo = mid;
            else hi = mid;
        }
        return (lo + hi) * 0.5;
    }

    public static double EvalCubicBezier(double t, double p1x, double p1y, double p2x, double p2y)
    {
        // Parametric cubic Bezier from (0,0) -> (p1x, p1y) -> (p2x, p2y) -> (1,1).
        double c1x = Math.Clamp(p1x, 0.01, 0.99);
        double c2x = Math.Clamp(p2x, 0.01, 0.99);
        double c1y = Math.Clamp(p1y, 0.0, 1.0);
        double c2y = Math.Clamp(p2y, 0.0, 1.0);
        double lo = 0, hi = 1;
        for (int i = 0; i < 24; i++)
        {
            double u = (lo + hi) * 0.5;
            double m = 1 - u;
            double x = 3 * m * m * u * c1x + 3 * m * u * u * c2x + u * u * u;
            if (x < t) lo = u;
            else hi = u;
        }
        double s = (lo + hi) * 0.5;
        double r = 1 - s;
        return Math.Clamp(3 * r * r * s * c1y + 3 * r * s * s * c2y + s * s * s, 0, 1);
    }

    public double AnchorTimeFraction => InvertCurve(Curve, AnchorFraction);
}

public enum VisionActionOutcome { Completed, Cancelled }

/// <summary>Contract 15. Composed movement at one controller poll, in host stopwatch ticks.</summary>
public readonly record struct VisionMovementSample(long Timestamp, short ComposedLeftX, short ComposedLeftY,
    byte ComposedLeftTrigger, byte ComposedRightTrigger);

public readonly record struct VisionTriggerSample(long Timestamp, short LeftX, short LeftY, short ComposedLeftX, short ComposedLeftY)
{
    // Up to 500 ms, oldest first through the press. Clip reports export this once
    // at the trigger, without duplicating it in every frame or status update.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<VisionMovementSample>? MovementHistory { get; init; }
}

public sealed record VisionActionReceipt(long Id, long SessionGeneration, long ShotToken,
    long StartedTimestamp, long AnchorTimestamp, long CompletedTimestamp,
    double StrokeDurationMs, double AnchorFraction, string ConfigurationKey, string RunId = "")
{
    public VisionTriggerSample? TriggerSample { get; init; }
    public VisionActionOutcome Outcome { get; init; }
    public string? CancellationReason { get; init; }
    // Successful local device handoffs, not Xbox input receipt. Zero means unobserved.
    public long ActualStartedTimestamp { get; init; }
    public long ActualAnchorTimestamp { get; init; }
    public double? AnchorLatenessMs { get; init; }
    public bool EligibleForFeedback { get; init; }
    public bool UsedCaptureGapTiming { get; init; }
    public bool UsedTimingBackup { get; init; }
    public StreamTelemetryAssessment? StreamTelemetry { get; init; }
    public double DecoderRecoveryMs { get; init; }
    public long? ForecastTargetTimestamp { get; init; }
    public double StreamDelayAdjustmentMs { get; init; }
    public bool StreamDelayChanging { get; init; }
    // The round trip this action's saved timing belongs to. The adjustment above already includes any lasting change from it.
    public StreamPing? TimingPing { get; init; }
    public double CorrectionMs { get; init; }
    public double TempoCorrectionMs { get; init; }
    public double AppliedTimingJitterMs { get; init; }
    public double AppliedTempoJitterMs { get; init; }
    public double AppliedAxisDrift { get; init; }
    public VisionStrokeCurve AppliedCurve { get; init; }
    public double AppliedContextLoad { get; init; }
    public bool IsJitterOutlier { get; init; }
    public double AppliedEndHoldMs { get; init; }
    public string? AppliedTemplateId { get; init; }
}

public readonly record struct VisionSignalContext(ControllerState? Physical, long InputTimestamp,
    long SessionGeneration, long ShotToken, long ShotStartedTimestamp, bool Armed)
{
    // Optional, single-use evidence from an earlier frame of this exact press.
    // Plugins select the shooter and retain only relevant measurements.
    [System.Text.Json.Serialization.JsonIgnore]
    public VisionPoseSample? Pose { get; init; }
    public VisionTriggerSample? TriggerSample { get; init; }
    // Host poll transition, including observation-only holds before qualification opens a shot.
    public long HoldStartedTimestamp { get; init; }
    // Nonzero only after the host has actually started the calibrated stroke.
    public long StrokeAnchorTimestamp { get; init; }
    // Current scheduler budget in capture time, including its active per-profile corrections.
    public double? MinimumStrokeLeadMs { get; init; }
    // Contract 33. The press's measured stream delay above its usual level, already part of the
    // lead above. A deadline the plugin measures from the picture has to subtract it as well.
    public double StreamDelayAdjustmentMs { get; init; }
    // Independent stream component added in quadrature by the output arbiter.
    // A predictor can defer a premature submission. Submit always rechecks it.
    public double StreamUncertaintyMs { get; init; }
    public PaddleButtons HeldPaddles { get; init; }
    public uint AssignedTriggerMask { get; init; }
    public bool VirtualTriggerHeld { get; init; }
    public long? SourcePtsNs { get; init; }
}

public sealed record VisionSignalObservation(long Sequence, long CaptureTimestamp, bool Acquired,
    VisionCrop? Region, double Progress, double Target, double VelocityPerMs,
    double? TimeToTargetMs, double Confidence, double UncertaintyMs, string Message,
    int Samples = 0, double ProcessingMs = 0, int CaptureWidth = 0, int CaptureHeight = 0, bool InvalidateAttempt = false)
{
    // A fresh visual dropout may finish an already-started stroke. A visible completion
    // still requires a post-anchor frame. Neither supplies a timing forecast.
    public bool ContinueCommittedAction { get; init; }
    public bool WithdrawPendingForecast { get; init; }
    // An optional, replaceable deadline in the host clock for the current
    // physical action. It carries no claim about the live forecast's accuracy.
    public long? BackupAnchorTimestamp { get; init; }
    public string? ForecastLimit { get; init; }
    public double ContextLoad { get; init; }
    public double? StrokeDurationMs { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasDecision => TimeToTargetMs.HasValue || BackupAnchorTimestamp.HasValue ||
        InvalidateAttempt || ContinueCommittedAction || WithdrawPendingForecast;
}

/// <summary>Trusted plugin CPU predictor. No model loading or output/device APIs are exposed.</summary>
public interface IVisionLivePredictor : IDisposable
{
    string Name { get; }
    VisionControllerAction Action { get; }
    bool CanArm { get; }
    string Status { get; }
    VisionSignalObservation Observe(ReadOnlySpan<byte> bgra, int width, int height, int stride,
        long sequence, long generation, long captureTicks, VisionSignalContext context);
    void Reset();
}

public interface IVisionClassifiedPredictor : IVisionLivePredictor
{
    VisionColorRules ColorRules { get; }
    VisionSignalObservation ObserveClassified(IVisionClassifiedFrame frame, int width, int height,
        long sequence, long generation, long captureTicks, VisionSignalContext context);
}

/// <summary>Contract 14. A predictor can request asynchronous pose samples while
/// acquiring a target. Returning null cancels outstanding work. The capture
/// worker never waits for a result or exposes input or output to a model.</summary>
public interface IVisionPosePredictor
{
    bool PoseDetectionEnabled => true;
    VisionCaptureModelSet PoseModels { get; }
    VisionPoseRequest? PoseRequest { get; }
    // Contract 18. Where to look closely between presses, for the overlay and
    // diagnostics only. The host still scans the whole frame regularly.
    VisionPoseRequest? SceneFocus => null;
}

public readonly record struct VisionPoseRequest(VisionCrop Region, long UntilTicks)
{
    // Contract 18. The plugin's own marker for the tracked player, when visible.
    // It only labels scene analysis. The host never uses it to choose a region.
    public VisionPoint? Subject { get; init; }
}
public sealed record VisionPoseSample(long SessionGeneration, long ShotToken, long CaptureTicks,
    VisionPersonPose[] People, double AnalysisMs, string Provider,
    VisionHandPose[]? Hands = null);

/// <summary>Optional timing advice for a gap on the same live source. Only the
/// host can maintain or schedule output for an existing physical attempt.</summary>
public interface IVisionCaptureGapTiming
{
    double MaximumGapMs { get; }
    long? OnCaptureGap(VisionSignalContext context);
}
