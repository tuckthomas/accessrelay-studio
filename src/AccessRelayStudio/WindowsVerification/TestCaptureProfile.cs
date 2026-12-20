using System.Text.Json;
using EliteScriptStudio.Core;

/// <summary>Game-independent recorder fixture; contains no game policy.</summary>
internal sealed class TestCaptureProfile : IVisionCaptureProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Preview fixture";
    public string CameraView => "Fixture camera";
    public string ConfigurationFingerprint => new('a', 64);
    public string AnimationProfile => "preview-fixture";
    public bool UsesSupervisionOverlay => false;
    public void Validate() { }
    public object ExportProfile() => new { Id, Name };
    public JsonElement ConfigureFeedbackTuning(VisionSettings current, bool enabled, long? generation) =>
        JsonSerializer.SerializeToElement(new { enabled, generation });
    public void ValidateCapture(VisionTrainingCaptureSettings settings) => settings.Validate();
    public IReadOnlyList<VisionEvidenceRegion> EvidenceRegions(VisionSettings settings) =>
        [new("primary", "frames.bgra", 160, 160, settings.Crop)];
}
