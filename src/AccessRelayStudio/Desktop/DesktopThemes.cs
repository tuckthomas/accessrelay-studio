using System.Text.Json.Serialization;
using AccessRelayStudio.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace AccessRelayStudio.Desktop;

internal sealed record InstalledTheme(string Id, string Name, string Version, [property: JsonIgnore] StudioTheme Theme)
{
    public string Base => Theme.Base;
    public IReadOnlyDictionary<string, string> Colors => Theme.Colors;
}

/// <summary>Colors for the parts of Studio's window that Windows draws.</summary>
internal static class DesktopThemes
{
    internal static Windows.UI.Color Color(string mode, StudioTheme? theme, string name)
    {
        var (a, r, g, b) = StudioTheme.Parse(StudioTheme.Resolve(mode, theme, name));
        return ColorHelper.FromArgb(a, r, g, b);
    }

    /// <summary>Recolors the shared brushes from App.xaml. The Windows contrast theme has its own, which stay as they are.</summary>
    internal static void ApplyBrushes(string mode, StudioTheme? theme)
    {
        if (Microsoft.UI.Xaml.Application.Current.Resources.ThemeDictionaries[mode == "dark" ? "Dark" : "Light"] is not ResourceDictionary brushes) return;
        foreach (var (key, name) in StudioThemeColors.AppBrushes)
            if (brushes[key] is SolidColorBrush brush) brush.Color = Color(mode, theme, name);
    }
}
