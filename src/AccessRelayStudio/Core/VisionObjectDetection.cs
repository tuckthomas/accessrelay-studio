using System.Collections.Immutable;

namespace AccessRelayStudio.Core;

/// <summary>How one add-on uses the shared detector. The host owns the choice, so switching
/// back never depends on an add-on's own state.</summary>
public enum VisionObjectMode
{
    /// <summary>Never read the detector. This is the default until a model passes its evidence checks.</summary>
    Heuristics,
    /// <summary>Compare results for diagnostics. They must not change an action or a decision.</summary>
    Compare,
    /// <summary>Use an observed result. Use the add-on's own fallback for every other state.</summary>
    Auto
}

/// <summary>Only <see cref="Current"/> is an observation, including one with no objects.
/// Every other state means that the model said nothing about the requested moment.</summary>
public enum VisionObjectState { Off, Missing, Loading, Late, Failed, Current }

/// <summary>One labeled box in normalized full-frame coordinates. The model's manifest names the classes.</summary>
public readonly record struct VisionObject(int ClassId, string Label, double Confidence, VisionCrop Bounds);

/// <summary>The immutable result of one admitted frame. Every subscriber receives the same instance.</summary>
public sealed record VisionObjectDetections(string ModelId, long CaptureTicks, long SourceGeneration,
    long FrameSequence, ImmutableArray<VisionObject> Objects)
{
    public long CompletedTicks { get; init; }
    public double ProcessingMs { get; init; }
}

/// <summary>A result matched to one capture time. Two reads can return the same detections.
/// Compare <see cref="VisionObjectDetections.FrameSequence"/> before counting one as new evidence.</summary>
public readonly record struct VisionObjectRead(VisionObjectState State, VisionObjectMode Mode = VisionObjectMode.Heuristics,
    VisionObjectDetections? Detections = null)
{
    /// <summary>The model examined this moment. It may have found nothing.</summary>
    public bool Observed => State == VisionObjectState.Current && Detections is not null;
    /// <summary>The add-on may act on this result.</summary>
    public bool Drives => Observed && Mode == VisionObjectMode.Auto;
}

/// <summary>Contract 36. Implement on the object a game factory returns to subscribe to the detector
/// shared by every add-on for the same title. The host attaches results to VisionSceneInput.Objects.</summary>
public interface IVisionObjectConsumer
{
    /// <summary>Class labels this add-on understands. The host selects a model that supplies the first one.</summary>
    IReadOnlyList<string> ObjectClasses { get; }
    /// <summary>Shadow compare totals since the add-on loaded, or null before the first comparison.
    /// The host reads this from its interface thread.</summary>
    VisionObjectComparison? Comparison => null;
}

/// <summary>How often the detector and the add-on's own detection gave the same answer.
/// It measures agreement, not accuracy. Either side can be the wrong one.</summary>
public sealed record VisionObjectComparison(long Compared, long Agreed, long DetectorOnly, long FallbackOnly);

internal readonly record struct PoseSignalSource(string PluginId, IControllerPoseSignal Signal);

/// <summary>Reads the newest result near a capture time. A read never waits for inference.</summary>
internal interface IVisionObjectDetector
{
    VisionObjectRead Read(string? consumer, long captureTicks, long sourceGeneration);
}
