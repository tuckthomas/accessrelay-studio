using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using static WindowsObserver;

internal static class IdleObservation
{
    // The ordinary profile can contain unsaved work. This command only measures an already
    // open window and returns before the launch, keyboard and close paths in Program.
    internal static int ObserveInstalled(string[] args)
    {
        if (args is not ["--observe-installed", var process, var path, var batch] ||
            !int.TryParse(process, out int pid) || pid <= 0 || !Regex.IsMatch(batch, @"^[a-zA-Z0-9_-]{1,48}\z"))
            throw new ArgumentException("Expected --observe-installed <PID> <full Studio executable path> <batch>.");
        using var host = Process.GetProcessById(pid);
        string? image = host.MainModule?.FileName;
        if (image == null || !Path.IsPathFullyQualified(path) ||
            !Path.GetFileName(image).Equals("AccessRelayStudio.exe", StringComparison.OrdinalIgnoreCase) ||
            !image.Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The process does not match the installed Studio executable.");
        nint window = host.MainWindowHandle;
        bool Visible() => window != 0 && BelongsTo(window, pid) && IsWindowVisible(window) && !IsIconic(window);
        var before = Snapshot();
        if (!Visible() || before.Count(r => r.Name.Equals("AccessRelayStudio.exe", StringComparison.OrdinalIgnoreCase)) != 1)
            throw new InvalidOperationException("Keep one Studio window open and visible on Home.");
        string directory = Path.GetFullPath(Path.Combine("artifacts", "benchmarks", "runs", batch));
        Directory.CreateDirectory(directory);
        var now = DateTime.UtcNow;
        var run = new Run
        {
            Id = $"{now:yyyyMMddTHHmmssfffZ}-installed-01-{Guid.NewGuid():N}",
            Utc = now, Host = pid, Order = 1, Label = "installed", App = "Studio", Channel = "beta",
            Build = FileVersionInfo.GetVersionInfo(image).ProductVersion ?? throw new InvalidDataException("Missing version."),
            Profile = "normal", Scenario = "open-idle", Action = "Observe only, leave open",
            Idle = true, Passive = true, ObserveInstalled = true, FrameCsv = "",
            PreExisting = before.Where(ProcessTree.Relevant).ToList()
        };
        using var tree = new ProcessTree(run, before);
        var timer = Stopwatch.StartNew();
        Sample Take(string phase)
        {
            var snapshot = Snapshot();
            var point = tree.Read(snapshot, timer.Elapsed.TotalMilliseconds, phase, Visible());
            if (phase is "idle" or "idle-start") point.Foreground = IsForeground(window);
            return point;
        }
        try
        {
            Take("attach");
            if (run.Browser == 0 || run.Processes.SingleOrDefault(p => p.Pid == pid)?.CreatedUtc != host.StartTime.ToUniversalTime())
                run.Failure = "unexpected-host";
            else Measure(run, host, timer, Take);
            if (host.HasExited || run.Processes.Any(p => p.ExitCode is not null and not 0)) run.Failure ??= "unexpected-exit";
            if (run.Unreadable.Count != 0 || run.Ambiguous.Count != 0) run.Failure ??= "ownership-review";
        }
        catch (Exception error) { run.Failure = error.GetType().Name; }
        using var output = new FileStream(Path.Combine(directory, run.Id + ".json"), FileMode.CreateNew);
        JsonSerializer.Serialize(output, run);
        Console.WriteLine($"{run.Id} {run.Outcome} processes={run.Processes.Count}");
        return run.Failure == null ? 0 : 1;
    }

    internal static void Measure(Run run, Process host, Stopwatch timer, Func<string, Sample> take)
    {
        double Now() => timer.Elapsed.TotalMilliseconds;
        double settle = Now() + (run.Probe ? 10000 : 60000);
        for (int i = 0; i <= (run.Probe ? 30 : 120); i++)
        {
            double due = settle + i * 1000;
            while (Now() + 250 < due && !host.HasExited && run.Failure == null) { take("settle-or-between"); Thread.Sleep(200); }
            if (run.Failure != null) break;
            if (host.HasExited) { run.Failure = "early-exit"; break; }
            Thread.Sleep(TimeSpan.FromMilliseconds(Math.Max(0, due - Now())));
            var point = take(i == 0 ? "idle-start" : "idle");
            foreach (var item in run.Processes)
            {
                if (i == 0) item.IdleStartCpu = item.CpuTicks;
                item.IdleCpuTicks = item.CpuTicks - item.IdleStartCpu;
            }
            if (!point.Visible || point.PrivateWs == null) run.Failure ??= "incomplete-idle";
        }
    }
}
