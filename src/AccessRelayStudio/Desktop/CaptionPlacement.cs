using System.Runtime.InteropServices;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

internal readonly record struct CaptionPlacement(double X, double Y, double Width, double Height, double Font, double Step)
{
    internal static CaptionPlacement Fit(double w, double h, CaptionSettings s)
    {
        double font = Math.Max(14, Math.Min(s.Size, h * .45 / s.Lines / 1.5));
        double step = Math.Ceiling(font * 1.5);
        double width = Math.Min(w, Math.Max(320, w * .58)), height = Math.Min(h, step * s.Lines + 12);
        double x = (w - width) * (s.Position == "custom" ? s.X / 100d : .5);
        double y = (h - height) * (s.Position switch { "top" => .08, "custom" => s.Y / 100d, _ => .87 });
        // For the default lower placement keep both corners clear. A custom zone is explicit.
        if (s.Position == "bottom" && s.Visual != "off")
        {
            double right = s.Visual switch { "custom" => s.Region.Left + s.Region.Width, "party" => .35, _ => .34 };
            double top = s.Visual switch { "custom" => s.Region.Top, "party" => .55, _ => .62 };
            if (x < w * right && y + height > h * top)
            {
                double available = w * (.79 - right - .01);
                if (available >= 280) { width = available; x = w * (right + .01); }
                else y = Math.Max(0, h * top - height - 4);
            }
        }
        return new(x, y, width, height, font, step);
    }
}

// Explicitly return HTTRANSPARENT even where WinUI painted an opaque glyph.
internal static class CaptionInput
{
    private delegate nint Procedure(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    private static readonly Procedure Callback = Receive;
    internal static void Attach(nint hwnd)
    {
        if (!SetWindowSubclass(hwnd, Callback, 1, 0)) throw new InvalidOperationException("Cannot make the caption layer click-through.");
    }
    private static nint Receive(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == 0x84) return -1; // WM_NCHITTEST
        if (message == 0x21) return 3; // WM_MOUSEACTIVATE, MA_NOACTIVATE
        if (message == 0x82) RemoveWindowSubclass(hwnd, Callback, id);
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, Procedure callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, Procedure callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
}
