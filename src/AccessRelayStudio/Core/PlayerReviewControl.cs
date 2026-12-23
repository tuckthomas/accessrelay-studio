namespace AccessRelayStudio.Core;

/// <summary>The button Studio adds to a plugin's player menu to correct timing from the last shot.</summary>
internal static class PlayerReviewControl
{
    internal const string Id = "studio.reviewLastShot";

    internal static VisionPlayerMenu Add(VisionPlayerMenu menu, bool available) => menu with
    {
        Controls = [new(Id, BuiltInScripts.ReviewLastShot.Name, VisionPlayerControlKind.Action, Enabled: available),
            .. menu.Controls.Where(control => control.Id != Id)]
    };
}
