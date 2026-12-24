using System.Text.Json;

namespace AccessRelayStudio.Core;

/// <summary>One session per active predictor. Only the host owns capture, inference and controller output.</summary>
public interface IVisionFeedbackSession
{
    bool Enabled { get; }
    TimeSpan ReadWindow { get; }
    VisionCrop SearchRegion(TimeSpan? elapsed);
    FeedbackObservation Observe(VisionCrop crop, VisionTextRegion[] regions, long captureTicks, long lastClearTicks);
    FeedbackDecision Evaluate(FeedbackContext context);
    // A plugin may update a shot group without changing the controller's shared
    // timing. Called under the feedback lock for a durable group-only decision.
    JsonElement? CaptureTimingSettings(FeedbackContext context) => null;
    // Serialized with Evaluate, only after the new preference was saved.
    void FeedbackTuningChanged(VisionSettings settings) { }
    // Contract 19. The player asked to correct timing from the last shot. The
    // host passes that shot again, after Evaluate, with the correction now in
    // use. Return null when the plugin cannot review a shot.
    FeedbackDecision? ReviewLast(FeedbackContext context) => null;
    // Evaluate an unassisted physical stick stroke against the recognized feedback banner.
    StrokeFeedbackVerdict? EvaluateCapturedStroke(object result) => null;
}

public sealed record StrokeFeedbackVerdict(bool Accepted, string Label);

public sealed record FeedbackObservation(long StartedAt, object? Result, VisionTextRegion? Heading = null);

public sealed record FeedbackContext(VisionActionReceipt Receipt, object? Result, long CaptureTicks,
    double ProcessingMs, string? Disposition, VisionSettings Settings, double CurrentCorrectionMs,
    bool Current, bool AssignedTrigger, Guid? ProfileId, string? ProfileName)
{
    public bool CanAdjust(double proposed) =>
        Current && AssignedTrigger && Result is not null && Disposition is null
        && Receipt.Id > 0 && Receipt.ShotToken > 0 && !string.IsNullOrWhiteSpace(Receipt.RunId)
        && CaptureTicks >= Receipt.CompletedTimestamp && Receipt.CompletedTimestamp > 0
        && Receipt.Outcome == VisionActionOutcome.Completed && Receipt.EligibleForFeedback
        && Receipt.StreamTelemetry?.CanAdapt == true && !Receipt.StreamDelayChanging && Receipt.CorrectionMs == CurrentCorrectionMs
        && Receipt.TempoCorrectionMs == Settings.TempoCorrectionMs
        && VisionSettings.CanStoreCorrection(Receipt.ConfigurationKey, proposed);
    public bool CanAdjustTempo(double proposedTempo) =>
        Current && AssignedTrigger && Result is not null && Disposition is null
        && Receipt.Id > 0 && Receipt.ShotToken > 0 && !string.IsNullOrWhiteSpace(Receipt.RunId)
        && CaptureTicks >= Receipt.CompletedTimestamp && Receipt.CompletedTimestamp > 0
        && Receipt.Outcome == VisionActionOutcome.Completed && Receipt.EligibleForFeedback
        && Receipt.StreamTelemetry?.CanAdapt == true && !Receipt.StreamDelayChanging && Receipt.CorrectionMs == CurrentCorrectionMs
        && Receipt.TempoCorrectionMs == Settings.TempoCorrectionMs
        && double.IsFinite(proposedTempo) && proposedTempo is >= -200 and <= 200;
}

/// <summary>Propose an adjustment. The host validates the receipt and commits it at a safe boundary.
/// Describe receives the value actually applied and the final status, including any storage failure.</summary>
public sealed record FeedbackDecision(double? ProposedCorrectionMs, string Message, Func<double, string, object> Describe)
{
    // Existing policies retain their save-on-accept behavior. Contract 13
    // policies may stage a value and later confirm that same value for storage.
    public bool SessionOnly { get; init; }
    public double? ProposedTempoCorrectionMs { get; init; }
    // Contract 17. Called once after the controller accepts a durable
    // correction, before storage. Return any accompanying group settings
    // for the same atomic write. Rejected proposals never invoke this.
    public Func<JsonElement?>? AcceptTimingSettings { get; init; }
    // Contract 20. Called once after Describe, with the same value and status.
    // Return a short message for the player, or null to show nothing. The
    // plugin owns which results its user wants to see. Never called for a review.
    public Func<double, string, string?>? Notify { get; init; }
}

/// <summary>Periodic idle check that lets an add-on report a changed player control (e.g. venue or mode).</summary>
public sealed record VisionEnvironmentUpdate(string ControlId, string OptionId, int RequiredConfirmations = 2);

public interface IVisionEnvironmentMonitor
{
    VisionCrop SearchRegion { get; }
    TimeSpan CheckInterval { get; }
    bool UsesTextRecognition => true;
    VisionEnvironmentUpdate? Observe(VisionCrop crop, ReadOnlySpan<byte> pixels, int width, int height,
        int stride, VisionTextRegion[]? text, StreamTelemetryAssessment? telemetry);
}

/// <summary>Installed policies can tune a bound replay. They cannot arm, inject input, or save a profile.</summary>
public interface IReplayPractice
{
    bool Accepts(LuaControllerScript script);
    RecordedInputTraining Describe(LuaControllerScript script);
    PracticeAdjustment Adjust(LuaControllerScript script, JsonElement feedback);
    int RequiredConfirmations { get; }
    int DelayMs { get; }
    PracticeInput? Preparation { get; }
}

public sealed record PracticeAdjustment(LuaControllerScript Script, bool Confirmed, string Message);
public sealed record PracticeInput(ControlId Control, int DurationMs);
