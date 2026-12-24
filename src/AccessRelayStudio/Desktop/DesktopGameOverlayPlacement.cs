using System.Runtime.InteropServices;
using Windows.Graphics;

namespace AccessRelayStudio.Desktop;

/// <summary>Follows another app's window and keeps Studio's overlay windows directly above it.
/// It only reads that window. It never owns, moves, resizes or sends input to it.</summary>
internal sealed class DesktopGameOverlayPlacement(nint target)
{
    private static readonly nint TopMost = -1, NotTopMost = -2;

    internal bool TargetExists => IsWindow(target);

    /// <summary>The visible frame, without its shadow. Windows Graphics Capture returns this same area.</summary>
    internal RectInt32? Bounds
    {
        get
        {
            if (!IsWindowVisible(target) || IsIconic(target) ||
                DwmGetWindowAttribute(target, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) >= 0 && cloaked != 0 ||
                DwmGetWindowAttribute(target, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out Rect r, Marshal.SizeOf<Rect>()) < 0 && !GetWindowRect(target, out r) ||
                r.Right <= r.Left || r.Bottom <= r.Top) return null;
            return new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
    }

    internal double Scale => Math.Max(96u, GetDpiForWindow(target)) / 96d;

    /// <summary>Gives keyboard and controller focus back to the game after the pointer used an overlay.</summary>
    internal void FocusTarget() => SetForegroundWindow(target);

    /// <summary>Puts the overlays, listed from bottom to top, above the target. Another app that covers
    /// the target covers them too.</summary>
    internal void Stack(ReadOnlySpan<nint> overlays)
    {
        if (overlays.Length == 0) return;
        nint foreground = GetForegroundWindow();
        nint root = foreground == 0 ? 0 : GetAncestor(foreground, 3 /* GA_ROOTOWNER */);
        if (foreground == target || root == target || overlays.Contains(foreground) || overlays.Contains(root))
        {
            // Windows does not let a background app pass the active window without topmost.
            bool stacked = true;
            foreach (nint overlay in overlays) stacked &= IsTopMost(overlay) && IsAbove(overlay);
            if (stacked) return;
            foreach (nint overlay in overlays) Place(overlay, TopMost);
            return;
        }
        int found = 0;
        nint next = target;
        bool covered = false;
        while ((next = GetWindow(next, 3 /* GW_HWNDPREV */)) != 0)
        {
            if (overlays.Contains(next)) { found++; continue; }
            if (IsWindowVisible(next)) { covered = true; break; }
        }
        bool demoted = true;
        if (!IsTopMost(target)) foreach (nint overlay in overlays) demoted &= !IsTopMost(overlay);
        if (found == overlays.Length && demoted) return;
        // The target is already the highest ordinary window when nothing, or only a topmost window, is above it.
        nint after = covered && (!IsTopMost(next) || IsTopMost(target)) ? next : IsTopMost(target) ? TopMost : NotTopMost;
        foreach (nint overlay in overlays) Place(overlay, after);
    }

    private bool IsAbove(nint overlay)
    {
        for (nint next = GetWindow(target, 3); next != 0; next = GetWindow(next, 3))
            if (next == overlay) return true;
        return false;
    }

    private static bool IsTopMost(nint window) => (GetWindowLongW(window, -20 /* GWL_EXSTYLE */) & 8 /* WS_EX_TOPMOST */) != 0;
    private static void Place(nint window, nint after) => SetWindowPos(window, after, 0, 0, 0, 0, 0x13 /* NOSIZE | NOMOVE | NOACTIVATE */);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint kind);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out Rect value, int size);
}
