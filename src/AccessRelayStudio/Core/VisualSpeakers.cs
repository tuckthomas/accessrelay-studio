namespace AccessRelayStudio.Core;

/// <summary>Optional hints read by Studio's local caption worker. Implementations return an
/// immutable roster snapshot and never receive captured pixels, voiceprints or speech.</summary>
public interface IVisualSpeakerProvider
{
    VisionCrop SpeakerRegion { get; }
    IReadOnlyList<string> SpeakerRoster => Array.Empty<string>();
}

public sealed record VisualSpeakerSnapshot(long CaptureTicks, string[] ActiveSpeakers, string SourceKind, double Confidence);
