namespace AccessRelayStudio.Core;

// A shared title groups the controls in the player. LaunchIds separately opt
// an add-on into opening its workspace automatically when a title gets focus.
internal sealed record PlayerPlugin(IVisionGamePlugin Plugin, uint? TitleId, uint[] LaunchIds);

internal readonly record struct PlayerPlugins(
    IVisionGamePlugin? Primary, IVisionGamePlugin? Autopilot, IVisionGamePlugin? Movement)
{
    internal VisionPlayerMenu? AddCompanions(VisionPlayerMenu? menu, VisionSettings settings,
        string? activePilot, string? enabledMovement)
    {
        if (Autopilot?.DescribePlayerMenu(settings) is { } pilot)
            menu = VisionPlayerMenu.WithAutopilot(menu, pilot, Autopilot.Id, Autopilot.Id == activePilot);
        return Movement?.DescribePlayerMenu(settings) is { } controls
            ? VisionPlayerMenu.WithMovement(menu, controls, Movement.Id, Movement.Id == enabledMovement)
            : menu;
    }
}

internal sealed class PlayerPluginCatalog(PlayerPlugin[] entries)
{
    internal IVisionGamePlugin? MatchXboxTitle(uint id)
    {
        IVisionGamePlugin? match = null;
        foreach (var entry in entries)
        {
            if (id == 0 || !entry.LaunchIds.Contains(id)) continue;
            if (match is not null) return null;
            match = entry.Plugin;
        }
        return match;
    }

    internal PlayerPlugins Resolve(bool direct, uint focusedTitle, IVisionGamePlugin? selected,
        string? activePilot, string? enabledMovement)
    {
        // A missing or unfocused Xbox title must never inherit the last workspace.
        if (direct && focusedTitle == 0) return default;
        var current = entries.FirstOrDefault(e => e.Plugin.Id == selected?.Id);
        if (!direct && current is null) return default;
        var launch = direct ? MatchXboxTitle(focusedTitle) : null;
        // Some titles report a second ID. A unique launch match also identifies
        // the canonical title shared by its companion add-ons.
        uint? title = direct
            ? entries.FirstOrDefault(e => e.Plugin == launch)?.TitleId ?? focusedTitle
            : current?.TitleId;
        bool Matches(PlayerPlugin entry) =>
            (title.HasValue && entry.TitleId == title) ||
            (direct ? entry.LaunchIds.Contains(focusedTitle) : entry == current);

        var candidates = entries.Where(Matches).Select(e => e.Plugin).ToArray();
        IVisionGamePlugin? Choose<T>(string? enabled)
        {
            var choices = candidates.Where(p => p is T).ToArray();
            return choices.FirstOrDefault(p => p.Id == enabled)
                ?? choices.FirstOrDefault(p => p.Id == selected?.Id)
                ?? choices.FirstOrDefault(p => p == launch)
                ?? (choices.Length == 1 ? choices[0] : null);
        }

        var primary = current is not null && Matches(current) &&
            selected is not (IVisionAutopilotPlugin or IVisionMovementPlugin) ? selected : null;
        return new(primary, Choose<IVisionAutopilotPlugin>(activePilot), Choose<IVisionMovementPlugin>(enabledMovement));
    }
}
