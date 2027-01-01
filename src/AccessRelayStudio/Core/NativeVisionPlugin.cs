using System.Text.Json;
using static AccessRelayStudio.Core.NativeVisionRuntime;

namespace AccessRelayStudio.Core;

/// <summary>The verified root and provider may be borrowed only during this synchronous setup call.
/// Each successfully opened engine worker owns a separate native session and module reference.</summary>
internal interface INativeLiveProfile
{
    string ManifestHash { get; }
    T OpenNative<T>(VisionSettings settings, Func<nint, nint, byte[], T> open);
}

internal sealed class NativeVisionPlugin : IVisionGamePlugin, IGameControllerPlugin, IHistoryPlugin
{
    private sealed record Descriptor(string Id, string Name, string OutputContract, string? TrainingWorkflowFile,
        string? AcquisitionInstructions, string? ReviewInstructions, string? ReferenceInstructions, string[] CameraViews,
        PluginControllerAction[] ControllerActions, bool UseSavedFeedback, ProfileData[] Profiles, Guid? SelectedId);
    private sealed record ProfileData(Guid Id, string Name, string CameraView, string ConfigurationFingerprint,
        string AnimationProfile, string AnalysisPolicy, bool UsesSupervisionOverlay, VisionCaptureModelSet? PoseModels, int ReferenceDelayMs);
    private sealed record Snapshot(Descriptor Metadata, IVisionCaptureProfile[] Profiles, IVisionCaptureProfile? Selected);
    private readonly Session _root;
    private volatile Snapshot _current;
    private readonly object _edit = new();
    internal NativeVisionPlugin(Session root)
    {
        _root = root;
        _current = Read("info");
        History = root.Invoke<HistorySchema>("history") ?? throw new InvalidDataException("No native history schema.");
    }
    private Snapshot Read(string operation, object? data = null)
    {
        var info = _root.Invoke<Descriptor>(operation, data);
        if (info is null || string.IsNullOrEmpty(info.Id) || string.IsNullOrEmpty(info.Name) ||
            info.Profiles is null || info.CameraViews is null || info.ControllerActions is null ||
            info.Profiles.Any(p => p.Id == Guid.Empty || string.IsNullOrWhiteSpace(p.Name)) ||
            info.Profiles.Select(p => p.Id).Distinct().Count() != info.Profiles.Length)
            throw new InvalidDataException("Invalid native plugin description.");
        var profiles = info.Profiles.Select(p => (IVisionCaptureProfile)new Profile(_root, p)).ToArray();
        var selected = profiles.SingleOrDefault(p => p.Id == info.SelectedId);
        if (info.SelectedId.HasValue && selected is null) throw new InvalidDataException("The selected profile is missing.");
        return new(info, profiles, selected);
    }
    private Snapshot Edit(string op, object data)
    {
        lock (_edit) return _current = Read(op, data);
    }
    public string Id => _current.Metadata.Id;
    public string Name => _current.Metadata.Name;
    public string OutputContract => _current.Metadata.OutputContract;
    public string? TrainingWorkflowFile => _current.Metadata.TrainingWorkflowFile;
    public string? AcquisitionInstructions => _current.Metadata.AcquisitionInstructions;
    public string? ReferenceInstructions => _current.Metadata.ReferenceInstructions;
    public string? ReviewInstructions => _current.Metadata.ReviewInstructions;
    public IReadOnlyList<string> CameraViews => _current.Metadata.CameraViews;
    public IReadOnlyList<PluginControllerAction> ControllerActions => _current.Metadata.ControllerActions;
    public IReadOnlyList<IVisionCaptureProfile> Profiles => _current.Profiles;
    public IVisionCaptureProfile? SelectedProfile => _current.Selected;
    public HistorySchema History { get; }
    public string? HistoryMode(VisionSettings settings) => _root.Invoke<string?>("historyMode", new { settings });
    public void SelectProfile(Guid id) => Edit("selectProfile", new { id });
    public IVisionCaptureProfile SaveProfile(JsonElement profile, string expectedFingerprint) =>
        Edit("saveProfile", new { profile, expectedFingerprint }).Selected ?? throw new InvalidDataException("Missing saved profile.");
    public IVisionCaptureProfile DuplicateProfile(Guid id, string name) =>
        Edit("duplicateProfile", new { id, name }).Selected ?? throw new InvalidDataException("Missing duplicate profile.");
    public void DeleteProfile(Guid id) => Edit("deleteProfile", new { id });
    public bool UseSavedFeedback(VisionSettings settings) => _current.Metadata.UseSavedFeedback;
    public double? InitialFeedbackCorrection(VisionSettings settings, string actionKey) =>
        _root.Invoke<double?>("initialFeedbackCorrection", new { settings, actionKey });
    public VisionPlayerMenu? DescribePlayerMenu(VisionSettings settings, bool outputArmed = false) =>
        _root.Invoke<VisionPlayerMenu?>("describePlayerMenu", new { settings, outputArmed });
    public bool PlayerControlRequiresRestart(string controlId) =>
        _root.Invoke<bool>("playerControlRequiresRestart", new { controlId });
    public JsonElement? PreparePlayerControlPreferences(string controlId, JsonElement value) =>
        _root.Invoke<JsonElement?>("preparePlayerControlPreferences", new { controlId, value });
    public JsonElement? EnablePlayerAssistance(VisionSettings settings) =>
        _root.Invoke<JsonElement?>("enablePlayerAssistance", new { settings });
    public string? ResolveLegacyControllerAction(string command) =>
        _root.Invoke<string?>("resolveLegacyControllerAction", new { command });
    public (StudioProfile Profile, object Result) ApplyControllerAction(StudioProfile profile, string action, JsonElement args)
    {
        var response = _root.Call("applyControllerAction", new { profile, action, args });
        return (response.GetProperty("profile").Deserialize<StudioProfile>(Json)
            ?? throw new InvalidDataException("Controller action returned no profile."), response.GetProperty("result"));
    }
    public IVisionFeedbackSession CreateFeedbackSession(VisionSettings settings) =>
        new NativeFeedback(_root.Open("$feedback", new { id = SelectedProfile?.Id, settings }));
    public IVisionEnvironmentMonitor CreateEnvironmentMonitor(VisionSettings settings) =>
        new NativeEnvironment(_root.Open("$environment", new { id = SelectedProfile?.Id, settings }));

    private sealed class Profile(Session root, ProfileData metadata) : IVisionCaptureProfile, INativeLiveProfile
    {
        public string ManifestHash => root.ManifestHash;
        public T OpenNative<T>(VisionSettings settings, Func<nint, nint, byte[], T> open)
        {
            ValidateLiveAssistance(settings);
            return root.OpenNative(new { Id, settings }, open);
        }
        public Guid Id => metadata.Id;
        public string Name => metadata.Name;
        public string CameraView => metadata.CameraView;
        public string ConfigurationFingerprint => metadata.ConfigurationFingerprint;
        public string AnimationProfile => metadata.AnimationProfile;
        public string AnalysisPolicy => metadata.AnalysisPolicy;
        public bool UsesSupervisionOverlay => metadata.UsesSupervisionOverlay;
        public int ReferenceDelayMs => metadata.ReferenceDelayMs;
        public VisionCaptureModelSet? PoseModels => metadata.PoseModels;
        public object ExportProfile() => root.Call("exportProfile", new { Id });
        public void Validate() => root.Call("validate", new { Id });
        public void ValidateCapture(VisionTrainingCaptureSettings settings) => root.Call("validateCapture", new { Id, settings });
        public bool? IsPoseDetectionEnabled(VisionSettings settings) =>
            root.Invoke<bool?>("isPoseDetectionEnabled", new { Id, settings });
        public JsonElement ConfigurePoseDetection(VisionSettings current, bool enabled) =>
            root.Call("configurePoseDetection", new { Id, current, enabled });
        public void ValidateLiveAssistance(VisionSettings settings) => root.Call("validateLiveAssistance", new { Id, settings });
        public object? DescribeLiveAssistance(VisionSettings settings) =>
            root.Invoke<JsonElement?>("describeLiveAssistance", new { Id, settings });
        public JsonElement ConfigureLiveAssistance(VisionSettings current, JsonElement proposed) =>
            root.Call("configureLiveAssistance", new { Id, current, proposed });
        public JsonElement ConfigureFeedbackTuning(VisionSettings current, bool enabled, long? generation) =>
            root.Call("configureFeedbackTuning", new { Id, current, enabled, generation });
        public JsonElement ConfigureFeedbackPreferences(VisionSettings current, JsonElement preferences) =>
            root.Call("configureFeedbackPreferences", new { Id, current, preferences });
        public JsonElement ApplyLiveCalibration(VisionSettings settings, JsonElement feedback, VisionActionReceipt receipt, VisionSignalObservation observation) =>
            root.Call("applyLiveCalibration", new { Id, settings, feedback, receipt, observation });
        public IVisionLivePredictor? CreateLivePredictor(VisionSettings settings)
        {
            var input = new { Id, settings };
            return root.Invoke<bool>("predictorEnabled", input) ? new NativePredictor(root.Open("$predictor", input)) : null;
        }
        public IVisionSceneAnalyzer CreateSceneAnalyzer(VisionSettings settings) =>
            new NativeScene(root.Open("$scene", new { Id, settings }));
        public IVisionRegionTracker? CreateRegionTracker(VisionSettings settings, Func<VisionCaptureModelSet, IVisionAnalysisModels>? models = null) =>
            NativeTracker.Create(root.Open("$tracker", new { Id, settings }), models);
        public IReadOnlyList<VisionEvidenceRegion> EvidenceRegions(VisionSettings settings) =>
            root.Invoke<VisionEvidenceRegion[]>("evidenceRegions", new { Id, settings });
        public VisionSettings PrepareAutomaticCapture(VisionSettings settings) =>
            root.Invoke<VisionSettings>("prepareAutomaticCapture", new { Id, settings });
        public VisionSettings CompleteAutomaticCapture(VisionSettings settings, VisionRegionObservation observation, int width, int height) =>
            root.Invoke<VisionSettings>("completeAutomaticCapture", new { Id, settings, observation, width, height });
        public VisionSettings PrepareCalibrationCapture(VisionSettings settings, int width, int height) =>
            root.Invoke<VisionSettings>("prepareCalibrationCapture", new { Id, settings, width, height });
        public bool ReferenceTriggered(ControllerState input) => root.Invoke<bool>("referenceTriggered", new { Id, input });
        public bool CalibrationTriggered(ControllerState? input, VisionRegionObservation? observation) =>
            root.Invoke<bool>("calibrationTriggered", new { Id, input, observation });
        public VisionTrainingCaptureSettings ConfigureCapture(VisionTrainingCaptureSettings settings, ReadOnlySpan<byte> referenceBitmap) =>
            root.Invoke<VisionTrainingCaptureSettings>("configureCapture", new { Id, settings, referenceBitmap = Convert.ToBase64String(referenceBitmap) });
    }
}
