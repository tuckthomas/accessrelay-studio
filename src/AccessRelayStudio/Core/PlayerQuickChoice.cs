namespace AccessRelayStudio.Core;

internal static class PlayerQuickChoice
{
    internal static (VisionPlayerControl? Control, VisionPlayerControlOption? Selected) Resolve(VisionPlayerMenu? menu)
    {
        if (menu is null || string.IsNullOrWhiteSpace(menu.QuickChoiceControlId)) return (null, null);
        var control = menu.Controls.FirstOrDefault(c => c.Id == menu.QuickChoiceControlId);
        if (control?.Options is not { Count: > 0 } options) return (control, null);
        var selected = options.FirstOrDefault(o => o.Id == control.SelectedOptionId) ?? options[0];
        return (control, selected);
    }

    internal static (string ControlId, string OptionId)? Next(VisionPlayerMenu? menu)
    {
        var (control, _) = Resolve(menu);
        if (control is not { Enabled: true, Options: { Count: > 1 } options }) return null;
        for (int i = 0; i < options.Count; i++)
            if (options[i].Id == control.SelectedOptionId)
                return (control.Id, options[(i + 1) % options.Count].Id);
        return (control.Id, options[0].Id);
    }

    internal static string? ChangedLabel(VisionPlayerMenu? previous, VisionPlayerMenu? current)
    {
        if (previous is null || current is null || previous.Title != current.Title ||
            previous.QuickChoiceControlId != current.QuickChoiceControlId) return null;
        var (before, oldOption) = Resolve(previous);
        var (after, newOption) = Resolve(current);
        if (oldOption is null || newOption is null || oldOption.Id == newOption.Id ||
            before?.SelectedOptionId != oldOption.Id || after?.SelectedOptionId != newOption.Id) return null;
        return newOption.Label;
    }
}
