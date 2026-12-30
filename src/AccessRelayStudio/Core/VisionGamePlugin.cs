using System.Text.Json;

namespace AccessRelayStudio.Core;

/// <summary>Game-owned configuration consumed by host-owned capture and scheduling.</summary>
public interface IVisionCaptureProfile : ITrainingCaptureProfile
{
    Guid Id { get; }
    string Name { get; }
    string CameraView { get; }
    string ConfigurationFingerprint { get; }
    string AnimationProfile { get; }
    string AnalysisPolicy => "plugin-regions-v1";
    IVisionLivePredictor? CreateLivePredictor(VisionSettings settings) => null;
    VisionCaptureModelSet? PoseModels => null;
    IVisionSceneAnalyzer? CreateSceneAnalyzer(VisionSettings settings) => null;
    bool? IsPoseDetectionEnabled(VisionSettings settings) => null;
    JsonElement ConfigurePoseDetection(VisionSettings current, bool enabled) =>
        throw new NotSupportedException("This add-on does not support pose detection settings.");
    void ValidateLiveAssistance(VisionSettings settings) { }
    object? DescribeLiveAssistance(VisionSettings settings) => null;
    JsonElement ConfigureLiveAssistance(VisionSettings current, JsonElement proposed) => proposed.Clone();
    // A feedback preference can change during play. It must preserve the
    // predictor, action key and controller configuration of the current run.
    JsonElement ConfigureFeedbackTuning(VisionSettings current, bool enabled, long? generation) =>
        throw new NotSupportedException("This add-on does not support separate timing controls.");
    // Only the plugin can validate its feedback preferences. A live edit
    // preserves the tuning toggle, action key and current timing corrections.
    JsonElement ConfigureFeedbackPreferences(VisionSettings current, JsonElement preferences) =>
        throw new NotSupportedException("This add-on does not support live feedback preferences.");
    JsonElement ApplyLiveCalibration(VisionSettings settings, JsonElement feedback,
        VisionActionReceipt receipt, VisionSignalObservation observation) => throw new NotSupportedException("This add-on has no live calibration workflow.");
    object ExportProfile();
    void ValidateCapture(VisionTrainingCaptureSettings settings);
    IReadOnlyList<VisionEvidenceRegion> EvidenceRegions(VisionSettings settings);
    IVisionRegionTracker? CreateRegionTracker(VisionSettings settings, Func<VisionCaptureModelSet, IVisionAnalysisModels>? models = null) => null;
    VisionSettings PrepareAutomaticCapture(VisionSettings settings) => throw new NotSupportedException("This add-on does not provide automatic capture acquisition.");
    VisionSettings CompleteAutomaticCapture(VisionSettings settings, VisionRegionObservation observation, int width, int height) =>
        throw new NotSupportedException("This add-on does not provide automatic capture acquisition.");
    VisionSettings PrepareCalibrationCapture(VisionSettings settings, int width, int height) => throw new NotSupportedException("This add-on has no calibration capture policy.");
    bool CalibrationTriggered(ControllerState? input, VisionRegionObservation? observation) => input is { } state && ReferenceTriggered(state);
    VisionTrainingCaptureSettings ConfigureCapture(VisionTrainingCaptureSettings settings, ReadOnlySpan<byte> referenceBitmap) => settings;
    bool ReferenceTriggered(ControllerState input) => false;
    int ReferenceDelayMs => 0;
}

public enum VisionPlayerControlKind { Toggle, Choice, Stepper, Action }

public sealed record VisionPlayerControlOption(string Id, string Label, string? IconGeometry = null);

public sealed record VisionPlayerControl(
    string Id,
    string Label,
    VisionPlayerControlKind Kind,
    bool Enabled = true,
    bool BoolValue = false,
    int IntValue = 0,
    int MinValue = 1,
    int MaxValue = 100,
    string? SelectedOptionId = null,
    IReadOnlyList<VisionPlayerControlOption>? Options = null);

internal enum PlayerMenuSlot { Primary, Companion, Movement }

public sealed record VisionPlayerMenu(
    string Title,
    string IconGeometry,
    IReadOnlyList<VisionPlayerControl> Controls,
    string? QuickChoiceControlId = null)
{
    // Studio composes independently installed providers without changing the plugin constructor.
    internal VisionPlayerMenu? Companion { get; init; }
    internal VisionPlayerMenu? Movement { get; init; }
    internal string? MovementId { get; init; }
    internal const string MovementPrefix = "studio.movement.";
    internal int ExtraLauncherWidth => (Companion is null ? 0 : 46) + (Movement is null ? 0 : 46);
    internal VisionPlayerMenu? ForSlot(PlayerMenuSlot slot) => slot switch
    {
        PlayerMenuSlot.Companion => Companion,
        PlayerMenuSlot.Movement => Movement,
        _ => this
    };

    internal static VisionPlayerMenu WithMovement(VisionPlayerMenu? primary, VisionPlayerMenu provider, string id, bool enabled)
    {
        var movement = provider with
        {
            MovementId = id,
            Controls = [new(MovementPrefix + id, "Enabled", VisionPlayerControlKind.Toggle, BoolValue: enabled)]
        };
        return primary is null ? movement : primary with { Movement = movement };
    }

    internal string? AutopilotId { get; init; }
    internal bool Running { get; init; }
    internal string? AutopilotCommand => AutopilotId is null || Controls.Count != 1 ? null : Running ? Stop : StartAutopilot;
    internal const string GuidePrefix = "studio.autopilot.guide.";
    internal VisionPlayerControl? Assistance => Controls.FirstOrDefault(c =>
        c.Id == (MovementId is null ? "assistance" : MovementPrefix + MovementId) && c.Kind == VisionPlayerControlKind.Toggle);
    internal bool? Indicator => AutopilotId is null ? Assistance?.BoolValue : Running;
    internal bool? AssistanceTarget => Assistance is { Enabled: true } toggle ? !toggle.BoolValue : null;

    internal static VisionPlayerMenu WithAutopilot(VisionPlayerMenu? primary, VisionPlayerMenu provider, string id, bool running)
    {
        var pilot = provider with
        {
            AutopilotId = id,
            Running = running,
            Controls = [new(running ? Stop : StartAutopilot, running ? "Stop Autopilot" : "Start Autopilot",
                VisionPlayerControlKind.Action), ..provider.Controls
                    .Where(c => c.Kind == VisionPlayerControlKind.Toggle)
                    .Select(c => c with { Id = GuidePrefix + c.Id })]
        };
        return primary is null ? pilot : primary with { Companion = pilot };
    }

    internal const string StartAutopilot = "studio.autopilot.start", Stop = "studio.autopilot.stop";
}

public sealed record VisionEvidenceRegion(string Name, string File, int Width, int Height, VisionCrop Crop);

public enum PluginControllerActionKind { LuaScript, VisionTrigger }

public sealed record PluginControllerAction(
    string Id,
    string Label,
    PluginControllerActionKind Kind,
    LuaControllerScript? Script = null,
    string? Description = null)
{
    /// <summary>Contract 36. The add-on this action moved from. Saved macros that name it use this action.
    /// Keep the action ID and script ID when moving it.</summary>
    public string? FormerPluginId { get; init; }
}

/// <summary>Installed, trusted game implementation. The host owns device activation and capture lifecycle.</summary>
public interface IVisionGamePlugin
{
    string Id { get; }
    string Name { get; }
    string OutputContract { get; }
    /// <summary>Assignable controller actions exposed by this add-on on Studio's Controls page.</summary>
    IReadOnlyList<PluginControllerAction> ControllerActions => [];
    // Older packages remain loadable. Optional services are created only by an installed implementation.
    IVisionFeedbackSession? CreateFeedbackSession(VisionSettings settings) => null;
    IVisionEnvironmentMonitor? CreateEnvironmentMonitor(VisionSettings settings) => null;
    bool UseSavedFeedback(VisionSettings settings) => false;
    IReplayPractice? ReplayPractice => null;
    VisionPlayerMenu? DescribePlayerMenu(VisionSettings settings, bool outputArmed = false) => null;
    bool PlayerControlRequiresRestart(string controlId) => false;
    JsonElement? PreparePlayerControlPreferences(string controlId, JsonElement value) => null;
    double? InitialFeedbackCorrection(VisionSettings settings, string actionKey) => null;
    JsonElement? EnablePlayerAssistance(VisionSettings settings) => null;
    string? AcquisitionInstructions => null;
    string? ReviewInstructions => null;
    string? ReferenceInstructions => null;
    string? TrainingWorkflowFile => null;
    IReadOnlyList<string> CameraViews { get; }
    IReadOnlyList<IVisionCaptureProfile> Profiles { get; }
    IVisionCaptureProfile? SelectedProfile { get; }
    void SelectProfile(Guid id);
    IVisionCaptureProfile SaveProfile(JsonElement profile, string expectedFingerprint);
    IVisionCaptureProfile DuplicateProfile(Guid id, string name);
    void DeleteProfile(Guid id);
}

public interface IGameControllerPlugin
{
    string Id { get; }
    string? ResolveLegacyControllerAction(string command) => null;
    (StudioProfile Profile, object Result) ApplyControllerAction(StudioProfile profile, string action, JsonElement args);
}

/// <summary>API 1 for installed .NET game extensions, shared from the host assembly.</summary>
public interface IGamePluginFactory
{
    IVisionGamePlugin Create(GamePluginContext context);
}

public sealed record GamePluginContext(string PackageDirectory, string? ProfileDirectory)
{
    /// <summary>Contract 34. Optional, host-scoped history. An unavailable store never prevents play.</summary>
    public IPluginHistory History { get; init; } = NoPluginHistory.Instance;
    // Contract 27. Resolve an active prerequisite when a session starts, after activation completes.
    public Func<string, IVisionMovementPlugin?> ResolveMovement { get; init; } = static _ => null;
    // Contract 22.
    public IPluginNotifications Notifications { get; init; } = NoPluginNotifications.Instance;
    // Contract 24.
    public string DataDirectory { get; init; } = ProfileDirectory ?? "";
    public string AppDirectory { get; init; } = AppContext.BaseDirectory;
    public Action<WorkspacePluginEvent> PublishEvent { get; init; } = static _ => { };
    public IStudioLlmService Llm { get; init; } = NullStudioLlmService.Instance;
    public Func<StudioWorkspaceInfo> GetStudioInfo { get; init; } = static () => new("", "", "", []);
}
