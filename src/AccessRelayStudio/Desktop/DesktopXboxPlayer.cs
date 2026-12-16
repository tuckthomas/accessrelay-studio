using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace EliteScriptStudio.Desktop;

// The UI thread owns this window. The media worker releases its video overlay before Destroy.
internal sealed class DesktopXboxPlayer
{
    private const uint StopCommand = 0x6040;
    private const uint SystemCommand = 0x112, KeyDown = 0x100, F9 = 0x78;
    private readonly AppWindow _window;
    private readonly WindowSubclass _handleMessage;
    internal event Action? StopRequested;
    internal nint Handle { get; }
    internal event Action? CloseRequested;

    internal DesktopXboxPlayer(WindowId owner)
    {
        var area = DisplayArea.GetFromWindowId(owner, DisplayAreaFallback.Nearest).WorkArea;
        var width = Math.Min(1280, (int)(area.Width * .85));
        var height = Math.Min((int)(area.Height * .85), width * 9 / 16 + 40);
        _window = AppWindow.Create(OverlappedPresenter.Create(), owner);
        try
        {
            _window.Title = "Xbox Remote Play — F9 to Stop All";
            _window.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
            Handle = Win32Interop.GetWindowFromWindowId(_window.Id);
            _handleMessage = HandleMessage;
            if (!SetWindowSubclass(Handle, _handleMessage, StopCommand, 0))
                throw new InvalidOperationException("The player could not register its Stop All shortcut.");
            // The standard Alt+Space menu is accessible without covering the video.
            nint menu = GetSystemMenu(Handle, false);
            if (menu != 0) AppendMenuW(menu, 0, StopCommand, "Stop &All\tF9");
            _window.Closing += Closing;
        }
        catch { _window.Destroy(); throw; }
    }

    internal void Show()
    {
        if (_window.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        _window.Show(true);
    }

    private void Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        _window.Hide();
        CloseRequested?.Invoke();
    }

    private nint HandleMessage(nint hwnd, uint message, nuint key, nint data, nuint id, nuint reference)
    {
        if ((message == SystemCommand && (key & 0xfff0) == StopCommand) || (message == KeyDown && key == F9))
        {
            if (message != KeyDown || (data & (1 << 30)) == 0) StopRequested?.Invoke();
            return 0;
        }
        return DefSubclassProc(hwnd, message, key, data);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowSubclass(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, WindowSubclass callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, WindowSubclass callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint GetSystemMenu(nint hwnd, bool revert);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string text);

    internal void Destroy()
    {
        _window.Closing -= Closing;
        RemoveWindowSubclass(Handle, _handleMessage, StopCommand);
        _window.Destroy();
    }
}
