using System.Text.Json;
using System.Text.Json.Serialization;

namespace AccessRelayStudio.Core;

internal sealed record VisionObjectWeights(string File, long Bytes, string Sha256)
{
    internal GamePackAsset Asset(bool half) => new(half ? SharedPoseStore.ObjectsHalfPath : SharedPoseStore.ObjectsFullPath,
        GamePackAssetKind.CaptureModel, Bytes, Sha256) { Shared = true };
}

/// <summary>Order is always oldest to newest. Each earlier frame must be SpacingMs apart, within ToleranceMs.
/// The worker never repeats a frame to fill a gap.</summary>
internal sealed record VisionObjectInput(int Width, int Height, int Frames = 1, double SpacingMs = 0, double ToleranceMs = 0,
    double Scale = 1 / 255d, double[]? Mean = null, double[]? Deviation = null, string Color = "rgb", int Padding = 114,
    string Letterbox = "topLeft", string Resize = "nearest", VisionCrop? Region = null);

/// <summary>"yolo" is one [1, 4 + classes, N] output of center x, center y, width, height and class scores.
/// "corners" is [1, N, 4] left, top, right, bottom boxes followed by [1, N, classes] scores.
/// Boxes are in input pixels and scores are from 0 to 1.</summary>
internal sealed record VisionObjectOutput(string Layout, double ScoreThreshold, double IouThreshold = .5,
    int MaximumObjects = 16, bool Suppress = true);

/// <summary>Everything the host needs to run one title's detector. Game rules belong to the add-ons.</summary>
internal sealed record VisionObjectManifest
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };

    public int SchemaVersion { get; init; } = 1;
    public string Kind { get; init; } = "";
    public string Id { get; init; } = "";
    public string Version { get; init; } = "";
    public string License { get; init; } = "";
    public uint? XboxTitleId { get; init; }
    public string GameId { get; init; } = "";
    public string[] Classes { get; init; } = [];
    public VisionObjectInput? Input { get; init; }
    public VisionObjectOutput? Output { get; init; }
    // Frames also used by the pose model are admitted sooner, so both describe the same moment.
    public double IntervalMs { get; init; } = 30;
    public double MaximumSkewMs { get; init; } = 34;
    public double MaximumAgeMs { get; init; } = 150;
    // A CPU benchmark must fit this limit before the host uses the full-precision weights.
    public double CpuBudgetMs { get; init; } = 30;
    public VisionObjectWeights? Fp16 { get; init; }
    public VisionObjectWeights? Fp32 { get; init; }

    [JsonIgnore] internal string TitleKey => XboxTitleId is { } title ? $"xbox-{title}" : $"game-{GameId}";
    [JsonIgnore] internal string ModelId => $"{Id}@{Version}";

    internal static VisionObjectManifest Parse(ReadOnlySpan<byte> json)
    {
        VisionObjectManifest? value;
        try { value = JsonSerializer.Deserialize<VisionObjectManifest>(json, Json); }
        catch (JsonException error) { throw new InvalidDataException("The detector manifest is not valid JSON.", error); }
        if (value is null) throw new InvalidDataException("The detector manifest is empty.");
        value.Validate();
        return value;
    }

    internal void Validate()
    {
        static bool Within(double value, double minimum, double maximum) => double.IsFinite(value) && value >= minimum && value <= maximum;
        static void Require(bool ok, string message) { if (!ok) throw new InvalidDataException(message); }
        Require(SchemaVersion == 1 && Kind == "object-detector", "This is not a supported detector manifest.");
        Require(GamePackManifest.Identifier(Id, 60) && GamePackManifest.Identifier(Version, 40), "The detector needs a valid ID and version.");
        Require(!string.IsNullOrWhiteSpace(License) && License.Length <= 300 && !License.Any(char.IsControl), "The detector needs its license.");
        Require(XboxTitleId is > 0 || XboxTitleId is null && GamePackManifest.Identifier(GameId, 60), "The detector needs one game title.");
        Require(Classes is { Length: >= 1 and <= 16 } && Classes.All(c => GamePackManifest.Identifier(c, 40))
            && Classes.Distinct(StringComparer.Ordinal).Count() == Classes.Length, "The detector needs 1 to 16 unique class labels.");
        // The capture thumbnail is limited to 1024 pixels on a side.
        Require(Input is { } i && i.Width is >= 32 and <= 1024 && i.Height is >= 32 and <= 1024 && i.Width % 32 == 0 && i.Height % 32 == 0
            && i.Frames is >= 1 and <= 3 && Within(i.Scale, 1e-6, 1) && i.Padding is >= 0 and <= 255
            && i.Color is "rgb" or "bgr", "The detector input must be static, a multiple of 32 and at most 1024 pixels.");
        Require(Input!.Letterbox == "topLeft" && Input.Resize == "nearest", "The detector must use the host's resize and letterbox.");
        Require(Input.Frames == 1 || Within(Input.SpacingMs, 8, 100) && Within(Input.ToleranceMs, 1, Input.SpacingMs / 2),
            "A multiple-frame detector must declare its frame spacing and tolerance.");
        foreach (var values in new[] { Input.Mean, Input.Deviation })
            Require(values is null || values.Length == 3 && values.All(v => Within(v, -1000, 1000)), "Detector normalization needs three values.");
        Require(Input.Deviation is null || Input.Deviation.All(v => v > 0), "Detector normalization cannot divide by zero.");
        Input.Region?.Validate();
        Require(Output is { } o && o.Layout is "yolo" or "corners", "Unknown detector output layout.");
        Require(Within(Output!.ScoreThreshold, .01, .99) && Within(Output.IouThreshold, .05, .95) && Output.MaximumObjects is >= 1 and <= 64,
            "The detector thresholds are out of range.");
        Require(Within(IntervalMs, 8, 200) && Within(MaximumSkewMs, 1, 100) && Within(MaximumAgeMs, 20, 500) && Within(CpuBudgetMs, 5, 200),
            "The detector timing limits are out of range.");
        Require(Fp16 is not null || Fp32 is not null, "The detector needs at least one set of weights.");
        foreach (var weights in new[] { Fp16, Fp32 })
            Require(weights is null || weights.Bytes is > 0 and <= 128L * 1024 * 1024 && GamePackManifest.Hash(weights.Sha256)
                && weights.Sha256 == weights.Sha256.ToLowerInvariant() && Path.GetFileName(weights.File) == weights.File
                && weights.File.EndsWith(".onnx", StringComparison.Ordinal), "Invalid detector weights. Check the file name, size and SHA-256.");
    }
}

/// <summary>An add-on that reads the title's detector and the first class it needs.</summary>
internal readonly record struct VisionObjectSubscriber(PoseGame Addon, string RequiredClass);

/// <summary>The default applies to every title. A title or one add-on can override it.</summary>
internal sealed record VisionObjectModes(VisionObjectMode Default, Dictionary<string, VisionObjectMode> Overrides)
{
    internal static VisionObjectModes Initial => new(VisionObjectMode.Heuristics, []);
    internal VisionObjectMode For(PoseGame addon) => Overrides.GetValueOrDefault(addon.PluginKey, Overrides.GetValueOrDefault(addon.Key, Default));
    internal VisionObjectModes With(string key, string value)
    {
        VisionObjectMode? mode = value switch
        {
            "auto" => VisionObjectMode.Auto,
            "compare" => VisionObjectMode.Compare,
            "heuristics" => VisionObjectMode.Heuristics,
            "inherit" when key.Length > 0 => null,
            _ => throw new InvalidDataException("Choose Auto, Shadow compare or Heuristics only.")
        };
        if (key.Length == 0) return this with { Default = mode!.Value };
        var overrides = new Dictionary<string, VisionObjectMode>(Overrides);
        if (mode is { } selected) overrides[key] = selected;
        else overrides.Remove(key);
        return new(Default, overrides);
    }
    internal static string Name(VisionObjectMode mode) => mode switch
    { VisionObjectMode.Auto => "auto", VisionObjectMode.Compare => "compare", _ => "heuristics" };
}
