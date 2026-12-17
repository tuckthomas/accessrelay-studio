using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace EliteScriptStudio.Desktop;

public sealed partial class PlayerOverlayButton : Button
{
    private readonly InputSystemCursor _hand = InputSystemCursor.Create(InputSystemCursorShape.Hand);
    private readonly InputSystemCursor _arrow = InputSystemCursor.Create(InputSystemCursorShape.Arrow);

    public PlayerOverlayButton()
    {
        ProtectedCursor = _hand;
        IsEnabledChanged += (_, _) => ProtectedCursor = IsEnabled ? _hand : _arrow;
    }
}
