# Capture private resident and committed bytes for every currently live descendant.
# Adapter allocations are sampled separately. They are never added to process RAM.
if (!('StudioPrivateMemory' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
public static class StudioPrivateMemory {
    [StructLayout(LayoutKind.Sequential)]
    struct Counters {
        public int Size, Faults;
        public long Peak, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged, Pagefile,
            PeakPagefile, PrivateUsage, PrivateWorkingSetSize, SharedCommit;
    }
    [DllImport("psapi")] static extern bool GetProcessMemoryInfo(IntPtr handle, ref Counters data, int size);
    public static long[] Read(Process process) {
        var data = new Counters { Size = Marshal.SizeOf<Counters>() };
        if (!GetProcessMemoryInfo(process.Handle, ref data, data.Size)) throw new InvalidOperationException("Private memory unavailable.");
        return new long[] { data.PrivateWorkingSetSize, data.PrivateUsage };
    }
}
"@
}
function Measure-PlayerMemory([Diagnostics.Process]$Process, [string]$Stage, [string]$Csv) {
    if ($Process.HasExited) { throw 'Host exited before memory measurement.' }
    $started = [datetime]::UtcNow
    $birth = @{ $Process.Id = $Process.StartTime.ToUniversalTime() }
    $rows = @(Get-CimInstance Win32_Process -Property ProcessId,ParentProcessId,CreationDate |
        Where-Object { $_.CreationDate -and $_.CreationDate.ToUniversalTime() -ge $birth[$Process.Id] } |
        Sort-Object CreationDate)
    do {
        $before = $birth.Count
        foreach ($row in $rows) {
            $pidKey = [int]$row.ProcessId
            $parent = [int]$row.ParentProcessId
            if (!$birth.ContainsKey($pidKey) -and $birth.ContainsKey($parent) -and $row.CreationDate.ToUniversalTime() -ge $birth[$parent]) {
                $birth[$pidKey] = $row.CreationDate.ToUniversalTime()
            }
        }
    } while ($birth.Count -gt $before)
    $live = @(Get-Process -Id @($birth.Keys))
    $ws = 0L
    $commit = 0L
    $cpu = 0L
    $stamp = [datetime]::UtcNow
    foreach ($item in $live) {
        if ([math]::Abs(($birth[$item.Id] - $item.StartTime.ToUniversalTime()).TotalMilliseconds) -gt 1) { throw 'Reused process ID.' }
        $v = [StudioPrivateMemory]::Read($item)
        $ws += $v[0]
        $commit += $v[1]
        $cpu += $item.TotalProcessorTime.Ticks
    }
    $paths = '\GPU Process Memory(*)\Dedicated Usage','\GPU Process Memory(*)\Shared Usage'
    $points = @((Get-Counter -Counter $paths -ErrorAction SilentlyContinue).CounterSamples | Where-Object {
        $_.InstanceName -match '^pid_(\d+)_' -and $birth.ContainsKey([int]$Matches[1]) -and $_.Status -in 0,1
    })
    $dedicated = @($points | Where-Object Path -Like '*\dedicated usage')
    $shared = @($points | Where-Object Path -Like '*\shared usage')
    $row = [pscustomobject]@{
        Stage = $Stage
        Utc = $stamp.ToString('O')
        ElapsedMs = [math]::Round(($stamp - $Process.StartTime.ToUniversalTime()).TotalMilliseconds)
        AcquisitionMs = [math]::Round(([datetime]::UtcNow - $started).TotalMilliseconds)
        Processes = $live.Count
        Handles = ($live | Measure-Object HandleCount -Sum).Sum
        Threads = @($live.Threads).Count
        PrivateWorkingSetBytes = $ws
        PrivateCommitBytes = $commit
        DedicatedGpuBytes = if ($dedicated.Count) { [int64]($dedicated | Measure-Object CookedValue -Sum).Sum }
        SharedGpuBytes = if ($shared.Count) { [int64]($shared | Measure-Object CookedValue -Sum).Sum }
        CpuTicks = $cpu
        ExitsDuringSample = @($live | Where-Object HasExited).Count
    }
    $row | Export-Csv -LiteralPath $Csv -NoTypeInformation -Append
    foreach ($item in $live) { $item.Dispose() }
    if ($row.ExitsDuringSample) { Write-Warning 'Exclude this checkpoint. A process exited during the reading.' }
}
