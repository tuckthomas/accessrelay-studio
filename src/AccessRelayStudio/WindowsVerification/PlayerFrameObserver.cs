using System.Diagnostics;
using EliteScriptStudio.Vision;
using System.Runtime.InteropServices;
using System.Text;

internal static class PlayerFrameObserver
{
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint owner);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder name, int length);

    // No saved images and no desktop-wide capture. Read a small patch at the
    // center of one fixture-owned window and retain only the test state and QPC.
    internal static void Run(uint processId, nint hwnd, string output, bool preview = false)
    {
        using var host = Process.GetProcessById(checked((int)processId));
        var windows = RemotePlayCapture.EnumerateWindows().Where(w => w.ProcessId == processId).ToArray();
        // Studio's player is an owned window and is deliberately absent from
        // the normal source picker. Validate its HWND separately.
        var title = new StringBuilder(128);
        if (GetWindowThreadProcessId(hwnd, out uint owner) == 0 || owner != processId ||
            GetWindowText(hwnd, title, title.Capacity) == 0) throw new InvalidOperationException("Wrong player owner.");
        bool studio = host.ProcessName == "AccessRelayStudio" && title.ToString() == "Xbox Remote Play — F9 to Stop All" &&
            File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(host.MainModule!.FileName)!, "AccessRelayStudio.dll"))
                .AsSpan().IndexOf("PlaybackFixture"u8) >= 0 &&
            windows.Any(w => w.Title.StartsWith("AccessRelay Studio", StringComparison.Ordinal) &&
                w.Title.EndsWith("· Verification", StringComparison.Ordinal));
        bool minimal = host.ProcessName == "AccessRelay.PlayerExperiment" && title.ToString() == "AccessRelay response verification";
        if (!studio && !minimal) throw new InvalidOperationException("A verification player is required.");
        if (preview)
        {
            if (!studio || !Path.GetExtension(output).Equals(".bmp", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Preview requires the local Studio fixture and a new bitmap path.");
            Preview(processId, hwnd, output);
            return;
        }
        if (!File.Exists(Path.Combine(output, "observe-local")) || File.Exists(Path.Combine(output, "dispatch.done")))
            throw new IOException("Use a new response fixture.");
        using var log = new StreamWriter(new FileStream(Path.Combine(output, "frames.csv"), FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        log.WriteLine("Sequence,CompositorTicks,ReceiptTicks,CheckedTicks,Choice");
        using var capture = RemotePlayCapture.Open(hwnd, false);
        var elapsed = Stopwatch.StartNew();
        long last = 0, lastTime = 0;
        int? previous = null;
        int changes = 0;
        while (!host.HasExited && elapsed.Elapsed.TotalSeconds < 55)
        {
            if (changes == 30 && File.Exists(Path.Combine(output, "dispatch.done"))) return;
            if (!capture.FrameReady.WaitOne(100) || !capture.TryAcquireLatest(out var frame) || frame == null) continue;
            using (frame)
            {
                if (frame.Sequence <= last || frame.CompositorTicks is not long time || time <= lastTime) continue;
                last = frame.Sequence; lastTime = time;
                if (frame.Width < 64 || frame.Height < 64) throw new InvalidOperationException("Player is too small.");
                int diff = 0;
                var pixels = frame.Buffer;
                for (int y = -4; y <= 4; y++)
                for (int x = -4; x <= 4; x++)
                {
                    int i = (frame.Height / 2 + y) * frame.Stride + 4 * (frame.Width / 2 + x);
                    diff += pixels[i + 1] - pixels[i];
                }
                // Two dim colors preserve the sign under video color conversion.
                int choice = diff > 81 * 10 ? 1 : diff < -81 * 10 ? 0 : -1;
                if (!previous.HasValue && choice != 0) continue;
                log.WriteLine($"{last},{time},{frame.CaptureTicks},{Stopwatch.GetTimestamp()},{choice}");
                if (choice < 0) continue;
                if (!previous.HasValue)
                {
                    using var ready = new FileStream(Path.Combine(output, "observer.ready"), FileMode.CreateNew);
                }
                else if (choice != previous) changes++;
                previous = choice;
            }
        }
        throw new TimeoutException($"Observed {changes} of 30 response changes in the verification player.");
    }

    // Opt-in image of the synthetic stream and its controls, never the desktop.
    private static void Preview(uint processId, nint hwnd, string output)
    {
        using var capture = RemotePlayCapture.Open(hwnd, false);
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed.TotalSeconds < 8)
        {
            if (!capture.FrameReady.WaitOne(100) || !capture.TryAcquireLatest(out var frame) || frame == null) continue;
            using (frame)
            {
                if (elapsed.ElapsedMilliseconds < 230) continue;
                if (GetWindowThreadProcessId(hwnd, out var owner) == 0 || owner != processId)
                    throw new InvalidOperationException("The verification window has closed.");
                using var bitmap = new BinaryWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write));
                int width = frame.Width, height = frame.Height, bytes = checked(width * height * 4);
                bitmap.Write((ushort)0x4D42); bitmap.Write(54 + bytes); bitmap.Write(0); bitmap.Write(54);
                bitmap.Write(40); bitmap.Write(width); bitmap.Write(-height); // top-down DIB
                bitmap.Write((ushort)1); bitmap.Write((ushort)32); bitmap.Write(0); bitmap.Write(bytes);
                bitmap.Write(0); bitmap.Write(0); bitmap.Write(0); bitmap.Write(0);
                for (int y = 0; y < height; y++) bitmap.Write(frame.Buffer, y * frame.Stride, width * 4);
                return;
            }
        }
        throw new TimeoutException("The local player did not present a preview.");
    }
}
