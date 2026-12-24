using System.Runtime.InteropServices;
using AccessRelayStudio.Vision;
using Windows.Graphics;

namespace AccessRelayStudio.Desktop;

/// <summary>Draws detection outlines over another app's window. Everything between the lines is transparent,
/// and every click and touch goes to the game.</summary>
internal sealed class DesktopGameOutlineWindow : IDisposable
{
    internal readonly record struct Box(OverlayOutline Area, uint Color);

    private const string ClassName = "AccessRelayStudio.GameOutline";
    private const uint Clear = 0x00030201; // Close to black, so a stray edge pixel is not noticeable.
    // The class outlives every window, so its procedure must never be collected.
    private static readonly WindowProcedure Procedure = HandleMessage;
    private static readonly Dictionary<nint, DesktopGameOutlineWindow> OpenWindows = [];
    private static bool _registered;
    private readonly Func<PoseTone, uint> _poseColor;
    private Box[] _boxes = [];
    private BoneSegment[] _bones = [];
    private JointDot[] _joints = [];
    private double _scale = 1;
    private Rect _drawn;
    private RectInt32 _bounds;
    private bool _shown;

    internal nint Window { get; }

    /// <summary>Colors are COLORREF values, 0x00BBGGRR.</summary>
    internal DesktopGameOutlineWindow(Func<PoseTone, uint> poseColor)
    {
        _poseColor = poseColor;
        nint instance = GetModuleHandleW(null);
        if (!_registered)
        {
            var type = new WindowClass { Procedure = Marshal.GetFunctionPointerForDelegate(Procedure), Instance = instance, Name = ClassName };
            if (RegisterClassW(ref type) == 0) throw new InvalidOperationException("The game overlay could not be prepared.");
            _registered = true;
        }
        const uint layered = 0x80000, transparent = 0x20, toolWindow = 0x80, noActivate = 0x08000000;
        Window = CreateWindowExW(layered | transparent | toolWindow | noActivate, ClassName, "AccessRelay game outlines",
            0x80000000 /* WS_POPUP */, 0, 0, 1, 1, 0, 0, instance, 0);
        if (Window == 0) throw new InvalidOperationException("The game overlay could not open.");
        OpenWindows[Window] = this;
        SetLayeredWindowAttributes(Window, Clear, 0, 1 /* LWA_COLORKEY */);
    }

    /// <summary>Covers <paramref name="bounds"/> and draws the shapes, in pixels from its upper left corner.
    /// Returns whether anything is on screen.</summary>
    internal bool Update(RectInt32 bounds, double scale, Box[] boxes, BoneSegment[] bones, JointDot[] joints)
    {
        if (boxes.Length == 0 && bones.Length == 0 && joints.Length == 0) { Hide(); return false; }
        if (!_bounds.Equals(bounds))
        {
            _bounds = bounds;
            SetWindowPos(Window, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x14 /* NOZORDER | NOACTIVATE */);
        }
        if (scale != _scale || !boxes.AsSpan().SequenceEqual(_boxes) || !bones.AsSpan().SequenceEqual(_bones) || !joints.AsSpan().SequenceEqual(_joints))
        {
            _scale = scale; _boxes = boxes; _bones = bones; _joints = joints;
            var next = Extent();
            // Only the old and new shapes need repainting, not a whole 4K picture.
            InvalidateRect(Window, ref _drawn, false);
            InvalidateRect(Window, ref next, false);
            _drawn = next;
        }
        if (!_shown) { _shown = true; ShowWindow(Window, 4 /* SW_SHOWNOACTIVATE */); }
        return true;
    }

    internal void Hide()
    {
        if (!_shown) return;
        _shown = false;
        ShowWindow(Window, 0);
    }

    private Rect Extent()
    {
        double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
        void Add(double x, double y)
        {
            left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x); bottom = Math.Max(bottom, y);
        }
        foreach (var (area, _) in _boxes) { Add(area.Left, area.Top); Add(area.Right, area.Bottom); }
        foreach (var bone in _bones) { Add(bone.X1, bone.Y1); Add(bone.X2, bone.Y2); }
        foreach (var joint in _joints) Add(joint.X, joint.Y);
        double margin = 6 * _scale;
        return new() { Left = (int)(left - margin), Top = (int)(top - margin), Right = (int)(right + margin) + 1, Bottom = (int)(bottom + margin) + 1 };
    }

    private void Paint()
    {
        nint screen = BeginPaint(Window, out var paint);
        if (screen == 0) return;
        int width = paint.Area.Right - paint.Area.Left, height = paint.Area.Bottom - paint.Area.Top;
        nint memory = 0, bitmap = 0, previous = 0;
        try
        {
            if (width <= 0 || height <= 0) return;
            memory = CreateCompatibleDC(screen);
            bitmap = CreateCompatibleBitmap(screen, width, height);
            if (memory == 0 || bitmap == 0) return;
            previous = SelectObject(memory, bitmap);
            SetViewportOrgEx(memory, -paint.Area.Left, -paint.Area.Top, 0);
            Fill(memory, paint.Area, Clear);
            foreach (var (a, color) in _boxes)
            {
                Fill(memory, new() { Left = a.Left, Top = a.Top, Right = a.Right, Bottom = a.Top + a.Stroke }, color);
                Fill(memory, new() { Left = a.Left, Top = a.Bottom - a.Stroke, Right = a.Right, Bottom = a.Bottom }, color);
                Fill(memory, new() { Left = a.Left, Top = a.Top, Right = a.Left + a.Stroke, Bottom = a.Bottom }, color);
                Fill(memory, new() { Left = a.Right - a.Stroke, Top = a.Top, Right = a.Right, Bottom = a.Bottom }, color);
            }
            foreach (var tone in Enum.GetValues<PoseTone>()) DrawPose(memory, tone);
            BitBlt(screen, paint.Area.Left, paint.Area.Top, width, height, memory, paint.Area.Left, paint.Area.Top, 0x00CC0020 /* SRCCOPY */);
        }
        finally
        {
            if (previous != 0) SelectObject(memory, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            EndPaint(Window, ref paint);
        }
    }

    private void DrawPose(nint context, PoseTone tone)
    {
        if (!_bones.Any(b => b.Tone == tone) && !_joints.Any(j => j.Tone == tone)) return;
        uint color = _poseColor(tone);
        // Thickness also separates defenders without relying on color.
        nint pen = CreatePen(0, Math.Max(2, (int)Math.Round((tone == PoseTone.Defender ? 4 : 2) * _scale)), color), brush = CreateSolidBrush(color);
        nint oldPen = SelectObject(context, pen), oldBrush = SelectObject(context, brush);
        foreach (var b in _bones)
            if (b.Tone == tone)
            {
                MoveToEx(context, (int)Math.Round(b.X1), (int)Math.Round(b.Y1), 0);
                LineTo(context, (int)Math.Round(b.X2), (int)Math.Round(b.Y2));
            }
        SelectObject(context, GetStockObject(8 /* NULL_PEN */));
        foreach (var j in _joints)
            if (j.Tone == tone)
            {
                int x = (int)Math.Round(j.X), y = (int)Math.Round(j.Y), r = Math.Max(2, (int)Math.Round(j.Radius * _scale));
                Ellipse(context, x - r, y - r, x + r + 1, y + r + 1);
            }
        SelectObject(context, oldPen); SelectObject(context, oldBrush);
        DeleteObject(pen); DeleteObject(brush);
    }

    private static void Fill(nint context, Rect area, uint color)
    {
        nint brush = CreateSolidBrush(color);
        FillRect(context, ref area, brush);
        DeleteObject(brush);
    }

    private static nint HandleMessage(nint window, uint message, nuint key, nint data)
    {
        switch (message)
        {
            case 0x000F /* WM_PAINT */ when OpenWindows.TryGetValue(window, out var owner): owner.Paint(); return 0;
            case 0x0014 /* WM_ERASEBKGND */: return 1;
            case 0x0021 /* WM_MOUSEACTIVATE */: return 3; // MA_NOACTIVATE
            case 0x0084 /* WM_NCHITTEST */: return -1; // HTTRANSPARENT
            default: return DefWindowProcW(window, message, key, data);
        }
    }

    public void Dispose()
    {
        if (!OpenWindows.Remove(Window)) return;
        DestroyWindow(Window);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? Menu;
        public string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintArea
    {
        public nint Context;
        public int Erase;
        public Rect Area;
        public int Restore, Update;
        private readonly long _reserved0, _reserved1, _reserved2, _reserved3;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowProcedure(nint window, uint message, nuint key, nint data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern ushort RegisterClassW(ref WindowClass type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint exStyle, string name, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint DefWindowProcW(nint window, uint message, nuint key, nint data);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(nint window, ref Rect area, bool erase);
    [DllImport("user32.dll")] private static extern nint BeginPaint(nint window, out PaintArea paint);
    [DllImport("user32.dll")] private static extern bool EndPaint(nint window, ref PaintArea paint);
    [DllImport("user32.dll")] private static extern int FillRect(nint context, ref Rect area, nint brush);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint context);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint context);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint context, int width, int height);
    [DllImport("gdi32.dll")] private static extern bool SetViewportOrgEx(nint context, int x, int y, nint previous);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint context, nint item);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint item);
    [DllImport("gdi32.dll")] private static extern nint GetStockObject(int item);
    [DllImport("gdi32.dll")] private static extern nint CreatePen(int style, int width, uint color);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool MoveToEx(nint context, int x, int y, nint previous);
    [DllImport("gdi32.dll")] private static extern bool LineTo(nint context, int x, int y);
    [DllImport("gdi32.dll")] private static extern bool Ellipse(nint context, int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint target, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint operation);
}
