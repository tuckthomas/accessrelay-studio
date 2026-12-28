using System.IO;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace AccessRelayStudio.Core;

public enum VisionExecutionProvider { Cpu, Cuda }
public enum VisionPreprocessingBackend { Cpu, D3D11Cuda }

public readonly record struct VisionCrop(double Left, double Top, double Width, double Height)
{
    public void Validate()
    {
        if (!double.IsFinite(Left) || !double.IsFinite(Top) || !double.IsFinite(Width) || !double.IsFinite(Height)
            || Left < 0 || Top < 0 || Width <= 0 || Height <= 0 || Left + Width > 1 || Top + Height > 1)
            throw new InvalidDataException("Choose a nonempty player region inside the captured image.");
    }
}

public sealed record VisionSettings
{
    public static VisionSettings Default { get; } = new();
    public VisionCrop Crop { get; init; } = new(0, 0, 1, 1);
    public VisionTrainingCaptureSettings TrainingCapture { get; init; } = new();
    public StreamTelemetrySettings StreamTelemetry { get; init; } = new();
    public string ModelManifestPath { get; init; } = "";
    public string AnimationProfile { get; init; } = "Default";
    public string CameraView { get; init; } = "";
    public JsonElement? PluginAssistance { get; init; }
    public string CaptureSourceKey { get; init; } = "";
    public VisionExecutionProvider ExecutionProvider { get; init; } = VisionExecutionProvider.Cuda;
    public VisionPreprocessingBackend PreprocessingBackend { get; init; } = VisionPreprocessingBackend.Cpu;
    [JsonIgnore]
    public string PreprocessingBackendName => PreprocessingBackend switch
    {
        VisionPreprocessingBackend.Cpu => "cpu-rgb-v2",
        VisionPreprocessingBackend.D3D11Cuda => "d3d11-cuda-rgb-v2-experimental",
        _ => throw new InvalidDataException("Choose CPU or experimental D3D11/CUDA preprocessing.")
    };
    [JsonIgnore]
    public string ExecutionProviderName => ExecutionProvider switch
    {
        VisionExecutionProvider.Cpu => "CPUExecutionProvider",
        VisionExecutionProvider.Cuda => "CUDAExecutionProvider",
        _ => throw new InvalidDataException("Choose CPU or CUDA as the inference backend.")
    };
    public ControlId ShootButton { get; init; } = ControlId.X;
    public double MinimumConfidence { get; init; } = .9;
    public double MaximumUncertaintyMs { get; init; } = 5;
    public double MaximumFrameAgeMs { get; init; } = 80;
    public double EstimatedVideoDelayMs { get; init; }
    public double EstimatedInputDelayMs { get; init; }
    public double CorrectionMs { get; init; }
    // Only the runtime copy carries the active feedback value. The profile's
    // manual input stays separate from corrections saved under action keys.
    private double? ActiveFeedbackMs { get; init; }
    internal static bool ValidFeedbackCorrection(double ms) =>
        double.IsFinite(ms) && Math.Abs(ms) * System.Diagnostics.Stopwatch.Frequency / 1000 < long.MaxValue;
    // A legacy action without a key writes the manual field directly.
    // Validate that destination before staging the runtime update.
    internal static bool CanStoreCorrection(string? key, double ms) =>
        string.IsNullOrEmpty(key) ? ms is >= -1000 and <= 1000 : ValidFeedbackCorrection(ms);
    internal VisionSettings WithActiveFeedback(double ms, double? tempoMs = null)
    {
        if (!ValidFeedbackCorrection(ms))
            throw new InvalidDataException("The timing correction cannot be represented on the playback clock.");
        if (tempoMs is { } t)
        {
            Check(t, -200, 200, "Tempo correction");
            return this with { CorrectionMs = ms, ActiveFeedbackMs = ms, TempoCorrectionMs = t };
        }
        return this with { CorrectionMs = ms, ActiveFeedbackMs = ms };
    }
    public double TempoCorrectionMs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, double>? FeedbackTempoCorrections { get; init; }
    public double FeedbackTempoCorrection(string? key, bool useSaved) =>
        useSaved && !string.IsNullOrEmpty(key) && FeedbackTempoCorrections is { } saved && saved.TryGetValue(key, out var value)
            ? value : TempoCorrectionMs;
    public VisionSettings WithFeedbackTempoCorrection(string? key, double value)
    {
        Check(value, -200, 200, "Tempo correction");
        if (string.IsNullOrEmpty(key))
            return this with { TempoCorrectionMs = value };
        var saved = FeedbackTempoCorrections is { } prior ? new Dictionary<string, double>(prior) : [];
        saved[key] = value;
        return this with { FeedbackTempoCorrections = saved };
    }
    // Preserve beta.50's range-specific history when rewriting an existing profile.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, double>? PracticeTimingCorrections { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, double>? FeedbackTimingCorrections { get; init; }
    public double FeedbackCorrection(string? key, bool useSaved) =>
        useSaved && !string.IsNullOrEmpty(key) && FeedbackTimingCorrections is { } saved && saved.TryGetValue(key, out var value)
            ? value : CorrectionMs;
    public VisionSettings WithFeedbackCorrection(string? key, double value)
    {
        if (!CanStoreCorrection(key, value))
            throw new InvalidDataException("The timing correction cannot be stored for this action.");
        if (string.IsNullOrEmpty(key))
            return this with { CorrectionMs = value, ActiveFeedbackMs = null };
        var saved = FeedbackTimingCorrections is { } prior ? new Dictionary<string, double>(prior) : [];
        saved[key] = value;
        return this with { FeedbackTimingCorrections = saved };
    }
    // The stream's round trip when each action's timing was first used. A later lasting change
    // shifts the action from this level, so it must never be replaced by a newer ping.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, StreamPing>? FeedbackTimingPings { get; init; }
    public StreamPing? TimingPing(string? key) =>
        !string.IsNullOrEmpty(key) && FeedbackTimingPings is { } saved && saved.TryGetValue(key, out var ping) ? ping : null;
    // Only a verified action on a settled connection can fix the level its timing belongs to.
    internal VisionSettings RememberTimingPing(string? key, VisionActionReceipt receipt) =>
        receipt is { Outcome: VisionActionOutcome.Completed, EligibleForFeedback: true, StreamDelayChanging: false,
            StreamTelemetry.CanAdapt: true, TimingPing: { } ping } && key == receipt.ConfigurationKey ? WithTimingPing(key, ping) : this;
    public VisionSettings WithTimingPing(string? key, StreamPing ping)
    {
        ping.Validate();
        if (string.IsNullOrEmpty(key) || TimingPing(key)?.Source == ping.Source) return this;
        var saved = FeedbackTimingPings is { } prior ? new Dictionary<string, StreamPing>(prior) : [];
        saved[key] = ping;
        return this with { FeedbackTimingPings = saved };
    }
    public double MaximumLatenessMs { get; init; } = 5;
    public double MaximumShotDurationMs { get; init; } = 5000;

    public void Validate()
    {
        Crop.Validate();
        if (TrainingCapture is null) throw new InvalidDataException("Training capture settings are missing.");
        TrainingCapture.Validate();
        if (StreamTelemetry is null) throw new InvalidDataException("Stream statistics settings are missing.");
        StreamTelemetry.Validate();
        if (CaptureSourceKey is null || CaptureSourceKey.Length > 128 || CaptureSourceKey.Any(char.IsControl))
            throw new InvalidDataException("The capture source identity is invalid.");
        if (PluginAssistance is { } configuration && (configuration.ValueKind != JsonValueKind.Object || configuration.GetRawText().Length > 65536))
            throw new InvalidDataException("Add-on assistance settings must be an object of at most 64 KiB.");
        if (!Enum.IsDefined(ExecutionProvider))
            throw new InvalidDataException("Choose CPU or CUDA as the inference backend.");
        if (!Enum.IsDefined(PreprocessingBackend) || (PreprocessingBackend == VisionPreprocessingBackend.D3D11Cuda && ExecutionProvider != VisionExecutionProvider.Cuda))
            throw new InvalidDataException("Experimental GPU preprocessing requires NVIDIA CUDA inference. Select CPU preprocessing for CPU inference.");
        if (!Enum.IsDefined(ShootButton) || (uint)ShootButton > ushort.MaxValue)
            throw new InvalidDataException("Vision release requires a digital controller button.");
        if (ModelManifestPath is null || ModelManifestPath.Length > 2048 || ModelManifestPath.Any(char.IsControl))
            throw new InvalidDataException("The model manifest path is invalid.");
        if (string.IsNullOrWhiteSpace(AnimationProfile) || AnimationProfile.Length > 80 || AnimationProfile.Any(char.IsControl))
            throw new InvalidDataException("Choose an animation profile of up to 80 characters.");
        if (CameraView is null || CameraView.Length > 80 || CameraView.Any(char.IsControl))
            throw new InvalidDataException("Choose a camera configuration of up to 80 readable characters.");
        Check(MinimumConfidence, 0, 1, "Confidence");
        Check(MaximumUncertaintyMs, 0, 1000, "Uncertainty");
        Check(MaximumFrameAgeMs, 1, 1000, "Frame age");
        Check(EstimatedVideoDelayMs, 0, 1000, "Estimated video delay");
        Check(EstimatedInputDelayMs, 0, 1000, "Estimated input delay");
        if (CorrectionMs != ActiveFeedbackMs) Check(CorrectionMs, -1000, 1000, "Timing correction");
        Check(TempoCorrectionMs, -200, 200, "Tempo correction");
        if (FeedbackTempoCorrections?.Any(p => p.Key.Length is 0 or > 128 || p.Key.Any(char.IsControl)
            || !double.IsFinite(p.Value) || p.Value is < -200 or > 200) == true)
            throw new InvalidDataException("The saved feedback tempo corrections are invalid.");
        if (FeedbackTimingCorrections?.Any(p => p.Key.Length is 0 or > 128 || p.Key.Any(char.IsControl)
            || !ValidFeedbackCorrection(p.Value)) == true)
            throw new InvalidDataException("The saved feedback timing corrections are invalid.");
        if (FeedbackTimingPings?.Any(p => p.Key.Length is 0 or > 128 || p.Key.Any(char.IsControl) || p.Value is null) == true)
            throw new InvalidDataException("The saved stream pings are invalid.");
        foreach (var ping in FeedbackTimingPings?.Values ?? Enumerable.Empty<StreamPing>()) ping.Validate();
        // Opaque legacy plugin history is retained for profile round trips.
        if (PracticeTimingCorrections?.Any(p => p.Key.Length is 0 or > 128 || p.Key.Any(char.IsControl)
            || !double.IsFinite(p.Value) || Math.Abs(p.Value) > 1000) == true)
            throw new InvalidDataException("The saved practice timing corrections are invalid.");
        Check(MaximumLatenessMs, 0, 100, "Deadline lateness");
        Check(MaximumShotDurationMs, 1, 10000, "Action duration");
    }

    private static void Check(double value, double minimum, double maximum, string name)
    {
        if (!double.IsFinite(value) || value < minimum || value > maximum)
            throw new InvalidDataException($"{name} must be between {minimum} and {maximum}.");
    }
}
