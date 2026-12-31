using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using Microsoft.UI.Composition;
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
    private NotificationOverlay _appearance = NotificationOverlay.Default;
    private int _request;
    private bool _closing;
    internal nint Handle { get; }
    internal bool IsShown => !_closing && (Notice.IsShown || StreamHud.Visibility == Visibility.Visible);

    // Let the underlying game show through the XAML brush, including the rounded corners.
    private sealed partial class ClearBackdrop : SystemBackdrop
    {
        // The system backdrop contract takes a Windows.UI.Composition brush.
        private Windows.UI.Composition.Compositor? _compositor;

        protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
        {
            base.OnTargetConnected(target, root);
            _compositor = new();
            target.SystemBackdrop = _compositor.CreateColorBrush(Microsoft.UI.Colors.Transparent);
        }

        protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
        {
            target.SystemBackdrop = null;
            _compositor?.Dispose();
            _compositor = null;
            base.OnTargetDisconnected(target);
        }
    }

    internal DesktopGameNoticeWindow(nint owner = 0)
    {
        InitializeComponent();
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = presenter.IsMinimizable = presenter.IsMaximizable = false;
        presenter.PreferredMinimumWidth = presenter.PreferredMinimumHeight = 1;
        AppWindow.IsShownInSwitchers = false;
        SystemBackdrop = new ClearBackdrop();
        const int exStyle = -20, noActivate = 0x08000000, transparent = 0x20;
        SetWindowLongPtrW(Handle, exStyle, GetWindowLongPtrW(Handle, exStyle) | noActivate | transparent);
        if (owner != 0) SetWindowLongPtrW(Handle, -8 /* GWLP_HWNDPARENT */, owner);
        int corner = 1; // The XAML panel draws its own corners.
        _ = DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref corner, sizeof(int));
        EnableTransparentClient();
        // Text can only be measured reliably once it is on screen.
        Notice.SizeChanged += (_, _) => Fit();
        StreamHud.SizeChanged += (_, _) => Fit();
    }

    // Both XAML and the desktop compositor must preserve the background alpha.
    // Keep the blur region outside the window so the game picture stays sharp.
    private void EnableTransparentClient()
    {
        var frame = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        _ = DwmExtendFrameIntoClientArea(Handle, ref frame);
        nint region = CreateRectRgn(-2, -2, -1, -1);
        if (region == 0) return;
        try
        {
            var options = new BlurBehind { Flags = 3 /* ENABLE | BLURREGION */, Enabled = 1, Region = region };
            _ = DwmEnableBlurBehindWindow(Handle, ref options);
        }
        finally { DeleteObject(region); }
    }

    internal void SetAppearance(NotificationOverlay appearance)
    {
        if (_appearance == appearance) return;
        _appearance = appearance;
        if (!IsShown) return;
        Notice.Apply(appearance);
        Fit();
    }

    internal async void Show(string message, RectInt32 game)
    {
        if (_closing) return;
        int request = ++_request;
        _game = game;
        Notice.Apply(_appearance);
        Notice.Show(message);
        Fit();
        AppWindow.Show(false);
        await Task.Delay(4000);
        if (!_closing && request == _request) Hide();
    }

    // On the HWND video path a dedicated, non-activating instance stays above the
    // opaque child window. It has no notification timeout or live announcement.
    private readonly StreamReadingStrip _strip = new();
    internal void ShowStatistics(StreamReading[] readings, RectInt32 game)
    {
        if (_closing || game.Width <= 0 || game.Height <= 0) return;
        if (!AppWindow.IsVisible) AppWindow.Move(new(game.X + game.Width / 2, game.Y + game.Height / 2));
        double scale = Math.Max(96u, GetDpiForWindow(Handle)) / 96d;
        bool layoutChanged = _strip.Update(StreamReadings, readings,
            game.Width / scale - StreamHud.Padding.Left - StreamHud.Padding.Right);
        if (!layoutChanged && IsShown && _game.Equals(game)) return;
        _game = game;
        StreamHud.Visibility = Visibility.Visible;
        Fit();
        if (!AppWindow.IsVisible) AppWindow.Show(false);
    }

    internal void Hide()
    {
        if (_closing) return;
        _request++;
        Notice.Hide();
        StreamHud.Visibility = Visibility.Collapsed;
        AppWindow.Hide();
    }

    internal void Follow(RectInt32 game)
    {
        if (_closing || _game.Equals(game)) return;
        _game = game;
        if (IsShown) Fit();
    }

    private void Fit()
    {
        if (!IsShown || _game.Width <= 0 || _game.Height <= 0) return;
        // Move to the game's display first, so the text is measured at that display's scale.
        if (!AppWindow.IsVisible && Notice.IsShown)
            AppWindow.Move(new(_game.X + _game.Width / 2, _game.Y + _game.Height / 2));
        double scale = Math.Max(96u, GetDpiForWindow(Handle)) / 96d;
        int mx = (int)Math.Round(14 * scale), my = (int)Math.Round(16 * scale);
        bool statistics = StreamHud.Visibility == Visibility.Visible;
        int limit = statistics ? _game.Width : Math.Max(1, _game.Width - 2 * mx);
        FrameworkElement panel = statistics ? StreamHud : Notice;
        panel.Measure(new Size(limit / scale, double.PositiveInfinity));
        int width = Math.Clamp((int)Math.Ceiling(panel.DesiredSize.Width * scale) + 2, 1, limit);
        int height = Math.Clamp((int)Math.Ceiling(panel.DesiredSize.Height * scale) + 2, 1, _game.Height);
        int x = statistics ? _game.Width - width : NotificationOverlay.Offset(_game.Width, width, mx, _appearance.Column);
        int y = statistics ? 0 : NotificationOverlay.Offset(_game.Height, height, my, _appearance.Row);
        AppWindow.MoveAndResize(new(_game.X + x, _game.Y + y, width, height));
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

    [StructLayout(LayoutKind.Sequential)] private struct Margins { public int Left, Right, Top, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct BlurBehind { public uint Flags; public int Enabled; public nint Region; public int Transition; }
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(nint window, ref Margins margins);
    [DllImport("dwmapi.dll")] private static extern int DwmEnableBlurBehindWindow(nint window, ref BlurBehind options);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
