using System.Text.Json.Serialization;

namespace EliteScriptStudio.RemotePlay;

// The control channel and the nested JSON strings have fixed wire shapes.
// Keep them statically discoverable in the trimmed local player as well.
internal sealed record Handshake(string Type, string Version, string Id, string Cv);
internal sealed record Authorization(string Message, string AccessKey);
internal sealed record Keyframe(string Message, bool IfrRequested);
internal sealed record GamepadChange(string Message, int GamepadIndex, bool WasAdded);
internal sealed record StreamConfig(string Type, string Target, string Id, string Cv, string Content);
internal sealed record SystemUiConfig(int[] Version, int[] SystemUis);
internal sealed record OrientationConfig(int Orientation);
internal sealed record TouchConfig(bool TouchInputEnabled);
internal sealed record VideoSize(int Width, int Height);
internal sealed record VideoPreference(string Message, string Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VideoSize? Resolution,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VideoSize? Dimensions,
    [property: JsonPropertyName("maxFPS"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxFps);
internal sealed record ResolutionUpdate(string Message, string ResolutionAlias);
internal sealed record DimensionsConfig(int Horizontal, int Vertical, int PreferredWidth, int PreferredHeight,
    int SafeAreaLeft, int SafeAreaTop, int SafeAreaRight, int SafeAreaBottom, bool SupportsCustomResolution);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Handshake))]
[JsonSerializable(typeof(Authorization))]
[JsonSerializable(typeof(Keyframe))]
[JsonSerializable(typeof(GamepadChange))]
[JsonSerializable(typeof(StreamConfig))]
[JsonSerializable(typeof(SystemUiConfig))]
[JsonSerializable(typeof(OrientationConfig))]
[JsonSerializable(typeof(TouchConfig))]
[JsonSerializable(typeof(DimensionsConfig))]
[JsonSerializable(typeof(VideoPreference))]
[JsonSerializable(typeof(ResolutionUpdate))]
internal sealed partial class GStreamerMessages : JsonSerializerContext;
