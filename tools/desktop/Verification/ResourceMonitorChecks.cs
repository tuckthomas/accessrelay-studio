using System.Runtime.InteropServices;
using System.Text;
using AccessRelayStudio.Desktop;
using AccessRelayStudio.Diagnostics;

internal static class ResourceMonitorChecks
{
    internal static async Task RunAsync(string directory)
    {
        int created = 0, reads = 0, disposed = 0, active = 0, maximum = 0;
        using (var monitor = new SystemPerformanceMonitor(() =>
        {
            Interlocked.Increment(ref created); maximum = Math.Max(maximum, Interlocked.Increment(ref active));
            return new Probe(() => { Interlocked.Increment(ref reads); return new(CpuPercent: 25); },
                () => { Interlocked.Increment(ref disposed); Interlocked.Decrement(ref active); });
        }, TimeSpan.FromMilliseconds(5)))
        {
            Check(monitor.Completion.IsCompleted && created == 0, "Disabled startup created a sampling worker.");
            await Task.Delay(25); Check(created == 0 && reads == 0, "Disabled startup sampled resources.");
            monitor.Enabled = true; await Until(() => monitor.Latest.SamplesCollected >= 65);
            Check(monitor.Latest.History?.Count == 60, "History was not bounded to 60 readings.");
            monitor.Enabled = false; await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            int stoppedReads = reads; long stoppedSamples = monitor.Latest.SamplesCollected;
            await Task.Delay(30);
            Check(reads == stoppedReads && monitor.Latest.SamplesCollected == stoppedSamples && !monitor.Latest.IsSampling,
                "Disabled monitoring continued sampling.");
            Check(disposed == 1 && active == 0, "Disabling left native probe resources open.");
            monitor.Enabled = true; await Until(() => created == 2 && monitor.Latest.IsSampling);
            monitor.Dispose(); await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            Check(active == 0 && disposed == 2 && maximum == 1, "Restart/disposal leaked or overlapped probes.");
        }

        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        int generations = 0;
        using (var monitor = new SystemPerformanceMonitor(() =>
        {
            int generation = Interlocked.Increment(ref generations);
            return new Probe(() =>
            {
                if (generation == 1) { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException(); }
                return new(CpuPercent: generation == 1 ? 99 : 27);
            }, () => { });
        }, TimeSpan.FromMilliseconds(5)))
        {
            monitor.Enabled = true; await Until(() => entered.IsSet);
            monitor.Enabled = false; monitor.Enabled = true;
            await Task.Delay(20); Check(generations == 1, "A new probe overlapped an in-flight old reading.");
            release.Set(); await Until(() => monitor.Latest.IsSampling);
            Check(monitor.Latest.CpuPercent == 27, "A cancelled generation published a stale reading.");
            monitor.Enabled = false; await monitor.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }

        var preferences = new DesktopPreferenceStore(directory);
        Check(preferences.LoadResourceMonitoring(), "New preference default changed unexpectedly.");
        preferences.SaveResourceMonitoring(false);
        Check(!new DesktopPreferenceStore(directory).LoadResourceMonitoring(), "Off did not persist across launches.");
        Check(!preferences.LoadXboxCpuConversion(), "A legacy installation did not default to automatic color conversion.");
        preferences.SaveXboxCpuConversion(true);
        Check(!preferences.LoadResourceMonitoring(), "Changing conversion enabled resource monitoring.");
        var overlay = new StreamOverlaySettings(Enabled: false, Fps: false, JitterBuffer: true, Codec: true);
        preferences.SaveStreamOverlay(overlay);
        Check(!preferences.LoadResourceMonitoring() && preferences.LoadXboxCpuConversion(), "Overlay changed other desktop preferences.");
        preferences.SaveResourceMonitoring(true);
        Check(new DesktopPreferenceStore(directory).LoadXboxCpuConversion(), "CPU conversion did not persist independently.");
        preferences.SaveXboxCpuConversion(false);
        Check(new DesktopPreferenceStore(directory).LoadStreamOverlay() == overlay, "Statistics choices did not survive other settings and restart.");
        Check(new DesktopPreferenceStore(directory).LoadResourceMonitoring(), "On did not persist across launches.");
        File.WriteAllText(Path.Combine(directory, "desktop-preferences.json"), "invalid");
        Check(!preferences.LoadResourceMonitoring(), "A damaged preference enabled sampling.");
        Check(preferences.LoadStreamOverlay() == new StreamOverlaySettings(), "Damaged preferences did not reset overlay defaults.");
        Check(SystemPerformanceMonitor.ProcessPercent(TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), 4) == 50,
            "Host CPU was not normalized to the whole machine.");
        Check(SystemPerformanceMonitor.ProcessPercent(TimeSpan.FromSeconds(2), TimeSpan.Zero, TimeSpan.FromSeconds(1), 4) is null
            && SystemPerformanceMonitor.ProcessPercent(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.Zero, 4) is null,
            "Invalid CPU intervals were presented as valid usage.");
        CheckCounterBuffer();
        if (OperatingSystem.IsWindows())
        {
            using var windows = new SystemPerformanceMonitor(interval: TimeSpan.FromMilliseconds(50));
            windows.Enabled = true;
            await Until(() => windows.Latest.SamplesCollected >= 3 || windows.Latest.Error is not null);
            var reading = windows.Latest;
            windows.Enabled = false;
            await windows.Completion.WaitAsync(TimeSpan.FromSeconds(4));
            Check(reading is { AppMemoryBytes: > 0, AppPrivateBytes: > 0, AppThreadCount: > 0, AppCpuPercent: >= 0 and <= 100, Error: null },
                "Missing host memory, CPU or thread data on a repeat Windows sample.");
        }
        Console.WriteLine("SUCCESS: resource monitor idle startup, native probe disposal, no disabled polling, bounded history, generation fencing, CPU accounting and saved preference.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Item
    {
        public nint Name;
        public uint Status;
        public double Value;
    }

    private static void CheckCounterBuffer()
    {
        const int start = 0x1000;
        const string adapter = "luid_0xa_0xb_phys_";
        var buffer = new byte[2048];
        const int count = 9;
        var cursor = count * Marshal.SizeOf<Item>();
        void Put(int index, string name, double value, uint status = 0)
        {
            var items = MemoryMarshal.Cast<byte, Item>(buffer.AsSpan());
            items[index] = new Item { Name = start + cursor, Status = status, Value = value };
            cursor += Encoding.Unicode.GetBytes(name + "\0", buffer.AsSpan(cursor));
        }
        Put(0, "pid_1_" + adapter + "0_eng_2_engtype_3D", 20);
        Put(1, "pid_2_" + adapter.ToUpperInvariant() + "0_eng_2", 35, 1);
        Put(2, "pid_3_" + adapter + "0_eng_3_engtype_Copy", 33);
        Put(3, "pid_1_luid_0x4_0x3_phys_0_eng_2", 91);
        Put(4, "pid_4_" + adapter + "0_eng_2", double.NaN);
        Put(5, "pid_5_" + adapter + "0_eng_2", 85, 5);
        Put(6, adapter + "0", 4096);
        Put(7, adapter + "1", 1024);
        Put(8, adapter + "2", -100);
        double? Read(bool usage, uint length = count) =>
            SystemPerformanceMonitor.SumGpuCounters(buffer.AsSpan(0, cursor), start, length, adapter, usage);
        Check(Read(true) == 55 && Read(false) == 5120, "Incorrect per-engine sum, adapter filter or VRAM total.");
        Check(Read(true, uint.MaxValue) is null && Read(false, 0) is null, "Invalid PDH count was accepted.");
        var values = MemoryMarshal.Cast<byte, Item>(buffer.AsSpan());
        values[1].Value = 90;
        Check(Read(true) == 100, "Unbounded engine usage.");
        values[0].Name = start - 1;
        values[1].Name = start + cursor;
        values[2].Name++;
        Check(Read(true) is null, "A bad name pointer produced a GPU reading.");
        values[6].Name = start;
        cursor = (int)values[8].Name - start - 2; // Drop the terminator of the last valid VRAM entry.
        Check(Read(false) is null, "A header or unterminated name was accepted.");
    }

    private static async Task Until(Func<bool> condition)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (!condition()) { if (started.Elapsed > TimeSpan.FromSeconds(4)) throw new TimeoutException("Resource monitor state did not arrive."); await Task.Delay(5); }
    }
    private static void Check(bool condition, string reason) { if (!condition) throw new InvalidOperationException(reason); }
    private sealed class Probe(Func<SystemPerformanceSnapshot> read, Action dispose) : ISystemPerformanceProbe
    {
        public SystemPerformanceSnapshot Read() => read();
        public void Dispose() => dispose();
    }
}
