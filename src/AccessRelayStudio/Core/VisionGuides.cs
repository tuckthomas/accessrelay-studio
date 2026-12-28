namespace AccessRelayStudio.Core;

// Contract 31. Coordinates are fractions of the original capture. Providers
// publish an immutable snapshot and never draw into the capture buffer.
public enum VisionGuideInk { Primary, Secondary, Accent }

public sealed record VisionGuidePath(VisionGuideInk Ink, VisionPoint[] Points,
    bool Estimated = false, bool Fill = false);

public sealed record VisionGuideFrame(int Width, int Height, long CaptureTicks, VisionGuidePath[] Paths);

public interface IVisionGuideProvider
{
    IReadOnlyList<VisionPlayerControl> GuideControls { get; }
    VisionGuideFrame? MeasureGuides(ReadOnlySpan<byte> pixels, int width, int height, int stride, long captureTicks);
}

public interface IVisionGuideSession
{
    VisionGuideFrame? Guides { get; }
}
