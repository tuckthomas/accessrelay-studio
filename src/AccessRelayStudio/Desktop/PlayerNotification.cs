using AccessRelayStudio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AccessRelayStudio.Desktop;

/// <summary>A message over the game, with an optional button beside it. Declare one TextBlock and at most
/// one Button inside it. It never takes focus or controller input by itself.</summary>
public sealed partial class PlayerNotification : Grid
{
    public PlayerNotification()
    {
        ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
    }

    private TextBlock Message => Children.OfType<TextBlock>().First();
    private Button? Action => Children.OfType<Button>().FirstOrDefault();
    internal bool IsShown => Visibility == Visibility.Visible;
    internal string Text => Message.Text;

    internal void Apply(NotificationOverlay overlay)
    {
        Message.FontSize = overlay.FontSize;
        double pad = overlay.FontSize * 4d / 7;
        Padding = new Thickness(overlay.FontSize, pad, overlay.FontSize, pad);
        // Clear local overrides first, including when restoring the theme defaults.
        Message.ClearValue(TextBlock.ForegroundProperty);
        ClearValue(BackgroundProperty);
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return;
        if (overlay.TextColor is { } ink) Message.Foreground = new SolidColorBrush(Parse(ink));
        if (overlay.BackgroundColor is not null || overlay.Transparency != 0)
        {
            var color = overlay.BackgroundColor is { } fill ? Parse(fill) :
                Background is SolidColorBrush current ? current.Color : Microsoft.UI.Colors.Black;
            Background = new SolidColorBrush(color) { Opacity = overlay.Opacity };
        }

        static Windows.UI.Color Parse(string hex) => Windows.UI.Color.FromArgb(255,
            Convert.ToByte(hex[1..3], 16), Convert.ToByte(hex[3..5], 16), Convert.ToByte(hex[5..], 16));
    }

    internal void Show(string message)
    {
        bool opened = !IsShown;
        Visibility = Visibility.Visible;
        DesktopAnnouncement.Update(Message, this, message, repeat: opened);
    }

    internal void Hide() => Visibility = Visibility.Collapsed;

    /// <summary>Stack the action in a narrow window or at large Windows text sizes.</summary>
    internal void Fit(double width)
    {
        if (!IsShown || Action is not { Visibility: Visibility.Visible } action) return;
        var space = new Size(double.PositiveInfinity, double.PositiveInfinity);
        Message.Measure(space);
        action.Measure(space);
        bool stack = Message.DesiredSize.Width + action.DesiredSize.Width - action.Margin.Left + 10
            > width - Padding.Left - Padding.Right;
        SetColumn(action, stack ? 0 : 1);
        SetRow(action, stack ? 1 : 0);
        action.Margin = stack ? new Thickness(0, 8, 0, 0) : new Thickness(10, 0, 0, 0);
    }
}
