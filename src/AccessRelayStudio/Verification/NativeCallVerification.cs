using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AccessRelayStudio.Core;

// Offline only. The caller supplies a trusted package, a synthetic profile and a
// private evidence directory. No capture source, inference runtime or output owner.
internal static class NativeCallVerification
{
    private const int Width = 320, Height = 180, Stride = Width * 4;
    private const int FramesPerSecond = 60, Warmup = 120, Frames = 1200;
    private static readonly string[] Operations = ["observe", "analyze", "prepareTrack", "searchRegion", "track"];

    internal static void Run(string manifest, string syntheticProfile, string evidence)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Requires a Windows native extension.");
        if (!BenchmarkTrace.Enabled)
            throw new InvalidOperationException("Set ACCESSRELAY_BENCHMARK_TRACE to a new absolute file in a private folder.");
        string root = Directory.CreateDirectory(Path.GetFullPath(evidence)).FullName;
        string isolated = Path.Combine(root, "fixture");
        string output = Path.Combine(root, "native-calls.json");
        Check(!Directory.Exists(isolated) && !File.Exists(output), "Use a fresh evidence folder.");
        using var input = File.OpenRead(syntheticProfile);
        Check(input.Length is > 0 and <= 65536, "Invalid synthetic input length.");
        using var doc = JsonDocument.Parse(input);
        var source = doc.RootElement;
        Check(source.GetProperty("synthetic").GetBoolean(), "Only synthetic verification profiles are allowed.");
        var label = source.GetProperty("label").GetString();
        if (string.IsNullOrWhiteSpace(label)) throw new InvalidDataException("A synthetic label is required.");
        var raw = source.GetProperty("profile");
        var previousRoot = AppContext.GetData(StudioDataPaths.RootKey);
        AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool previousSwitch);
        try
        {
            AppContext.SetData(StudioDataPaths.RootKey, isolated);
            AppContext.SetSwitch("AccessRelayStudio.Experimental", true);
            var library = new GamePackLibrary(Path.Combine(isolated, "Packages"));
            var pack = library.Import(Path.GetFullPath(manifest), CancellationToken.None);
            Check(pack.Manifest.Runtime is { Factory: NativeVisionRuntime.Entry, ContractVersion: NativeVisionRuntime.RequiredContract },
                "A compatible native package is required.");
            var runtime = new NativeVisionRuntime(pack);
            IVisionGamePlugin Open(string name)
            {
                string folder = Directory.CreateDirectory(Path.Combine(isolated, name)).FullName;
                return runtime.Create(new(pack.DirectoryPath, folder) { AppDirectory = folder, DataDirectory = folder });
            }
            var plugin = Open("first");
            Check(plugin.Id == pack.Manifest.GameId && plugin.Profiles.Count == 0, "Unexpected runtime identity or profile state.");
            var profile = plugin.SaveProfile(raw, "");
            var other = Open("second");
            Check(other.Profiles.Count == 0, "An independent plugin inherited a profile.");
            var second = other.SaveProfile(raw, "");
            var settings = VisionSettings.Default with {
                ExecutionProvider = VisionExecutionProvider.Cpu,
                PluginAssistance = plugin.EnablePlayerAssistance(VisionSettings.Default)
            };
            ValidateResponses();
            var workload = new Workload(label);
            workload.ValidateSessions(profile, second, settings);
            var results = workload.Measure(profile, settings);
            File.WriteAllBytes(output, JsonSerializer.SerializeToUtf8Bytes(new {
                synthetic = true, contract = NativeVisionRuntime.RequiredContract,
                clockHz = Stopwatch.Frequency, simulatedFramesPerSecond = FramesPerSecond,
                width = Width, height = Height, warmup = Warmup, framesPerWorkload = Frames,
                pixelsBorrowed = true, modelsSimulated = true, results
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
            Console.WriteLine($"PASS native JSON bridge, isolated handles, cancellation, malformed replies and {Frames} frames per workload.");
        }
        finally
        {
            AppContext.SetData(StudioDataPaths.RootKey, previousRoot);
            AppContext.SetSwitch("AccessRelayStudio.Experimental", previousSwitch);
        }
    }

    private static void ValidateResponses()
    {
        const int limit = 64 * 1024 * 1024;
        Check(NativeVisionRuntime.Session.CheckedReplyLength(limit, true, false, 0) == limit, "Wrong native length limit.");
        Check(NativeVisionRuntime.Session.CheckedReplyLength(0, false, true, 1) == 0, "A valid session was rejected.");
        Reject<InvalidDataException>(() => NativeVisionRuntime.Session.CheckedReplyLength(limit + 1, true, false, 0));
        Reject<InvalidDataException>(() => NativeVisionRuntime.Session.CheckedReplyLength(nuint.MaxValue, false, false, 0));
        Reject<InvalidDataException>(() => NativeVisionRuntime.Session.CheckedReplyLength(1, false, false, 0));
        Reject<InvalidDataException>(() => NativeVisionRuntime.Session.CheckedReplyLength(0, false, true, 0));

        var valid = new VisionSignalObservation(5, 100, true, new VisionCrop(0, 0, 1, 1), .5, 1, .01, 25, .9, 2, "Synthetic");
        static JsonElement Encode(VisionSignalObservation value) => JsonSerializer.SerializeToElement(value, NativeVisionRuntime.Json);
        static void Parse(JsonElement json) => NativePredictor.ReadObservation(json, 5, 100);
        Parse(Encode(valid));
        foreach (string name in new[] { "sequence", "captureTimestamp", "acquired", "confidence", "uncertaintyMs", "timeToTargetMs" })
        {
            var node = JsonNode.Parse(Encode(valid).GetRawText())!.AsObject();
            Check(node.Remove(name), "Invalid missing-field fixture.");
            Reject<JsonException>(() => Parse(JsonSerializer.SerializeToElement(node)));
        }
        foreach (var rejected in new[] {
            valid with { Sequence = 4 }, valid with { CaptureTimestamp = 99 }, valid with { Region = null },
            valid with { Progress = double.NaN }, valid with { Target = double.PositiveInfinity },
            valid with { VelocityPerMs = double.NegativeInfinity }, valid with { Confidence = 1.01 },
            valid with { UncertaintyMs = double.NaN }, valid with { TimeToTargetMs = double.NaN },
            valid with { TimeToTargetMs = -1 }, valid with { StrokeDurationMs = double.PositiveInfinity },
            valid with { InvalidateAttempt = true }, valid with { BackupAnchorTimestamp = 101 }
        })
            Reject<InvalidDataException>(() => Parse(Encode(rejected)));
    }

    private sealed class Models(VisionPersonPose[] poses, string label) : IVisionAnalysisModels
    {
        private readonly VisionTextRegion[] _text = [new(label, .95, new(.46, .74, .08, .02))];
        private bool _stopped;
        public string ExecutionProvider => "Synthetic";
        public VisionPersonPose[] DetectPeople(ReadOnlySpan<byte> bgra, int width, int height, int stride, VisionCrop? searchRegion = null) =>
            !_stopped ? poses : throw new OperationCanceledException();
        public VisionTextRegion[] ReadText(ReadOnlySpan<byte> bgra, int width, int height, int stride) =>
            !_stopped ? _text : throw new OperationCanceledException();
        public void RequestStop() => _stopped = true;
        public void Dispose() => RequestStop();
    }

    private sealed class Workload
    {
        private readonly byte[] _pixels = new byte[Stride * Height];
        private readonly VisionSignalContext[] _controls = new VisionSignalContext[Warmup + Frames];
        private readonly VisionPoseSample[] _poses = new VisionPoseSample[Warmup + Frames];
        private readonly VisionPersonPose[] _people;
        private readonly string _label;

        internal Workload(string label)
        {
            _label = label;
            var joints = Enumerable.Repeat(new VisionKeypoint(.5, .5, .9), VisionSharedModels.BodyPoseKeypoints).ToArray();
            joints[15] = joints[16] = new(.5, .7, .9);
            _people = [new(new(.43, .3, .14, .4), .9, joints)];
            long hz = Stopwatch.Frequency;
            // A deterministic press every second. Generate all evidence outside
            // the timed regions and reuse a single zero-filled BGRA surface.
            for (int i = 0; i < _poses.Length; i++)
            {
                int phase = i % FramesPerSecond;
                long now = 5 * hz + i * hz / FramesPerSecond;
                bool held = phase is >= 8 and < 40;
                long press = held ? 5 * hz + (i - phase + 8) * hz / FramesPerSecond : 0;
                long token = held ? 1 + i / FramesPerSecond : 0;
                _poses[i] = new(1, token, now, _people, 1, "Synthetic");
                VisionTriggerSample? trigger = null;
                if (held)
                {
                    var history = new VisionMovementSample[16];
                    for (int p = 0; p < history.Length; p++) history[p] = new(press - (15 - p) * hz / 250, 0, 0, 0, 0);
                    trigger = new VisionTriggerSample(press, 0, 0, 0, 0) { MovementHistory = history };
                }
                _controls[i] = new VisionSignalContext(new ControllerState(), now, 1, token, press, true) {
                    HoldStartedTimestamp = press, AssignedTriggerMask = (uint)ControlId.LargeRight,
                    HeldPaddles = held ? PaddleButtons.LargeRight : PaddleButtons.None, TriggerSample = trigger,
                    Pose = held && phase > 8 ? _poses[i - 1] : null
                };
            }
        }

        private static IVisionLivePredictor Open(IVisionCaptureProfile profile, VisionSettings settings) =>
            profile.CreateLivePredictor(settings) ?? throw new InvalidDataException("The synthetic profile did not enable prediction.");

        private VisionSignalObservation Predict(IVisionLivePredictor predictor, int i, bool stale = false)
        {
            var context = _controls[i];
            if (stale) context = context with { InputTimestamp = context.InputTimestamp - Stopwatch.Frequency / 5 };
            return predictor.Observe(_pixels, Width, Height, Stride, i + 1, 1, _poses[i].CaptureTicks, context);
        }

        private VisionSceneView? Analyze(IVisionSceneAnalyzer scene, int i)
        {
            var image = new VisionSceneInput(_poses[i], new(0, 0, 1, 1), Width, Height) {
                Pixels = _pixels, Width = Width, Height = Height, Stride = Stride, Subject = new VisionPoint(.5, .78)
            };
            return scene.Analyze(image);
        }

        private VisionRegionObservation Track(IVisionRegionTracker tracker, int i) =>
            tracker.Track(_pixels, Width, Height, Stride, i + 1, 1, _poses[i].CaptureTicks);

        internal void ValidateSessions(IVisionCaptureProfile first, IVisionCaptureProfile second, VisionSettings settings)
        {
            var restored = JsonSerializer.SerializeToElement(_controls[10], NativeVisionRuntime.Json);
            Check(restored.GetProperty("pose").GetProperty("people").GetArrayLength() == 1 &&
                restored.GetProperty("triggerSample").GetProperty("movementHistory").GetArrayLength() == 16,
                "Live observation omitted a borrowed input.");
            using var a = Open(first, settings);
            using var b = Open(second, settings);
            Reject<InvalidDataException>(() => a.Observe(_pixels.AsSpan(0, 4), Width, Height, Stride, 1, 1, _poses[0].CaptureTicks, _controls[0]));
            Predict(a, 0);
            Check(a.CanArm && !b.CanArm, "Prediction state leaked across handles.");
            Predict(b, 0);
            var stale = Predict(a, 8, stale: true);
            Check(stale.InvalidateAttempt && stale.TimeToTargetMs is null && stale.BackupAnchorTimestamp is null,
                "Expired input produced a decision.");
            a.Reset();
            Check(!a.CanArm && b.CanArm, "Reset crossed sessions.");
            a.Dispose();
            Reject<ObjectDisposedException>(() => Predict(a, 9));
            Check(Predict(b, 1).Sequence == 2, "Closing one handle disturbed a second session.");
        }

        internal object[] Measure(IVisionCaptureProfile profile, VisionSettings settings)
        {
            using var predictor = Open(profile, settings);
            var scene = profile.CreateSceneAnalyzer(settings) ?? throw new InvalidDataException("Scene analyzer required.");
            Check(Analyze(scene, 0) is not null && Analyze(scene, 0) is null, "A stale scene timestamp was accepted.");
            scene.Reset();
            using var tracker = profile.CreateRegionTracker(profile.PrepareAutomaticCapture(settings), _ => new Models(_people, _label))
                ?? throw new InvalidDataException("Automatic tracker required.");
            var predictions = Benchmark("prediction", i => Predict(predictor, i).Sequence == i + 1, "observe");
            var scenes = Benchmark("scene", i => Analyze(scene, i) is { People.Length: > 0 }, "analyze");
            var tracks = Benchmark("tracking", i => Track(tracker, i).Valid, "prepareTrack", "searchRegion", "track");
            tracker.RequestStop();
            Reject<OperationCanceledException>(() => Track(tracker, 0));
            return [predictions, scenes, tracks];
        }
    }

    private static object Benchmark(string workload, Func<int, bool> invoke, params string[] expected)
    {
        using (new NativeCallWindow.Measurement())
            for (int i = 0; i < Warmup; i++) invoke(i);

        using var window = new NativeCallWindow.Measurement();
        int accepted = 0;
        long cpu = ThreadCpu();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = Warmup; i < Warmup + Frames; i++)
            if (invoke(i)) accepted++;
        long ticks = Stopwatch.GetTimestamp() - start;
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        cpu = ThreadCpu() - cpu;
        Check(ticks > 0 && cpu >= 0 && accepted > 0, "No usable observations for " + workload);
        Check(window.Read("other").Calls == 0, "Unaccounted bridge operation.");
        foreach (string op in Operations)
        {
            var n = window.Read(op);
            bool active = expected.Contains(op);
            Check(n.Calls == (active ? Frames : 0) && (!active || (n.RequestBytes > 0 && n.ResponseBytes > 0)),
                "Unexpected call count or empty payload for " + op);
        }
        return new {
            workload, accepted, adapterWallTicks = ticks, adapterManagedBytes = allocated, threadCpu100ns = cpu,
            processedFramesPerSecond = Frames * (double)Stopwatch.Frequency / ticks,
            callsPerSimulatedSecond = expected.Length * FramesPerSecond,
            operations = expected.Select(op => new { operation = op, session = window.Read(op) }).ToArray()
        };
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetThreadTimes(nint thread, out long created, out long exited, out long kernel, out long user);
    private static long ThreadCpu()
    {
        if (GetThreadTimes(GetCurrentThread(), out _, out _, out long kernel, out long user) == 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return kernel + user;
    }
    private static void Reject<T>(Action act) where T : Exception
    {
        try { act(); }
        catch (T) { return; }
        throw new InvalidDataException("Expected " + typeof(T).Name);
    }
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }
}
