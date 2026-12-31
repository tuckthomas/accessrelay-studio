using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace AccessRelayStudio.Desktop;

// One top-level window for the lifetime of the stream. Video and controls share
// the WinUI compositor when the runtime supports a D3D12 composition swap chain.
public sealed partial class DesktopXboxPlayer : Window
{
    private const uint StopCommand = 0x6040;
    private const uint FullScreenCommand = 0x6050;
    private const uint SystemCommand = 0x112, KeyDown = 0x100;
    private readonly OverlappedPresenter _windowed;
    private readonly nint _frame;
    private readonly WindowSubclass _handleMessage;
    private uint _windowDpi;
    private bool _closing;
    internal event Action? StopRequested;
    private nint _videoWindow;
    internal event Action? CloseRequested;
    internal bool IsClosing => _closing;

    internal DesktopXboxPlayer(WindowId studio)
    {
        _handleMessage = HandleMessage;
        _frame = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        try
        {
            InitializeComponent();
            // An unowned window can be switched and minimized independently.
            // The capture picker already excludes every window in this process.
            AppWindow.IsShownInSwitchers = true;
            if (File.Exists(PlayerIcon)) AppWindow.SetIcon(PlayerIcon);
            SetTaskbarProperties(clear: false);
            _windowed = (OverlappedPresenter)AppWindow.Presenter;
            // Keep the standard Windows frame, caption buttons, Snap and system menu.
            // Only the full-screen presenter should take over the entire display.
            _windowed.SetBorderAndTitleBar(true, true);
            _windowed.IsResizable = _windowed.IsMinimizable = _windowed.IsMaximizable = true;
            StyleTitleBar();
            PositionWindow(studio);
            if (!SetWindowSubclass(_frame, _handleMessage, StopCommand, 0))
                throw new InvalidOperationException("The player could not register its Stop All shortcut.");
            nint menu = GetSystemMenu(_frame, false);
            if (menu != 0)
            {
                AppendMenuW(menu, 0, FullScreenCommand, "Toggle &full screen\tF11");
                AppendMenuW(menu, 0, StopCommand, "Stop &All\tF9");
            }
            InitializeControls();
            PlayerRoot.KeyDown += PlayerKeyDown;
            PlayerRoot.SizeChanged += (_, _) => LayoutPlayer();
            VideoArea.DoubleTapped += (_, _) => ToggleFullScreen();
            VideoArea.Tapped += (_, _) => ShowPanel(Panel.Grip);
            VideoArea.RightTapped += (_, _) => ShowPanel(Panel.Options);
            VideoArea.PointerEntered += (_, _) => UpdateVideoCursor();
            VideoArea.PointerMoved += (_, _) => UpdateVideoCursor();
            VideoArea.PointerExited += (_, _) => _pointerOnVideo = false;
            RegisterDrag(VideoArea);
            RegisterDrag(Grip);
            Activated += PlayerActivated;
            AppWindow.Changed += WindowChanged;
            AppWindow.Closing += Closing;
        }
        catch { Destroy(); throw; }
    }

    private bool FullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    private void StyleTitleBar()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported() || Rail.Background is not SolidColorBrush background ||
            Grip.Foreground is not SolidColorBrush ink) return;
        var bar = AppWindow.TitleBar;
        bar.BackgroundColor = bar.ButtonBackgroundColor = background.Color;
        bar.ForegroundColor = bar.ButtonForegroundColor = ink.Color;
        bar.InactiveBackgroundColor = bar.ButtonInactiveBackgroundColor = background.Color;
    }

    private SizeInt32 UpdateWindowLimits(uint dpi)
    {
        // Keep enough space for the compact controls when crossing displays.
        _windowDpi = dpi;
        var outer = AppWindow.Size;
        var client = AppWindow.ClientSize;
        var frame = new SizeInt32(outer.Width - client.Width, outer.Height - client.Height);
        _windowed.PreferredMinimumWidth = (int)Math.Ceiling(380 * dpi / 96d) + frame.Width;
        _windowed.PreferredMinimumHeight = (int)Math.Ceiling(252 * dpi / 96d) + frame.Height;
        return frame;
    }

    private void PositionWindow(WindowId studio)
    {
        var area = DisplayArea.GetFromWindowId(studio, DisplayAreaFallback.Nearest).WorkArea;
        // Measure the native frame on Studio's display before centering the 16:9 picture.
        AppWindow.Move(new PointInt32(area.X, area.Y));
        var frame = UpdateWindowLimits(GetDpiForWindow(_frame));
        int unit = Math.Max(1, (int)Math.Min((area.Width * .85 - frame.Width) / 16, (area.Height * .85 - frame.Height) / 9));
        int w = unit * 16 + frame.Width, h = unit * 9 + frame.Height;
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
    }

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_closing) return;
        if (args.DidPresenterChange) UpdateFullScreen();
        uint dpi = GetDpiForWindow(_frame);
        bool scaleChanged = dpi != _windowDpi && !FullScreen && _windowed.State != OverlappedPresenterState.Minimized;
        if (scaleChanged) UpdateWindowLimits(dpi);
        if (args.DidPresenterChange || args.DidSizeChange || scaleChanged) LayoutPlayer();
        else if (args.DidPositionChange)
        {
            FollowSurfaceNotice();
            FollowStreamOverlay();
        }
    }

    private void ToggleFullScreen()
    {
        if (_closing) return;
        CancelDrag();
        if (FullScreen) AppWindow.SetPresenter(_windowed);
        else AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        ShowPanel(Panel.Grip);
    }

    internal void Show()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        DesktopEnvironment.Present(this);
        LayoutPlayer();
    }

    private void Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        AppWindow.Hide();
        CloseRequested?.Invoke();
    }

    private void PlayerKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (Shortcut(args.Key, args.KeyStatus.WasKeyDown)) args.Handled = true;
        else if (_panel != Panel.Grip && args.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)
        {
            MoveFocus(args.Key is VirtualKey.Right or VirtualKey.Down ? 1 : -1);
            args.Handled = true;
        }
    }

    private bool Shortcut(VirtualKey key, bool repeated)
    {
        if (key == VirtualKey.F9)
        {
            if (!repeated) StopRequested?.Invoke();
            return true;
        }
        if (key == VirtualKey.F11 || key == VirtualKey.Escape && FullScreen)
        {
            if (!repeated) ToggleFullScreen();
            return true;
        }
        if (_disconnected)
        {
            if (key == VirtualKey.Escape && !repeated) CloseRequested?.Invoke();
            return key is VirtualKey.F10 or VirtualKey.Escape;
        }
        if (key == VirtualKey.F10)
        {
            if (!repeated) ShowPanel(_panel == Panel.Grip ? Panel.Rail : Panel.Grip, keyboard: true);
            return true;
        }
        if (key == VirtualKey.Escape && _panel != Panel.Grip)
        {
            if (!repeated) Back(keyboard: true);
            return true;
        }
        return false;
    }

    private nint HandleMessage(nint hwnd, uint message, nuint key, nint data, nuint id, nuint reference)
    {
#if STUDIO_PLAYBACK_FIXTURE
        if (message == 0x8033)
            return _nativePanel != 0 && _videoPanel is { ActualWidth: > 0, ActualHeight: > 0 } &&
                VideoArea.Children.Count == 1 && VideoArea.Children[0] is Microsoft.UI.Xaml.Controls.Viewbox
                { IsHitTestVisible: false } view && view.Child == _videoPanel ? 1 : 0;
        if (message == 0x8032 && PlayerRoot.XamlRoot is { } root)
        {
            double scale = root.RasterizationScale;
            var point = new Windows.Foundation.Point((int)key / scale, (int)data / scale);
            var hit = Microsoft.UI.Xaml.Media.VisualTreeHelper.FindElementsInHostCoordinates(point, PlayerRoot, false)
                .OfType<Microsoft.UI.Xaml.Controls.Button>().FirstOrDefault();
            return hit == Grip ? 1 : hit == Guide ? 2 : hit == More ? 3 : hit == Disconnect ? 4 :
                hit == Overlays ? 5 : hit == Expand ? 6 : 0;
        }
        if (message == 0x8031 && PlaybackFixture.TestPad is { } pad)
        {
            // Only this offline fixture can simulate focus. Do not foreground
            // a hidden test window or inject any operating-system input.
            if (key is 0x10000 or 0x20000) SetPlayerFocus(key == 0x10000);
            pad.SetState(new Core.ControllerState { Buttons = (ushort)key, LeftX = (short)data });
            return 0;
        }
#endif
        // Only the fallback HWND can intercept a press before it reaches VideoArea.
        if (_videoWindow != 0 && (message == 0x0201 /* WM_LBUTTONDOWN */ ||
            (message == 0x0210 /* WM_PARENTNOTIFY */ && (key & 0xffff) is 0x0201 or 0x0246 /* WM_POINTERDOWN */)))
            BeginDrag();
        if (message == 0x0202 /* WM_LBUTTONUP */) CancelDrag();
        // The player owns the cursor over the native video surface. Leave
        // non-client resize borders and the XAML overlay buttons to Windows.
        if (message == 0x0020 /* WM_SETCURSOR */ && (data & 0xffff) == 1 /* HTCLIENT */ &&
            (_pointerOnVideo || _dragging || (_videoWindow != 0 && (nint)key == _videoWindow)) && _videoArrow != 0)
        {
            SetCursor(_videoArrow);
            return 1;
        }
        if ((message == KeyDown || message == 0x104 && key == (nuint)VirtualKey.F10) && Shortcut((VirtualKey)key, (data & (1 << 30)) != 0)) return 0;
        if (message == SystemCommand)
        {
            if ((key & 0xfff0) == StopCommand) { StopRequested?.Invoke(); return 0; }
            if ((key & 0xfff0) == FullScreenCommand) { ToggleFullScreen(); return 0; }
        }
        return DefSubclassProc(hwnd, message, key, data);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowSubclass(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, WindowSubclass callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, WindowSubclass callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint GetSystemMenu(nint hwnd, bool revert);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint exStyle, string name, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string text);

    internal void Destroy()
    {
        if (_closing) return;
        _closing = true;
        _surfaceNotice?.Destroy();
        _surfaceStats?.Destroy();
        _captionLayer?.Destroy();
        CancelDrag();
        Unbind();
        Activated -= PlayerActivated;
        AppWindow.Closing -= Closing;
        AppWindow.Changed -= WindowChanged;
        RemoveWindowSubclass(_frame, _handleMessage, StopCommand);
        // The media worker has finished presenting by this point.
        DetachVideo();
        if (AppWindow.IsVisible) AppWindow.Hide();
        SetTaskbarProperties(clear: true);
        Close();
    }
}
