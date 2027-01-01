using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using AccessRelayStudio.Core;
using NAudio.Wave;

namespace AccessRelayStudio.Audio;

internal sealed record VoiceModelOption(string Name, string Description, string? Package = null, string? Executable = null,
    int OutputPrimeMilliseconds = 20, string? ModelFile = null, string? Variant = null,
    InstalledAudioModel? Download = null, VoiceTraining? Trainer = null)
{
    internal const string TrainedKey = "trained-rvc";
    /// <summary>Runs voices that were trained on this PC. Each voice brings its own model.</summary>
    internal static VoiceModelOption Trained(VoiceTraining trainer) => new("Trained voice (RVC)",
        "Uses the model you trained for this voice, in 160 ms blocks. Requires an NVIDIA GPU.", OutputPrimeMilliseconds: 40, Trainer: trainer);

    /// <summary>Models that people add from Marketplace.</summary>
    internal static InstalledAudioModels Downloads { get; } = new(Path.Combine(AppContext.BaseDirectory, "NeuralVoice"));
    private static string DownloadHost => RemotePlay.RustEngineSpeech.Enabled ? "accessrelay_speech_host.exe" : "AccessRelay.VoiceHost.exe";

    private static readonly VoiceModelOption[] Catalog =
    [
        new("Built-in effects", "Adjust pitch and tone with the original real-time presets."),
        new("MeanVC2 (4-bit)", "Smaller streaming reference-voice model with 120 ms synthesis and 40 ms of lookahead.",
            "MeanVC2", "PlaySignal.MeanVC2Host.exe", OutputPrimeMilliseconds: 200,
            ModelFile: "meanvc2-120ms-40ms-q4_k.gguf"),
        new("MeanVC2 (Full precision)", "Full-precision streaming reference-voice model with 120 ms synthesis and 40 ms of lookahead.",
            "MeanVC2", "PlaySignal.MeanVC2Host.exe", OutputPrimeMilliseconds: 200,
            ModelFile: "FullPrecision/meanvc2-120ms-40ms-fp32.gguf", Variant: "fp32"),
        new("MioCodec V2", "Local reference-voice conversion in 160 ms blocks. Requires a Vulkan-capable GPU.",
            "MioCodec", "PlaySignal.MioCodecHost.exe", ModelFile: "miocodec-25hz-44khz-v2-q8_0.gguf")
    ];

    public bool UsesReference => Executable is not null || Trainer is not null;
    /// <summary>What the voice host needs from a saved voice: its trained model or its reference clip.</summary>
    internal string? Source(VoiceProfile? profile) => Trainer is null ? profile?.ReferencePath : profile?.TrainedPath;
    public string? SelectionKey => Trainer is not null ? TrainedKey : Download is { } download ? "hub-" + download.Id : Variant is null ? Package : $"{Package}-{Variant}";
    public string PathOnDisk => Path.Combine(AppContext.BaseDirectory, "NeuralVoice", Package ?? "");
    public bool IsAvailable => Trainer is not null ? Trainer.IsInstalled : !UsesReference || Download is { } download && Downloads.HasEngine && File.Exists(Downloads.WeightsPath(download)) ||
        File.Exists(Path.Combine(PathOnDisk, Executable!)) &&
        File.Exists(Path.Combine(PathOnDisk, "audiocpp.dll")) &&
        ModelFile is { } model && File.Exists(Path.Combine(PathOnDisk, model));

    public static VoiceModelOption[] Installed() => [.. Catalog.Where(model => model.IsAvailable), .. Downloaded()];

    private static IEnumerable<VoiceModelOption> Downloaded()
    {
        if (!Downloads.HasEngine || !File.Exists(Path.Combine(AppContext.BaseDirectory, DownloadHost))) yield break;
        foreach (var model in Downloads.Read())
            if (AudioModelCatalog.Family(model.Family) is { Purpose: AudioModelCatalog.LiveVoice } family)
                yield return new(model.Name, family.Description, Executable: DownloadHost,
                    OutputPrimeMilliseconds: family.OutputPrimeMilliseconds, Download: model);
    }

    internal ProcessStartInfo HostCommand(string reference)
    {
        if (Trainer is not null) return Trainer.ConvertCommand(reference);
        string folder = Download is null ? PathOnDisk : AppContext.BaseDirectory;
        var start = new ProcessStartInfo(Path.Combine(folder, Executable!)) { WorkingDirectory = folder };
        if (Download is { } model)
            foreach (string argument in (string[])["--engine", Downloads.EngineDirectory, "--family", model.Family, "--model", Downloads.WeightsPath(model)])
                start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--reference");
        start.ArgumentList.Add(reference);
        if (Variant is { } variant)
        {
            start.ArgumentList.Add("--variant");
            start.ArgumentList.Add(variant);
        }
        return start;
    }
}

internal sealed class NeuralVoiceWorker : IDisposable
{
    private const int MaxSamples = VoiceSignal.SampleRate;
    private const int BlockSamples = VoiceSignal.SampleRate * 160 / 1000;
    private const int InputQueueCapacity = 2;
    private readonly Process _process;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<float[]> _input = Channel.CreateBounded<float[]>(new BoundedChannelOptions(InputQueueCapacity)
        { SingleWriter = true, SingleReader = true });
    private float[] _pending = new float[BlockSamples];
    private Task? _processing;
    private int _filled;
    private int _disposed;

    private NeuralVoiceWorker(Process process, int outputPrimeMilliseconds)
    {
        _process = process;
        OutputPrimeMilliseconds = outputPrimeMilliseconds;
    }

    public int OutputPrimeMilliseconds { get; }
    public bool IsInputQueueFull => _input.Reader.Count >= InputQueueCapacity;

    public static async Task<NeuralVoiceWorker> OpenAsync(VoiceModelOption model, string reference, CancellationToken cancellation)
    {
        if (!model.UsesReference || !model.IsAvailable)
            throw new InvalidOperationException("The selected AI model package is missing.");
        if (model.Trainer is null ? !File.Exists(reference) : !Directory.Exists(reference))
            throw new InvalidOperationException("The voice profile’s reference clip is missing. Import the clip again.");

        var start = model.HostCommand(reference);
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardInputEncoding = new UTF8Encoding(false);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Windows could not start the AI voice host.");
        var worker = new NeuralVoiceWorker(process, model.OutputPrimeMilliseconds);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // Without a GPU, preparing the reference voice alone can take a minute. The interface waits three.
        deadline.CancelAfter(TimeSpan.FromSeconds(170));
        try
        {
            var errors = process.StandardError.ReadToEndAsync();
            string? ready = await process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            if (ready != "READY")
            {
                string detail = (await errors.WaitAsync(deadline.Token).ConfigureAwait(false)).Trim();
                if (detail.Length > 500)
                    detail = detail[^500..];
                throw new InvalidOperationException(detail.Length > 0 ? detail : "The AI voice host did not start.");
            }
            return worker;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            worker.Dispose();
            throw new TimeoutException("The AI voice model did not finish loading in time.");
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }

    public bool Capture(ReadOnlySpan<float> samples)
    {
        while (!samples.IsEmpty)
        {
            int count = Math.Min(samples.Length, BlockSamples - _filled);
            samples[..count].CopyTo(_pending.AsSpan(_filled));
            samples = samples[count..];
            _filled += count;
            if (_filled < BlockSamples)
                continue;
            if (!_input.Writer.TryWrite(_pending))
                return false;
            _pending = new float[BlockSamples];
            _filled = 0;
        }
        return true;
    }

    public void Start(Action<float[], int> onSamples, Action<Exception> onFault)
    {
        CancellationToken stop = _stop.Token;
        _processing = Task.Run(() => ProcessAudioAsync(onSamples, onFault, stop));
    }

    /// <summary>
    /// Converts what is left after capture has stopped. Trailing silence pushes the last words through the model's lookahead.
    /// </summary>
    public async Task FinishAsync(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            for (int block = 0; block < 4; block++)
            {
                await _input.Writer.WriteAsync(_pending, deadline.Token).ConfigureAwait(false);
                _pending = new float[BlockSamples];
                _filled = 0;
            }
            _input.Writer.TryComplete();
            if (_processing is { } processing)
                await processing.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            // Keep the speech converted so far if the model stalls on the tail.
        }
    }

    private async Task ProcessAudioAsync(Action<float[], int> onSamples, Action<Exception> onFault, CancellationToken stop)
    {
        try
        {
            var packets = new AudioPackets(_process);
            await foreach (var block in _input.Reader.ReadAllAsync(stop).ConfigureAwait(false))
            {
                int count = await packets.ConvertAsync(block, stop).ConfigureAwait(false);
                if (count > 0)
                    onSamples(packets.Samples, count);
            }
        }
        catch (Exception error) when (!stop.IsCancellationRequested)
        {
            onFault(error is OperationCanceledException ? new TimeoutException("The AI model stopped returning audio.") : error);
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
    }

    /// <summary>Times the model on generated sound. Voice changing keeps up only while each 160 ms block takes less than that.</summary>
    public static async Task<(double TypicalMs, double SlowMs)> MeasureAsync(VoiceModelOption model, CancellationToken cancellation)
    {
        // A buzz with a moving pitch. Its content doesn't matter, only the time it takes.
        var sound = new float[VoiceSignal.SampleRate * 7];
        double phase = 0;
        for (int index = 0; index < sound.Length; index++)
        {
            phase += (140 + 40 * Math.Sin(index * 4.0 / VoiceSignal.SampleRate)) / VoiceSignal.SampleRate;
            sound[index] = (float)((phase % 1 - 0.5) * 0.3);
        }
        string reference = Path.Combine(StudioDataPaths.TemporaryDirectory, "AccessRelay-voice-test-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using (var file = new WaveFileWriter(reference, new WaveFormat(VoiceSignal.SampleRate, 16, 1)))
                file.WriteSamples(sound, 0, sound.Length);
            using var worker = await OpenAsync(model, reference, cancellation).ConfigureAwait(false);
            var packets = new AudioPackets(worker._process);
            var times = new double[40];
            int returned = 0;
            for (int block = 0; block < times.Length; block++)
            {
                long started = Stopwatch.GetTimestamp();
                returned += await packets.ConvertAsync(sound.AsMemory(block * BlockSamples, BlockSamples), cancellation).ConfigureAwait(false);
                times[block] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            if (returned == 0) throw new InvalidDataException("The AI model returned no audio.");
            Array.Sort(times);
            return (times[times.Length / 2], times[times.Length * 95 / 100]);
        }
        finally { File.Delete(reference); }
    }

    private sealed class AudioPackets(Process process)
    {
        private readonly Stream _input = process.StandardInput.BaseStream;
        private readonly Stream _output = process.StandardOutput.BaseStream;
        private readonly byte[] _request = new byte[BlockSamples * sizeof(float)];
        private readonly byte[] _header = new byte[sizeof(int)];
        private readonly byte[] _response = new byte[MaxSamples * sizeof(float)];

        public float[] Samples { get; } = new float[MaxSamples];

        public async Task<int> ConvertAsync(ReadOnlyMemory<float> block, CancellationToken stop)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            var timeLimit = deadline.Token;
            MemoryMarshal.AsBytes(block.Span).CopyTo(_request);
            await _input.WriteAsync(_request, timeLimit).ConfigureAwait(false);
            await _input.FlushAsync(timeLimit).ConfigureAwait(false);
            await _output.ReadExactlyAsync(_header, timeLimit).ConfigureAwait(false);
            int count = BinaryPrimitives.ReadInt32LittleEndian(_header);
            if (count is < 0 or > MaxSamples)
                throw new InvalidDataException("The AI model returned an invalid audio block.");
            int bytes = count * sizeof(float);
            await _output.ReadExactlyAsync(_response.AsMemory(0, bytes), timeLimit).ConfigureAwait(false);
            Buffer.BlockCopy(_response, 0, Samples, 0, bytes);
            return count;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stop.Cancel();
        _input.Writer.TryComplete();
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        finally
        {
            _processing?.Wait(TimeSpan.FromMilliseconds(500));
            _process.Dispose();
            _stop.Dispose();
        }
    }
}
