namespace AccessRelayStudio.Core;

/// <summary>Recording switches that Studio adds to every plugin's menu in the player. A plugin does not have to provide them.</summary>
internal static class PlayerRecordingControls
{
    internal const string Game = "studio.recordGame", Diagnostics = "studio.recordDiagnostics";

    internal static VisionPlayerMenu Add(VisionPlayerMenu menu, bool canRecord, bool recordingGame, bool recordingDiagnostics) => menu with
    {
        Controls =
        [
            new(Game, "Record game", VisionPlayerControlKind.Toggle, Enabled: canRecord || recordingGame, BoolValue: recordingGame),
            new(Diagnostics, "Record diagnostics", VisionPlayerControlKind.Toggle, Enabled: canRecord || recordingDiagnostics, BoolValue: recordingDiagnostics),
            .. menu.Controls.Where(control => control.Id is not (Game or Diagnostics))
        ]
    };
}
