using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Vision;

internal static class FocusFrameObserver
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi")]
    private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out Rect bounds, int size);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetPropW(nint hwnd, string name);
    internal static bool IsIsolatedHost(nint hwnd, uint processId) =>
        GetPropW(hwnd, "AccessRelayStudio.IsolatedHost") == (nint)processId;

    // Never store a screenshot. Inspect only the small focus-ring strip inside an
    // identified verification window and retain the match count per presented frame.
    internal static void Run(nint hwnd, uint processId, int x, int y, string csv)
    {
        var target = RemotePlayCapture.EnumerateWindows().Single(w => w.Hwnd == hwnd && w.ProcessId == processId);
        using var host = Process.GetProcessById((int)processId);
        if (host.ProcessName != "AccessRelayStudio" || !target.Title.StartsWith("AccessRelay Studio", StringComparison.Ordinal) ||
            !IsIsolatedHost(hwnd, processId))
            throw new InvalidOperationException("Only isolated Studio is supported.");
        if (File.Exists(csv + ".ready") || File.Exists(csv + ".end")) throw new IOException("Use a fresh sample name.");
        using var output = new StreamWriter(new FileStream(csv, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        output.WriteLine("Sequence,CompositorTicks,ReceiptTicks,CheckedTicks,Matches,Center");
        using var capture = RemotePlayCapture.Open(hwnd, false);
        var timeout = Stopwatch.StartNew();
        long last = 0;
        while (!host.HasExited && timeout.Elapsed.TotalSeconds < 15)
        {
            if (File.Exists(csv + ".end")) return;
            if (!capture.FrameReady.WaitOne(50) || !capture.TryAcquireLatest(out var frame) || frame is null) continue;
            using (frame)
            {
                if (frame.Sequence <= last) continue;
                last = frame.Sequence;
                if (DwmGetWindowAttribute(hwnd, 9, out var bounds, Marshal.SizeOf<Rect>()) < 0)
                    throw new InvalidOperationException("No window bounds.");
                int cx = x - bounds.Left, cy = y - bounds.Top;
                if (cx < 5 || cy < 5 || cx >= frame.Width - 5 || cy >= frame.Height - 5)
                    throw new InvalidOperationException("Focus target left the verified surface.");
                var pixels = frame.Buffer;
                int matches = 0, center = 0;
                for (int dy = -4; dy <= 4; dy++)
                for (int dx = -3; dx <= 3; dx++)
                {
                    int index = (cy + dy) * frame.Stride + 4 * (cx + dx);
                    int color = pixels[index] << 16 | pixels[index + 1] << 8 | pixels[index + 2];
                    if (color is not (0x556C27 or 0xC3F998)) continue;
                    matches++;
                    if (dx == 0 && dy == 0) center = 1;
                }
                output.WriteLine($"{last},{frame.CompositorTicks},{frame.CaptureTicks},{Stopwatch.GetTimestamp()},{matches},{center}");
                if (!File.Exists(csv + ".ready"))
                {
                    output.Flush();
                    using var ready = new FileStream(csv + ".ready", FileMode.CreateNew);
                }
            }
        }
        throw new TimeoutException("The verification window did not finish the frame check.");
    }
}
