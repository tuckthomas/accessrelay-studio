using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
