using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Audio;

internal sealed record CaptionModelOption(string Id, string Name, string License);
internal sealed record CaptionSpeech(string Text, double InferenceMs, float? Confidence);
internal sealed record CaptionEmbedding(float[] Vector, SpeakerTurn[] Turns);

internal sealed class CaptionSpeakerPackage(InstalledAudioModel model, InstalledAudioModels store, ModelHubClient client) : IVoiceModelPackage
{
    public string Id => model.Id;
    public string Name => model.Name;
    public string License => model.License;
    public string Purpose => AudioModelCatalog.SpeakerRecognition;
    public string Summary => "Recognizes recurring speakers in live captions. Voiceprints are specific to this model.";
    public string SourceUrl => $"https://github.com/{model.File.Repository}/releases/tag/{model.File.Revision}";
    public long Bytes => model.File.Bytes;
    public long InstalledBytes => Bytes;
    public bool Installed => new FileInfo(store.WeightsPath(model)) is { Exists: true } file && file.Length == Bytes
        && File.Exists(Path.Combine(Path.GetDirectoryName(file.FullName)!, "model.json"));
    public bool CanRemove => Installed;
    public ModelFit Rate(PcHardware pc) => ModelHardware.Rate(AudioModelCatalog.Family(model.Family)!, Bytes, true, Installed, pc);
    public Task InstallAsync(Action<string, long, long> progress, CancellationToken cancellation)
        => store.InstallAsync(client, model, progress, cancellation);
    public void Remove() => store.Remove(model.Id);
}

/// <summary>One pair per caption session. No transcript, PCM or request files are written to disk.</summary>
internal sealed class CaptionModels(string speechModelId, string language, string speakerModelId, bool benchmarkVulkan = false) : IDisposable
{
    private static InstalledAudioModels Store => VoiceModelOption.Downloads;
    private static string Assets => Path.Combine(AppContext.BaseDirectory, "Assets", "SpeakerDetection");
    private static string NativeHost => Path.Combine(AppContext.BaseDirectory, "accessrelay_speech_host.exe");
    private static string ManagedSpeechHost => Path.Combine(AppContext.BaseDirectory, "AccessRelay.VoiceHost.exe");
    private static string VoiceHost => RustEngineCaptions.Experimental ? NativeHost : ManagedSpeechHost;
    private static string SpeakerHost => RustEngineCaptions.Experimental ? NativeHost
        : Path.Combine(AppContext.BaseDirectory, "SpeakerHost", "AccessRelay.SpeakerHost.exe");
    private readonly CaptionModelPipe _speech = new(() => SpeechCommand(speechModelId, language, benchmarkVulkan));
    private readonly CaptionModelPipe _speaker = new(() => SpeakerCommand(speakerModelId));

    private static IEnumerable<InstalledAudioModel> Speech() => Store.HasEngine && File.Exists(VoiceHost)
        ? Store.Read().Where(model => AudioModelCatalog.Family(model.Family)?.Purpose == AudioModelCatalog.SpeechToText)
            .OrderBy(model => model.TotalBytes)
        : [];

    private static IEnumerable<InstalledAudioModel> Speakers()
    {
        if (!File.Exists(SpeakerHost)) yield break;
        var bundled = AudioModelCatalog.BundledSpeaker;
        if (new FileInfo(Path.Combine(Assets, bundled.File.Path)) is { Exists: true } file && file.Length == bundled.File.Bytes)
            yield return bundled;
        foreach (var installed in Store.Read().Where(model => model.Family == AudioModelCatalog.SpeakerFamilyId))
        {
            if (AudioModelCatalog.SpeakerDownloads.FirstOrDefault(model => model.Id == installed.Id) is { } pinned)
                yield return pinned;
            else if (installed.File is { Site: "local", Sha256.Length: 64 } && installed.Id == "speaker-" + installed.File.Sha256)
                yield return installed;
        }
    }

    private static CaptionModelOption Option(InstalledAudioModel model) => new(model.Id, model.Name, model.License);
    internal static CaptionModelOption[] SpeechModels() => [.. Speech().Select(Option)];
    internal static CaptionModelOption[] SpeakerModels() => [.. Speakers().Select(Option)];

    internal static async Task<string> ImportSpeakerAsync(string path, string sha256, string license, CancellationToken cancellation,
        InstalledAudioModels? destination = null)
    {
        var store = destination ?? Store;
        sha256 = sha256.Trim().ToLowerInvariant();
        license = license.Trim();
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) ||
            sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit) || license.Length is < 1 or > 120)
            throw new InvalidDataException("Choose a speaker ONNX file and supply its SHA-256 and license.");
        string id = "speaker-" + sha256;
        string partial = store.PartialPath(Guid.NewGuid().ToString("N"));
        try
        {
            await using var source = File.OpenRead(path);
            if (source.Length is < 1 or > 512 * 1024 * 1024) throw new InvalidDataException("Choose a model of up to 512 MB.");
            await using (var copy = File.Create(partial))
            {
                await source.CopyToAsync(copy, cancellation).ConfigureAwait(false);
                copy.Position = 0;
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(copy, cancellation).ConfigureAwait(false)) != sha256)
                    throw new InvalidDataException("The speaker model does not match the supplied SHA-256.");
            }
            // Confirm sherpa can open the export in a separate process before advertising it.
            using (var probe = new CaptionModelPipe(() => SpeakerStart(partial)))
                await probe.WarmAsync(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.Length is < 1 or > 120) name = "Custom speaker " + sha256[..12];
            store.Add(new(1, id, name, AudioModelCatalog.SpeakerFamilyId, license,
                new("", "", "embedding.onnx", source.Length, sha256, "local")), partial);
            return id;
        }
        finally { File.Delete(partial); }
    }

    internal static ProcessStartInfo SpeechCommand(string id, string language, bool benchmarkVulkan)
    {
        var model = Speech().FirstOrDefault(item => string.IsNullOrEmpty(id) || item.Id == id)
            ?? throw new InvalidOperationException("Install a speech to text model in Marketplace and select it for captions.");
        if (string.IsNullOrWhiteSpace(language)) language = "auto";
        if (language.Length > 32 || !language.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new InvalidDataException("Choose a supported language.");
        var start = new ProcessStartInfo(benchmarkVulkan ? ManagedSpeechHost : VoiceHost)
        {
            ArgumentList = { "--studio-transcribe-v1", "--engine", Store.EngineDirectory, "--family", model.Family,
                "--model", Store.WeightsPath(model), "--language", language }
        };
        if (benchmarkVulkan) start.ArgumentList.Add("--benchmark-vulkan");
        return start;
    }

    internal static ProcessStartInfo SpeakerCommand(string id, List<FileStream>? verified = null)
    {
        if (string.IsNullOrEmpty(id)) id = AudioModelCatalog.BundledSpeaker.Id;
        var model = Speakers().FirstOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException("Choose an installed speaker recognition model.");
        string path = model == AudioModelCatalog.BundledSpeaker ? Path.Combine(Assets, model.File.Path) : Store.WeightsPath(model);
        Verify(path, model.File.Sha256, verified);
        if (verified == null) VerifySegmentation(null);
        return SpeakerStart(path);
    }

    internal static string? VerifySegmentation(List<FileStream>? verified)
    {
        string path = Path.Combine(Assets, "segmentation.onnx");
        if (!File.Exists(path)) return null;
        Verify(path, AudioModelCatalog.SegmentationSha256, verified);
        return path;
    }

    // Keep the verified files read-locked while the native workers can open
    // or reopen a resident model, including after their idle timeout.
    private static void Verify(string path, string sha256, List<FileStream>? verified)
    {
        var file = File.OpenRead(path);
        try
        {
            if (Convert.ToHexStringLower(SHA256.HashData(file)) != sha256)
                throw new InvalidDataException("The speaker model failed verification. Reinstall it before use.");
            if (verified != null) { verified.Add(file); return; }
        }
        catch { file.Dispose(); throw; }
        file.Dispose();
    }

    private static ProcessStartInfo SpeakerStart(string path) => new(SpeakerHost)
        { WorkingDirectory = Assets, ArgumentList = { "--studio-speaker-embed-v1", path } };

    internal Task WarmSpeechAsync(CancellationToken cancellation) => _speech.WarmAsync(cancellation);
    internal Task WarmSpeakerAsync(CancellationToken cancellation) => _speaker.WarmAsync(cancellation);

    internal Task<CaptionSpeech> TranscribeAsync(short[] pcm, CancellationToken cancellation) =>
        _speech.RequestAsync((input, output) =>
        {
            var clock = Stopwatch.StartNew();
            Send(input, pcm);
            int bytes = output.ReadInt32();
            if (bytes is < 0 or > 16 * 1024) throw new InvalidDataException("Invalid speech result.");
            byte[] data = new byte[bytes];
            output.BaseStream.ReadExactly(data);
            return new CaptionSpeech(CleanText(Encoding.UTF8.GetString(data), pcm), clock.Elapsed.TotalMilliseconds, null);
        }, cancellation);

    internal Task<CaptionEmbedding> EmbedAsync(short[] pcm, bool splitTurns, CancellationToken cancellation)
    {
        if (pcm.Length < 9600) return Task.FromResult(new CaptionEmbedding([], []));
        return _speaker.RequestAsync((input, output) =>
        {
            Send(input, pcm, splitTurns);
            int dimension = output.ReadInt32();
            if (dimension is < 0 or > 4096) throw new InvalidDataException("Invalid voiceprint dimension.");
            var vector = new float[dimension];
            output.BaseStream.ReadExactly(MemoryMarshal.AsBytes(vector.AsSpan()));
            if (dimension > 0 && vector.Sum(x => x * x) is not (>= 0.99f and <= 1.01f)) throw new InvalidDataException("Invalid voiceprint.");
            int count = output.ReadInt32();
            if (count is < 0 or > 128) throw new InvalidDataException("Invalid speaker count.");
            var turns = new List<SpeakerTurn>();
            for (int i = 0; i < count; i++)
            {
                var turn = new SpeakerTurn(output.ReadInt32(), output.ReadInt32(), output.ReadInt32());
                if (turn.StartMs < 0 || turn.EndMs > pcm.Length / 16 || turn.Speaker < 0) throw new InvalidDataException("Invalid speaker turn.");
                if (turn.EndMs > turn.StartMs) turns.Add(turn);
            }
            return new CaptionEmbedding(vector, [.. turns.OrderBy(t => t.StartMs)]);
        }, cancellation);
    }

    private static void Send(BinaryWriter input, short[] pcm, bool? split = null)
    {
        if (pcm.Length is < 1 or > 192000) throw new InvalidDataException("Invalid caption audio length.");
        input.Write(pcm.Length);
        if (split.HasValue) input.Write(split.Value);
        input.Write(MemoryMarshal.AsBytes(pcm.AsSpan()));
        input.Flush();
    }

    internal static string CleanText(string text, short[] pcm)
    {
        string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || pcm.Length == 0 || !text.Any(char.IsLetterOrDigit)) return "";
        double rms = Math.Sqrt(pcm.Average(sample => (double)sample * sample));
        string clean = string.Join(' ', words);
        if (rms < 20 || rms < 130 && clean.ToLowerInvariant().TrimEnd('.', '!', '?') is
            "thank you" or "thanks for watching" or "uh" or "um" or "music" or "[music]") return "";
        // Preserve short repeated callouts ("go go go"). Suppress four or more cycles of a phrase.
        var tokens = words.Select(word => word.Trim('.', '!', '?', ',').ToLowerInvariant()).ToArray();
        for (int size = 1; size <= Math.Min(8, tokens.Length / 4); size++)
            for (int i = 0; i <= tokens.Length - 4 * size; i++)
                if (tokens.AsSpan(i, size * 3).SequenceEqual(tokens.AsSpan(i + size, size * 3)))
                    return string.Join(' ', words.Take(i));
        return clean;
    }

    public void Dispose()
    {
        _speech.Dispose();
        _speaker.Dispose();
    }
}
