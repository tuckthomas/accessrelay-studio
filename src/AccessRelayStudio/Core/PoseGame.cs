namespace AccessRelayStudio.Core;

internal sealed record PoseGame(string PluginId, string Key, string Name, int IntervalMs)
{
    internal string PluginName { get; init; } = PluginId;
    internal string PluginKey => $"addon-{PluginId}";
    internal const int RightStickMs = 30;
    internal const int ShotMs = 40;
    internal const int MovementMs = 80;

    internal static PoseGame From(GamePackManifest manifest, bool rightStick) =>
        new(manifest.GameId, manifest.XboxTitleId is { } title ? $"xbox-{title}" : $"game-{manifest.GameId}",
            manifest.GameName.Length > 0 ? manifest.GameName : manifest.Name,
            rightStick ? RightStickMs : manifest.TrainingAdapter != "none" ? ShotMs : MovementMs)
        { PluginName = manifest.Name };
}
