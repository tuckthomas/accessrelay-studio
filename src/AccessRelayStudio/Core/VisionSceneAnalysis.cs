namespace AccessRelayStudio.Core;

public enum VisionSceneRole { Unknown, Subject, Teammate, Opponent, Outside }

/// <summary>One followed person. Relevant people are drawn; the rest are kept for review.</summary>
public sealed record VisionScenePerson(int Id, VisionSceneRole Role, bool Relevant,
    [property: System.Text.Json.Serialization.JsonIgnore] VisionPersonPose Pose)
{
    public VisionCrop Bounds => Pose.Bounds;
    // Distance from the subject in subject body heights, and how fast it shrinks per second.
    public double? Separation { get; init; }
    public double? ClosingSpeed { get; init; }
}

/// <summary>Assessment is a plugin-owned summary that diagnostics save without interpreting it.</summary>
public sealed record VisionSceneView(long CaptureTicks, VisionScenePerson[] People, object? Assessment = null);

/// <summary>Pixels hold the small BGRA model input covering Region. They are empty for a shot
/// sample and are valid only during the call. Coordinates use the full frame.</summary>
public readonly ref struct VisionSceneInput(VisionPoseSample sample, VisionCrop region, int sourceWidth, int sourceHeight)
{
    public VisionPoseSample Sample { get; } = sample;
    public VisionCrop Region { get; } = region;
    public int SourceWidth { get; } = sourceWidth;
    public int SourceHeight { get; } = sourceHeight;
    public VisionPoint? Subject { get; init; }
    // Net left (-1) / right (+1) gestures since the preceding movement sample.
    public int HorizontalFlicks { get; init; }
    // Last pulse started by the controller poll during this physical hold.
    public int LastRightTriggerPulse { get; init; }
    public ReadOnlySpan<byte> Pixels { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Stride { get; init; }
    /// <summary>Contract 36. Shared detections matched to this sample's capture time, or the reason
    /// there are none. The default is Off.</summary>
    public VisionObjectRead Objects { get; init; }
}

/// <summary>Contract 18. Follows people across pose samples for the overlay and diagnostics.
/// It runs off the capture thread and its result never reaches a predictor or the controller.</summary>
public interface IVisionSceneAnalyzer
{
    VisionSceneView? Analyze(in VisionSceneInput input);
    void Reset();
}
