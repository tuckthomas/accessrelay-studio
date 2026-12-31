using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using NAudio.Wave;

namespace AccessRelayStudio.Audio;

/// <summary>The optional pack owns its CPU runtime. Only bounded PCM and
/// plain text cross the process boundary. No profile paths or command shell.</summary>
internal sealed class NeuralNarrationVoice : INarrationVoice
{
    private const string Host = "AccessRelay.NarrationHost.exe";
    private readonly Process _process;
    internal int WorkerId => _process.Id;
    private readonly Stream _input, _output;

    internal static bool IsInstalled(string directory) =>
        (RemotePlay.RustEngineSpeech.Enabled
            ? File.Exists(RemotePlay.RustEngineSpeech.Host) && File.Exists(Path.Combine(directory, "sherpa-onnx-c-api.dll"))
                && File.Exists(Path.Combine(directory, "onnxruntime.dll"))
            : File.Exists(Path.Combine(directory, Host))) && File.Exists(Path.Combine(directory, "English", "model.fp32.onnx"))
        && File.Exists(Path.Combine(directory, "English", "lexicon-en-us.txt"));

    internal static bool HasProfiles(string directory) =>
        File.Exists(Path.Combine(directory, "Profiles", "lm_main.int8.onnx"));

    private NeuralNarrationVoice(string directory)
    {
        var start = new ProcessStartInfo(Path.Combine(directory, Host))
        {
            WorkingDirectory = directory, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        };
        start.ArgumentList.Add("--studio-narration-v1");
        _process = Process.Start(start) ?? throw new InvalidDataException("The narration voice pack could not start.");
        _process.BeginErrorReadLine(); // Drain native diagnostics without logging text or file names.
        _input = _process.StandardInput.BaseStream;
        _output = _process.StandardOutput.BaseStream;
    }

    private static (int Rate, byte[] Samples) ReadReference(string reference)
    {
        using var wav = new WaveFileReader(reference);
        int rate = wav.WaveFormat.SampleRate;
        if (wav.WaveFormat.Encoding != WaveFormatEncoding.Pcm || wav.WaveFormat.Channels != 1 ||
            wav.WaveFormat.BitsPerSample != 16 || rate is < 8000 or > 48000 || wav.Length < rate * 2L)
            throw new InvalidDataException("Select a saved voice with at least a second of clear speech.");
        var samples = new byte[(int)Math.Min(rate * 20L, wav.Length)];
        wav.ReadExactly(samples);
        return (rate, samples);
    }

    internal static async Task<NeuralNarrationVoice> OpenAsync(string directory, string id, string? reference, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // A zero reference rate selects a bundled speaker. Positive rates
        // precede a bounded block of mono PCM for saved profiles only.
        var (rate, samples) = reference == null ? (0, Array.Empty<byte>()) : ReadReference(reference);
        var voice = new NeuralNarrationVoice(directory);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            using var registration = deadline.Token.Register(voice.Terminate);
            await voice.WriteIntAsync(rate).ConfigureAwait(false);
            int value = rate == 0 ? (id == "kitten:jasper" ? 0 : 3) : samples.Length / 2;
            await voice.WriteIntAsync(value).ConfigureAwait(false);
            if (rate != 0) await voice._input.WriteAsync(samples).ConfigureAwait(false);
            await voice._input.FlushAsync().ConfigureAwait(false);
            if (await voice.ReadIntAsync().ConfigureAwait(false) != 24000) throw new IOException();
            cancellation.ThrowIfCancellationRequested();
            return voice;
        }
        catch (Exception)
        {
            voice.Dispose();
            cancellation.ThrowIfCancellationRequested();
            throw new InvalidDataException("The voice pack did not start. Reinstall it or select a Windows voice.");
        }
    }

    private Task WriteIntAsync(int number)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, number);
        return _input.WriteAsync(bytes, 0, 4);
    }

    private async Task<int> ReadIntAsync()
    {
        var bytes = new byte[4];
        await _output.ReadExactlyAsync(bytes).ConfigureAwait(false);
        return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }

    public async Task RenderAsync(string text, int rate, Action<byte[]> write, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var timeout = deadline.Token.Register(Terminate);
        var request = Encoding.UTF8.GetBytes(text);
        await WriteIntAsync(request.Length).ConfigureAwait(false);
        await _input.WriteAsync(request).ConfigureAwait(false);
        await _input.FlushAsync().ConfigureAwait(false);
        using var cancel = cancellation.Register(() =>
        {
            try
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                _input.Write(new byte[4]);
                _input.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        });
        int total = 0;
        while (true)
        {
            int count = await ReadIntAsync().ConfigureAwait(false);
            if (count == 0) break;
            if (count < 0 || count > 24000 * 30 - total)
                throw new InvalidDataException("The voice pack could not speak this message.");
            total += count;
            var block = new byte[count * 2];
            await _output.ReadExactlyAsync(block).ConfigureAwait(false);
            // Drain a cancelled request through its end marker so the same
            // voice can speak the next target without a cold model load.
            if (!cancellation.IsCancellationRequested)
            {
                try { write(block); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
        }
        cancellation.ThrowIfCancellationRequested();
    }

    private void Terminate()
    {
        try { if (!_process.HasExited) _process.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        try { _input.Dispose(); if (!_process.WaitForExit(200)) Terminate(); }
        finally { _process.Dispose(); }
    }
}
