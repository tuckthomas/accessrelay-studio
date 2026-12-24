using System.Text.Json;

namespace AccessRelayStudio.Core;

public enum VisionActionKind { ButtonRelease, RightStickStroke }
public enum StickDirection { LeftUp, LeftDown, LeftLeft, LeftRight, RightUp, RightDown, RightLeft, RightRight }
public enum VisionStrokeCurve { Linear = 0, Smoothstep = 1, CubicEaseInOut = 2, CubicBezier = 3, Smootherstep = 4 }
public enum VisionJitterDistribution { Gaussian = 0, Uniform = 1 }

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
            || !double.IsFinite(ContextualDrift) || ContextualDrift is < 0 or > 1.0)
            throw new InvalidDataException("The add-on's stroke variation settings are invalid.");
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
    public StickDirection? TriggerDirection { get; init; }
    public bool ContinueAfterTriggerRelease { get; init; }
    public bool AdaptStreamDelay { get; init; }
    public bool HasAssignedTrigger => TriggerControl.HasValue || TriggerDirection.HasValue || TriggerPaddle != PaddleButtons.None;
    internal PaddleButtons ReservedPaddles => TriggerPaddle | (PaddleButtons)(((uint)(TriggerControl ?? 0) >> 18) & 15);

    public bool IsTriggerHeld(ControllerState state, PaddleButtons paddles)
    {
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
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(Curve)
            || (TriggerPaddle & ~SupportedPaddles) != 0 || (HasAssignedTrigger && Kind != VisionActionKind.RightStickStroke)
            || (TriggerControl is { } control && !Enum.IsDefined(control))
            || (TriggerDirection is { } direction && !Enum.IsDefined(direction))
            || (TriggerControl.HasValue && TriggerDirection.HasValue)
            || (ContinueAfterTriggerRelease && Kind == VisionActionKind.RightStickStroke && !HasAssignedTrigger)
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

    public static double EvaluateCurve(VisionStrokeCurve curve, double t, double bezierP1X = 0.42, double bezierP2X = 0.22)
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
            VisionStrokeCurve.CubicBezier => EvalCubicBezier(u, bezierP1X, bezierP2X),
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

    public static double InvertCurve(VisionStrokeCurve curve, double y, double bezierP1X = 0.42, double bezierP2X = 0.22)
    {
        double target = Math.Clamp(y, 0, 1);
        if (curve == VisionStrokeCurve.Linear || target is 0 or 1) return target;
        double lo = 0, hi = 1;
        for (int i = 0; i < 28; i++)
        {
            double mid = (lo + hi) * 0.5;
            if (EvaluateCurve(curve, mid, bezierP1X, bezierP2X) < target) lo = mid;
            else hi = mid;
        }
        return (lo + hi) * 0.5;
    }

    private static double EvalCubicBezier(double t, double p1x, double p2x)
    {
        // Parametric cubic Bezier from (0,0) -> (p1x, 0) -> (p2x, 1) -> (1,1).
        double c1x = Math.Clamp(p1x, 0.01, 0.99);
        double c2x = Math.Clamp(p2x, 0.01, 0.99);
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
        return 3 * (1 - s) * s * s + s * s * s;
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
    public double CorrectionMs { get; init; }
    public double TempoCorrectionMs { get; init; }
    public double AppliedTimingJitterMs { get; init; }
    public double AppliedTempoJitterMs { get; init; }
    public double AppliedAxisDrift { get; init; }
    public VisionStrokeCurve AppliedCurve { get; init; }
    public double AppliedContextLoad { get; init; }
    public bool IsJitterOutlier { get; init; }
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
    public PaddleButtons HeldPaddles { get; init; }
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
