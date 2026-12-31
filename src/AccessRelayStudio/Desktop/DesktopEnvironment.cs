using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;

namespace AccessRelayStudio.Desktop;

internal static class DesktopEnvironment
{
    private static readonly string? VerificationRoot = FindVerificationRoot();
    private static readonly string? IsolatedRoot = VerificationRoot ?? (BuildInfo.Experimental
        ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Data")) : null);
    internal static bool IsVerification => VerificationRoot is not null;
    internal static bool DisableUpdates => IsVerification || BuildInfo.Experimental;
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
        // Cloaking hides the XAML controls from UI Automation. The startup
        // observer needs those controls, just like the playback tests do.
        bool observeControls = window is DesktopWindow;
        bool taskbar = false;
#if STUDIO_PLAYBACK_FIXTURE
        if (PlaybackFixture.Enabled)
        {
            observeControls = true;
            // The taskbar check needs the real switcher settings on both windows.
            taskbar = Environment.GetCommandLineArgs().Contains("--verify-taskbar", StringComparer.Ordinal);
        }
#endif
        if (!taskbar) app.IsShownInSwitchers = false;
        if (observeControls)
        {
            const int exStyle = -20, layered = 0x80000, noActivate = 0x08000000, transparent = 0x20;
            int required = layered | transparent | (taskbar ? 0 : noActivate);
            SetWindowLongPtrW(hwnd, exStyle, GetWindowLongPtrW(hwnd, exStyle) | required);
            if ((GetWindowLongPtrW(hwnd, exStyle) & required) != required ||
                !SetLayeredWindowAttributes(hwnd, 0, 0, 2 /* LWA_ALPHA */))
                throw new InvalidOperationException("Could not hide the verification window.");
        }
        else
        {
            int cloak = 1;
            Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(hwnd, 13 /* DWMWA_CLOAK */, ref cloak, sizeof(int)));
        }
        app.Show(false);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetPropW(nint window, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint RemovePropW(nint window, string name);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, uint attribute, ref int value, int size);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);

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
