using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;

/// <summary>Checks the detector with a hand-calculated model and with one that the test can stall or break.</summary>
internal static class ObjectDetectorChecks
{
    private static readonly VisionCrop Whole = new(0, 0, 1, 1);
    private static readonly long Ms = Stopwatch.Frequency / 1000;

    // Windows has an older ONNX Runtime. Checks that load a model need the one from a Studio build.
    internal static void Run(string? studio)
    {
        if (studio is not null) System.Runtime.InteropServices.NativeLibrary.Load(Path.GetFullPath(Path.Combine(studio, "onnxruntime.dll")));
        else Console.WriteLine("SKIP model loading. Add a Studio build folder to include it.");
        (string Name, Action Check)[] checks =
        [
            ("letterbox maps both ways", Letterbox),
            ("manifest rules", Manifests),
            ("modes inherit and stay separate", Modes),
            .. studio is null ? [] : new (string, Action)[] { ("import, digest and provider choice", Library), ("known model on CPU", KnownModel) },
            ("one inference serves three add-ons", FanOut),
            ("states other than current are unavailable", Unavailable),
            ("stale, repeated and changed-source frames", Stale),
            ("a stalled model keeps one newer frame", Stall),
            ("multiple-frame history", Temporal),
            ("live mode change and rollback", ModeSwitch),
            ("native detector metrics and replacement", NativeMetrics),
            ("failure and provider recovery", Failure),
            ("shutdown during inference", Shutdown)
        ];
        foreach (var (name, check) in checks) { check(); Console.WriteLine("PASS " + name); }
    }

    // CUDA needs an installed Studio and a real GPU. It is separate from the checks above.
    internal static void Live(string studio)
    {
        System.Runtime.InteropServices.NativeLibrary.Load(Path.GetFullPath(Path.Combine(studio, "onnxruntime.dll")));
        VisionModel.RegisterCudaDllDirectories(Path.Combine(studio, "CudaRuntime"));
        using var folder = new Scratch();
        var library = new VisionObjectLibrary(folder.Path);
        var manifest = library.Import(folder.Export(Grid()), default);
        var plan = new VisionObjectPlan(library.Root, manifest, VisionExecutionProvider.Cuda, null);
        var (model, fallback) = plan.Open(null);
        using (model)
        {
            Check(model.ExecutionProvider.StartsWith("CUDA", StringComparison.Ordinal) && fallback is null, "CUDA did not load the half-precision weights.");
            CheckGrid(model, manifest);
        }
        var timing = VisionObjectBenchmark.Measure(library, manifest, VisionExecutionProvider.Cuda, [Picture(1280, 720)], 40, default);
        Console.WriteLine($"PASS half precision on CUDA. Fixture p50 {timing.MedianMs:0.00} ms, p95 {timing.P95Ms:0.00} ms. This is not a real detector.");
    }

    private static void NativeMetrics()
    {
        var info = new VisionObjectTelemetry("ball", VisionObjectState.Current, "CPU", null, 2)
        { MetricsId = 7, MetricsAvailable = false };
        var counters = new RustMediaEngineNative.ObjectMetrics
        {
            MetricsId = 7, Admitted = 35, Completed = 27, ThumbnailDrops = 3, InferenceDrops = 4,
            StaleDrops = 1, OutOfOrder = 2, HistoryGaps = 5, Reads = 19, LateReads = 6,
            Inference = new() { Count = 27, P50Ms = 2, P95Ms = 5, P99Ms = 8 }
        };
        Check(System.Runtime.InteropServices.Marshal.SizeOf<RustMediaEngineNative.ObjectMetrics>() == 176,
            "Unexpected detector counter layout.");
        var current = counters.Apply(info);
        Check(current is { MetricsAvailable: true, Admitted: 35, Completed: 27, QueueDrops: 7,
            ThumbnailDrops: 3, InferenceDrops: 4, StaleDrops: 1, OutOfOrder: 2, HistoryGaps: 5, Reads: 19, LateReads: 6,
            Inference: { Count: 27, P50Ms: 2, P95Ms: 5, P99Ms: 8 }, CaptureToUse: null, Copy: null },
            "Detector counters lost provenance or represented absent timings as zero.");
        Check(!counters.Apply(info with { MetricsId = 8 }).MetricsAvailable, "A replacement inherited old counters.");
        counters.LateReads = 20;
        Check(!counters.Apply(info).MetricsAvailable, "Inconsistent counters were published.");
        counters.LateReads = 6;
        foreach (var bad in new RustMediaEngineNative.ObjectTiming[]
        {
            new() { Count = 513 }, new() { Count = 1, Reserved = 1 }, new() { Count = 1, P50Ms = -1 },
            new() { Count = 2, P95Ms = 2, P99Ms = 1 }, new() { Count = 1, P99Ms = double.PositiveInfinity }
        })
        {
            counters.Copy = bad;
            try { _ = counters.Apply(info); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Invalid detector timings reached the settings view.");
        }
    }

    private static void Letterbox()
    {
        foreach (var (w, h, region) in new[] { (2560, 1440, Whole), (1920, 1080, new VisionCrop(.1, .2, .5, .6)), (720, 1280, Whole) })
        {
            var fit = VisionLetterbox.Fit(w, h, region, 640, 640);
            Check(fit.ContentWidth == 640 || fit.ContentHeight == 640, "The picture does not fill one side.");
            double scaleX = fit.ContentWidth / (w * region.Width), scaleY = fit.ContentHeight / (h * region.Height);
            Check(Math.Abs(scaleX - scaleY) < .002, "The picture is stretched.");
            // A box drawn in the frame returns to the same position.
            var box = new VisionCrop(region.Left + region.Width * .25, region.Top + region.Height * .5, region.Width * .03, region.Height * .04);
            double left = (box.Left - region.Left) / region.Width * fit.ContentWidth, top = (box.Top - region.Top) / region.Height * fit.ContentHeight;
            var back = fit.ToSource(left, top, left + box.Width / region.Width * fit.ContentWidth, top + box.Height / region.Height * fit.ContentHeight)!.Value;
            Check(Near(back.Left, box.Left) && Near(back.Top, box.Top) && Near(back.Width, box.Width) && Near(back.Height, box.Height), "The box moved.");
        }
        var wide = VisionLetterbox.Fit(2560, 1440, Whole, 640, 640);
        Check((wide.ContentWidth, wide.ContentHeight) == (640, 360), "Unexpected 16:9 size.");
        Check(wide.ToSource(300, 500, 320, 520) is null, "A box in the padding was mapped to the frame.");
        Check(wide.ToSource(float.NaN, 0, 10, 10) is null, "An invalid box was accepted.");
        Check(wide.ToSource(-10, 350, 20, 370) is { Left: 0 } edge && Near(edge.Top + edge.Height, 1), "An edge box was not clipped.");
    }

    private static void Manifests()
    {
        var good = Grid();
        good.Validate();
        Check(VisionObjectManifest.Parse(JsonSerializer.SerializeToUtf8Bytes(good, VisionObjectManifest.Json)).TitleKey == "xbox-91", "The manifest did not round trip.");
        Rejects(good with { XboxTitleId = null }, "no title");
        Rejects(good with { License = "" }, "no license");
        Rejects(good with { Classes = ["ball", "ball"] }, "duplicate class");
        Rejects(good with { Input = good.Input! with { Width = 100 } }, "uneven size");
        Rejects(good with { Input = good.Input! with { Width = 1280 } }, "a size above the thumbnail limit");
        Rejects(good with { Input = good.Input! with { Frames = 2 } }, "no frame spacing");
        Rejects(good with { Input = good.Input! with { Resize = "bilinear" } }, "a different resize");
        Rejects(good with { Output = good.Output! with { ScoreThreshold = double.NaN } }, "an invalid threshold");
        Rejects(good with { Fp32 = good.Fp32! with { File = "../object.onnx" } }, "a path");
        Rejects(good with { Fp16 = null, Fp32 = null }, "no weights");

        static void Rejects(VisionObjectManifest manifest, string what)
        {
            try { manifest.Validate(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException($"A manifest with {what} was accepted.");
        }
    }

    private static void Modes()
    {
        var dribble = Addon("dribble", 91);
        var pilot = Addon("pilot", 91);
        var other = Addon("other", 92);
        var modes = VisionObjectModes.Initial;
        Check(modes.For(dribble) == VisionObjectMode.Heuristics, "The detector is not off by default.");
        modes = modes.With(dribble.Key, "compare").With(pilot.PluginKey, "auto");
        Check(modes.For(dribble) == VisionObjectMode.Compare && modes.For(pilot) == VisionObjectMode.Auto &&
            modes.For(other) == VisionObjectMode.Heuristics, "An override leaked.");
        modes = modes.With(pilot.PluginKey, "inherit");
        Check(modes.For(pilot) == VisionObjectMode.Compare, "An add-on did not inherit its game's choice.");
        try { modes.With("", "inherit"); throw new InvalidOperationException("The default cannot inherit."); }
        catch (InvalidDataException) { }
    }

    private static void Library()
    {
        using var folder = new Scratch();
        var library = new VisionObjectLibrary(folder.Path);
        var addon = Addon("dribble", 91);
        Check(library.For(addon.Key) is null, "A detector appeared without an import.");
        string source = folder.Export(Grid());
        var manifest = library.Import(source, default);
        Check(library.For("xbox-91")?.ModelId == "grid@1" && library.For("xbox-92") is null, "The detector is not limited to its title.");
        string weights = library.PathFor(manifest.Fp32!, false);
        Check(weights.Replace('\\', '/').EndsWith($".shared/vision/{manifest.Fp32!.Sha256}/objects.onnx", StringComparison.Ordinal), "Weights are not content addressed.");

        library.SaveModes(library.Modes().With(addon.PluginKey, "compare"));
        Check(new VisionObjectLibrary(folder.Path).Modes().For(addon) == VisionObjectMode.Compare, "The mode was not saved.");

        // The processor needs its own passing benchmark.
        VisionObjectPlan Plan() => new VisionObjectPolicy(library, [new(addon, "ball")], VisionExecutionProvider.Cpu).Plan("dribble")!;
        Refuses(() => Plan().Open(null), "An unmeasured CPU was used.");
        void Save(double p95, string device) => library.SaveResults(new(VisionExecutionProvider.Cpu, device, DateTimeOffset.UtcNow, "Test",
            [new(manifest.ModelId, manifest.Fp32.Sha256, 40, p95 / 2, p95, p95 / 2, 0)]));
        string here = RtmoReport.DeviceKey(VisionExecutionProvider.Cpu);
        Save(manifest.CpuBudgetMs + 1, here);
        Refuses(() => Plan().Open(null), "A CPU over its limit was used.");
        Save(1, "another-device");
        Refuses(() => Plan().Open(null), "Another PC's result was used.");
        Save(1, here);
        var (model, fallback) = Plan().Open("CUDA stopped: test");
        using (model) Check(model.ExecutionProvider.StartsWith("CPU", StringComparison.Ordinal) && fallback!.Contains("CUDA stopped", StringComparison.Ordinal), "The fallback reason was lost.");
        Check(new VisionObjectPolicy(library, [new(addon, "net")], VisionExecutionProvider.Cpu).Plan("dribble") is null, "A model without the required class was selected.");

        // One changed byte must stop the model from loading.
        var bytes = File.ReadAllBytes(weights);
        bytes[^1] ^= 1;
        File.WriteAllBytes(weights, bytes);
        Refuses(() => Plan().Open(null), "Damaged weights were loaded.");
        library.Import(source, default);
        using (Plan().Open(null).Model) { }
        string exported = Path.Combine(Path.GetDirectoryName(source)!, manifest.Fp32.File);
        File.WriteAllBytes(exported, bytes);
        File.Delete(weights);
        Refuses(() => library.Import(source, default), "Damaged weights were imported.");
        Check(!File.Exists(weights), "Damaged weights were kept.");
        library.Remove("xbox-91");
        Check(library.For("xbox-91") is null, "The detector was not removed.");

        static void Refuses(Action action, string message)
        {
            try { action(); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException) { return; }
            throw new Exception(message);
        }
    }

    private static void KnownModel()
    {
        using var folder = new Scratch();
        var library = new VisionObjectLibrary(folder.Path);
        var manifest = library.Import(folder.Export(Grid()), default);
        var plan = new VisionObjectPlan(library.Root, manifest, VisionExecutionProvider.Cpu, 1);
        using (var model = plan.Open(null).Model) CheckGrid(model, manifest);
        var timing = VisionObjectBenchmark.Measure(library, manifest, VisionExecutionProvider.Cpu, [Picture(1280, 720)], 20, default);
        Check(timing.Hash == manifest.Fp32!.Sha256 && timing.Count == 20 && timing.MedianMs > 0 && timing.P95Ms >= timing.MedianMs, "The benchmark is incomplete.");
        library.SaveResults(new(VisionExecutionProvider.Cpu, RtmoReport.DeviceKey(VisionExecutionProvider.Cpu), DateTimeOffset.UtcNow, "Test", [timing]));
        Check(library.Result(VisionExecutionProvider.Cpu, manifest) is not null && library.Result(VisionExecutionProvider.Cuda, manifest) is null, "Benchmark results crossed providers.");
    }

    // A 1280 x 720 picture becomes 64 x 36, so one 8 px model cell covers 160 x 160 px.
    private static void CheckGrid(IVisionObjectModel model, VisionObjectManifest manifest)
    {
        var input = manifest.Input!;
        var picture = Picture(1280, 720, (320, 160, 160, 160, 0, 0, 255), (960, 320, 160, 160, 255, 0, 0));
        using var frame = new CapturedVisionFrame(picture.Pixels, 1280, 720, 1, 1, 1, static () => { });
        var fit = VisionLetterbox.Fit(1280, 720, Whole, input.Width, input.Height);
        var pixels = new byte[input.Width * input.Height * 4];
        VisionPoseWorker.CopyThumbnail(frame, Whole, fit.ContentWidth, fit.ContentHeight, pixels);
        var objects = model.Detect([new(pixels, fit)], default);
        Check(objects.Length == 2, $"Expected two objects, got {objects.Length}.");
        var ball = objects.Single(o => o.Label == "ball");
        var rim = objects.Single(o => o.Label == "rim");
        Check(ball.ClassId == 0 && ball.Confidence > .99 && Near(ball.Bounds.Left, .25) && Near(ball.Bounds.Top, 160 / 720d) &&
            Near(ball.Bounds.Width, .125) && Near(ball.Bounds.Height, 160 / 720d), "The ball is in the wrong place or color order.");
        Check(rim.ClassId == 1 && Near(rim.Bounds.Left, .75) && Near(rim.Bounds.Top, 320 / 720d), "The rim is in the wrong place.");
        Array.Clear(pixels);
        Check(model.Detect([new(pixels, fit)], default).IsEmpty, "An empty picture produced an object.");
    }

    private static void FanOut()
    {
        using var folder = new Scratch();
        var library = new VisionObjectLibrary(folder.Path);
        var manifest = library.Import(folder.Export(Grid()), default);
        PoseGame[] addons = [Addon("dribble", 91), Addon("lockdown", 91), Addon("pilot", 91)];
        library.SaveModes(library.Modes().With("", "auto"));
        var fake = new FakeModel();
        int opened = 0;
        using var host = new VisionObjectHost((plan, previous) => { opened++; return new(plan.Manifest, _ => (fake, null), previous); })
        { Policy = new(library, addons.Select(a => new VisionObjectSubscriber(a, "ball")), VisionExecutionProvider.Cpu) };
        string?[] running = [.. addons.Select(a => a.PluginId)];
        host.Update(running);
        Ready(() => host.Telemetry.State);
        int warm = fake.Calls;
        long at = Now;
        using (var frame = Frame(at, 7)) host.Offer(frame, aligned: true);
        Until(() => host.Latest is not null, "No result.");
        var reads = addons.Select(a => host.Read(a.PluginId, at, 1)).ToArray();
        Check(opened == 1 && fake.Calls == warm + 1, $"Three add-ons ran {fake.Calls - warm} inferences.");
        Check(reads.All(r => r.Drives && ReferenceEquals(r.Detections, reads[0].Detections)), "Add-ons did not share one result.");
        Check(reads[0].Detections is { FrameSequence: 7, SourceGeneration: 1, ModelId: "grid@1" } first && first.CaptureTicks == at && first.CompletedTicks >= at, "The result lost its source.");
        Check(host.Telemetry is { Consumers: 3, Admitted: 1, Completed: 1, Inference.Count: 1 }, "Telemetry is wrong.");
        // Two pose samples near one detection receive the same evidence, not two detections.
        var later = host.Read("dribble", at + 20 * Ms, 1);
        Check(later.Detections!.FrameSequence == reads[0].Detections!.FrameSequence && fake.Calls == warm + 1, "One box became two detections.");
        host.Update(["dribble"]);
        Check(opened == 1 && host.Telemetry.Consumers == 1, "A stopped add-on reloaded the model.");
        host.Update([]);
        Check(host.Telemetry.State == VisionObjectState.Off, "The model stayed active without an add-on.");
        Until(() => fake.Disposed == 1, "The unused model was not released.");
    }

    private static void Unavailable()
    {
        Check(default(VisionObjectRead) is { State: VisionObjectState.Off, Observed: false, Drives: false }, "The default read is not off.");
        using var folder = new Scratch();
        var library = new VisionObjectLibrary(folder.Path);
        var addon = Addon("dribble", 91);
        library.SaveModes(library.Modes().With("", "auto"));
        using (var host = new VisionObjectHost { Policy = new(library, [new(addon, "ball")], VisionExecutionProvider.Cpu) })
        {
            host.Update(["dribble"]);
            Check(host.Read("dribble", Now, 1) is { State: VisionObjectState.Missing, Observed: false, Drives: false }, "A missing model is not reported.");
            Check(host.Read("unknown", Now, 1).State == VisionObjectState.Off, "An unknown add-on can read the detector.");
        }
        // Finding nothing is an observation. An unfinished frame is not.
        var fake = new FakeModel { Objects = [] };
        using var worker = Worker(fake);
        long at = Now;
        Check(worker.Read(at, 1).State == VisionObjectState.Late, "A frame without a result was not late.");
        using (var frame = Frame(at, 1)) worker.Offer(frame, true);
        Until(() => worker.Latest is not null, "No result.");
        var (state, found) = worker.Read(at, 1);
        var read = new VisionObjectRead(state, VisionObjectMode.Auto, found);
        Check(read is { Observed: true, Drives: true } && read.Detections!.Objects.IsEmpty, "An empty result was treated as unavailable.");
        Check(!(read with { Mode = VisionObjectMode.Compare }).Drives, "A comparison can drive an action.");
    }

    private static void Stale()
    {
        long clock = 1_000_000 * Ms;
        var fake = new FakeModel();
        using var worker = Worker(fake, clock: () => Volatile.Read(ref clock));
        long at = clock;
        void Send(long ticks, long sequence, long source = 1)
        {
            using var frame = Frame(ticks, sequence, source);
            worker.Offer(frame, true);
        }
        Send(at, 1);
        Until(() => worker.Latest?.FrameSequence == 1, "No first result.");
        Check(worker.Read(at + 30 * Ms, 1).State == VisionObjectState.Current && worker.Read(at + 60 * Ms, 1).State == VisionObjectState.Late, "The time limit between frames is wrong.");
        Check(worker.Read(at, 2).State == VisionObjectState.Late, "Another source received this result.");
        Send(at, 2);
        Send(at - 5 * Ms, 3);
        Check(worker.Telemetry(1).OutOfOrder == 2 && worker.Telemetry(1).Admitted == 1, "A repeated or older frame was admitted.");
        Volatile.Write(ref clock, at + 151 * Ms);
        Check(worker.Read(at, 1).State == VisionObjectState.Late, "An old result stayed usable.");

        // The source changes while the model works.
        at = clock;
        fake.Gate.Reset();
        int calls = fake.Calls;
        Send(at, 4);
        Until(() => fake.Calls == calls + 1, "The model did not start.");
        Send(at + 40 * Ms, 5, source: 2);
        fake.Gate.Set();
        Until(() => worker.Latest?.FrameSequence == 5, "The new source has no result.");
        Check(worker.Telemetry(1).StaleDrops == 1 && worker.Read(at, 1).State == VisionObjectState.Late, "A result crossed a source change.");

        // The result finishes too late.
        fake.Gate.Reset();
        calls = fake.Calls;
        Send(at + 80 * Ms, 6, source: 2);
        Until(() => fake.Calls == calls + 1, "The model did not start.");
        Volatile.Write(ref clock, at + 400 * Ms);
        fake.Gate.Set();
        Until(() => worker.Telemetry(1).StaleDrops == 2, "A late result was not counted.");
        Check(worker.Latest?.FrameSequence == 5, "A late result was published.");
    }

    private static void Stall()
    {
        var fake = new FakeModel();
        using var worker = Worker(fake);
        fake.Gate.Reset();
        int warm = fake.Calls;
        long at = Now;
        int releases = 0;
        var slowest = 0d;
        for (int i = 0; i < 40; i++)
        {
            long start = Stopwatch.GetTimestamp();
            // Each picture has its own color. A reused buffer would change what the model reads.
            using (var frame = Frame(at + i * 10 * Ms, i, shade: (byte)(10 + i), release: () => releases++)) worker.Offer(frame, true);
            slowest = Math.Max(slowest, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (i == 0) Until(() => fake.Calls == warm + 1, "The model did not start.");
        }
        Check(releases == 40, "A capture frame was not returned exactly once.");
        Check(slowest < 100, $"A stalled model held the capture thread for {slowest:0} ms.");
        Check(worker.Telemetry(1).QueueDrops == 38 && worker.Outstanding == 2, "More than one frame waited.");
        Check(fake.Shade() == 10, "The running picture was overwritten.");
        fake.Gate.Set();
        Until(() => fake.Calls == warm + 2 && worker.Outstanding == 0, "The newest frame did not run.");
        Check(fake.Shades[^1] == 49, "An older frame ran instead of the newest.");
        Check(worker.Telemetry(1) is { Admitted: 40, Completed: 2 }, "The counts do not match the work.");
    }

    private static void Temporal()
    {
        var manifest = Grid() with { Input = Grid().Input! with { Frames = 3, SpacingMs = 33, ToleranceMs = 8 }, MaximumAgeMs = 500 };
        var fake = new FakeModel();
        using var worker = Worker(fake, manifest);
        int warm = fake.Calls;
        long at = Now;
        void Send(double ms, byte shade, long source = 1)
        {
            using var frame = Frame(at + (long)(ms * Ms), (long)ms, source, shade);
            worker.Offer(frame, true);
        }
        Send(0, 20); Send(33, 21);
        Check(worker.Telemetry(1) is { Admitted: 0, HistoryGaps: 2 }, "A model ran without its earlier frames.");
        Send(66, 22);
        Until(() => fake.Calls == warm + 1, "Three frames did not run.");
        Check(fake.Order.SequenceEqual(new byte[] { 20, 21, 22 }), "Frames are not oldest to newest.");
        // Capture skips a frame. Repeating one would describe motion that did not happen.
        Send(150, 23);
        Check(worker.Telemetry(1).HistoryGaps == 3, "A gap was filled with the wrong frame.");
        Send(183, 24); Send(216, 25);
        Until(() => fake.Calls == warm + 2, "History did not recover after a gap.");
        Check(fake.Order.SequenceEqual(new byte[] { 23, 24, 25 }), "History has the wrong frames after a gap.");
        // A camera cut and a new source both start again.
        Send(249, 220);
        Check(worker.Telemetry(1).HistoryGaps == 5, "Frames before a camera cut were used.");
        Send(282, 220); Send(315, 220);
        Until(() => fake.Calls == warm + 3, "History did not recover after a cut.");
        Send(348, 220, source: 2);
        Check(worker.Telemetry(1).HistoryGaps == 7, "Frames from another source were used.");
        Until(() => worker.Outstanding == 1, "History kept buffers from the old source.");
    }

    private static void ModeSwitch()
    {
        using var folder = new Scratch();
        var library = new VisionObjectLibrary(folder.Path);
        library.Import(folder.Export(Grid()), default);
        var addon = Addon("dribble", 91);
        VisionObjectPolicy Policy(string mode)
        {
            library.SaveModes(library.Modes().With(addon.PluginKey, mode));
            return new(library, [new(addon, "ball")], VisionExecutionProvider.Cpu);
        }
        var fake = new FakeModel();
        int opened = 0;
        using var host = new VisionObjectHost((plan, previous) => { opened++; return new(plan.Manifest, _ => (fake, null), previous); });
        host.Policy = Policy("heuristics");
        host.Update(["dribble"]);
        Check(opened == 0 && host.Read("dribble", Now, 1).State == VisionObjectState.Off, "Heuristics only loaded a model.");
        host.Policy = Policy("compare");
        host.Update(["dribble"]);
        Ready(() => host.Telemetry.State);
        long at = Now;
        using (var frame = Frame(at, 1)) host.Offer(frame, true);
        Until(() => host.Latest is not null, "No comparison result.");
        Check(host.Read("dribble", at, 1) is { Observed: true, Drives: false, Mode: VisionObjectMode.Compare }, "A comparison result is missing or can drive.");
        host.Policy = Policy("auto");
        Check(host.Read("dribble", at, 1).Drives && opened == 1, "Auto did not use the loaded model immediately.");
        // Roll back while the model is working. The next read is already off.
        fake.Gate.Reset();
        int calls = fake.Calls;
        using (var frame = Frame(at + 40 * Ms, 2)) host.Offer(frame, true);
        Until(() => fake.Calls == calls + 1, "The model did not start.");
        host.Policy = Policy("heuristics");
        Check(host.Read("dribble", at, 1).State == VisionObjectState.Off, "Rollback waited for the model.");
        long start = Stopwatch.GetTimestamp();
        host.Update(["dribble"]);
        Check(Stopwatch.GetElapsedTime(start).TotalMilliseconds < 100, "Rollback held the capture thread.");
        fake.Gate.Set();
        Until(() => fake.Disposed == 1, "Rollback did not release the model.");
        Check(host.Read("dribble", at + 40 * Ms, 1).State == VisionObjectState.Off, "A late result arrived after rollback.");
    }

    private static void Failure()
    {
        var broken = new FakeModel { Provider = "CUDAExecutionProvider" };
        var spare = new FakeModel();
        List<string?> reasons = [];
        using (var worker = new VisionObjectWorker(Grid(), failure => { reasons.Add(failure); return failure is null ? (broken, null) : (spare, failure); }))
        {
            Ready(() => worker.State);
            broken.Error = new InvalidOperationException("device removed");
            long at = Now;
            using (var frame = Frame(at, 1)) worker.Offer(frame, true);
            Until(() => reasons.Count == 2 && worker.State == VisionObjectState.Current && worker.Telemetry(1).Provider == "CPUExecutionProvider", "The CPU did not take over.");
            Check(broken.Disposed == 1 && reasons[1]!.Contains("device removed", StringComparison.Ordinal) && worker.Telemetry(1).Reason == reasons[1], "The CUDA failure is not reported.");
            spare.Error = new InvalidOperationException("broken model");
            using (var frame = Frame(Now, 2)) worker.Offer(frame, true);
            Until(() => worker.State == VisionObjectState.Failed, "A broken model stayed active.");
            Check(spare.Disposed == 1 && worker.Outstanding == 0 && worker.Read(at, 1) == (VisionObjectState.Failed, null) && worker.Latest is null, "A broken model left results or buffers.");
            using (var frame = Frame(Now, 3)) Check(!worker.Offer(frame, true), "A broken model accepted a frame.");
        }
        using var unavailable = new VisionObjectWorker(Grid(), _ => throw new InvalidOperationException("no provider"));
        Until(() => unavailable.State == VisionObjectState.Failed, "A model that cannot load did not fail.");
        Check(unavailable.Telemetry(1).Reason == "no provider", "The load failure has no reason.");
    }

    private static void Shutdown()
    {
        var fake = new FakeModel();
        var worker = Worker(fake);
        fake.Gate.Reset();
        int calls = fake.Calls;
        long at = Now;
        using (var frame = Frame(at, 1)) worker.Offer(frame, true);
        Until(() => fake.Calls == calls + 1, "The model did not start.");
        using (var frame = Frame(at + 40 * Ms, 2)) worker.Offer(frame, true);
        long start = Stopwatch.GetTimestamp();
        worker.Dispose();
        worker.Dispose();
        Check(Stopwatch.GetElapsedTime(start).TotalSeconds < 5, "Shutdown did not cancel the model.");
        Check(worker.Outstanding == 0 && fake.Disposed == 1 && worker.Latest is null, "Shutdown left buffers, results or the model.");
        using (var frame = Frame(at + 80 * Ms, 3)) Check(!worker.Offer(frame, true), "A stopped worker accepted a frame.");
        // Stop while the model is still loading.
        using var hold = new ManualResetEventSlim();
        var loading = new FakeModel();
        var early = new VisionObjectWorker(Grid(), _ => { hold.Wait(); return (loading, null); });
        var stopping = Task.Run(early.Dispose);
        hold.Set();
        Check(stopping.Wait(TimeSpan.FromSeconds(5)) && loading.Disposed == 1, "A model that finished loading during shutdown was not released.");
    }

    private sealed class FakeModel : IVisionObjectModel
    {
        internal readonly ManualResetEventSlim Gate = new(true);
        internal readonly ConcurrentQueue<byte> Seen = [];
        internal byte[] Shades => [.. Seen];
        internal volatile byte[] Order = [];
        internal ImmutableArray<VisionObject> Objects = [new(0, "ball", .9, new(.4, .4, .02, .03))];
        internal volatile Exception? Error;
        internal volatile int Calls, Disposed;
        internal string Provider = "CPUExecutionProvider";
        private volatile byte[]? _current;
        public string ExecutionProvider => Provider;
        internal byte Shade() => _current![0];

        public ImmutableArray<VisionObject> Detect(IReadOnlyList<VisionObjectImage> frames, CancellationToken stop)
        {
            _current = frames[^1].Pixels;
            Order = [.. frames.Select(f => f.Pixels[0])];
            Interlocked.Increment(ref Calls);
            Gate.Wait(stop);
            if (Error is { } error) throw error;
            Seen.Enqueue(frames[^1].Pixels[0]);
            return Objects;
        }
        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    private static VisionObjectWorker Worker(FakeModel fake, VisionObjectManifest? manifest = null, Func<long>? clock = null)
    {
        var worker = new VisionObjectWorker(manifest ?? Grid() with { MaximumAgeMs = clock is null ? 500 : 150 }, _ => (fake, null), clock: clock);
        Ready(() => worker.State);
        return worker;
    }

    // The repository holds no model packages. These tiny test graphs use a neutral extension.
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", Path.ChangeExtension(name, ".bin"));

    private static VisionObjectManifest Grid()
    {
        VisionObjectWeights Weights(string name)
        {
            var bytes = File.ReadAllBytes(Fixture(name));
            return new(name, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }
        return new()
        {
            Kind = "object-detector", Id = "grid", Version = "1", License = "0BSD", XboxTitleId = 91, Classes = ["ball", "rim"],
            Input = new(64, 64), Output = new("yolo", .5), Fp16 = Weights("object-grid-fp16.onnx"), Fp32 = Weights("object-grid-fp32.onnx")
        };
    }

    private static PoseGame Addon(string id, uint title) => PoseGame.From(new() { GameId = id, XboxTitleId = title, Name = id }, false);
    private static long Now => Stopwatch.GetTimestamp();
    private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;

    private static CapturedCropFrame Picture(int width, int height, params (int X, int Y, int W, int H, byte B, byte G, byte R)[] boxes)
    {
        var pixels = new byte[width * height * 4];
        foreach (var box in boxes)
            for (int y = box.Y; y < box.Y + box.H; y++)
                for (int x = box.X; x < box.X + box.W; x++)
                    (pixels[(y * width + x) * 4], pixels[(y * width + x) * 4 + 1], pixels[(y * width + x) * 4 + 2]) = (box.B, box.G, box.R);
        return new(pixels, width, height, width * 4, 0);
    }

    private static CapturedVisionFrame Frame(long ticks, long sequence, long source = 1, byte shade = 0, Action? release = null)
    {
        var pixels = new byte[128 * 72 * 4];
        Array.Fill(pixels, shade);
        return new(pixels, 128, 72, ticks, sequence, source, release ?? (static () => { }));
    }

    private static void Ready(Func<VisionObjectState> state) => Until(() => state() == VisionObjectState.Current, "The model did not become ready.");
    private static void Until(Func<bool> done, string message)
    {
        if (!SpinWait.SpinUntil(done, TimeSpan.FromSeconds(10))) throw new InvalidOperationException(message);
    }
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class Scratch : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("object-checks-");
        internal string Path => System.IO.Path.Combine(_root.FullName, "library");
        internal string Export(VisionObjectManifest manifest)
        {
            string folder = System.IO.Path.Combine(_root.FullName, "export");
            Directory.CreateDirectory(folder);
            foreach (string name in new[] { manifest.Fp16!.File, manifest.Fp32!.File })
                File.Copy(Fixture(name), System.IO.Path.Combine(folder, name), true);
            string path = System.IO.Path.Combine(folder, "manifest.json");
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(manifest, VisionObjectManifest.Json));
            return path;
        }
        public void Dispose() => _root.Delete(true);
    }
}
