using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace AccessRelayStudio.Desktop;

/// <summary>Frameless, per-pixel alpha splash displaying only the glowing AccessRelay icon while Studio starts.</summary>
internal sealed class DesktopSplashWindow : IDisposable
{
    private const string ClassName = "AccessRelaySplashWindow";
    private static readonly WndProcDelegate WindowProc = DefWindowProcW;
    private static bool _classRegistered;

    private readonly DispatcherQueueTimer _timer;
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly byte[]? _iconBgra;
    private readonly int _iconW, _iconH;
    private readonly int _sizePx, _drawIconSize;
    private readonly byte[] _canvas;
    private readonly nint _hwnd, _memDc, _bitmap, _oldBitmap, _bits;
    private bool _disposed;
    internal TimeSpan Elapsed => Stopwatch.GetElapsedTime(_startedAt);

    internal DesktopSplashWindow()
    {
        var area = DisplayArea.Primary.WorkArea;
        double scale = Math.Clamp(area.Height / 1080.0, 1.0, 2.0);
        _sizePx = Math.Clamp((int)Math.Round(164 * scale), 140, 320);
        _drawIconSize = Math.Clamp((int)Math.Round(84 * scale), 64, 168);
        _canvas = new byte[_sizePx * _sizePx * 4];

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AccessRelayStudio.png");
        (_iconBgra, _iconW, _iconH) = LoadPremultipliedPng(iconPath, _drawIconSize);

        EnsureClassRegistered();
        int left = area.X + (area.Width - _sizePx) / 2;
        int top = area.Y + (area.Height - _sizePx) / 2;

        // WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE
        _hwnd = CreateWindowExW(0x080800A8u, ClassName, "AccessRelay Studio",
            0x80000000u /* WS_POPUP */, left, top, _sizePx, _sizePx, 0, 0, GetModuleHandleW(null), 0);

        var screenDc = GetDC(0);
        _memDc = CreateCompatibleDC(screenDc);
        var info = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = _sizePx,
                biHeight = -_sizePx, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            }
        };
        _bitmap = CreateDIBSection(_memDc, ref info, 0, out _bits, 0, 0);
        _oldBitmap = SelectObject(_memDc, _bitmap);
        ReleaseDC(0, screenDc);

        RenderFrame();
        ShowWindow(_hwnd, 8 /* SW_SHOWNA */);

        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Tick += (_, _) => RenderFrame();
        _timer.Start();
    }

    private void RenderFrame()
    {
        if (_disposed || _hwnd == 0 || _bits == 0) return;
        Array.Clear(_canvas);

        double elapsed = Stopwatch.GetElapsedTime(_startedAt).TotalSeconds;
        double pulse = 0.5 + 0.5 * Math.Sin(elapsed * 2.8);
        double floatY = -3.0 * (_sizePx / 164.0) * Math.Sin(elapsed * 2.2);

        double cx = _sizePx * 0.5;
        double cy = _sizePx * 0.5 + floatY;
        double glowRadius = _sizePx * (0.40 + 0.05 * pulse);
        double invGlow2 = 1.0 / (glowRadius * glowRadius);

        // Soft pulsing circular halo behind the icon (mint #87DFB8 -> premultiplied B=184, G=223, R=135).
        double peakAlpha = 0.20 + 0.16 * pulse;
        for (int y = 0; y < _sizePx; y++)
        {
            double dy = y - cy;
            double dy2 = dy * dy;
            int row = y * _sizePx * 4;
            for (int x = 0; x < _sizePx; x++)
            {
                double dx = x - cx;
                double d2 = (dx * dx + dy2) * invGlow2;
                if (d2 >= 1.0) continue;
                double falloff = 1.0 - d2;
                double a = peakAlpha * falloff * falloff;
                int idx = row + x * 4;
                _canvas[idx] = (byte)(184 * a);
                _canvas[idx + 1] = (byte)(223 * a);
                _canvas[idx + 2] = (byte)(135 * a);
                _canvas[idx + 3] = (byte)(255 * a);
            }
        }

        if (_iconBgra is { } icon)
        {
            int dstX0 = (int)Math.Round(cx - _iconW * 0.5);
            int dstY0 = (int)Math.Round(cy - _iconH * 0.5);
            for (int sy = 0; sy < _iconH; sy++)
            {
                int dy = dstY0 + sy;
                if ((uint)dy >= (uint)_sizePx) continue;
                int srcRow = sy * _iconW * 4;
                int dstRow = dy * _sizePx * 4;
                for (int sx = 0; sx < _iconW; sx++)
                {
                    int dx = dstX0 + sx;
                    if ((uint)dx >= (uint)_sizePx) continue;
                    int si = srcRow + sx * 4;
                    int sa = icon[si + 3];
                    if (sa == 0) continue;
                    int di = dstRow + dx * 4;
                    if (sa == 255)
                    {
                        _canvas[di] = icon[si];
                        _canvas[di + 1] = icon[si + 1];
                        _canvas[di + 2] = icon[si + 2];
                        _canvas[di + 3] = 255;
                    }
                    else
                    {
                        int invA = 255 - sa;
                        _canvas[di] = (byte)Math.Min(255, icon[si] + (_canvas[di] * invA + 127) / 255);
                        _canvas[di + 1] = (byte)Math.Min(255, icon[si + 1] + (_canvas[di + 1] * invA + 127) / 255);
                        _canvas[di + 2] = (byte)Math.Min(255, icon[si + 2] + (_canvas[di + 2] * invA + 127) / 255);
                        _canvas[di + 3] = (byte)Math.Min(255, sa + (_canvas[di + 3] * invA + 127) / 255);
                    }
                }
            }
        }

        Marshal.Copy(_canvas, 0, _bits, _canvas.Length);
        var area = DisplayArea.Primary.WorkArea;
        var dstPt = new POINT { X = area.X + (area.Width - _sizePx) / 2, Y = area.Y + (area.Height - _sizePx) / 2 };
        var size = new SIZE { Width = _sizePx, Height = _sizePx };
        var srcPt = default(POINT);
        var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
        UpdateLayeredWindow(_hwnd, 0, ref dstPt, ref size, _memDc, ref srcPt, 0, ref blend, 2 /* ULW_ALPHA */);
    }

    private static (byte[]? Bgra, int Width, int Height) LoadPremultipliedPng(string path, int targetSize)
    {
        try
        {
            if (!File.Exists(path)) return (null, 0, 0);
            using var stream = File.OpenRead(path);
            using var ras = stream.AsRandomAccessStream();
            var decoder = BitmapDecoder.CreateAsync(ras).AsTask().GetAwaiter().GetResult();
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)targetSize,
                ScaledHeight = (uint)targetSize,
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            var data = decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)
                .AsTask().GetAwaiter().GetResult();
            return (data.DetachPixelData(), targetSize, targetSize);
        }
        catch
        {
            return (null, 0, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        if (_hwnd != 0) DestroyWindow(_hwnd);
        if (_memDc != 0)
        {
            if (_oldBitmap != 0) SelectObject(_memDc, _oldBitmap);
            if (_bitmap != 0) DeleteObject(_bitmap);
            DeleteDC(_memDc);
        }
    }

    private static void EnsureClassRegistered()
    {
        if (_classRegistered) return;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(WindowProc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = ClassName
        };
        RegisterClassExW(ref wc);
        _classRegistered = true;
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int Width, Height; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(nint hwnd, nint dstDc, ref POINT pptDst, ref SIZE psize, nint srcDc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint flags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
}
