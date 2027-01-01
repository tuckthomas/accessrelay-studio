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
    IVisionGuideProvider? Guides = null, bool ObservePredictor = false);

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_engine_stage_model_v1(ulong id, ulong generation, in byte config, nuint length);
    [LibraryImport(Library)]
    internal static partial int ar_engine_load_auxiliary_v1(ulong id, ulong generation, ulong lease, in byte config, nuint length);
    [LibraryImport(Library)]
    internal static partial int ar_engine_analysis_v1(ulong id, ulong generation, ulong lease, uint enabled, in byte modes, nuint length);
}

internal sealed partial class RustEngineSession
{
    private static readonly JsonSerializerOptions ModelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static double[] Region(VisionCrop crop)
    {
        crop.Validate();
        return [crop.Left, crop.Top, crop.Width, crop.Height];
    }

    private sealed record Alternative(string Path, long Bytes, string Hash, int Size = 0, int Rank = 0);

    private sealed class CandidateFiles : IDisposable
    {
        private readonly List<FileStream> _opened = new();

        public void Verify(string path, string hash, long limit, long? expected)
        {
            if (!string.Equals(Path.GetExtension(path), ".onnx", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Expected an ONNX model.");
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            _opened.Add(stream);
            if (stream.Length <= 0 || stream.Length > limit || (expected.HasValue && expected.Value != stream.Length))
                throw new InvalidDataException("Unexpected model size.");
            if (!string.Equals(hash, Convert.ToHexStringLower(SHA256.HashData(stream)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The installed model does not match its manifest.");
        }

        public void Dispose()
        {
            foreach (var stream in _opened) stream.Dispose();
        }
    }

    // Keep a read-only share through session creation. No model name, metadata,
    // hash or file access is required while delivering frames to the engine.
    private void Stage(ulong id, CancellationToken stop, string kind, string path, string hash,
        VisionExecutionProvider provider, long limit = 128 * 1024 * 1024, long? expected = null,
        int? size = null, object? temporal = null, object? objects = null, ulong liveLease = 0,
        Alternative[]? alternatives = null, int budgetMs = 0)
    {
        stop.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        using var handles = new CandidateFiles();
        handles.Verify(path, hash, limit, expected);
        var backups = new List<object>(3);
        foreach (var item in alternatives ?? [])
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                var candidate = Path.GetFullPath(item.Path);
                handles.Verify(candidate, item.Hash, item.Bytes, item.Bytes);
                backups.Add(new { path = candidate, item.Size, item.Rank });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Trace.TraceWarning("An optional model fallback is unavailable ({0}).", error.GetType().Name);
            }
        }
        bool cuda = provider == VisionExecutionProvider.Cuda;
        if (cuda) VisionModel.PrepareLocalCudaRuntime();
        stop.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { kind, path, cuda, size, temporal, objects, budgetMs, backups }, ModelJson);
        if (liveLease == 0)
            ThrowIfFailed(ar_engine_stage_model_v1(id, _generation, in bytes[0], (nuint)bytes.Length), nameof(ar_engine_stage_model_v1));
        else
            ThrowIfFailed(ar_engine_load_auxiliary_v1(id, _generation, liveLease, in bytes[0], (nuint)bytes.Length),
                nameof(ar_engine_load_auxiliary_v1));
        stop.ThrowIfCancellationRequested();
    }

    private string StageTemporal(ulong id, CancellationToken stop)
    {
        var settings = _settings.Vision;
        string path = settings.ModelManifestPath;
        var (manifest, hash) = VisionModelManifest.Read(path);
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
        return hash;
    }

    private string StagePose(ulong id, CancellationToken stop, string kind, VisionCaptureModelSet set, string root, RtmoPlan? plan, ulong lease = 0)
    {
        RtmoModel[] candidates = set.PoseSha256 == RtmoModel.Tiny.Hash && plan is not null ? plan.Candidates : [RtmoModel.Tiny];
        Alternative FileFor(RtmoModel model)
        {
            if (model == RtmoModel.Tiny)
                return new(SharedPoseStore.ForInference(root, set.PoseSha256), model.Bytes, set.PoseSha256, model.Size, 1);
            var selected = RtmoModel.Require(model.Id);
            var library = plan!.Library;
            var file = library.PathFor(selected);
            GamePackDefinition.RejectLinks(library.Root, file);
            return new(file, selected.Bytes, selected.Hash, selected.Size, Array.IndexOf(RtmoModel.All, selected) + 1);
        }

        for (int i = 0; i < candidates.Length; i++)
        {
            try
            {
                var model = candidates[i];
                var asset = FileFor(model);
                List<Alternative> fallbacks = [];
                for (int j = i + 1; j < candidates.Length; j++)
                {
                    try { fallbacks.Add(FileFor(candidates[j])); }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        Trace.TraceWarning("An optional pose candidate is unavailable ({0}).", error.GetType().Name);
                    }
                }
                bool custom = model == RtmoModel.Tiny && asset.Hash != model.Hash;
                Stage(id, stop, kind, asset.Path, asset.Hash, _settings.Vision.ExecutionProvider,
                    custom ? 128 * 1024 * 1024 : asset.Bytes, custom ? null : asset.Bytes,
                    size: asset.Size, liveLease: lease, alternatives: [.. fallbacks],
                    budgetMs: plan is { Automatic: true } ? plan.Game.IntervalMs : 0);
                return model.Id;
            }
            catch (Exception error) when (i + 1 < candidates.Length && error is not OperationCanceledException)
            {
                Trace.TraceWarning("Experimental pose candidate {0} unavailable ({1}).", candidates[i].Id, error.GetType().Name);
            }
        }
        throw new InvalidOperationException("No pose candidates are installed.");
    }

    private void StageObjects(ulong id, CancellationToken stop, VisionObjectPlan detector, byte[] choices, ulong lease, ulong metricsId)
    {
        var manifest = detector.Manifest;
        manifest.Validate();
        var input = manifest.Input!;
        var output = manifest.Output!;
        int[] modes = Array.ConvertAll(choices, mode => (int)mode);
        var contract = new
        {
            manifest.ModelId, manifest.Classes, input.Width, input.Height, input.Frames, input.SpacingMs, input.ToleranceMs,
            input.Scale, mean = input.Mean ?? [0d, 0, 0], deviation = input.Deviation ?? [1d, 1, 1], input.Color, input.Padding,
            region = Region(input.Region ?? new(0, 0, 1, 1)), output.Layout, output.ScoreThreshold, output.IouThreshold,
            output.MaximumObjects, output.Suppress, manifest.IntervalMs, manifest.MaximumSkewMs, manifest.MaximumAgeMs, modes, metricsId
        };
        void Load(VisionObjectWeights weights, bool half, VisionExecutionProvider provider, VisionObjectWeights? backup = null)
        {
            var asset = weights.Asset(half);
            var file = SharedPoseStore.FilePath(detector.Root, asset);
            GamePackDefinition.RejectLinks(detector.Root, file);
            Alternative[]? alternatives = null;
            if (backup != null)
            {
                var fallback = SharedPoseStore.FilePath(detector.Root, backup.Asset(false));
                GamePackDefinition.RejectLinks(detector.Root, fallback);
                alternatives = [new(fallback, backup.Bytes, backup.Sha256)];
            }
            Stage(id, stop, "objects", file, weights.Sha256, provider, expected: weights.Bytes, objects: contract,
                liveLease: lease, alternatives: alternatives);
        }
        bool cpu = detector.CpuP95Ms is double elapsed && elapsed > 0 && elapsed <= manifest.CpuBudgetMs && manifest.Fp32 is not null;
        if (detector.Provider == VisionExecutionProvider.Cuda)
        {
            try
            {
                Load(manifest.Fp16 ?? manifest.Fp32!, manifest.Fp16 is not null, VisionExecutionProvider.Cuda, cpu ? manifest.Fp32 : null);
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

    private void StageHand(ulong id, CancellationToken stop, VisionCaptureModelSet set, string root, ulong lease)
    {
        string hand = Path.Combine(root, "hand.onnx");
        if (string.IsNullOrWhiteSpace(set.HandSha256) || !File.Exists(hand)) return;
        try { Stage(id, stop, "hand", hand, set.HandSha256, _settings.Vision.ExecutionProvider, liveLease: lease); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Trace.TraceWarning("Optional hand landmarks unavailable ({0}).", error.GetType().Name);
        }
    }

    private void StageAnalysis(ulong id, CancellationToken stop, EngineVisionPlan plan,
        IVisionCaptureProfile? profile, IVisionLivePredictor? descriptor, bool tracking, ref CaptureOptions options)
    {
        _modelSelection = null;
        var body = descriptor as IVisionPosePredictor;
        bool detect = plan.EnablePose;
        var models = body?.PoseModels ?? plan.Models ?? profile?.PoseModels ?? plan.FeedbackModels;
        if (models is null)
        {
            if (plan.Feedback || plan.Text || plan.MovementId is not null) throw new InvalidOperationException("Missing capture model set.");
            return;
        }
        if (models.Id.Length == 0 || models.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new InvalidDataException("Invalid capture model set.");
        var root = Path.GetFullPath(plan.Root ?? Path.Combine(AppContext.BaseDirectory, "CaptureModels", models.Id));
        var provider = _settings.Vision.ExecutionProvider;
        bool active = detect || plan.MovementId is not null || tracking;
        string? primary = null, movement = null;
        if (active)
        {
            var routes = plan.Pose?.Routes(plan.PrimaryId, plan.MovementId, detect) ?? default;
            primary = StagePose(id, stop, "pose", models, root, routes.Primary);
            if (!tracking && routes.Movement is not null)
                movement = StagePose(id, stop, "movement", VisionSharedModels.BodyPose, root, routes.Movement);
            if (!tracking) StageHand(id, stop, models, root, 0);
        }
        if (plan.Feedback || plan.Text || tracking && !string.IsNullOrWhiteSpace(models.TextDetectorSha256))
        {
            var text = plan.FeedbackModels ?? models;
            var textRoot = Path.GetFullPath(plan.FeedbackRoot ?? root);
            var textProvider = plan.Feedback ? VisionExecutionProvider.Cpu : provider;
            Stage(id, stop, "detector", Path.Combine(textRoot, "text-det.onnx"), text.TextDetectorSha256, textProvider);
            Stage(id, stop, "recognizer", Path.Combine(textRoot, "text-rec.onnx"), text.TextRecognizerSha256, textProvider);
        }
        var next = new ModelSelection(options.Lease, plan, models, root, primary, movement, detect,
            plan.Objects ?? VisionObjectPolicy.None, null, VisionObjectTelemetry.Off);
        if (!tracking)
        {
            if (!active) options.Flags |= 32; // Keep pose weights unloaded until explicitly requested.
            if (detect) options.Flags |= 64;
            if (profile is INativeLiveProfile scene) Bind(id, scene, 4);
            StagePolicies(id, stop, plan, profile is INativeLiveProfile);
            if (active) next = SelectObjects(id, next, stop, live: false);
        }
        _modelSelection = next;
    }
}
