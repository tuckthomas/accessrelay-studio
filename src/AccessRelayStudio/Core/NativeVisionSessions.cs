using System.Diagnostics;
using System.Text.Json;
using static AccessRelayStudio.Core.NativeVisionRuntime;

namespace AccessRelayStudio.Core;

internal sealed class NativePredictor : IVisionClassifiedPredictor, IVisionPosePredictor, IVisionCaptureGapTiming
{
    private readonly Session _session;
    // Required prediction fields cannot silently deserialize to zero. Keep the
    // stricter setting local to this reply, away from profile and settings data.
    private static readonly JsonSerializerOptions PredictionJson = new(Json) { RespectRequiredConstructorParameters = true };
    private sealed record Descriptor(string Name, VisionControllerAction Action, VisionColorRules ColorRules,
        bool PoseDetectionEnabled, VisionCaptureModelSet PoseModels, double MaximumGapMs, bool CanArm, string Status);
    private readonly Descriptor _info;
    public string Name => _info.Name;
    public VisionControllerAction Action => _info.Action;
    public bool PoseDetectionEnabled => _info.PoseDetectionEnabled;
    public VisionCaptureModelSet PoseModels => _info.PoseModels;
    public VisionColorRules ColorRules => _info.ColorRules;
    public double MaximumGapMs { get; private set; }
    public bool CanArm { get; private set; }
    public string Status { get; private set; }
    public VisionPoseRequest? PoseRequest { get; private set; }
    public VisionPoseRequest? SceneFocus { get; private set; }
    internal NativePredictor(Session session)
    {
        _session = session;
        _info = session.Invoke<Descriptor>("info");
        if (_info is null || _info.Action is null || string.IsNullOrWhiteSpace(_info.Name) || _info.PoseModels is null)
            throw new InvalidDataException("Incomplete native predictor description.");
        Status = _info.Status;
        CanArm = _info.CanArm;
        MaximumGapMs = _info.MaximumGapMs;
    }
    public void Reset()
    {
        _session.Call("reset");
        SceneFocus = PoseRequest = null;
        Status = _info.Status;
        CanArm = _info.CanArm;
        MaximumGapMs = _info.MaximumGapMs;
    }
    public void Dispose() => _session.Dispose();
    public long? OnCaptureGap(VisionSignalContext context) => _session.Invoke<long?>("gap", new { context });
    public VisionSignalObservation Observe(ReadOnlySpan<byte> bgra, int width, int height, int stride,
        long sequence, long generation, long captureTicks, VisionSignalContext context) =>
        Process(bgra, null, width, height, stride, sequence, generation, captureTicks, context);
    public VisionSignalObservation ObserveClassified(IVisionClassifiedFrame frame, int width, int height,
        long sequence, long generation, long captureTicks, VisionSignalContext context) =>
        Process(default, frame, width, height, checked(width * 4), sequence, generation, captureTicks, context);
    private VisionSignalObservation Process(ReadOnlySpan<byte> pixels, IVisionClassifiedFrame? mask, int width, int height, int stride,
        long sequence, long generation, long captureTicks, VisionSignalContext context)
    {
        long started = Stopwatch.GetTimestamp();
        var response = _session.Invoke<JsonElement>("observe", new { sequence, generation, captureTicks, context },
            pixels, width, height, stride, mask);
        var observed = ReadObservation(response, sequence, captureTicks);
        PoseRequest = response.TryGetProperty("poseRequest", out var pose) ? pose.Deserialize<VisionPoseRequest?>(Json) : null;
        SceneFocus = response.TryGetProperty("sceneFocus", out var focus) ? focus.Deserialize<VisionPoseRequest?>(Json) : null;
        if (response.TryGetProperty("canArm", out var arm)) CanArm = arm.GetBoolean();
        if (response.TryGetProperty("maximumGapMs", out var gap)) MaximumGapMs = gap.GetDouble();
        if (response.TryGetProperty("status", out var status)) Status = status.GetString() ?? "";
        return observed with { ProcessingMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds };
    }
    internal static VisionSignalObservation ReadObservation(JsonElement response, long sequence, long captureTicks)
    {
        var value = response.Deserialize<VisionSignalObservation>(PredictionJson);
        if (value is null || value.Sequence != sequence || value.CaptureTimestamp != captureTicks ||
            value.Message is null || !double.IsFinite(value.Progress) || !double.IsFinite(value.Target) ||
            !double.IsFinite(value.VelocityPerMs) || value.Confidence is not (>= 0 and <= 1) ||
            value.ContextLoad is not (>= 0 and <= 1) || value.UncertaintyMs is not (>= 0 and <= 60_000) ||
            value.TimeToTargetMs is double time && time is not (>= 0 and <= 60_000) ||
            value.StrokeDurationMs is double duration && duration is not (>= 8 and <= 500) ||
            value.BackupAnchorTimestamp is <= 0 || value.Acquired && value.Region is null ||
            (value.TimeToTargetMs.HasValue ? 1 : 0) + (value.BackupAnchorTimestamp.HasValue ? 1 : 0) +
                (value.ContinueCommittedAction ? 1 : 0) + (value.WithdrawPendingForecast ? 1 : 0) +
                (value.InvalidateAttempt ? 1 : 0) > 1 ||
            response.TryGetProperty("maximumGapMs", out var gap) &&
                (gap.ValueKind != JsonValueKind.Number || !gap.TryGetDouble(out var ms) || ms is not (>= 0 and <= 60_000)))
            throw new InvalidDataException("Invalid native prediction for this frame.");
        return value;
    }
}

internal sealed class NativeFeedback : IVisionFeedbackSession
{
    private readonly Session _session;
    public bool Enabled { get; }
    public TimeSpan ReadWindow { get; }
    internal NativeFeedback(Session session)
    {
        _session = session;
        var info = session.Call("info");
        Enabled = info.GetProperty("enabled").GetBoolean();
        ReadWindow = TimeSpan.FromMilliseconds(info.GetProperty("readWindowMs").GetDouble());
    }
    public VisionCrop SearchRegion(TimeSpan? elapsed) =>
        _session.Invoke<VisionCrop>("search", new { elapsedMs = elapsed?.TotalMilliseconds });
    public FeedbackObservation Observe(VisionCrop crop, VisionTextRegion[] regions, long captureTicks, long lastClearTicks) =>
        _session.Invoke<FeedbackObservation>("observe", new { crop, regions, captureTicks, lastClearTicks });
    public void FeedbackTuningChanged(VisionSettings settings) =>
        _session.Call("change", new { settings, ticks = Stopwatch.GetTimestamp() });
    public StrokeFeedbackVerdict? EvaluateCapturedStroke(object result) =>
        _session.Invoke<StrokeFeedbackVerdict?>("verdict", new { result });
    public FeedbackDecision Evaluate(FeedbackContext context) =>
        Decision("evaluate", context) ?? throw new InvalidDataException("Native feedback decision missing.");
    public FeedbackDecision? ReviewLast(FeedbackContext context) => Decision("review", context);
    private sealed record Proposal(long Id, double? ProposedCorrectionMs, string Message, bool SessionOnly, double? ProposedTempoCorrectionMs);
    private FeedbackDecision? Decision(string operation, FeedbackContext context)
    {
        var proposal = _session.Invoke<Proposal?>(operation, context);
        if (proposal is null) return null;
        long id = proposal.Id;
        return new(proposal.ProposedCorrectionMs, proposal.Message,
            (applied, status) => _session.Call("describe", new { id, applied, status }))
        {
            ProposedTempoCorrectionMs = proposal.ProposedTempoCorrectionMs,
            SessionOnly = proposal.SessionOnly,
            AcceptTimingSettings = () => _session.Invoke<JsonElement?>("accept", new { id }),
            Notify = (applied, status) => _session.Invoke<string?>("notify", new { id, applied, status })
        };
    }
}

internal sealed class NativeEnvironment : IVisionEnvironmentMonitor
{
    private readonly Session _session;
    internal NativeEnvironment(Session session)
    {
        _session = session;
        var info = session.Call("envInfo");
        UsesTextRecognition = info.GetProperty("usesTextRecognition").GetBoolean();
    }
    public TimeSpan CheckInterval => TimeSpan.FromMilliseconds(_session.Call("envInfo").GetProperty("checkIntervalMs").GetDouble());
    public bool UsesTextRecognition { get; }
    public VisionCrop SearchRegion => _session.Invoke<VisionCrop>("envSearch", new { ticks = Stopwatch.GetTimestamp() });
    public VisionEnvironmentUpdate? Observe(VisionCrop crop, ReadOnlySpan<byte> pixels, int width, int height,
        int stride, VisionTextRegion[]? text, StreamTelemetryAssessment? telemetry) =>
        _session.Invoke<VisionEnvironmentUpdate?>("envObserve", new { crop, text, telemetry, ticks = Stopwatch.GetTimestamp() }, pixels, width, height, stride);
}

internal sealed class NativeScene(Session session) : IVisionSceneAnalyzer
{
    private sealed record Tracked(int Id, VisionSceneRole Role, bool Relevant, int PoseIndex, double? Separation, double? ClosingSpeed, VisionPersonPose? PriorPose = null);
    private sealed record View(long CaptureTicks, Tracked[] People, JsonElement? Assessment);
    public void Reset() => session.Call("reset");
    public VisionSceneView? Analyze(in VisionSceneInput input)
    {
        var view = session.Invoke<View?>("analyze", new { input.Sample, input.Region, input.SourceWidth, input.SourceHeight,
            input.Subject, input.HorizontalFlicks, input.LastRightTriggerPulse, input.Objects },
            input.Pixels, input.Width, input.Height, input.Stride);
        if (view == null) return null;
        if (view.CaptureTicks != input.Sample.CaptureTicks || view.People is null || view.People.Length > 96)
            throw new InvalidDataException("Invalid native scene for this frame.");
        var poses = input.Sample.People;
        return new(view.CaptureTicks, view.People.Select(p => new VisionScenePerson(p.Id, p.Role, p.Relevant,
            p.PriorPose ?? ((uint)p.PoseIndex < poses.Length ? poses[p.PoseIndex] :
                throw new InvalidDataException("Native scene referred to an unavailable pose.")))
            { Separation = p.Separation, ClosingSpeed = p.ClosingSpeed }).ToArray(), view.Assessment);
    }
}

internal sealed class NativeTracker(Session session, IVisionAnalysisModels? models) : IVisionRegionTracker
{
    private sealed record Descriptor(bool Enabled, VisionCaptureModelSet? Models);
    internal static NativeTracker? Create(Session session, Func<VisionCaptureModelSet, IVisionAnalysisModels>? open)
    {
        try
        {
            var info = session.Invoke<Descriptor>("info");
            if (!info.Enabled) { session.Dispose(); return null; }
            if (info.Models != null && open is null)
                throw new InvalidOperationException("This tracker requires an analysis model provider.");
            return new(session, info.Models is null ? null : open!(info.Models));
        }
        catch { session.Dispose(); throw; }
    }
    public VisionRegionObservation Track(ReadOnlySpan<byte> bgra, int width, int height, int stride,
        long sequence, long generation, long captureTicks = 0)
    {
        if (captureTicks == 0) captureTicks = Stopwatch.GetTimestamp();
        VisionPersonPose[]? people = null;
        VisionTextRegion[]? text = null;
        if (models != null)
        {
            var plan = session.Call("prepareTrack", new { sequence, generation, captureTicks, width, height });
            if (plan.GetProperty("readText").GetBoolean()) text = models.ReadText(bgra, width, height, stride);
            var crop = session.Invoke<VisionCrop?>("searchRegion", new { sequence, generation, captureTicks, width, height, text });
            people = models.DetectPeople(bgra, width, height, stride, crop);
        }
        var result = session.Invoke<VisionRegionObservation>("track", new { sequence, generation, captureTicks, people, text, executionProvider = models?.ExecutionProvider },
            bgra, width, height, stride);
        if (result is null || result.Sequence != sequence || result.Court is null || result.Court.Length > 64 ||
            result.Confidence is not (>= 0 and <= 1) || result.CourtConfidence is not (>= 0 and <= 1))
            throw new InvalidDataException("Invalid native tracking for this frame.");
        return result;
    }
    public void RequestStop() => models?.RequestStop();
    public void Dispose() { session.Dispose(); models?.Dispose(); }
}
