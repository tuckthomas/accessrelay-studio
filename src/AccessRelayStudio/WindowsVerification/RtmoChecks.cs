using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;

internal static class RtmoChecks
{
    // No camera, service, game, downloads, preference writes or library imports. Measure all runners
    // on the same synthetic negative control. Zero false positives here says nothing about recall.
    internal static void CatalogBenchmark(string studio, string pluginModels)
    {
        using var process = Process.GetCurrentProcess();
        process.PriorityClass = ProcessPriorityClass.BelowNormal;
        System.Runtime.InteropServices.NativeLibrary.Load(Path.GetFullPath(Path.Combine(studio, "onnxruntime.dll")));
        const VisionExecutionProvider provider = VisionExecutionProvider.Cpu;
        const int width = 320, height = 192, stride = width * 4, warmup = 10, count = 25;
        var pixels = new byte[stride * height];
        var region = new VisionCrop(0, 0, 1, 1);
        var library = new RtmoLibrary(Path.Combine(studio, "InstalledPacks"));
        void Measure(string model, string hash, string preprocessing, Func<bool> detected)
        {
            var times = new double[count];
            for (int i = 0; i < warmup; i++) detected();
            var cpu = process.TotalProcessorTime;
            int falsePositives = 0;
            for (int i = 0; i < count; i++)
            {
                long start = Stopwatch.GetTimestamp();
                if (detected()) falsePositives++;
                times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            process.Refresh();
            double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            Array.Sort(times);
            double Percentile(double p) => times[(int)Math.Ceiling(p * count) - 1];
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                model, hash, provider = provider.ToString(), hardware = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
                runtime = typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly.GetName().Version?.ToString(),
                measuredUtc = DateTimeOffset.UtcNow, width, height, preprocessing, warmup, count, falsePositives,
                errorRate = falsePositives / (double)count, medianMs = Percentile(.5), p95Ms = Percentile(.95),
                p99Ms = Percentile(.99), cpuMs, peakWorkingSet = process.PeakWorkingSet64,
                droppedFrames = 0, workload = "isolatedInference", source = "syntheticBlankBgraV1"
            }));
        }
        foreach (var model in RtmoModel.All.Where(library.Present))
        {
            using var body = new VisionAnalysisModels(VisionSharedModels.BodyPose, provider,
                poseOnly: true, rtmo: new(library, model));
            Measure(model.Id, model.Hash, $"BGRA aspect-preserving resize, pad {model.Size}",
                () => body.DetectPeople(pixels, width, height, stride).Length != 0);
        }
        var pack = GamePackDefinition.Discover(Path.Combine(pluginModels, "..", "pack.json"), null).Manifest;
        string Hash(string name) => pack.Assets.Single(a => a.Path == "capture-models/" + name + ".onnx").Sha256;
        var models = new VisionCaptureModelSet("test", RtmoModel.Tiny.Hash, Hash("text-det"), Hash("text-rec"), Hash("hand"));
        using var capture = new VisionAnalysisModels(models, provider, pluginModels, rtmo: new(library, RtmoModel.Tiny));
        Check(capture.HasHandModel, "Missing hand model.");
        // The hand network always returns landmark coordinates. Use the overlay's confidence floor.
        Measure("hand", models.HandSha256!, "RGB full patch, 224, unit scale, confidence >= 0.25",
            () => capture.DetectHandFromPatch(pixels, width, height, stride, region, region, "left", default) is { Score: >= .25 });
        Measure("text", models.TextDetectorSha256 + "/" + models.TextRecognizerSha256, "BGRA normalized, detect then recognize regions",
            () => capture.ReadText(pixels, width, height, stride).Length != 0);
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Verify()
    {
        var models = RtmoModel.All;
        var samples = models.Select((m, i) => new RtmoTiming(m.Id, m.Hash, 40, 10, 15 + 15 * i, 12, 0)).ToArray();
        var match = PoseGame.From(new() { GameId = "alpha", XboxTitleId = 91 }, true);
        var companion = PoseGame.From(new() { GameId = "beta", XboxTitleId = 91 }, false);
        var another = PoseGame.From(new() { GameId = "third", XboxTitleId = 92, TrainingAdapter = "test" }, false);
        Check(match.Key == companion.Key && match.Key != another.Key, "Group by title.");
        Check(match.IntervalMs == 30 && companion.IntervalMs == 80 && another.IntervalMs == 40, "Wrong interval.");
        string Pick(int budget) => RtmoPolicy.Rank("auto", budget, samples, models)[0].Id;
        Check(Pick(14) == "rtmo-t" && Pick(30) == "rtmo-s" && Pick(45) == "rtmo-m" && Pick(80) == "rtmo-l", "Wrong timing policy.");
        Check(RtmoPolicy.Rank("rtmo-l", 10, [], models)[0] == models[3], "Respect explicit choices.");
        Check(RtmoPolicy.Rank("auto", 80, samples, models[..3])[0] == models[2], "Skip missing weights.");
        Check(RtmoPolicy.Rank("auto", 80, [samples[3] with { Hash = "stale" }], models)[0] == models[0], "Refuse stale results.");
        Check(RtmoPolicy.Rank("auto", 80, [], models)[0] == models[0], "Use the base dependency until measured.");
        using var frame = new CapturedVisionFrame(new byte[640 * 360 * 4], 640, 360, 0, 1, 1, static () => { });
        var image = new byte[640 * 640 * 4];
        Check(VisionPoseWorker.Prepare(frame, new(0, 0, 1, 1), image, 640) == (640, 360), "640 input truncated.");
        Check(VisionPoseWorker.Prepare(frame, new(0, 0, 1, 1), image) == (416, 234), "416 input changed.");
        var temp = Directory.CreateTempSubdirectory("pose-checks-");
        try
        {
            var library = new RtmoLibrary(temp.FullName);
            var prefs = library.Preferences().With("", "rtmo-m").With(match.Key, "auto");
            library.SavePreferences(prefs);
            var loaded = library.Preferences();
            Check(loaded.Choice(companion.Key) == "auto" && loaded.Choice(another.Key) == "rtmo-m", "Override leaked.");
            Check(loaded.With(match.Key, "inherit").Choice(match.Key) == "rtmo-m", "Reset did not inherit.");
            try { loaded.With("", "../pose"); throw new Exception("Unknown model accepted."); }
            catch (InvalidDataException) { }
            var report = new RtmoReport(VisionExecutionProvider.Cpu, RtmoReport.DeviceKey(VisionExecutionProvider.Cpu),
                DateTimeOffset.UtcNow, "Test", samples);
            library.SaveResults(report);
            Check(library.Results(report.Provider)?.Samples.Length == 4 && library.Results(VisionExecutionProvider.Cuda) == null, "Provider isolation.");
            // Only the availability probe runs here. Live() uses verified CUDA files.
            foreach (var m in models.Skip(1))
            {
                var path = library.PathFor(m);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var placeholder = File.Create(path);
                placeholder.SetLength(m.Bytes);
            }
            var shot = PoseGame.From(new() { GameId = "shot", XboxTitleId = 91, TrainingAdapter = "test" }, false);
            var local = loaded.With(shot.Key, "rtmo-m").With(shot.PluginKey, "auto");
            library.SavePreferences(local);
            var saved = library.Preferences();
            Check(saved.Choice(shot) == "auto" && saved.Choice(companion) == "rtmo-m" &&
                saved.Choice(another) == "rtmo-m", "Add-on override leaked.");
            var policy = new RtmoPolicy(library, [shot, companion, another], report.Provider);
            var pair = policy.Routes(shot.PluginId, companion.PluginId, true);
            Check(pair.Primary?.Candidates[0] == models[1] && pair.Movement?.Candidates[0] == models[2],
                "The shot model replaced the movement model.");
            Check(policy.Routes(shot.PluginId, companion.PluginId, false) == (pair.Movement, null),
                "Disabled detection took over movement.");
            Check(policy.Routes(shot.PluginId, null, true) == (pair.Primary, null), "Standalone shot lost its model.");
            Check(policy.Routes(shot.PluginId, another.PluginId, true) == (policy.For(another.PluginId), null),
                "Unexpected cross-title pairing.");
            var cleared = saved.With(shot.PluginKey, "inherit");
            Check(!cleared.Overrides.ContainsKey(shot.PluginKey) && cleared.Choice(shot) == "rtmo-m",
                "Reset did not restore the game setting.");
            library.SavePreferences(cleared.With(shot.Key, "rtmo-s"));
            var shared = new RtmoPolicy(library, [shot, companion], report.Provider).Routes(shot.PluginId, companion.PluginId, true);
            Check(shared.Primary?.Candidates[0] == models[1] && shared.Movement == null, "Identical models loaded twice.");
            foreach (var m in models.Skip(1)) File.Delete(library.PathFor(m));
            library.SaveResults(report with { Device = "wrong-device" });
            Check(library.Results(report.Provider) is null, "Hardware change was ignored.");
            using var bad = new MemoryStream();
            using (var archive = new System.IO.Compression.ZipArchive(bad, System.IO.Compression.ZipArchiveMode.Create, true))
                archive.CreateEntry("end2end.onnx");
            bad.Position = 0;
            try { library.Import(models[3], bad, default); throw new Exception("Invalid weights accepted."); }
            catch (InvalidDataException) { }
            Check(!library.Present(models[3]), "Invalid weights were published.");
        }
        finally { temp.Delete(true); }
        Console.WriteLine("PASS title grouping, selection, overrides, hardware isolation, sizes, corrupt archive.");
    }

    internal static void Live(string studio)
    {
        System.Runtime.InteropServices.NativeLibrary.Load(Path.GetFullPath(Path.Combine(studio, "onnxruntime.dll")));
        VisionModel.RegisterCudaDllDirectories(Path.Combine(studio, "CudaRuntime"));
        var library = new RtmoLibrary(Path.Combine(studio, "InstalledPacks"));
        var game = new PoseGame("test", "xbox-1", "Example", 80);
        var plans = RtmoModel.All.Select(m => new RtmoPlan(library, game, false, [m])).ToArray();
        string basePath = Path.GetDirectoryName(library.PathFor(RtmoModel.Tiny))!;
        using var worker = new VisionPoseWorker(VisionSharedModels.BodyPose, VisionExecutionProvider.Cuda, basePath, plan: plans[0]);
        void WaitFor(string expected)
        {
            if (!SpinWait.SpinUntil(() => worker.Failed || worker.Ready, TimeSpan.FromSeconds(60)) ||
                worker.Failed || worker.ModelId != expected)
                throw new InvalidDataException($"Expected {expected}, got {worker.ModelId}. {worker.FailureReason}");
            Console.WriteLine($"PASS {expected} active.");
        }
        foreach (var plan in plans)
        {
            worker.Select(plan);
            WaitFor(plan.Candidates[0].Id);
        }
        worker.Select(plans[0], plans[2]);
        WaitFor("rtmo-t");
        Check(SpinWait.SpinUntil(() => worker.MovementModelId == "rtmo-m", TimeSpan.FromSeconds(60)),
            "The independent movement model was not loaded.");
        worker.Select(plans[2]);
        Check(worker.ModelId == "rtmo-m" && worker.MovementModelId is null, "Movement should stay warm.");
        worker.Select(plans[0], plans[2]);
        Check(worker.MovementModelId == "rtmo-m", "Re-enabling shot detection reloaded movement.");
        WaitFor("rtmo-t");
        worker.Select(plans[0]);
        Check(worker.ModelId == "rtmo-t" && worker.MovementModelId is null, "Stopping movement interrupted the shot model.");
        Console.WriteLine("PASS independent shot and movement models on CUDA.");
        // A missing optional model must recover to the package's tiny dependency.
        var missing = new RtmoLibrary(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        worker.Select(new(missing, game, true, [RtmoModel.All[3], RtmoModel.Tiny]));
        WaitFor("rtmo-t");
    }

    internal static void Benchmark(string studio, string archives, string raw, string backend)
    {
        var provider = backend switch
        {
            "cuda" => VisionExecutionProvider.Cuda,
            "cpu" => VisionExecutionProvider.Cpu,
            _ => throw new ArgumentException("Choose cpu or cuda.")
        };
        // Windows also ships a different ORT in System32. Bind the selected Studio build.
        System.Runtime.InteropServices.NativeLibrary.Load(Path.GetFullPath(Path.Combine(studio, "onnxruntime.dll")));
        if (provider == VisionExecutionProvider.Cuda)
            VisionModel.RegisterCudaDllDirectories(Path.Combine(studio, "CudaRuntime"));
        var library = new RtmoLibrary(Path.Combine(studio, "InstalledPacks"));
        const int stride = 1280 * 4, height = 720, bytes = height * stride;
        using var input = File.OpenRead(raw);
        if (input.Length % bytes != 0 || input.Length / bytes is < 1 or > 120)
            throw new InvalidDataException("Supply 1 to 120 frames of 1280x720 BGRA.");
        var frames = new List<CapturedCropFrame>();
        while (input.Position < input.Length)
        {
            var frame = new byte[bytes];
            input.ReadExactly(frame);
            frames.Add(new(frame, 1280, height, stride, 0));
        }
        var samples = new List<RtmoTiming>();
        foreach (var model in RtmoModel.All)
        {
            if (!SharedPoseStore.Verified(library.Root, model.Asset))
            {
                using var archive = File.OpenRead(Path.Combine(archives, model.Archive));
                library.Import(model, archive, default);
            }
            Console.WriteLine($"Testing {model.Id} on {provider}...");
            var timing = RtmoBenchmark.Measure(library, model, provider, frames, Math.Max(60, 3 * frames.Count), default);
            Console.WriteLine(JsonSerializer.Serialize(timing));
            samples.Add(timing);
        }
        var report = new RtmoReport(provider, RtmoReport.DeviceKey(provider), DateTimeOffset.UtcNow,
            $"Replay of {frames.Count} frames", samples.ToArray());
        library.SaveResults(report);
        if (library.Results(provider)?.Samples.Length != 4) throw new InvalidDataException("Benchmark round trip failed.");
        Console.WriteLine($"PASS {report.Device}");
    }
}
