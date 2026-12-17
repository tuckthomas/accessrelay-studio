using Microsoft.Win32.SafeHandles;
using static WindowsObserver;

internal sealed record Lifetime(int Pid, int Parent, string Name, DateTime CreatedUtc, double SeenMs, string Owner)
{
    internal SafeProcessHandle Handle { get; init; } = null!;
    public double? ExitMs { get; set; }
    public int? ExitCode { get; set; }
    public long CpuTicks { get; set; }
    internal long IdleStartCpu { get; set; }
    public long IdleCpuTicks { get; set; }
}

internal record Sample(double Ms, string Phase, long? PrivateWs, long? PrivateCommit, long CpuTicks, int Count,
    long? HostWs, bool Visible, long? ResidentWs)
{
    // A visible non-minimized window may still be covered. Only track our own foreground state.
    public bool? Foreground { get; set; }
}
internal sealed class ProcessTree(Run run, List<Row> before) : IDisposable
{
    private readonly HashSet<int> _existing = before.Select(p => p.Pid).ToHashSet();
    private readonly Dictionary<int, Lifetime> _tracked = [];
    private static bool Browser(Row row) => row.Name.Equals("msedgewebview2.exe", StringComparison.OrdinalIgnoreCase);
    internal static bool Shared(Row row) => row.Name.StartsWith("GamingServices", StringComparison.OrdinalIgnoreCase)
        || row.Name.StartsWith("GameInput", StringComparison.OrdinalIgnoreCase) || row.Name.Equals("XboxService.exe", StringComparison.OrdinalIgnoreCase);
    internal static bool XboxHost(Row row) => XboxRegistration.OrdinaryHost(row.Name) || XboxRegistration.PreviewHost(row.Name);
    internal static bool XboxPackage(Row row) => XboxHost(row)
        || row.Name.Equals("XboxPcAppFT.exe", StringComparison.OrdinalIgnoreCase)
        || row.Name.Equals("XboxPcTray.exe", StringComparison.OrdinalIgnoreCase)
        || row.Name.Equals("XboxPartyChatHost.exe", StringComparison.OrdinalIgnoreCase);
    internal static bool Relevant(Row row) => Shared(row) || XboxPackage(row) || Browser(row)
        || row.Name.StartsWith("AccessRelay", StringComparison.OrdinalIgnoreCase);

    public Sample Read(List<Row> rows, double ms, string phase, bool visible)
    {
        // Pin handles so a recycled PID cannot inherit another process's CPU or ownership.
        bool changed;
        do
        {
            changed = false;
            foreach (var row in rows)
            {
                if (_tracked.ContainsKey(row.Pid) || Shared(row)) continue;
                bool host = row.Pid == run.Host;
                bool child = _tracked.TryGetValue(row.Parent, out var parent) && parent.ExitMs == null;
                bool package = run.App == "Xbox" && XboxPackage(row);
                bool resident = _existing.Contains(row.Pid);
                // An open-profile idle check starts after the actual host and browser group.
                if (resident && !package && !(run.Resume && child) && !(run.ObserveInstalled && (host || child))) continue;
                if (!host && !child && !package) continue;

                var handle = OpenProcess(0x1000, false, row.Pid); // PROCESS_QUERY_LIMITED_INFORMATION
                if (handle.IsInvalid || !GetProcessTimes(handle, out var start, out _, out _, out _))
                {
                    handle.Dispose();
                    run.Unreadable.Add(row.Pid);
                    continue;
                }
                var created = DateTime.FromFileTimeUtc(start);
                if ((!resident && created < run.Utc.AddMilliseconds(-2)) || (!host && child && created < parent!.CreatedUtc))
                { handle.Dispose(); continue; }
                var item = new Lifetime(row.Pid, row.Parent, row.Name, created, ms, resident ? "resident" : host ? "host" : child ? "child" : "package")
                    { Handle = handle };
                _tracked.Add(row.Pid, item);
                if (Browser(row) && row.Parent == run.Host) run.Browser = row.Pid;
                run.Processes.Add(item);
                changed = true;
            }
        } while (changed);

        foreach (var row in rows)
            if (Relevant(row) && !Shared(row) && !_tracked.ContainsKey(row.Pid) && !_existing.Contains(row.Pid))
                run.Ambiguous.Add(row.Pid);
        long ws = 0, commit = 0, hostWs = 0, residentWs = 0;
        int count = 0;
        bool complete = true;
        foreach (var item in _tracked.Values)
        {
            if (item.ExitMs != null) continue;
            // The exit time returned by GetProcessTimes is undefined while a process is active.
            if (!GetExitCodeProcess(item.Handle, out int code) ||
                !GetProcessTimes(item.Handle, out _, out _, out var kernel, out var user))
            { run.Unreadable.Add(item.Pid); complete = false; continue; }
            item.CpuTicks = kernel + user;
            if (code != 259) // STILL_ACTIVE
            {
                item.ExitMs = ms;
                item.ExitCode = code;
                if (item.Pid == run.Host) run.HostExitMs = ms;
                if (item.Pid == run.Browser && (run.CloseMs == null || item.ExitCode != 0))
                    run.Failure ??= "browser-exit";
                continue;
            }
            count++;
            if (ReadMemory(item.Handle) is { } memory)
            {
                if (item.Pid == run.Host) hostWs = memory.WorkingSet;
                if (item.Owner == "resident") residentWs += memory.WorkingSet;
                ws += memory.WorkingSet;
                commit += memory.Commit;
            }
            else complete = false;
        }
        var sample = new Sample(ms, phase, complete ? ws : null, complete ? commit : null,
            _tracked.Values.Sum(item => item.CpuTicks), count, complete ? hostWs : null, visible, complete ? residentWs : null);
        run.Samples.Add(sample);
        return sample;
    }

    public void Dispose()
    {
        foreach (var item in _tracked.Values) item.Handle.Dispose();
    }
}
