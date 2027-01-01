using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

// Read a completed verifier nettrace offline. Only timing and aggregate counters
// leave this process. No process attachment or collection from a live session.
if (args is not [var tracePath, var destination])
    throw new ArgumentException("Supply one WindowsVerification .nettrace and a new private JSON file.");

using var source = new EventPipeEventSource(tracePath);
long begin = -1, end = -1, birth = 0, processStart = 0, frequency = 0, clockReadTicks = 0;
int pid = 0;
var markers = new List<object[]>();
var generations = new int[3];
int? runtime = null;
int allocationSamples = 0, largeSamples = 0, nonGc = 0;
long allocationBytes = 0, largeBytes = 0;
bool skipRestart = false;

// TraceEvent recommends relative milliseconds for charts. We must join these
// edges to integer Stopwatch timestamps without a floating-point round trip.
#pragma warning disable CS0618
static long RawQpc(TraceEvent row) => row.TimeStampQPC;
#pragma warning restore CS0618

bool InWindow(TraceEvent row, int instance)
{
    if (begin < 0 || end >= 0) return false;
    runtime ??= instance;
    if (runtime != instance || row.ProcessID != pid)
        throw new InvalidDataException("Multiple CLR instances or PIDs inside one measurement.");
    return true;
}

source.Dynamic.All += row =>
{
    if (row.ProviderName != "AccessRelay-Verification") return;
    long Read(string key) => Convert.ToInt64(row.PayloadByName(key) ??
        throw new InvalidDataException("Missing verification clock field " + key));
    if ((int)row.ID == 1 && begin < 0)
    {
        begin = RawQpc(row);
        pid = checked((int)Read("pid"));
        birth = Read("fileTime");
        processStart = Read("processStart");
        frequency = Read("frequency");
        clockReadTicks = Read("clockReadTicks");
        if (pid != row.ProcessID || birth <= 0 || frequency <= 0 || processStart < 0 ||
            processStart > begin || clockReadTicks < 0)
            throw new InvalidDataException("Invalid verifier clock.");
    }
    else if ((int)row.ID == 2 && begin >= 0 && end < 0 && row.ProcessID == pid && Read("pid") == pid)
        end = RawQpc(row);
    else throw new InvalidDataException("Unexpected or duplicate verification boundary.");
};

source.Clr.GCSuspendEEStart += row =>
{
    if (!InWindow(row, row.ClrInstanceID)) return;
    skipRestart = row.Reason is not (GCSuspendEEReason.SuspendForGC or GCSuspendEEReason.SuspendForGCPrep);
    if (skipRestart) nonGc++;
    else markers.Add(["pause_start", RawQpc(row)]);
};
source.Clr.GCRestartEEStart += row =>
{
    if (InWindow(row, row.ClrInstanceID) && !skipRestart)
        markers.Add(["GCRestartEEBegin", RawQpc(row)]);
};
source.Clr.GCRestartEEStop += row =>
{
    if (InWindow(row, row.ClrInstanceID) && !skipRestart)
        markers.Add(["GCRestartEEEnd", RawQpc(row)]);
    skipRestart = false;
};
source.Clr.GCStart += row =>
{
    if (InWindow(row, row.ClrInstanceID) && (uint)row.Depth < generations.Length) generations[row.Depth]++;
};
source.Clr.GCAllocationTick += row =>
{
    if (!InWindow(row, row.ClrInstanceID)) return;
    allocationSamples++;
    allocationBytes += row.AllocationAmount64;
    if (row.AllocationKind != GCAllocationKind.Large) return;
    largeSamples++;
    largeBytes += row.AllocationAmount64;
};
source.Process();
if (begin < 0 || end <= begin || runtime is null || source.EventsLost < 0)
    throw new InvalidDataException("Incomplete trace or no CLR GC events within the coverage markers.");
var result = new
{
    pid, process_start = processStart, process_start_filetime = birth, frequency,
    start = begin, end, lost_events = source.EventsLost, gaps = Array.Empty<long[]>(),
    markers, intervals = Array.Empty<object>(),
    // gc_markers.py intentionally strips this summary before correlation.
    statistics = new { clockReadTicks, collectionStartsByDepth = generations, nonGc,
        allocationSamples, sampledBytes = allocationBytes, largeSamples, sampledLargeBytes = largeBytes }
};
using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write))
    JsonSerializer.Serialize(output, result);
Console.WriteLine($"GC markers {markers.Count}, events lost {source.EventsLost}, allocation samples {allocationSamples} ({largeSamples} large).");
