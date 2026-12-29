namespace AccessRelayStudio.Core;

public readonly record struct VisionPoint(double X, double Y);
public readonly record struct VisionKeypoint(double X, double Y, double Confidence, double Z = 0);
public sealed record VisionBallObservation(double CenterX, double CenterY, double Radius, double Confidence,
    double? PalmDistance, double? FingertipDistance);
public sealed record VisionHandPose(string Side, VisionCrop Crop, double Score, double Handedness,
    VisionKeypoint[] Keypoints, double AnalysisMs = 0, VisionBallObservation? Ball = null);
public sealed record VisionPersonPose(VisionCrop Bounds, double Confidence, VisionKeypoint[] Keypoints);
public sealed record VisionTextRegion(string Text, double Confidence, VisionCrop Bounds);
public sealed record VisionCaptureModelSet(string Id, string PoseSha256, string TextDetectorSha256, string TextRecognizerSha256,
    string? HandSha256 = null);
/// <summary>Pinned shared body-pose contract owned by Studio's ONNX pose decoder.</summary>
public static class VisionSharedModels
{
    public const string BodyPoseName = "RTMO-t body7";
    public const int BodyPoseInputSize = 416;
    public const int BodyPoseKeypoints = 17;
    public const long BodyPoseBytes = 27_342_008;
    public const string BodyPoseSha256 = "20aad6e2e42359cac1c5b4a0b2da00e29bfe91a72a782fdcf287d273a04c1b24";
    public static readonly VisionCaptureModelSet BodyPose = new("shared-pose", BodyPoseSha256, "", "");
}
public interface IVisionAnalysisModels : IDisposable
{
    string ExecutionProvider { get; }
    VisionPersonPose[] DetectPeople(ReadOnlySpan<byte> bgra, int width, int height, int stride, VisionCrop? searchRegion = null);
    VisionTextRegion[] ReadText(ReadOnlySpan<byte> bgra, int width, int height, int stride);
    void RequestStop();
}
public sealed record VisionPlayerIdentity(string ExpectedTag, string ObservedTag, bool CaseSensitive, double Confidence, long VerifiedSequence, string RecognizedLine = "");
public sealed record VisionRegionObservation(long Sequence, bool Valid, VisionCrop Player, VisionCrop? Meter,
    VisionPoint[] Court, double Confidence, string Message,
    VisionPlayerIdentity? Identity = null, VisionKeypoint[]? Keypoints = null, VisionCrop? Feedback = null,
    bool MeterDetected = false, double CourtConfidence = 0, bool AcquisitionComplete = false, VisionCrop? BodyBounds = null, string CaptureBackend = "",
    VisionTextRegion[]? TextRegions = null, VisionPersonPose[]? DetectedPeople = null);

/// <summary>The game adapter resolves regions; the host owns the frame lease and capture lifecycle.</summary>
public interface IVisionRegionTracker : IDisposable
{
    VisionRegionObservation Track(ReadOnlySpan<byte> bgra, int width, int height, int stride, long sequence, long generation, long captureTicks = 0);
    void RequestStop() { }
    void IDisposable.Dispose() { }
}
