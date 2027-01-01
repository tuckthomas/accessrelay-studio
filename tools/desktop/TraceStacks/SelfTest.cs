using System.Text;
using System.Text.Json.Nodes;

/// <summary>Checks the rules on made-up events. No trace is opened, so this says nothing about a real one.</summary>
internal static class SelfTest
{
    private const int Pid = 42, Runtime = 9;

    internal static int Run()
    {
        (string Name, Action Check)[] cases =
        [
            ("a complete window keeps its identity and integer ticks", Identity),
            ("missing, repeated and misplaced boundaries are rejected", Boundaries),
            ("a boundary with a bad process or clock is rejected", BadBoundary),
            ("equal ticks follow trace order and a step back is rejected", DuplicateClock),
            ("a second process is rejected", WrongProcess),
            ("a second or unknown runtime is rejected", WrongRuntime),
            ("lost events are rejected", Loss),
            ("events outside the window are counted apart", OutsideWindow),
            ("two threads on one tick stay apart", SharedTick),
            ("unknown types and stacks keep their own buckets", Unknowns),
            ("stack coverage is missing, unresolved, partial or usable", AllocationCoverage),
            ("deep stacks are cut and marked", DeepStack),
            ("large objects are reported apart", LargeObjects),
            ("sums that overflow and negative sizes are rejected", Overflow),
            ("ties sort the same way in any order of arrival", Ties),
            ("long lists are cut and still add up", Remainders),
            ("names hide paths and stay short", SafeNames),
            ("a second pass with different events is rejected", SecondPass),
            ("an existing report is never replaced", Overwrite),
            ("a failed read leaves no report or scratch files", FailedRead),
            ("without profiler samples the report says missing", ProfilerAbsent),
            ("without allocation samples the profiler still reports", AllocationsAbsent),
            ("managed, external and unknown samples stay apart", SampleKinds),
            ("waiting threads do not push running code off the list", PathLists),
            ("sample coverage is missing, unresolved, partial or usable", ProfilerCoverage),
            ("threads sampled on one tick stay apart", SampledTick),
            ("samples follow the same window, clock and process rules", SampleRules),
            ("deep sampled stacks are cut and marked", DeepSample),
            ("sample ties sort the same way and long lists add up", SampleLists),
            ("a second pass with different samples is rejected", SecondSamplePass),
        ];
        int failed = 0;
        foreach (var (name, check) in cases)
        {
            try { check(); Console.WriteLine($"PASS {name}"); }
            catch (Exception error)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {error.GetType().Name}: {error.Message}");
            }
        }
        Console.WriteLine($"{cases.Length - failed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    private static void Identity()
    {
        const long tick = long.MaxValue - 1000;
        var evidence = new Evidence();
        evidence.Begin(tick, Pid, Pid, 133_000_000_000_000_001, 50, 10_000_000, 7);
        Allocate(evidence, tick + 1);
        var report = Build(Close(evidence, tick + 3));
        Equal("accessrelay-trace-stacks/1", (string)report["schema"]!);
        Equal(Pid, Number(report, "pid"));
        Equal(133_000_000_000_000_001, Number(report, "process_start_filetime"));
        Equal(50, Number(report, "process_start"));
        Equal(10_000_000, Number(report, "frequency"));
        Equal(tick, Number(report, "start"));
        Equal(tick + 3, Number(report, "end"));
        Equal(7, Number(report, "clock_read_ticks"));
        Equal(Runtime, Number(report, "runtime_instance"));
        Equal(0, Number(report, "lost_events"));
    }

    private static void Boundaries()
    {
        var unopened = new Evidence();
        unopened.SeeRuntime(Pid, Runtime);
        Rejects<InvalidDataException>("lacks a begin or end", () => unopened.Complete(0));
        var unclosed = Open();
        Allocate(unclosed, 200);
        Rejects<InvalidDataException>("lacks a begin or end", () => unclosed.Complete(0));
        Rejects<InvalidDataException>("comes before the begin", () => new Evidence().Finish(200, Pid, Pid));
        Rejects<InvalidDataException>("more than one begin", () => Begin(Open(), 200));
        Rejects<InvalidDataException>("more than one begin", () => Begin(Close(Open()), 1000));
        Rejects<InvalidDataException>("duplicated", () => Close(Open()).Finish(1000, Pid, Pid));
        Rejects<InvalidDataException>("no duration", () => Open(100).Finish(100, Pid, Pid));
    }

    private static void BadBoundary()
    {
        Rejects<InvalidDataException>("names another process", () => new Evidence().Begin(100, Pid, Pid + 1, 1, 1, 1, 0));
        Rejects<InvalidDataException>("names another process", () => new Evidence().Begin(100, 0, 0, 1, 1, 1, 0));
        Rejects<InvalidDataException>("names another process", () => Open().Finish(200, Pid, Pid + 1));
        foreach (var (birth, start, frequency, read) in new (long, long, long, long)[]
            { (0, 1, 1, 0), (1, -1, 1, 0), (1, 101, 1, 0), (1, 1, 0, 0), (1, 1, -1, 0), (1, 1, 1, -1) })
            Rejects<InvalidDataException>("invalid process creation time or clock",
                () => new Evidence().Begin(100, Pid, Pid, birth, start, frequency, read));
    }

    private static void DuplicateClock()
    {
        var evidence = new Evidence();
        Allocate(evidence, 100);
        Begin(evidence, 100);
        Allocate(evidence, 100);
        Allocate(evidence, 900);
        evidence.Finish(900, Pid, Pid);
        Allocate(evidence, 900);
        evidence.Complete(0);
        var report = Build(evidence);
        Equal(2, Number(report, "allocations/total/samples"));
        Equal(2, Number(report, "allocations/samples_outside_window"));
        var backwards = Open();
        Allocate(backwards, 300);
        Rejects<InvalidDataException>("out of order", () => Allocate(backwards, 299));
    }

    private static void WrongProcess()
    {
        Rejects<InvalidDataException>("more than one process",
            () => Open().Allocate(200, Pid + 1, Runtime, 1, 1, false, "T", () => StackPath.Missing));
        Rejects<InvalidDataException>("more than one process", () => Open().SeeRuntime(Pid + 1, Runtime));
        // Outside the window too. The trace is then not what it claims to be.
        Rejects<InvalidDataException>("more than one process", () => Close(Open()).SeeRuntime(Pid + 1, Runtime));
    }

    private static void WrongRuntime()
    {
        var evidence = Open();
        Allocate(evidence, 200);
        Rejects<InvalidDataException>("more than one CLR",
            () => evidence.Allocate(201, Pid, Runtime + 1, 1, 1, false, "T", () => StackPath.Missing));
        var nameless = Open();
        nameless.Finish(200, Pid, Pid);
        Rejects<InvalidDataException>("No CLR event", () => nameless.Complete(0));
    }

    private static void Loss()
    {
        var evidence = Open();
        Allocate(evidence, 200);
        evidence.Finish(900, Pid, Pid);
        Rejects<InvalidDataException>("lost 3 events", () => evidence.Complete(3));
    }

    private static void OutsideWindow()
    {
        var evidence = new Evidence();
        Allocate(evidence, 10, bytes: 1);
        Begin(evidence, 100);
        Allocate(evidence, 200, bytes: 20);
        evidence.Finish(900, Pid, Pid);
        Allocate(evidence, 901, bytes: 300);
        Allocate(evidence, 902, bytes: 4000);
        evidence.Complete(0);
        var report = Build(evidence);
        Equal(1, Number(report, "allocations/total/samples"));
        Equal(20, Number(report, "allocations/total/sampled_bytes"));
        Equal(3, Number(report, "allocations/samples_outside_window"));
    }

    private static void SharedTick()
    {
        var evidence = Open();
        Allocate(evidence, 200, thread: 7, bytes: 10, stack: Stack("First"));
        Allocate(evidence, 200, thread: 8, bytes: 30, stack: Stack("Second"));
        var report = Build(Close(evidence));
        Equal(2, Number(report, "allocations/total/samples"));
        Equal(8, Number(report, "allocations/sites/top/0/thread"));
        Equal("App!Second", Text(report, "allocations/sites/top/0/frames/0"));
        Equal(7, Number(report, "allocations/sites/top/1/thread"));
        Equal("App!First", Text(report, "allocations/sites/top/1/frames/0"));
        Equal(10, Number(report, "allocations/threads/top/1/sampled_bytes"));
    }

    private static void Unknowns()
    {
        var evidence = Open();
        Allocate(evidence, 200, bytes: 1, type: null);
        Allocate(evidence, 201, bytes: 2, type: " ");
        Allocate(evidence, 202, bytes: 4, stack: StackPath.Missing);
        Allocate(evidence, 203, bytes: 8, stack: StackPath.From([new(null, null), new("lib", null)]));
        Allocate(evidence, 204, bytes: 16, stack: StackPath.From([new("App", "Run"), new(null, null)]));
        Allocate(evidence, 205, bytes: 32, stack: StackPath.From([new(null, "dynamic")]));
        var report = Build(Close(evidence));
        Equal(3, Number(report, "allocations/unknown_types/sampled_bytes"));
        Equal(2, Number(report, "allocations/unknown_types/samples"));
        Equal(4, Number(report, "allocations/stacks/missing/sampled_bytes"));
        Equal(8, Number(report, "allocations/stacks/unresolved/sampled_bytes"));
        Equal(16, Number(report, "allocations/stacks/partial/sampled_bytes"));
        Equal(35, Number(report, "allocations/stacks/resolved/sampled_bytes"));
        Equal(63, Number(report, "allocations/total/sampled_bytes"));
        Equal("<unknown module>!dynamic", Text(report, "allocations/sites/top/0/frames/0"));
        Equal("App!Run", Text(report, "allocations/sites/top/1/frames/0"));
        Equal("<unresolved>", Text(report, "allocations/sites/top/1/frames/1"));
        // A module alone does not show whether the frame was managed.
        Equal("lib!<unresolved>", Text(report, "allocations/sites/top/2/frames/1"));
        Equal("missing", Text(report, "allocations/sites/top/3/stack"));
    }

    private static void AllocationCoverage()
    {
        StackPath known = Stack("Run"), unknown = StackPath.From([new(null, null)]);
        string Coverage(params StackPath[] stacks)
        {
            var evidence = Open();
            foreach (var stack in stacks) Allocate(evidence, 200, stack: stack);
            return Text(Build(Close(evidence)), "allocations/coverage");
        }
        Equal("missing", Coverage());
        Equal("unresolved", Coverage(StackPath.Missing));
        Equal("unresolved", Coverage(unknown, StackPath.Missing));
        Equal("partial", Coverage(known, unknown));
        Equal("partial", Coverage(known, StackPath.Missing));
        Equal("usable", Coverage(known, known));
    }

    private static void DeepStack()
    {
        var deep = StackPath.From(Enumerable.Range(0, 200).Select(i => new Frame("App", "M" + i)));
        var hidden = StackPath.From(Enumerable.Range(0, 200).Select(i => new Frame("App", i == 199 ? null : "M" + i)));
        var exact = StackPath.From(Enumerable.Range(0, StackPath.MaxFrames).Select(i => new Frame("App", "M" + i)));
        var evidence = Open();
        Allocate(evidence, 200, bytes: 9, stack: deep);
        Allocate(evidence, 201, bytes: 5, stack: hidden);
        Allocate(evidence, 202, bytes: 1, stack: exact);
        var report = Build(Close(evidence));
        Equal(StackPath.MaxFrames, ((JsonArray)At(report, "allocations/sites/top/0/frames")).Count);
        Equal("App!M0", Text(report, "allocations/sites/top/0/frames/0"));
        Equal(true, (bool)At(report, "allocations/sites/top/0/truncated"));
        Equal(false, (bool)At(report, "allocations/sites/top/2/truncated"));
        Equal(14, Number(report, "allocations/truncated_stacks/sampled_bytes"));
        // An unresolved frame still counts after it is cut from the display.
        Equal("partial", Text(report, "allocations/sites/top/1/stack"));
    }

    private static void LargeObjects()
    {
        var evidence = Open();
        Allocate(evidence, 200, bytes: 100);
        Allocate(evidence, 201, bytes: 5_000_000_000, large: true);
        var report = Build(Close(evidence));
        foreach (string where in new[] { "total", "threads/top/0", "types/top/0", "sites/top/0", "stacks/resolved" })
        {
            Equal(2, Number(report, $"allocations/{where}/samples"));
            Equal(5_000_000_100, Number(report, $"allocations/{where}/sampled_bytes"));
            Equal(1, Number(report, $"allocations/{where}/large_samples"));
            Equal(5_000_000_000, Number(report, $"allocations/{where}/large_sampled_bytes"));
        }
    }

    private static void Overflow()
    {
        var evidence = Open();
        Allocate(evidence, 200, bytes: long.MaxValue);
        Rejects<OverflowException>("", () => Allocate(evidence, 201, bytes: 1));
        Rejects<InvalidDataException>("negative size", () => Allocate(Open(), 200, bytes: -1));
    }

    private static void Ties()
    {
        (int Thread, string Type, string Method)[] rows =
            [(2, "B", "X"), (10, "A", "X"), (2, "A", "Y"), (2, "A", "X"), (1, "C", "X")];
        string Order(IEnumerable<(int Thread, string Type, string Method)> arrival)
        {
            var evidence = Open();
            foreach (var row in arrival) Allocate(evidence, 200, row.Thread, 10, type: row.Type, stack: Stack(row.Method));
            return Encoding.UTF8.GetString(Report.Write(Close(evidence)));
        }
        string forward = Order(rows);
        Equal(forward, Order(rows.Reverse()));
        var sites = (JsonArray)At(JsonNode.Parse(forward)!, "allocations/sites/top");
        Equal("1CX 2AX 2AY 2BX 10AX", string.Join(' ', sites.Select(s =>
            $"{s!["thread"]}{s["type"]}{((string)s["frames"]![0]!)["App!".Length..]}")));
        // Sampled bytes come first, then the number of samples.
        var uneven = Open();
        Allocate(uneven, 200, 1, 20);
        Allocate(uneven, 200, 2, 10);
        Allocate(uneven, 200, 2, 10);
        Allocate(uneven, 200, 3, 30);
        Equal("3 2 1", string.Join(' ', ((JsonArray)At(Build(Close(uneven)), "allocations/threads/top")).Select(t => t!["thread"])));
    }

    private static void Remainders()
    {
        const int count = 200;
        var evidence = Open();
        for (int i = 1; i <= count; i++) Allocate(evidence, 200, i, i, i % 2 == 0, "T" + i, Stack("M" + i));
        var report = Build(Close(evidence));
        foreach (var (list, limit) in new[]
            { ("threads", Report.MaxThreads), ("types", Report.MaxTypes), ("sites", Report.MaxSites) })
        {
            var top = (JsonArray)At(report, $"allocations/{list}/top");
            Equal(limit, top.Count);
            Equal(count - limit, Number(report, $"allocations/{list}/remainder/entries"));
            foreach (string field in Allocations.Fields)
                Equal(Number(report, "allocations/total/" + field),
                    top.Sum(item => (long)item![field]!) + Number(report, $"allocations/{list}/remainder/{field}"));
        }
        Equal(count * (count + 1) / 2, Number(report, "allocations/total/sampled_bytes"));
    }

    private static void SafeNames()
    {
        string tail = new('x', 500);
        var evidence = Open();
        Allocate(evidence, 200, bytes: 5, type: @"C:\Users\someone\secret", stack: StackPath.From(
        [
            new(@"C:\Users\someone\App.dll", "N.Type.Method(class System.String,int32)"),
            new("/home/someone/lib.so", null), new("App", "https://someone/secret"), new("App", "Line\nBreak\u0007")
        ]));
        Allocate(evidence, 201, bytes: 3, type: tail + "1", stack: Stack("Run"));
        Allocate(evidence, 202, bytes: 2, type: tail + "2", stack: Stack("Run"));
        string json = Encoding.UTF8.GetString(Report.Write(Close(evidence)));
        foreach (string hidden in new[] { "someone", "secret", "Users", "home", "System.String" })
            Equal(false, json.Contains(hidden, StringComparison.OrdinalIgnoreCase));
        var report = JsonNode.Parse(json)!;
        Equal("<redacted>", Text(report, "allocations/sites/top/0/type"));
        Equal("App.dll!N.Type.Method", Text(report, "allocations/sites/top/0/frames/0"));
        Equal("lib.so!<unresolved>", Text(report, "allocations/sites/top/0/frames/1"));
        Equal("App!<redacted>", Text(report, "allocations/sites/top/0/frames/2"));
        Equal("App!Line?Break?", Text(report, "allocations/sites/top/0/frames/3"));
        string first = Text(report, "allocations/types/top/1/type"), second = Text(report, "allocations/types/top/2/type");
        Equal(Names.MaxLength, first.Length);
        Equal(false, first == second);
    }

    private static void SecondPass()
    {
        Evidence Pass(params (long Tick, int Thread, long Bytes)[] rows)
        {
            var evidence = Open();
            foreach (var row in rows) Allocate(evidence, row.Tick, row.Thread, row.Bytes);
            return Close(evidence);
        }
        var recorded = Pass((200, 1, 10), (200, 2, 10), (300, 1, 20));
        Pass((200, 1, 10), (200, 2, 10), (300, 1, 20)).RequireSameAs(recorded);
        foreach (var other in new[]
        {
            Pass((200, 1, 10), (200, 2, 10)), Pass((200, 2, 10), (200, 1, 10), (300, 1, 20)),
            Pass((200, 1, 10), (201, 2, 10), (300, 1, 20)), Pass((200, 1, 10), (200, 2, 20), (300, 1, 10)),
            Close(Open(), 901)
        })
            Rejects<InvalidDataException>("changed the events", () => other.RequireSameAs(recorded));
    }

    private static void Overwrite() => InFolder(folder =>
    {
        string report = Path.Combine(folder, "report.json"), scratch = Path.Combine(folder, "scratch");
        TraceFile.WithScratch(scratch, () => TraceFile.Publish([1, 2, 3], scratch, report));
        Equal("1,2,3", string.Join(',', File.ReadAllBytes(report)));
        Rejects<IOException>("already exists", () => TraceFile.WithScratch(scratch, () => TraceFile.Publish([9], scratch, report)));
        Rejects<IOException>("already exists", () => TraceFile.Create(Path.Combine(folder, "absent.nettrace"), report));
        // A folder with the same name is a collision too.
        Rejects<IOException>("already exists", () => TraceFile.Create(Path.Combine(folder, "absent.nettrace"), folder));
        Equal("1,2,3", string.Join(',', File.ReadAllBytes(report)));
        Equal("report.json", Listing(folder));
    });

    private static void FailedRead() => InFolder(folder =>
    {
        string input = Path.Combine(folder, "broken.nettrace"), report = Path.Combine(folder, "report.json");
        byte[] bytes = [.. "Nettrace is not really here"u8];
        File.WriteAllBytes(input, bytes);
        Rejects<Exception>("", () => TraceFile.Create(input, report));
        Rejects<FileNotFoundException>("", () => TraceFile.Create(Path.Combine(folder, "absent.nettrace"), report));
        Rejects<DirectoryNotFoundException>("report folder", () => TraceFile.Create(input, Path.Combine(folder, "absent", "report.json")));
        Equal("broken.nettrace", Listing(folder));
        Equal(Convert.ToHexString(bytes), Convert.ToHexString(File.ReadAllBytes(input)));
    });

    private static void ProfilerAbsent()
    {
        var evidence = Open();
        Allocate(evidence, 200);
        var report = Build(Close(evidence));
        Equal("missing", Text(report, "profiler/coverage"));
        foreach (string field in Profile.Fields) Equal(0, Number(report, "profiler/total/" + field));
        Equal(0, Number(report, "profiler/samples_outside_window"));
        Equal(0, ((JsonArray)At(report, "profiler/threads/top")).Count);
        Equal("usable", Text(report, "allocations/coverage"));
    }

    private static void AllocationsAbsent()
    {
        var evidence = Open();
        Sample(evidence, 200);
        var report = Build(Close(evidence));
        Equal("usable", Text(report, "profiler/coverage"));
        Equal(1, Number(report, "profiler/total/samples"));
        Equal("missing", Text(report, "allocations/coverage"));
        Equal(0, Number(report, "allocations/total/samples"));
    }

    private static void SampleKinds()
    {
        var evidence = Open();
        for (int i = 0; i < 3; i++) Sample(evidence, 200, 1, SampleKind.Managed);
        for (int i = 0; i < 2; i++) Sample(evidence, 200, 1, SampleKind.External);
        Sample(evidence, 200, 1, SampleKind.Unknown, StackPath.Missing);
        var report = Build(Close(evidence));
        foreach (string where in new[] { "total", "threads/top/0" })
        {
            Equal(6, Number(report, $"profiler/{where}/samples"));
            Equal(3, Number(report, $"profiler/{where}/managed"));
            Equal(2, Number(report, $"profiler/{where}/external"));
            Equal(1, Number(report, $"profiler/{where}/unknown"));
        }
        // The same path counts once per kind.
        Equal("App!Run", Text(report, "profiler/managed_paths/top/0/frames/0"));
        Equal(3, Number(report, "profiler/managed_paths/top/0/samples"));
        Equal("App!Run", Text(report, "profiler/external_paths/top/0/frames/0"));
        Equal(2, Number(report, "profiler/external_paths/top/0/samples"));
        Equal("missing", Text(report, "profiler/unknown_paths/top/0/stack"));
        Equal(1, Number(report, "profiler/stacks/missing/unknown"));
        Equal(3, Number(report, "profiler/stacks/resolved/managed"));
    }

    private static void PathLists()
    {
        var evidence = Open();
        for (int i = 0; i < Report.MaxPaths + Report.MaxThreads; i++)
            for (int n = 0; n < 5; n++) Sample(evidence, 200, i, SampleKind.External, Stack("Wait" + i));
        Sample(evidence, 200, 5000, SampleKind.Managed, Stack("Busy"));
        var report = Build(Close(evidence));
        Equal("App!Busy", Text(report, "profiler/managed_paths/top/0/frames/0"));
        Equal(5000, Number(report, "profiler/threads/top/0/thread"));
        Equal(Report.MaxThreads, Number(report, "profiler/external_paths/remainder/entries"));
        Equal(Report.MaxThreads * 5, Number(report, "profiler/external_paths/remainder/samples"));
    }

    private static void ProfilerCoverage()
    {
        StackPath known = Stack("Run"), unknown = StackPath.From([new(null, null)]);
        string Coverage(params StackPath[] stacks)
        {
            var evidence = Open();
            foreach (var stack in stacks) Sample(evidence, 200, stack: stack);
            return Text(Build(Close(evidence)), "profiler/coverage");
        }
        Equal("missing", Coverage());
        Equal("unresolved", Coverage(StackPath.Missing, unknown));
        Equal("partial", Coverage(known, StackPath.Missing));
        Equal("usable", Coverage(known, known));
    }

    private static void SampledTick()
    {
        var evidence = Open();
        Sample(evidence, 200, 7, SampleKind.Managed, Stack("First"));
        Sample(evidence, 200, 8, SampleKind.External, Stack("Second"));
        var report = Build(Close(evidence));
        Equal(7, Number(report, "profiler/threads/top/0/thread"));
        Equal(1, Number(report, "profiler/threads/top/0/managed"));
        Equal(0, Number(report, "profiler/threads/top/0/external"));
        Equal(8, Number(report, "profiler/threads/top/1/thread"));
        Equal(1, Number(report, "profiler/threads/top/1/external"));
        Equal("App!First", Text(report, "profiler/managed_paths/top/0/frames/0"));
        Equal("App!Second", Text(report, "profiler/external_paths/top/0/frames/0"));
    }

    private static void SampleRules()
    {
        var evidence = new Evidence();
        Sample(evidence, 100);
        Begin(evidence, 100);
        Sample(evidence, 100);
        Allocate(evidence, 100);
        evidence.Finish(900, Pid, Pid);
        Sample(evidence, 900);
        evidence.Complete(0);
        var report = Build(evidence);
        Equal(1, Number(report, "profiler/total/samples"));
        Equal(2, Number(report, "profiler/samples_outside_window"));
        Equal(0, Number(report, "allocations/samples_outside_window"));
        Rejects<InvalidDataException>("more than one process",
            () => Open().Sample(200, Pid + 1, 1, SampleKind.Managed, () => StackPath.Missing));
        // Both populations share one clock.
        var mixed = Open();
        Allocate(mixed, 300);
        Rejects<InvalidDataException>("out of order", () => Sample(mixed, 299));
        // A sample does not name its runtime.
        var nameless = Open();
        Sample(nameless, 200);
        nameless.Finish(900, Pid, Pid);
        Rejects<InvalidDataException>("No CLR event", () => nameless.Complete(0));
    }

    private static void DeepSample()
    {
        var evidence = Open();
        Sample(evidence, 200, stack: StackPath.From(Enumerable.Range(0, 200).Select(i => new Frame("App", "M" + i))));
        Sample(evidence, 201);
        var report = Build(Close(evidence));
        Equal(1, Number(report, "profiler/truncated_stacks/managed"));
        var paths = (JsonArray)At(report, "profiler/managed_paths/top");
        var deep = paths.Single(p => (bool)p!["truncated"]!)!;
        Equal(StackPath.MaxFrames, ((JsonArray)deep["frames"]!).Count);
        Equal(1, paths.Count(p => !(bool)p!["truncated"]!));
    }

    private static void SampleLists()
    {
        const int count = 200;
        string Order(IEnumerable<int> arrival)
        {
            var evidence = Open();
            foreach (int i in arrival) Sample(evidence, 200, i, (SampleKind)(i % 3), Stack("M" + i.ToString("D3")));
            return Encoding.UTF8.GetString(Report.Write(Close(evidence)));
        }
        string forward = Order(Enumerable.Range(0, count));
        Equal(forward, Order(Enumerable.Range(0, count).Reverse()));
        var report = JsonNode.Parse(forward)!;
        Equal("App!M000", Text(report, "profiler/managed_paths/top/0/frames/0"));
        Equal("App!M003", Text(report, "profiler/managed_paths/top/1/frames/0"));
        var threads = (JsonArray)At(report, "profiler/threads/top");
        Equal(Report.MaxThreads, threads.Count);
        foreach (string field in Profile.Fields)
            Equal(Number(report, "profiler/total/" + field),
                threads.Sum(t => (long)t![field]!) + Number(report, "profiler/threads/remainder/" + field));
        foreach (string kind in new[] { "managed", "external", "unknown" })
        {
            var top = (JsonArray)At(report, $"profiler/{kind}_paths/top");
            Equal(Report.MaxPaths, top.Count);
            Equal(Number(report, "profiler/total/" + kind),
                top.Sum(p => (long)p!["samples"]!) + Number(report, $"profiler/{kind}_paths/remainder/samples"));
        }
    }

    private static void SecondSamplePass()
    {
        Evidence Pass(params (long Tick, int Thread, SampleKind Kind)[] rows)
        {
            var evidence = Open();
            foreach (var row in rows) Sample(evidence, row.Tick, row.Thread, row.Kind);
            return Close(evidence);
        }
        var recorded = Pass((200, 1, SampleKind.Managed), (200, 2, SampleKind.External));
        Pass((200, 1, SampleKind.Managed), (200, 2, SampleKind.External)).RequireSameAs(recorded);
        foreach (var other in new[]
        {
            Pass(), Pass((200, 2, SampleKind.External), (200, 1, SampleKind.Managed)),
            Pass((200, 1, SampleKind.External), (200, 2, SampleKind.Managed)),
            Pass((200, 1, SampleKind.Managed), (201, 2, SampleKind.External))
        })
            Rejects<InvalidDataException>("changed the events", () => other.RequireSameAs(recorded));
    }

    private static Evidence Begin(Evidence evidence, long tick)
    {
        evidence.Begin(tick, Pid, Pid, 1000, 50, 10_000_000, 7);
        return evidence;
    }

    private static Evidence Open(long tick = 100) => Begin(new(), tick);

    private static Evidence Close(Evidence evidence, long tick = 900)
    {
        evidence.SeeRuntime(Pid, Runtime);
        evidence.Finish(tick, Pid, Pid);
        evidence.Complete(0);
        return evidence;
    }

    private static void Allocate(Evidence evidence, long tick, int thread = 1, long bytes = 100, bool large = false,
        string? type = "App.Item", StackPath? stack = null) =>
        evidence.Allocate(tick, Pid, Runtime, thread, bytes, large, type, () => stack ?? Stack("Run"));

    private static void Sample(Evidence evidence, long tick, int thread = 1, SampleKind kind = SampleKind.Managed,
        StackPath? stack = null) => evidence.Sample(tick, Pid, thread, kind, () => stack ?? Stack("Run"));

    private static StackPath Stack(params string[] methods) => StackPath.From(methods.Select(m => new Frame("App", m)));

    // The written bytes, so the checks cover what a reader of the file gets.
    private static JsonNode Build(Evidence evidence) => JsonNode.Parse(Report.Write(evidence))!;

    private static JsonNode At(JsonNode node, string path) => path.Split('/').Aggregate(node, (at, key) =>
        (at is JsonArray list ? list[int.Parse(key)] : at[key]) ?? throw new InvalidOperationException("The report lacks " + path + "."));

    private static long Number(JsonNode node, string path) => (long)At(node, path);
    private static string Text(JsonNode node, string path) => (string)At(node, path)!;

    private static void InFolder(Action<string> check)
    {
        // Beside the build output, which the build command keeps off the system drive.
        string folder = Path.Combine(AppContext.BaseDirectory, "self-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try { check(folder); }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static string Listing(string folder) =>
        string.Join(' ', Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    private static void Rejects<TError>(string message, Action action) where TError : Exception
    {
        try { action(); }
        catch (TError error) when (error.Message.Contains(message, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException($"expected {typeof(TError).Name} containing '{message}'");
    }
}
