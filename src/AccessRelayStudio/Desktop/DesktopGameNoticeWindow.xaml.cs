using System.Runtime.InteropServices;
using AccessRelayStudio.Vision;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace AccessRelayStudio.Desktop;

/// <summary>A message over another app's window. It never takes focus, so the game keeps its controller input.</summary>
public sealed partial class DesktopGameNoticeWindow : Window
{
    private RectInt32 _game;
    private int _request;
    private bool _closing;
    internal nint Handle { get; }
    internal bool IsShown => !_closing && Notice.IsShown;

    internal DesktopGameNoticeWindow()
    {
        InitializeComponent();
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = presenter.IsMinimizable = presenter.IsMaximizable = false;
        presenter.PreferredMinimumWidth = presenter.PreferredMinimumHeight = 1;
        AppWindow.IsShownInSwitchers = false;
        const int exStyle = -20, noActivate = 0x08000000;
        SetWindowLongPtrW(Handle, exStyle, GetWindowLongPtrW(Handle, exStyle) | noActivate);
        int corner = 2; // DWMWCP_ROUND
        _ = DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref corner, sizeof(int));
        // Text can only be measured reliably once it is on screen.
        Notice.SizeChanged += (_, _) => Fit();
    }

    internal async void Show(string message, RectInt32 game)
    {
        if (_closing) return;
        int request = ++_request;
        _game = game;
        Notice.Show(message);
        Fit();
        AppWindow.Show(false);
        await Task.Delay(4000);
        if (!_closing && request == _request) Hide();
    }

    internal void Hide()
    {
        if (_closing) return;
        _request++;
        Notice.Hide();
        AppWindow.Hide();
    }

    internal void Follow(RectInt32 game)
    {
        if (_closing || _game.Equals(game)) return;
        _game = game;
        if (Notice.IsShown) Fit();
    }

    private void Fit()
    {
        if (_closing || !Notice.IsShown || _game.Width <= 0) return;
        // Move to the game's display first, so the text is measured at that display's scale.
        AppWindow.Move(new(_game.X + _game.Width / 2, _game.Y + _game.Height / 2));
        double scale = Math.Max(96u, GetDpiForWindow(Handle)) / 96d;
        Notice.Measure(new Size(Math.Max(120, _game.Width / scale - 28), double.PositiveInfinity));
        int width = Math.Max(1, (int)Math.Ceiling(Notice.DesiredSize.Width * scale) + 2);
        int height = Math.Max(1, (int)Math.Ceiling(Notice.DesiredSize.Height * scale) + 2);
        AppWindow.MoveAndResize(new(_game.X + (_game.Width - width) / 2,
            _game.Y + _game.Height - height - (int)Math.Round(16 * scale), width, height));
    }

    /// <summary>A shared player color as a COLORREF, including the Windows contrast theme's color.</summary>
    internal uint Color(string key) => NoticeRoot.Resources[key] is SolidColorBrush { Color: var c } ? (uint)(c.R | c.G << 8 | c.B << 16) : 0x00FFFFFF;

    internal uint Color(PoseTone tone) => Color(tone switch
    {
        PoseTone.Defender => "PoseDefenderOutline",
        PoseTone.Teammate => "PoseTeammateOutline",
        _ => "PoseOutline"
    });

    internal void Destroy()
    {
        if (_closing) return;
        _closing = true;
        if (AppWindow.IsVisible) AppWindow.Hide();
        Close();
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
