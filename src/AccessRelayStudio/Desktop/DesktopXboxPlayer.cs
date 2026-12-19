using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.System;

namespace EliteScriptStudio.Desktop;

// One owned window for the lifetime of the stream. GStreamer presents directly
// to a child HWND at full size. The controls never rescale the stream.
public sealed partial class DesktopXboxPlayer : Window
{
    private const uint StopCommand = 0x6040;
    private const uint FullScreenCommand = 0x6050;
    private const uint SystemCommand = 0x112, KeyDown = 0x100;
    private readonly OverlappedPresenter _windowed;
    private readonly nint _frame;
    private readonly WindowSubclass _handleMessage;
    private bool _closing;
    internal event Action? StopRequested;
    internal nint VideoHandle { get; }
    internal event Action? CloseRequested;

    internal DesktopXboxPlayer(WindowId owner)
    {
        _handleMessage = HandleMessage;
        _frame = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        try
        {
            InitializeComponent();
            // Keep the player owned by Studio, out of its capture-source picker.
            var parent = Win32Interop.GetWindowFromWindowId(owner);
            SetWindowLongPtrW(_frame, -8 /* GWLP_HWNDPARENT */, parent);
            if (parent == 0 || GetWindow(_frame, 4 /* GW_OWNER */) != parent)
                throw new InvalidOperationException("Studio could not own the player window.");
            string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AccessRelayStudio.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
            _windowed = (OverlappedPresenter)AppWindow.Presenter;
            _windowed.SetBorderAndTitleBar(true, false);
            var area = DisplayArea.GetFromWindowId(owner, DisplayAreaFallback.Nearest).WorkArea;
            var scale = GetDpiForWindow(parent) / 96d;
            int width = Math.Min(1280, (int)Math.Min(area.Width * .85, area.Height * .85 * 16 / 9)) / 16 * 16;
            int height = width * 9 / 16;
            _windowed.PreferredMinimumWidth = (int)(380 * scale);
            _windowed.PreferredMinimumHeight = (int)(252 * scale);
            // ResizeClient can include the former system caption in its estimate.
            // Use the actual frame inset after the caption has been removed.
            var outer = AppWindow.Size;
            var client = AppWindow.ClientSize;
            int w = width + outer.Width - client.Width, h = height + outer.Height - client.Height;
            AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));

            // A disabled surface leaves focus, keyboard shortcuts and pointer
            // gestures with the player. The renderer still owns its swap chain.
            const uint child = 0x40000000, visible = 0x10000000, disabled = 0x08000000,
                clipSiblings = 0x04000000, clipChildren = 0x02000000, blackRect = 4;
            VideoHandle = CreateWindowExW(0, "STATIC", "", child | visible | disabled | clipSiblings | clipChildren | blackRect,
                0, 0, width, height, _frame, 0, 0, 0);
            if (VideoHandle == 0) throw new InvalidOperationException("Studio could not create the playback surface.");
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

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_closing) return;
        if (args.DidPresenterChange) UpdateFullScreen();
        if (args.DidPresenterChange || args.DidSizeChange || (args.DidPositionChange && !_dragging)) LayoutPlayer();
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
        if (key == VirtualKey.F11 || key == VirtualKey.Escape && FullScreen)
        {
            if (!repeated) ToggleFullScreen();
            return true;
        }
        return false;
    }

    private nint HandleMessage(nint hwnd, uint message, nuint key, nint data, nuint id, nuint reference)
    {
#if STUDIO_PLAYBACK_FIXTURE
        if (message == 0x8032 && PlayerRoot.XamlRoot is { } root)
        {
            double scale = root.RasterizationScale;
            var point = new Windows.Foundation.Point((int)key / scale, (int)data / scale);
            var hit = Microsoft.UI.Xaml.Media.VisualTreeHelper.FindElementsInHostCoordinates(point, PlayerRoot, false)
                .OfType<Microsoft.UI.Xaml.Controls.Button>().FirstOrDefault();
            return hit == Grip ? 1 : hit == Guide ? 2 : hit == More ? 3 : hit == Disconnect ? 4 :
                hit == WindowMinimize ? 5 : hit == WindowFullScreen ? 6 : hit == WindowClose ? 7 : 0;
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
        if (!_closing && message == 0x0084 /* WM_NCHITTEST */)
        {
            nint hit = DefSubclassProc(hwnd, message, key, data);
            // Leave resize borders, overlays and the window-button hover area alone.
            return hit == 1 /* HTCLIENT */ && !FullScreen && IsPicture(data) ? 2 /* HTCAPTION */ : hit;
        }
        if (!_closing && key == 2 /* HTCAPTION */)
        {
            if (message == 0x00A3 /* WM_NCLBUTTONDBLCLK */) { ToggleFullScreen(); return 0; }
            if (message == 0x00A4 /* WM_NCRBUTTONDOWN */) { ShowPanel(Panel.Options); return 0; }
            if (message == 0x00A1 /* WM_NCLBUTTONDOWN */ && _panel != Panel.Grip) ShowPanel(Panel.Grip);
        }
        if (message == 0x0231 /* WM_ENTERSIZEMOVE */) _dragging = true;
        if (message == 0x0232 /* WM_EXITSIZEMOVE */) { _dragging = false; LayoutPlayer(); }
        if (message == 0x0020 /* WM_SETCURSOR */ && (data & 0xffff) == 2 /* HTCAPTION */ && _videoArrow != 0)
        {
            SetCursor(_videoArrow);
            return 1;
        }
        // The player owns the cursor over the native video surface. Leave
        // non-client resize borders and the XAML overlay buttons to Windows.
        if (message == 0x0020 /* WM_SETCURSOR */ && (data & 0xffff) == 1 /* HTCLIENT */ &&
            (_pointerOnVideo || _dragging || (nint)key == VideoHandle) && _videoArrow != 0)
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
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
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
        Unbind();
        Activated -= PlayerActivated;
        AppWindow.Closing -= Closing;
        AppWindow.Changed -= WindowChanged;
        RemoveWindowSubclass(_frame, _handleMessage, StopCommand);
        // The media worker has released its video overlay by this point.
        Close();
    }
}
