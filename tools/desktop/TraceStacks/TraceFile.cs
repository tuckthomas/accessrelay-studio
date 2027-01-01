using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.EventPipe;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

/// <summary>Reads a finished .nettrace twice, once as recorded and once converted for stacks.</summary>
internal static class TraceFile
{
    internal static void Create(string input, string destination)
    {
        destination = Path.GetFullPath(destination);
        RefuseExisting(destination);
        // Denying writers fails while a session still has the file open and keeps both passes on the same bytes.
        using var hold = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read);
        string scratch = Path.Combine(Path.GetDirectoryName(destination)!, ".tracestacks-" + Guid.NewGuid().ToString("N"));
        WithScratch(scratch, () => Publish(Report.Write(Read(Path.GetFullPath(input), scratch)), scratch, destination));
    }

    internal static void WithScratch(string scratch, Action work)
    {
        if (!Directory.Exists(Path.GetDirectoryName(scratch))) throw new DirectoryNotFoundException("The report folder does not exist.");
        Directory.CreateDirectory(scratch);
        try { work(); }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    /// <summary>Renames a finished file into place, so a partial report never has the final name.</summary>
    internal static void Publish(byte[] report, string scratch, string destination)
    {
        string finished = Path.Combine(scratch, "report.json");
        using (var output = new FileStream(finished, FileMode.CreateNew, FileAccess.Write))
        {
            output.Write(report);
            output.Flush(flushToDisk: true);
        }
        RefuseExisting(destination);
        File.Move(finished, destination, overwrite: false);
    }

    private static void RefuseExisting(string path)
    {
        if (Path.Exists(path)) throw new IOException("The report already exists. Choose a new path.");
    }

    private static Evidence Read(string input, string scratch)
    {
        var recorded = new Evidence();
        using (var source = new EventPipeEventSource(input))
        {
            Listen(source, recorded, _ => StackPath.Missing);
            void Runtime(TraceEvent row)
            {
                if (row.PayloadByName("ClrInstanceID") is { } instance)
                    recorded.SeeRuntime(row.ProcessID, Convert.ToInt32(instance));
            }
            source.Clr.All += Runtime;
            new ClrRundownTraceEventParser(source).All += Runtime;
            if (!source.Process()) throw Evidence.Invalid("The trace could not be read to its end.");
            recorded.Complete(source.EventsLost);
            CheckClock(source, recorded);
        }

        string converted = Path.Combine(scratch, "events.etlx");
        TraceLog.CreateFromEventPipeDataFile(input, converted, new TraceLogOptions
        {
            // Names come from the trace. Never look for symbol files.
            ShouldResolveSymbols = _ => false, LocalSymbolsOnly = true, MaxEventCount = int.MaxValue
        });
        using var log = new TraceLog(converted);
        if (log.Truncated) throw Evidence.Invalid("The trace is too large to convert. Record a shorter window.");
        var resolved = new Evidence();
        // This pass listens only for samples, so give it the runtime that the first pass found.
        resolved.SeeRuntime(recorded.Pid, recorded.Runtime!.Value);
        using (var source = log.Events.GetSource())
        {
            var paths = new Dictionary<CallStackIndex, StackPath>();
            Listen(source, resolved, row =>
            {
                var index = row.CallStackIndex();
                if (index == CallStackIndex.Invalid) return StackPath.Missing;
                if (!paths.TryGetValue(index, out var path)) paths.Add(index, path = StackPath.From(Frames(row.CallStack())));
                return path;
            });
            source.Process();
        }
        resolved.Complete(log.EventsLost);
        resolved.RequireSameAs(recorded);
        return resolved;
    }

    private static void Listen(TraceEventDispatcher source, Evidence evidence, Func<TraceEvent, StackPath> stack)
    {
        source.Dynamic.All += row =>
        {
            if (row.ProviderName != "AccessRelay-Verification") return;
            long Read(string key) => Convert.ToInt64(row.PayloadByName(key) ??
                throw Evidence.Invalid("A boundary lacks the field " + key + "."));
            int pid = checked((int)Read("pid"));
            if ((int)row.ID == 1)
                evidence.Begin(RawQpc(row), row.ProcessID, pid, Read("fileTime"), Read("processStart"), Read("frequency"), Read("clockReadTicks"));
            else if ((int)row.ID == 2) evidence.Finish(RawQpc(row), row.ProcessID, pid);
            else throw Evidence.Invalid("The verifier wrote an unknown boundary event.");
        };
        source.Clr.GCAllocationTick += row => evidence.Allocate(RawQpc(row), row.ProcessID, row.ClrInstanceID, row.ThreadID,
            row.AllocationAmount64, row.AllocationKind == GCAllocationKind.Large, row.TypeName, () => stack(row));
        new SampleProfilerTraceEventParser(source).ThreadSample += row =>
            evidence.Sample(RawQpc(row), row.ProcessID, row.ThreadID, Kind(row.Type), () => stack(row));
    }

    private static SampleKind Kind(ClrThreadSampleType type) => type switch
    {
        ClrThreadSampleType.Managed => SampleKind.Managed,
        ClrThreadSampleType.External => SampleKind.External,
        _ => SampleKind.Unknown
    };

    private static IEnumerable<Frame> Frames(TraceCallStack? stack)
    {
        for (; stack is not null; stack = stack.Caller)
        {
            var address = stack.CodeAddress;
            yield return new(address.ModuleName, address.Method is null ? null : address.FullMethodName);
        }
    }

    // The recorded frequency and creation time must describe the clock in the trace header.
    private static void CheckClock(EventPipeEventSource source, Evidence evidence)
    {
        var second = source.QPCTimeToTimeStamp(evidence.Start + evidence.Frequency) - source.QPCTimeToTimeStamp(evidence.Start);
        if ((second - TimeSpan.FromSeconds(1)).Duration() > TimeSpan.FromMicroseconds(1))
            throw Evidence.Invalid("The begin boundary has a different clock frequency from the trace.");
        var birth = source.QPCTimeToTimeStamp(evidence.ProcessStart).ToUniversalTime();
        if ((birth - DateTime.FromFileTimeUtc(evidence.Birth)).Duration() > TimeSpan.FromSeconds(1))
            throw Evidence.Invalid("The process creation time does not match the process start tick.");
    }

    // The library prefers relative milliseconds. The report needs the exact ticks.
#pragma warning disable CS0618
    private static long RawQpc(TraceEvent row) => row.TimeStampQPC;
#pragma warning restore CS0618
}
