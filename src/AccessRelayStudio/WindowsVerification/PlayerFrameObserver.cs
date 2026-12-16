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
    internal static void Run(uint processId, nint hwnd, string output)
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
}
