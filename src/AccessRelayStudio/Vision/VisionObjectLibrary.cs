using System.Diagnostics;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

/// <summary>Detectors installed on this PC, the choice for each add-on and measurements for each provider.
/// An installed detector takes priority over one supplied by a package.</summary>
internal sealed class VisionObjectLibrary(string directory, Func<IEnumerable<VisionObjectManifest>>? packaged = null)
{
    private const string ModesFile = "object-modes.json";
    private readonly SharedVisionFiles _files = new(directory);
    internal string Root => _files.Root;
    private static string ManifestFile(string title) => $"objects-{title}.json";
    private static string ResultsFile(VisionExecutionProvider provider) => $"objects-benchmark-{provider}.json";
    internal string PathFor(VisionObjectWeights weights, bool half) => SharedPoseStore.FilePath(Root, weights.Asset(half));

    // Also list digests that an installed package or another title still needs.
    private void Discard(VisionObjectManifest? old)
    {
        if (old is null) return;
        var kept = _files.Names("objects-*.json").Select(_files.Load<VisionObjectManifest>).Concat(packaged?.Invoke() ?? [])
            .SelectMany(m => new[] { m?.Fp16?.Sha256, m?.Fp32?.Sha256 }).ToHashSet();
        foreach (var (weights, half) in new[] { (old.Fp16, true), (old.Fp32, false) })
            if (weights is not null && !kept.Contains(weights.Sha256))
            {
                string path = PathFor(weights, half);
                if (!File.Exists(path)) continue;
                GamePackDefinition.RejectLinks(Root, path);
                File.Delete(path);
            }
    }

    internal VisionObjectManifest? Installed(string title)
    {
        var manifest = _files.Load<VisionObjectManifest>(ManifestFile(title));
        try { manifest?.Validate(); }
        catch (InvalidDataException) { return null; }
        return manifest?.TitleKey == title ? manifest : null;
    }

    internal VisionObjectManifest? For(string title) => Installed(title) ?? packaged?.Invoke().FirstOrDefault(m => m.TitleKey == title);

    /// <summary>Copy one exported model folder. Check every byte before a capture can see the new manifest.</summary>
    internal VisionObjectManifest Import(string manifestPath, CancellationToken stop)
    {
        var info = new FileInfo(manifestPath);
        if (!info.Exists || info.Length is <= 0 or > 65536) throw new InvalidDataException("Choose the manifest.json file of an exported detector.");
        var manifest = VisionObjectManifest.Parse(File.ReadAllBytes(info.FullName));
        Directory.CreateDirectory(Root);
        foreach (var (weights, half) in new[] { (manifest.Fp16, true), (manifest.Fp32, false) })
        {
            if (weights is null) continue;
            string source = Path.Combine(info.DirectoryName!, weights.File);
            if (!File.Exists(source)) throw new InvalidDataException($"{weights.File} is missing from the detector folder.");
            using var stream = File.OpenRead(source);
            if (stream.Length != weights.Bytes) throw new InvalidDataException($"{weights.File} has an unexpected size.");
            SharedPoseStore.Install(Root, weights.Asset(half), stream, stop);
        }
        var previous = Installed(manifest.TitleKey);
        _files.Save(ManifestFile(manifest.TitleKey), manifest);
        Discard(previous);
        return manifest;
    }

    /// <summary>A detector supplied by a package becomes active again.</summary>
    internal void Remove(string title)
    {
        var previous = Installed(title);
        _files.Delete(ManifestFile(title));
        Discard(previous);
    }

    internal VisionObjectModes Modes()
    {
        var value = _files.Load<VisionObjectModes>(ModesFile);
        return value is { Overrides: not null } && Enum.IsDefined(value.Default) && value.Overrides.Values.All(Enum.IsDefined)
            ? value : VisionObjectModes.Initial;
    }
    internal void SaveModes(VisionObjectModes modes) => _files.Save(ModesFile, modes);

    internal void SaveResults(RtmoReport report) => _files.Save(ResultsFile(report.Provider), report);
    internal void AddResult(VisionExecutionProvider provider, string source, RtmoTiming timing)
    {
        string device = RtmoReport.DeviceKey(provider);
        var others = _files.Load<RtmoReport>(ResultsFile(provider)) is { Samples: not null } old && old.Device == device
            ? old.Samples.Where(s => s is not null && s.Id != timing.Id) : [];
        SaveResults(new(provider, device, DateTimeOffset.UtcNow, source, [.. others, timing]));
    }
    internal RtmoTiming? Result(VisionExecutionProvider provider, VisionObjectManifest manifest)
    {
        var weights = provider == VisionExecutionProvider.Cuda ? manifest.Fp16 ?? manifest.Fp32 : manifest.Fp32;
        var report = _files.Load<RtmoReport>(ResultsFile(provider));
        return report is { Samples: not null } && report.Provider == provider && report.Device == RtmoReport.DeviceKey(provider)
            ? report.Samples.FirstOrDefault(s => s is not null && s.Id == manifest.ModelId && s.Hash == weights?.Sha256 &&
                s.Count >= 20 && s.MedianMs > 0 && s.P95Ms >= s.MedianMs && double.IsFinite(s.P95Ms)) : null;
    }
}

/// <summary>A snapshot made off the frame path. Replace it to apply a new choice to the next frame.</summary>
internal sealed class VisionObjectPolicy
{
    private readonly Dictionary<string, (VisionObjectPlan? Plan, VisionObjectMode Mode)> _addons = new(StringComparer.Ordinal);
    internal static readonly VisionObjectPolicy None = new();
    private VisionObjectPolicy() { }
    internal VisionObjectPolicy(VisionObjectLibrary library, IEnumerable<VisionObjectSubscriber> consumers, VisionExecutionProvider provider)
    {
        var modes = library.Modes();
        var plans = new Dictionary<string, VisionObjectPlan?>(StringComparer.Ordinal);
        foreach (var (addon, required) in consumers)
        {
            if (!plans.TryGetValue(addon.Key, out var plan))
                plans[addon.Key] = plan = library.For(addon.Key) is { } manifest
                    ? new(library.Root, manifest, provider, library.Result(VisionExecutionProvider.Cpu, manifest)?.P95Ms) : null;
            _addons[addon.PluginId] = (plan?.Manifest.Classes.Contains(required) == true ? plan : null, modes.For(addon));
        }
    }
    internal VisionObjectMode Mode(string? addon) => addon is not null && _addons.TryGetValue(addon, out var entry) ? entry.Mode : VisionObjectMode.Heuristics;
    internal VisionObjectPlan? Plan(string? addon) => addon is not null && _addons.TryGetValue(addon, out var entry) ? entry.Plan : null;
}

/// <summary>Equal plans share one loaded model.</summary>
internal sealed record VisionObjectPlan(string Root, VisionObjectManifest Manifest, VisionExecutionProvider Provider, double? CpuP95Ms)
{
    public bool Equals(VisionObjectPlan? other) => other is not null && Root == other.Root && Provider == other.Provider && CpuP95Ms == other.CpuP95Ms &&
        (ReferenceEquals(Manifest, other.Manifest) || Fingerprint(Manifest) == Fingerprint(other.Manifest));
    public override int GetHashCode() => HashCode.Combine(Root, Provider, Manifest.ModelId);
    private static string Fingerprint(VisionObjectManifest manifest) => System.Text.Json.JsonSerializer.Serialize(manifest, VisionObjectManifest.Json);

    /// <summary>Half precision on CUDA first. Use the processor only after its own benchmark meets the limit.</summary>
    internal (IVisionObjectModel Model, string? Fallback) Open(string? cudaFailure)
    {
        string? reason = cudaFailure;
        var half = Manifest.Fp16;
        if (Provider == VisionExecutionProvider.Cuda && cudaFailure is null)
        {
            try { return (Load(half ?? Manifest.Fp32!, half is not null, VisionExecutionProvider.Cuda), null); }
            catch (Exception error)
            {
                reason = "CUDA is unavailable: " + error.GetBaseException().Message;
                Trace.TraceWarning("Object detector on CUDA failed ({0}).", error.GetType().Name);
            }
        }
        string prefix = reason is null ? "" : reason.TrimEnd('.') + ". ";
        if (Manifest.Fp32 is not { } full) throw new InvalidOperationException(prefix + "This detector has no full-precision weights for the processor.");
        if (CpuP95Ms is not { } measured) throw new InvalidOperationException(prefix + "Run the detector benchmark on the CPU first.");
        if (measured > Manifest.CpuBudgetMs)
            throw new InvalidOperationException(FormattableString.Invariant($"{prefix}The CPU took {measured:0.0} ms and the limit is {Manifest.CpuBudgetMs:0.0} ms."));
        return (Load(full, false, VisionExecutionProvider.Cpu), reason);
    }

    internal IVisionObjectModel Load(VisionObjectWeights weights, bool half, VisionExecutionProvider provider)
    {
        var asset = weights.Asset(half);
        if (!SharedPoseStore.Verified(Root, asset)) throw new InvalidDataException("The detector weights are missing or damaged.");
        return new VisionObjectModel(SharedPoseStore.FilePath(Root, asset), Manifest, provider);
    }
}

internal static class VisionObjectBenchmark
{
    // Measure the same resize, tensor, inference and decoding as the live worker.
    internal static RtmoTiming Measure(VisionObjectLibrary library, VisionObjectManifest manifest, VisionExecutionProvider provider,
        IReadOnlyList<CapturedCropFrame> frames, int count, CancellationToken stop)
    {
        if (frames.Count == 0 || count < 20) throw new ArgumentException("Supply frames and at least 20 measurements.");
        bool half = provider == VisionExecutionProvider.Cuda && manifest.Fp16 is not null;
        var weights = (half ? manifest.Fp16 : manifest.Fp32) ?? throw new InvalidOperationException("This detector has no weights for this provider.");
        using var model = new VisionObjectPlan(library.Root, manifest, provider, null).Load(weights, half, provider);
        var input = manifest.Input!;
        var region = input.Region ?? new(0, 0, 1, 1);
        var images = Enumerable.Range(0, input.Frames).Select(_ => new VisionObjectImage(new byte[input.Width * input.Height * 4], default)).ToArray();
        var times = new double[count];
        int found = 0;
        using var process = Process.GetCurrentProcess();
        TimeSpan cpu = default;
        for (int i = -10; i < count; i++)
        {
            stop.ThrowIfCancellationRequested();
            var f = frames[Math.Abs(i) % frames.Count];
            if (f.Stride != f.Width * 4 || f.Pixels.Length < checked(f.Stride * f.Height)) throw new InvalidDataException("Expected a tightly packed BGRA frame.");
            using var frame = new CapturedVisionFrame(f.Pixels, f.Width, f.Height, 0, i, 0, static () => { });
            if (i == 0) { process.Refresh(); cpu = process.TotalProcessorTime; }
            long start = Stopwatch.GetTimestamp();
            var fit = VisionLetterbox.Fit(frame.Width, frame.Height, region, input.Width, input.Height);
            VisionPoseWorker.CopyThumbnail(frame, region, fit.ContentWidth, fit.ContentHeight, images[^1].Pixels);
            images[^1] = images[^1] with { Fit = fit };
            for (int k = 0; k + 1 < images.Length; k++)
                if (images[k].Fit != fit) { images[^1].Pixels.CopyTo(images[k].Pixels, 0); images[k] = images[k] with { Fit = fit }; }
            var objects = model.Detect(images, stop);
            if (i < 0) continue;
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            found += objects.Length;
        }
        process.Refresh();
        double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        Array.Sort(times);
        return new(manifest.ModelId, weights.Sha256, count, (times[(count - 1) / 2] + times[count / 2]) / 2,
            times[(int)Math.Ceiling(.95 * count) - 1], times.Average(), found)
        {
            P99Ms = times[(int)Math.Ceiling(.99 * count) - 1], CpuMs = cpuMs, PeakWorkingSet = process.PeakWorkingSet64,
            Width = frames[0].Width, Height = frames[0].Height,
            Runtime = typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly.GetName().Version?.ToString()
        };
    }
}
