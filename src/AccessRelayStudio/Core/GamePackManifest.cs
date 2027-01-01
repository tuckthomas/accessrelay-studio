using System.Collections.Immutable;

namespace AccessRelayStudio.Core;

public enum GamePackAssetKind { Lua, Model, VisionManifest, Runtime, Ui, Workflow, CaptureModel, Data, Theme }
public enum GamePackTuningKind { Range, Choice }
public sealed record GamePackAsset(string Path, GamePackAssetKind Kind, long Bytes, string Sha256)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Shared { get; init; }
}
public sealed record GamePackSidebarPage(string Id, string Label, string Icon, int Order = 100);
public sealed record GamePackRuntime(string Assembly, string Factory, string UiEntry, string TrainingEntry, string ModelDirectory, int ContractVersion = 1, string AuditEntry = "", string ExperimentsEntry = "", GamePackSidebarPage? SidebarPage = null, bool AiProvider = false);
public sealed record GamePackChoice(string Label, double Value);
public sealed record GamePackTuning(string Id, string Label, GamePackTuningKind Kind, double Minimum,
    double Maximum, double Step, double Default, ImmutableArray<GamePackChoice> Choices);
public sealed record GamePackBinding(ControlId Control, string Script, bool Consume = false);
public sealed record GamePackPreset(string Name, ImmutableDictionary<string, double> Values);
public sealed record ControllerTrainingShot(string Id, string Label, string Instructions);
public sealed record ControllerTrainingFeedback(string Id, string Label, int AdjustmentMs);
public sealed record ControllerTrainerDefinition(ImmutableArray<ControllerTrainingShot> Shots,
    ImmutableArray<ControllerTrainingFeedback> TimingFeedback, ImmutableArray<ControllerTrainingFeedback> TempoFeedback)
{
    internal void Validate()
    {
        if (Shots.IsDefaultOrEmpty || Shots.Length > 8 || Shots.Any(shot => shot is null || !GamePackManifest.Identifier(shot.Id, 40)
            || !ValidText(shot.Label, 80) || !ValidText(shot.Instructions, 500)) || Shots.Select(shot => shot.Id).Distinct().Count() != Shots.Length)
            throw new InvalidDataException("A controller trainer needs uniquely named actions and instructions.");
        ValidateFeedback(TimingFeedback); ValidateFeedback(TempoFeedback);
    }

    private static bool ValidText(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);
    private static void ValidateFeedback(ImmutableArray<ControllerTrainingFeedback> choices)
    {
        if (choices.IsDefaultOrEmpty || choices.Length > 16 || choices.Any(choice => choice is null || !GamePackManifest.Identifier(choice.Id, 40)
            || !ValidText(choice.Label, 80) || Math.Abs((long)choice.AdjustmentMs) > 100)
            || choices.Select(choice => choice.Id).Distinct().Count() != choices.Length)
            throw new InvalidDataException("Trainer feedback needs unique choices with corrections bounded to 100 ms.");
        if (!choices.Any(choice => choice.Id == "none" && choice.AdjustmentMs == 0))
            throw new InvalidDataException("Trainer feedback needs a neutral 'none' choice.");
    }

    public int Adjustment(string id, bool tempo = false) => (tempo ? TempoFeedback : TimingFeedback)
        .FirstOrDefault(choice => choice.Id == id)?.AdjustmentMs ?? throw new InvalidDataException("Choose the feedback reported by the game.");
}
public sealed record GamePackReference(string Id, string Version, string ManifestSha256, ImmutableDictionary<string, double> Tuning)
{
    internal void Validate()
    {
        if (!GamePackManifest.Identifier(Id, 60) || !GamePackManifest.Identifier(Version, 40) || !GamePackManifest.Hash(ManifestSha256))
            throw new InvalidDataException("Invalid game-pack profile reference.");
        GamePackManifest.ValidateNumbers(Tuning);
    }
}
public sealed record GamePackManifest
{
    internal const int MaximumRuntimeContract = 40;
    internal const long MaximumRuntimeBytes = 16L * 1024 * 1024;
    // The first contract with packages that supply audio and belong to no game.
    private const int AudioSourceContract = 21;
    // The first contract with non-game plugins that contribute a sidebar workspace page.
    private const int WorkspacePluginContract = 24;
    // The first contract with non-game plugins that register an AI provider.
    private const int AiProviderPluginContract = 35;
    // The first contract with an object detector shared by every add-on for a title.
    internal const int ObjectDetectorContract = 36;
    private static readonly HashSet<string> ReservedPages = new(StringComparer.OrdinalIgnoreCase)
    {
        "dashboard", "controller", "scripts", "vision", "training", "voice", "captions",
        "library", "plugins", "marketplace", "gameAddon", "settings"
    };

    public int SchemaVersion { get; init; } = 1;
    public int ApiVersion { get; init; } = 1;
    public string Id { get; init; } = "";
    public string Version { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string License { get; init; } = "";
    public string VisionAdapter { get; init; } = "none";
    public string GameId { get; init; } = "";
    public string GameName { get; init; } = "";
    // Library identity can be shared by multiple independently activated add-ons.
    public uint? XboxTitleId { get; init; }
    public string TrainingAdapter { get; init; } = "none";
    public GamePackRuntime? Runtime { get; init; }
    public ControllerTrainerDefinition? ControllerTrainer { get; init; }
    public ImmutableArray<GamePackAsset> Assets { get; init; } = [];
    public ImmutableArray<GamePackBinding> Bindings { get; init; } = [];
    public ImmutableArray<GamePackTuning> Tuning { get; init; } = [];
    public ImmutableArray<GamePackPreset> Presets { get; init; } = [];
    public ImmutableArray<string> Prerequisites { get; init; } = [];
    internal bool IsTheme => !Assets.IsDefault && Assets.Any(asset => asset?.Kind == GamePackAssetKind.Theme);
    internal static bool Identifier(string? value, int maximum) => !string.IsNullOrWhiteSpace(value) && value.Length <= maximum
        && value[0] is >= 'a' and <= 'z' or >= '0' and <= '9'
        && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.');
    internal static bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool Text(string? value, int maximum) => !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl);
    internal static void ValidateNumbers(IReadOnlyDictionary<string, double>? values)
    {
        if (values is null || values.Count > 32 || values.Any(pair => !Identifier(pair.Key, 40) || !double.IsFinite(pair.Value) || Math.Abs(pair.Value) > 10000))
            throw new InvalidDataException("Game-pack tuning needs up to 32 bounded finite numeric values.");
    }
    internal void Validate()
    {
        ControllerTrainer?.Validate();
        if (ControllerTrainer is not null && string.IsNullOrEmpty(GameId))
            throw new InvalidDataException("A controller trainer needs its game identity.");
        if (!((SchemaVersion == 1 && ApiVersion == 1) || (SchemaVersion == 2 && ApiVersion == 2)) || !Identifier(Id, 60) || !Identifier(Version, 40) || !Text(Name, 80)
            || !Text(Description, 1000) || !Text(License, 300) || VisionAdapter is not ("none" or "temporal-release-v1"))
            throw new InvalidDataException("Unsupported game-pack schema/API, identity, metadata or typed vision adapter.");
        if (GameId is null || (GameId.Length != 0 && !Identifier(GameId, 60))
            || XboxTitleId == 0 || (XboxTitleId.HasValue && GameId.Length == 0)
            || GameName is null || (GameName.Length != 0 && !Text(GameName, 80))
            || !Identifier(TrainingAdapter, 80)
            || (TrainingAdapter != "none" && (GameId.Length == 0 || VisionAdapter == "none" || Bindings.IsDefaultOrEmpty == false)))
            throw new InvalidDataException("A training add-on must identify its game and adapter independently of controller bindings.");
        // Checked early, because a newer contract can change the rules below.
        if (Runtime is { ContractVersion: > MaximumRuntimeContract } newer)
            throw new InvalidDataException($"This add-on needs runtime contract {newer.ContractVersion}. This version of Studio supports up to {MaximumRuntimeContract}. Update Studio in Settings, then try again.");
        if (Runtime is { Factory: NativeVisionRuntime.Entry } native &&
            (native.ContractVersion != NativeVisionRuntime.RequiredContract || GameId.Length == 0 || native.SidebarPage != null || native.AiProvider))
            throw new InvalidDataException($"Native vision implementations require a game and runtime contract {NativeVisionRuntime.RequiredContract}.");
        if ((SchemaVersion == 1 && Runtime is not null) || (SchemaVersion == 2 && (Runtime is null || (GameId.Length == 0 && Runtime.ContractVersion < AudioSourceContract))))
            throw new InvalidDataException("An implementation add-on requires schema/API 2, a game identity and a runtime declaration.");
        if (Assets.IsDefault || Assets.Length > 128 || Assets.Any(asset => asset is null) || Assets.Select(asset => asset.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Assets.Length)
            throw new InvalidDataException("A game pack needs at most 128 uniquely named resources.");
        long total = 0;
        foreach (var asset in Assets)
        {
            var (prefix, extension, limit) = asset.Kind switch {
                GamePackAssetKind.Lua => ("scripts/", ".lua", 128L * 1024),
                GamePackAssetKind.Model => ("models/", ".onnx", 128L * 1024 * 1024),
                GamePackAssetKind.VisionManifest => ("models/", ".json", 256L * 1024),
                GamePackAssetKind.Theme when SchemaVersion == 1 => ("theme/", ".json", 32L * 1024),
                GamePackAssetKind.Runtime when SchemaVersion == 2 => ("runtime/", ".dll", MaximumRuntimeBytes),
                GamePackAssetKind.Ui when SchemaVersion == 2 => ("ui/", ".js", 1024L * 1024),
                GamePackAssetKind.Workflow when SchemaVersion == 2 => ("training/", ".py", 1024L * 1024),
                GamePackAssetKind.CaptureModel when SchemaVersion == 2 => ("capture-models/", ".onnx", 128L * 1024 * 1024),
                GamePackAssetKind.Data when SchemaVersion == 2 => ("data/", "", 512L * 1024),
                _ => throw new InvalidDataException("Unsupported resource kind for this package API.") };
            if (asset.Path is null || asset.Path.Length > 180 || !asset.Path.StartsWith(prefix, StringComparison.Ordinal)
                || !asset.Path.EndsWith(extension, StringComparison.Ordinal) || asset.Path.Split('/').Any(segment => !Identifier(SchemaVersion == 2 ? segment.ToLowerInvariant() : segment, 80)
                    || segment is "." or ".." || segment.EndsWith('.') || segment.ToLowerInvariant().Split('.')[0] is "con" or "prn" or "aux" or "nul"
                    || (segment.Length >= 4 && (segment.StartsWith("com", StringComparison.OrdinalIgnoreCase) || segment.StartsWith("lpt", StringComparison.OrdinalIgnoreCase)) && char.IsDigit(segment[3])))
                || (asset.Kind == GamePackAssetKind.Data && Path.GetExtension(asset.Path) is not (".json" or ".txt" or ".md" or ".jpg" or ".jpeg" or ".png" or ".webp"))
                || !Hash(asset.Sha256) || asset.Bytes <= 0 || asset.Bytes > limit)
                throw new InvalidDataException("Invalid resource path, size, type or SHA-256.");
            bool objects = asset.Path is SharedPoseStore.ObjectsHalfPath or SharedPoseStore.ObjectsFullPath;
            if (asset.Shared && (Runtime is null || Runtime.ContractVersion < (objects ? ObjectDetectorContract : 32) || GameId.Length == 0 ||
                asset.Kind != GamePackAssetKind.CaptureModel || !objects && asset.Path != SharedPoseStore.AssetPath ||
                asset.Sha256 != asset.Sha256.ToLowerInvariant()))
                throw new InvalidDataException("Only the contract 32 pose model and contract 36 object detector can use shared storage.");
            if (objects && (!asset.Shared || !Assets.Any(a => a.Kind == GamePackAssetKind.Data && a.Path == SharedPoseStore.ObjectsManifestPath)))
                throw new InvalidDataException("An object detector needs shared weights and its manifest.");
            if (Runtime is { ContractVersion: >= 32 } && !asset.Shared &&
                asset.Path.Equals(SharedPoseStore.AssetPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Declare the shared pose dependency instead of bundling a private copy.");
            total += asset.Bytes;
        }
        if (total > 256L * 1024 * 1024 || Assets.Count(asset => asset.Kind == GamePackAssetKind.Lua) > 32
            || Assets.Count(asset => asset.Kind == GamePackAssetKind.Model) > 4 || Assets.Count(asset => asset.Kind == GamePackAssetKind.VisionManifest) > 4
            || Assets.Count(asset => asset.Kind == GamePackAssetKind.CaptureModel) > 8
            || (VisionAdapter == "none" && Assets.Any(asset => !asset.Shared &&
                asset.Kind is (GamePackAssetKind.Model or GamePackAssetKind.VisionManifest or GamePackAssetKind.CaptureModel))))
            throw new InvalidDataException("Game pack exceeds resource limits or supplies models without a vision adapter.");
        if (IsTheme && (Assets.Length != 1 || Assets[0].Path != StudioTheme.AssetPath || GameId.Length != 0 || VisionAdapter != "none"
            || !Bindings.IsDefaultOrEmpty || !Tuning.IsDefaultOrEmpty || !Presets.IsDefaultOrEmpty || !Prerequisites.IsDefaultOrEmpty))
            throw new InvalidDataException("A theme can only contain its colors, in " + StudioTheme.AssetPath + ".");
        if (!Prerequisites.IsDefaultOrEmpty)
        {
            if (Prerequisites.Length > 16 || Prerequisites.Any(req => !Identifier(req, 60) || string.Equals(req, Id, StringComparison.Ordinal))
                || Prerequisites.Distinct(StringComparer.Ordinal).Count() != Prerequisites.Length)
                throw new InvalidDataException("Package prerequisites need up to 16 unique valid add-on IDs excluding this package.");
        }
        if (Runtime is { } runtime && (runtime.ContractVersion < 1 || !Text(runtime.Factory, 240)
            || runtime.Factory.Split('.').Any(part => part.Length == 0 || !part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            || !Assets.Any(a => a.Kind == GamePackAssetKind.Runtime && a.Path == runtime.Assembly)))
            throw new InvalidDataException("The runtime must declare a supported contract, factory and checked implementation resources.");
        if (Runtime is { } service && GameId.Length == 0)
        {
            if (service.AiProvider && service.SidebarPage is not null)
                throw new InvalidDataException("An AI provider add-on cannot also declare a standalone sidebar page.");
            if (service.AiProvider)
            {
                if (service.ContractVersion < AiProviderPluginContract)
                    throw new InvalidDataException($"An AI provider add-on requires runtime contract {AiProviderPluginContract} or newer.");
                if (service is not { UiEntry: "", TrainingEntry: "", AuditEntry: "", ExperimentsEntry: "", ModelDirectory: "" }
                    || VisionAdapter != "none" || TrainingAdapter != "none"
                    || Assets.Any(a => a.Kind is not (GamePackAssetKind.Runtime or GamePackAssetKind.Data))
                    || !Bindings.IsDefaultOrEmpty || !Tuning.IsDefaultOrEmpty || !Presets.IsDefaultOrEmpty)
                    throw new InvalidDataException("An AI provider add-on can only declare its runtime and data resources.");
            }
            else if (service.SidebarPage is { } sidebarPage)
            {
                if (service.ContractVersion < WorkspacePluginContract)
                    throw new InvalidDataException($"A sidebar-page add-on requires runtime contract {WorkspacePluginContract} or newer.");
                if (!Identifier(sidebarPage.Id, 40) || ReservedPages.Contains(sidebarPage.Id)
                    || !Text(sidebarPage.Label, 40) || !Identifier(sidebarPage.Icon, 40)
                    || sidebarPage.Order is < 0 or > 10000)
                    throw new InvalidDataException("The sidebar page declaration needs a unique non-reserved id, label, icon and valid order.");
                if (service is not { TrainingEntry: "", AuditEntry: "", ExperimentsEntry: "", ModelDirectory: "" }
                    || !Assets.Any(a => a.Kind == GamePackAssetKind.Ui && a.Path == service.UiEntry)
                    || VisionAdapter != "none" || TrainingAdapter != "none"
                    || Assets.Any(a => a.Kind is not (GamePackAssetKind.Runtime or GamePackAssetKind.Ui or GamePackAssetKind.Data))
                    || !Bindings.IsDefaultOrEmpty || !Tuning.IsDefaultOrEmpty || !Presets.IsDefaultOrEmpty)
                    throw new InvalidDataException("A sidebar-page add-on can only declare its runtime, interface and data resources.");
            }
            else if (service is not { UiEntry: "", TrainingEntry: "", AuditEntry: "", ExperimentsEntry: "", ModelDirectory: "" }
                || VisionAdapter != "none" || Assets.Any(a => a.Kind is not (GamePackAssetKind.Runtime or GamePackAssetKind.Data))
                || !Bindings.IsDefaultOrEmpty || !Tuning.IsDefaultOrEmpty || !Presets.IsDefaultOrEmpty)
            {
                throw new InvalidDataException("An add-on without a game can only declare its runtime and data resources.");
            }
        }
        if (Runtime is { } game && GameId.Length != 0 && (game.SidebarPage is not null || game.AiProvider
            || !Assets.Any(a => a.Kind == GamePackAssetKind.Ui && a.Path == game.UiEntry)
            || !Assets.Any(a => a.Kind == GamePackAssetKind.Workflow && a.Path == game.TrainingEntry)
            || new[] { game.AuditEntry, game.ExperimentsEntry }.Any(path => path is null || (path.Length != 0 && !Assets.Any(a => a.Kind == GamePackAssetKind.Workflow && a.Path == path)))
            || game.ModelDirectory != "capture-models"))
            throw new InvalidDataException("The runtime must declare a supported contract, factory and checked implementation resources.");
        if (Bindings.IsDefault || Bindings.Length > ControlMap.All.Count || Bindings.Any(binding => binding is null || !Enum.IsDefined(binding.Control)
                || !Assets.Any(asset => asset.Path == binding.Script && asset.Kind == GamePackAssetKind.Lua))
            || Bindings.Select(binding => binding.Control).Distinct().Count() != Bindings.Length)
            throw new InvalidDataException("Pack bindings need unique supported controls and declared Lua scripts.");
        if (Tuning.IsDefault || Tuning.Length > 32 || Tuning.Any(control => control is null) || Tuning.Select(control => control.Id).Distinct().Count() != Tuning.Length)
            throw new InvalidDataException("Pack tuning needs up to 32 unique controls.");
        foreach (var control in Tuning)
        {
            if (!Identifier(control.Id, 40) || !Text(control.Label, 80) || !Enum.IsDefined(control.Kind)
                || !double.IsFinite(control.Minimum) || !double.IsFinite(control.Maximum) || !double.IsFinite(control.Step)
                || control.Minimum < -10000 || control.Maximum > 10000 || control.Maximum < control.Minimum || control.Step <= 0
                || control.Choices.IsDefault || control.Choices.Length > 32
                || control.Choices.Any(choice => choice is null || !Text(choice.Label, 80) || !double.IsFinite(choice.Value) || choice.Value < control.Minimum || choice.Value > control.Maximum)
                || (control.Kind == GamePackTuningKind.Choice && (control.Choices.Length == 0 || control.Choices.Select(choice => choice.Value).Distinct().Count() != control.Choices.Length)))
                throw new InvalidDataException("Invalid declarative game-pack tuning control.");
            ValidateValue(control, control.Default);
        }
        if (Presets.IsDefault || Presets.Length > 16 || Presets.Any(preset => preset is null || !Text(preset.Name, 80)))
            throw new InvalidDataException("A pack can contain up to 16 named tuning presets.");
        foreach (var preset in Presets) _ = ResolveTuning(preset.Values);
    }
    internal ImmutableDictionary<string, double> ResolveTuning(IReadOnlyDictionary<string, double> overrides)
    {
        ValidateNumbers(overrides);
        if (overrides.Keys.Any(key => !Tuning.Any(control => control.Id == key))) throw new InvalidDataException("Unknown game-pack tuning control.");
        return Tuning.ToImmutableDictionary(control => control.Id, control =>
        { double value = overrides.TryGetValue(control.Id, out var selected) ? selected : control.Default; ValidateValue(control, value); return value; });
    }
    private static void ValidateValue(GamePackTuning control, double value)
    {
        if (!double.IsFinite(value) || value < control.Minimum || value > control.Maximum
            || (control.Kind == GamePackTuningKind.Choice ? !control.Choices.Any(choice => choice.Value == value)
                : Math.Abs((value - control.Minimum) / control.Step - Math.Round((value - control.Minimum) / control.Step)) > 1e-6))
            throw new InvalidDataException("Tuning value is outside the pack's declared range/choices.");
    }
}
