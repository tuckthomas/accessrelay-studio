using System.Diagnostics;
using System.Text;
using AccessRelayStudio.Core;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AccessRelayStudio.Audio;

/// <summary>Speaks typed text with one downloaded model. The local speaker worker can retain the model between messages.</summary>
internal sealed class SpeechModelVoice : IDisposable
{
    internal const int MaxText = 1000;
    private const int MaxSeconds = 300, MaxError = 16 * 1024;
    private static string Host => RemotePlay.RustEngineSpeech.Enabled ? "accessrelay_speech_host.exe" : "AccessRelay.VoiceHost.exe";
    private readonly Process _process;
    private readonly BinaryWriter _input;
    private readonly BinaryReader _output;
    private int _disposed;

    private SpeechModelVoice(Process process)
    {
        _process = process;
        _input = new(process.StandardInput.BaseStream);
        _output = new(process.StandardOutput.BaseStream);
    }

    internal bool Exited => _disposed != 0 || _process.HasExited;

    /// <summary>Downloaded models that can speak text.</summary>
    internal static InstalledAudioModel[] Installed() =>
        !VoiceModelOption.Downloads.HasEngine || !File.Exists(Path.Combine(AppContext.BaseDirectory, Host)) ? []
            : [.. VoiceModelOption.Downloads.Read().Where(model => AudioModelCatalog.Family(model.Family)?.Speech is not null)];

    /// <param name="reference">A saved voice to copy, or null for the model's own voice.</param>
    /// <param name="transcript">The words in the reference clip. Some models need them.</param>
    internal static ProcessStartInfo HostCommand(InstalledAudioModel model, string? reference, string? transcript)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, Host)) { WorkingDirectory = AppContext.BaseDirectory };
        foreach (string argument in (string[])["--speak", "--engine", VoiceModelOption.Downloads.EngineDirectory, "--family", model.Family,
            "--model", VoiceModelOption.Downloads.WeightsPath(model)])
            start.ArgumentList.Add(argument);
        if (reference is null) return start;
        start.ArgumentList.Add("--reference");
        start.ArgumentList.Add(reference);
        if (string.IsNullOrWhiteSpace(transcript)) return start;
        start.ArgumentList.Add("--transcript");
        start.ArgumentList.Add(transcript);
        return start;
    }

    internal static async Task<SpeechModelVoice> OpenAsync(ProcessStartInfo start, CancellationToken cancellation)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        var process = Process.Start(start) ?? throw new InvalidOperationException("Windows could not start the voice host.");
        var voice = new SpeechModelVoice(process);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // The largest models read several gigabytes from the disk.
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var errors = process.StandardError.ReadToEndAsync();
            var ready = new byte[6];
            int count = await process.StandardOutput.BaseStream.ReadAtLeastAsync(ready, ready.Length, throwOnEndOfStream: false, deadline.Token).ConfigureAwait(false);
            if (count == ready.Length && ready.AsSpan().SequenceEqual("READY\n"u8)) return voice;
            string detail = (await errors.WaitAsync(deadline.Token).ConfigureAwait(false)).Trim();
            throw new InvalidOperationException(detail.Length == 0 ? "The text to speech model did not start." : Explain(detail.Length > 500 ? detail[^500..] : detail));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            voice.Dispose();
            throw new TimeoutException("The text to speech model did not finish loading in time.");
        }
        catch
        {
            voice.Dispose();
            throw;
        }
    }

    /// <summary>Returns the spoken text as 48 kHz mono. Cancelling ends the host, because the engine can't stop partway.</summary>
    internal async Task<float[]> SayAsync(string text, CancellationToken cancellation)
    {
        using var stop = cancellation.Register(Dispose);
        try
        {
            return await Task.Run(() =>
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                _input.Write(bytes.Length);
                _input.Write(bytes);
                _input.Flush();
                int rate = _output.ReadInt32(), count = _output.ReadInt32();
                if (rate == 0)
                {
                    if (count is < 0 or > MaxError) throw new InvalidDataException("The text to speech model returned an invalid answer.");
                    throw new InvalidOperationException(Explain(Encoding.UTF8.GetString(_output.ReadBytes(count))));
                }
                if (rate is < 8000 or > 192_000 || count < 1 || count > (long)rate * MaxSeconds) throw new InvalidDataException("The text to speech model returned invalid audio.");
                byte[] data = _output.ReadBytes(count * sizeof(float));
                if (data.Length != count * sizeof(float)) throw new EndOfStreamException();
                var samples = new float[count];
                Buffer.BlockCopy(data, 0, samples, 0, data.Length);
                return Resample(samples, rate);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("Speech stopped.", error, cancellation); }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            Dispose();
            throw new InvalidOperationException("The text to speech model stopped. It may need more video memory than is free. Close other apps or choose a smaller model.", error);
        }
    }

    /// <summary>Puts the engine's most common refusals in plain words.</summary>
    internal static string Explain(string detail) =>
        detail.Contains("reference_text", StringComparison.Ordinal) || detail.Contains("reference text", StringComparison.OrdinalIgnoreCase)
            ? "This model needs the words spoken in the saved voice’s clip. Type them under the voice, then try again."
        : detail.Contains("voice-ref", StringComparison.Ordinal) || detail.Contains("requires a reference", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("requires reference audio", StringComparison.OrdinalIgnoreCase)
            ? "This model has no voice of its own. Choose one of your saved voices."
        : detail;

    private static float[] Resample(float[] samples, int rate)
    {
        if (rate == VoiceSignal.SampleRate) return samples;
        var source = new WdlResamplingSampleProvider(new Samples(samples, rate), VoiceSignal.SampleRate);
        var output = new List<float>((int)((long)samples.Length * VoiceSignal.SampleRate / rate) + 1024);
        var block = new float[VoiceSignal.SampleRate];
        int read;
        while ((read = source.Read(block, 0, block.Length)) > 0) output.AddRange(block.AsSpan(0, read));
        return [.. output];
    }

    internal sealed class Samples(float[] samples, int rate) : ISampleProvider
    {
        private int _position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            int read = Math.Min(count, samples.Length - _position);
            // NAudio's SampleToWaveProvider can expose a byte[] as a float[].
            // Copy the PCM bytes so both that buffer and normal float arrays work.
            Buffer.BlockCopy(samples, _position * sizeof(float), buffer, offset * sizeof(float), read * sizeof(float));
            _position += read;
            return read;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { _process.Dispose(); }
    }
}
