using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal enum EngineVisionMode { Live, Acquisition, Calibration, CaptureOnly }

internal sealed record EngineVisionPlan(EngineVisionMode Mode = EngineVisionMode.Live,
    string? PrimaryId = null, string? MovementId = null, string? Root = null,
    VisionCaptureModelSet? Models = null, RtmoPolicy? Pose = null,
    VisionObjectPolicy? Objects = null, bool Overlay = false, bool Text = false,
    bool EnablePose = true, bool TrackPlayer = false, bool Feedback = false,
    Action<EngineHistory>? OnHistory = null, VisionCaptureModelSet? FeedbackModels = null,
    string? FeedbackRoot = null, InstalledGamePlugins? Installed = null, EngineMovement? Movement = null, string? RunId = null,
    IVisionGuideProvider? Guides = null);

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_engine_stage_model_v1(ulong id, ulong generation, in byte config, nuint length);
}

internal sealed partial class RustEngineSession
{
    private static readonly JsonSerializerOptions ModelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static double[] Region(VisionCrop crop)
    {
        crop.Validate();
        return [crop.Left, crop.Top, crop.Width, crop.Height];
    }

    // Keep a read-only share through session creation. No model name, metadata,
    // hash or file access is required while delivering frames to the engine.
    private void Stage(ulong id, CancellationToken stop, string kind, string path, string hash,
        VisionExecutionProvider provider, long limit = 128 * 1024 * 1024, long? expected = null,
        int? size = null, object? temporal = null, object? objects = null)
    {
        stop.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(path), ".onnx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected an ONNX model.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length <= 0 || stream.Length > limit || (expected.HasValue && expected.Value != stream.Length))
            throw new InvalidDataException("Unexpected model size.");
        if (!string.Equals(hash, Convert.ToHexStringLower(SHA256.HashData(stream)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The installed model does not match its manifest.");
        bool cuda = provider == VisionExecutionProvider.Cuda;
        if (cuda) VisionModel.PrepareLocalCudaRuntime();
        stop.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { kind, path, cuda, size, temporal, objects }, ModelJson);
        ThrowIfFailed(ar_engine_stage_model_v1(id, _generation, in bytes[0], (nuint)bytes.Length), nameof(ar_engine_stage_model_v1));
        stop.ThrowIfCancellationRequested();
    }

    private void StageTemporal(ulong id, CancellationToken stop)
    {
        var settings = _settings.Vision;
        string path = settings.ModelManifestPath;
        var (manifest, _) = VisionModelManifest.Read(path);
        if (settings.CameraView.Length != 0 && settings.CameraView != manifest.CameraConfiguration)
            throw new InvalidDataException("The temporal model does not match this camera view.");
        string blocker = manifest.CheckArmingEvidence(path, settings, out var report);
        int[]? validated = blocker.Length == 0 && report is not null ? [report.CaptureWidth, report.CaptureHeight] : null;
        Stage(id, stop, "temporal", VisionModelManifest.ResolveChildFile(path, manifest.ModelFile), manifest.ModelSha256,
            settings.ExecutionProvider, 1_073_741_824, temporal: new
            {
                manifest.InputName, manifest.OutputName, manifest.InputWidth, manifest.InputHeight, manifest.HistoryLength,
                manifest.HistoryIntervalMs, manifest.MaximumPredictionHorizonMs, manifest.RgbMean, manifest.RgbStandardDeviation,
                settings.MinimumConfidence, settings.MaximumFrameAgeMs, crop = Region(settings.Crop), validated,
                gpu = settings.PreprocessingBackend == VisionPreprocessingBackend.D3D11Cuda
            });
    }

    private void StagePose(ulong id, CancellationToken stop, string kind, VisionCaptureModelSet set, string root, RtmoPlan? plan)
    {
        RtmoModel[] candidates = set.PoseSha256 == RtmoModel.Tiny.Hash && plan is not null ? plan.Candidates : [RtmoModel.Tiny];
        for (int i = 0; i < candidates.Length; i++)
        {
            try
            {
                var model = candidates[i];
                if (model == RtmoModel.Tiny)
                    Stage(id, stop, kind, SharedPoseStore.ForInference(root, set.PoseSha256), set.PoseSha256,
                        _settings.Vision.ExecutionProvider, size: model.Size);
                else
                {
                    var selected = RtmoModel.Require(model.Id);
                    var library = plan!.Library;
                    var file = library.PathFor(selected);
                    GamePackDefinition.RejectLinks(library.Root, file);
                    Stage(id, stop, kind, file, selected.Hash, _settings.Vision.ExecutionProvider, selected.Bytes, selected.Bytes, selected.Size);
                }
                return;
            }
            catch (Exception error) when (i + 1 < candidates.Length && error is not OperationCanceledException)
            {
                Trace.TraceWarning("Experimental pose candidate {0} unavailable ({1}).", candidates[i].Id, error.GetType().Name);
            }
        }
        throw new InvalidOperationException("No pose candidates are installed.");
    }

    private void StageObjects(ulong id, CancellationToken stop, EngineVisionPlan plan)
    {
        if (plan.Objects is not { } policy) return;
        var primary = policy.Mode(plan.PrimaryId);
        var movement = policy.Mode(plan.MovementId);
        var a = primary == VisionObjectMode.Heuristics ? null : policy.Plan(plan.PrimaryId);
        var b = movement == VisionObjectMode.Heuristics ? null : policy.Plan(plan.MovementId);
        if (a is null && b is null) return;
        if (a is not null && b is not null && !a.Equals(b))
            throw new InvalidOperationException("The selected add-ons require different object models for this title.");
        var detector = (a ?? b)!;
        var manifest = detector.Manifest;
        manifest.Validate();
        var input = manifest.Input!;
        var output = manifest.Output!;
        int[] modes = [a is null ? 0 : (int)primary, b is null ? 0 : (int)movement];
        var contract = new
        {
            manifest.ModelId, manifest.Classes, input.Width, input.Height, input.Frames, input.SpacingMs, input.ToleranceMs,
            input.Scale, mean = input.Mean ?? [0d, 0, 0], deviation = input.Deviation ?? [1d, 1, 1], input.Color, input.Padding,
            region = Region(input.Region ?? new(0, 0, 1, 1)), output.Layout, output.ScoreThreshold, output.IouThreshold,
            output.MaximumObjects, output.Suppress, manifest.IntervalMs, manifest.MaximumSkewMs, manifest.MaximumAgeMs, modes
        };
        void Load(VisionObjectWeights weights, bool half, VisionExecutionProvider provider)
        {
            var asset = weights.Asset(half);
            var file = SharedPoseStore.FilePath(detector.Root, asset);
            GamePackDefinition.RejectLinks(detector.Root, file);
            Stage(id, stop, "objects", file, weights.Sha256, provider, expected: weights.Bytes, objects: contract);
        }
        bool cpu = detector.CpuP95Ms is double elapsed && elapsed > 0 && elapsed <= manifest.CpuBudgetMs && manifest.Fp32 is not null;
        if (detector.Provider == VisionExecutionProvider.Cuda)
        {
            try
            {
                Load(manifest.Fp16 ?? manifest.Fp32!, manifest.Fp16 is not null, VisionExecutionProvider.Cuda);
                return;
            }
            catch (Exception error) when (cpu && error is not OperationCanceledException)
            {
                Trace.TraceWarning("Object detection switched to measured CPU weights ({0}).", error.GetType().Name);
            }
        }
        if (!cpu) throw new InvalidOperationException("Object detection needs a current CPU result within the title budget.");
        Load(manifest.Fp32!, false, VisionExecutionProvider.Cpu);
    }

    private void StageAnalysis(ulong id, CancellationToken stop, EngineVisionPlan plan,
        IVisionCaptureProfile? profile, IVisionLivePredictor? descriptor, bool tracking)
    {
        var body = descriptor as IVisionPosePredictor;
        bool detect = body?.PoseDetectionEnabled ?? plan.EnablePose;
        var models = body?.PoseModels ?? plan.Models ?? profile?.PoseModels ?? plan.FeedbackModels;
        bool useBody = models is not null && (detect || plan.MovementId is not null || tracking);
        if (models is null)
        {
            if (plan.Feedback || plan.Text || plan.MovementId is not null) throw new InvalidOperationException("Missing capture model set.");
            return;
        }
        if (models.Id.Length == 0 || models.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new InvalidDataException("Invalid capture model set.");
        var root = Path.GetFullPath(plan.Root ?? Path.Combine(AppContext.BaseDirectory, "CaptureModels", models.Id));
        var provider = _settings.Vision.ExecutionProvider;
        if (useBody)
        {
            var routes = plan.Pose?.Routes(plan.PrimaryId, plan.MovementId, detect) ?? default;
            StagePose(id, stop, "pose", models, root, routes.Primary);
            if (!tracking && routes.Movement is not null)
                StagePose(id, stop, "movement", VisionSharedModels.BodyPose, root, routes.Movement);
            string hand = Path.Combine(root, "hand.onnx");
            if (!tracking && !string.IsNullOrWhiteSpace(models.HandSha256) && File.Exists(hand))
            {
                try { Stage(id, stop, "hand", hand, models.HandSha256, provider); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Trace.TraceWarning("Optional hand landmarks unavailable ({0}).", error.GetType().Name);
                }
            }
            if (!tracking && profile is INativeLiveProfile scene)
                Bind(id, scene, 4);
        }
        if (plan.Feedback || plan.Text || tracking && !string.IsNullOrWhiteSpace(models.TextDetectorSha256))
        {
            var text = plan.FeedbackModels ?? models;
            var textRoot = Path.GetFullPath(plan.FeedbackRoot ?? root);
            var textProvider = plan.Feedback ? VisionExecutionProvider.Cpu : provider;
            Stage(id, stop, "detector", Path.Combine(textRoot, "text-det.onnx"), text.TextDetectorSha256, textProvider);
            Stage(id, stop, "recognizer", Path.Combine(textRoot, "text-rec.onnx"), text.TextRecognizerSha256, textProvider);
        }
        if (!tracking && useBody)
        {
            StageObjects(id, stop, plan);
            StagePolicies(id, stop, plan, profile is INativeLiveProfile);
        }
    }
}
