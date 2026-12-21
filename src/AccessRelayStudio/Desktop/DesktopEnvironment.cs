using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;

namespace AccessRelayStudio.Desktop;

internal static class DesktopEnvironment
{
    private static readonly string? IsolatedRoot = FindVerificationRoot();
    internal static bool IsVerification => IsolatedRoot is not null;
    private static readonly bool BackgroundTest = IsVerification &&
        !Environment.GetCommandLineArgs().Contains("--ui-interactive", StringComparer.Ordinal);

    // Let automation identify the isolated host by its HWND and process.
    // The title and the visible header are reserved for the user.
    internal static void MarkVerificationHost(Window window)
    {
        if (!IsVerification) return;
        const string marker = "AccessRelayStudio.IsolatedHost";
        var hwnd = Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
        if (!SetPropW(hwnd, marker, Environment.ProcessId)) throw new InvalidOperationException("Could not identify the test host.");
        window.Closed += (_, _) => RemovePropW(hwnd, marker);
    }

    internal static void Present(Window window)
    {
        if (!BackgroundTest) { window.Activate(); return; }
        var app = window.AppWindow;
        var hwnd = Win32Interop.GetWindowFromWindowId(app.Id);
#if STUDIO_PLAYBACK_FIXTURE
        // DWM cloaking removes the automation tree. Keep the isolated player
        // fixture transparent and noninteractive while testing its actual controls.
        if (PlaybackFixture.Enabled)
        {
            // The taskbar check needs the real switcher settings on both windows.
            bool taskbar = Environment.GetCommandLineArgs().Contains("--verify-taskbar", StringComparer.Ordinal);
            if (!taskbar) app.IsShownInSwitchers = false;
            const int exStyle = -20, layered = 0x80000, noActivate = 0x08000000, transparent = 0x20;
            SetWindowLongPtrW(hwnd, exStyle, GetWindowLongPtrW(hwnd, exStyle) | layered | transparent | (taskbar ? 0 : noActivate));
            if (!SetLayeredWindowAttributes(hwnd, 0, 0, 2 /* LWA_ALPHA */))
                throw new InvalidOperationException("Could not hide the playback test window.");
            app.Show(false);
            return;
        }
#endif
        app.IsShownInSwitchers = false;
        int cloak = 1;
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(hwnd, 13 /* DWMWA_CLOAK */, ref cloak, sizeof(int)));
        app.Show(false);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetPropW(nint window, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint RemovePropW(nint window, string name);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, uint attribute, ref int value, int size);
#if STUDIO_PLAYBACK_FIXTURE
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
#endif

#if STUDIO_PLAYBACK_FIXTURE
    internal static bool XboxUnavailable => !PlaybackFixture.Enabled;
#else
    internal static bool XboxUnavailable => IsVerification;
#endif
    internal static string GamePackDirectory => DataDirectory("GamePacks") ?? Path.Combine(AppContext.BaseDirectory, "InstalledPacks");
    internal static string? DataDirectory(string component) => IsolatedRoot is null ? null : Path.Combine(IsolatedRoot, component);
    private static string? FindVerificationRoot()
    {
        var args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, "--ui-verification-data");
        return index >= 0 && index + 1 < args.Length ? Path.GetFullPath(args[index + 1]) : null;
    }
}
