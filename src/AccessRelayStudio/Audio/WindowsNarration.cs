using System.Diagnostics;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace EliteScriptStudio.Audio;

internal sealed record NarrationChoice(string Id, string Label);
internal sealed record NarrationChoices(NarrationChoice[] Voices, bool PackInstalled, bool ProfilesInstalled, string? Warning);

// This catalog never starts a microphone, a speech recognizer or an AI model.
internal sealed class NarrationVoices(VoiceProfiles profiles, string pack)
{
    internal NarrationChoices Choices()
    {
        var voices = new List<NarrationChoice> { new("windows", "Windows default") };
        string? warning = null;
        try
        {
            using var speech = new SpeechSynthesizer();
            foreach (var voice in speech.GetInstalledVoices().Where(v => v.Enabled))
                voices.Add(new("windows:" + voice.VoiceInfo.Name, $"{voice.VoiceInfo.Name} ({voice.VoiceInfo.Culture.Name})"));
        }
        catch (Exception) { warning = "Windows speech voices could not be listed."; }
        bool installed = NeuralNarrationVoice.IsInstalled(pack);
        bool canUseProfiles = installed && NeuralNarrationVoice.HasProfiles(pack);
        if (installed)
        {
            voices.Add(new("kitten:jasper", "Jasper · English"));
            voices.Add(new("kitten:luna", "Luna · English"));
        }
        if (canUseProfiles)
        {
            try
            {
                foreach (var profile in profiles.LoadAll().Where(p => p.ReferencePath != null))
                    voices.Add(new($"pocket:profile:{profile.Id:N}", $"{profile.Name} · Saved voice"));
            }
            catch (Exception) { warning = "Saved voice profiles could not be listed."; }
        }
        return new(voices.ToArray(), installed, canUseProfiles, warning);
    }

    internal async Task<INarrationVoice> OpenAsync(NarrationSettings settings, CancellationToken cancellation)
    {
        if (!settings.Neural) return new WindowsNarrationVoice(settings.Voice);
        if (!NeuralNarrationVoice.IsInstalled(pack))
            throw new InvalidDataException("The English voice pack is unavailable. Install the pack or choose a Windows voice.");
        string? reference = null;
        if (settings.ProfileId is { } id)
        {
            if (!NeuralNarrationVoice.HasProfiles(pack))
                throw new InvalidDataException("Install saved-voice support or select a different voice.");
            reference = profiles.LoadAll().FirstOrDefault(p => p.Id == id)?.ReferencePath;
            if (reference == null || !File.Exists(reference))
                throw new InvalidDataException("This reference voice is unavailable. Choose another voice in Settings.");
        }
        return await NeuralNarrationVoice.OpenAsync(pack, settings.Voice, reference, cancellation).ConfigureAwait(false);
    }

    internal static bool NarratorRunning()
    {
        // Narrator does not set SPI_GETSCREENREADER. Check only our session
        // when a request arrives. Never stop or reconfigure a screen reader.
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName("Narrator");
        try { return processes.Any(p => p.SessionId == current.SessionId); }
        catch (InvalidOperationException) { return false; }
        finally { foreach (var process in processes) process.Dispose(); }
    }
}

internal sealed class WindowsNarrationVoice : INarrationVoice
{
    private readonly SpeechSynthesizer _speech = new();

    internal WindowsNarrationVoice(string id)
    {
        try
        {
            _speech.SetOutputToNull();
            if (id != "windows") _speech.SelectVoice(id[8..]);
            _ = _speech.Voice ?? throw new InvalidDataException();
        }
        catch (Exception)
        {
            _speech.Dispose();
            throw new InvalidDataException("This Windows voice is unavailable. Choose another narration voice.");
        }
    }

    public async Task RenderAsync(string text, int rate, Action<byte[]> write, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var pcm = new MemoryStream();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(object? sender, SpeakCompletedEventArgs e)
        {
            if (e.Error != null) finished.TrySetException(e.Error);
            else if (e.Cancelled) finished.TrySetCanceled(cancellation);
            else finished.TrySetResult();
        }
        _speech.Rate = rate;
        _speech.SetOutputToAudioStream(pcm, new SpeechAudioFormatInfo(24000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        _speech.SpeakCompleted += Completed;
        try
        {
            _speech.SpeakAsync(new Prompt(text, SynthesisTextFormat.Text));
            using var cancel = cancellation.Register(_speech.SpeakAsyncCancelAll);
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            write(pcm.ToArray());
        }
        finally
        {
            _speech.SpeakCompleted -= Completed;
            if (!finished.Task.IsCompleted) _speech.SpeakAsyncCancelAll();
            _speech.SetOutputToNull();
        }
    }

    public void Dispose() => _speech.Dispose();
}

// Retain only the PCM chunks still being played. A short label must not
// allocate a 30-second audio buffer on every switch or keyboard move.
internal sealed class NarrationPcm(CancellationToken stop) : IWaveProvider
{
    private readonly Queue<byte[]> _chunks = new();
    private int _offset, _bytes;
    private bool _complete;
    public WaveFormat WaveFormat { get; } = new(24000, 16, 1);

    internal void Add(byte[] block)
    {
        lock (_chunks)
        {
            if (_complete || block.Length % 2 != 0 || block.Length > 30 * 48000 - _bytes)
                throw new InvalidDataException("The narration voice returned invalid audio.");
            if (block.Length > 0) _chunks.Enqueue(block);
            _bytes += block.Length;
        }
    }

    internal void Complete() { lock (_chunks) _complete = true; }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (stop.IsCancellationRequested) return 0;
        lock (_chunks)
        {
            int copied = 0;
            while (copied < count && _chunks.TryPeek(out var block))
            {
                int length = Math.Min(count - copied, block.Length - _offset);
                Buffer.BlockCopy(block, _offset, buffer, offset + copied, length);
                copied += length;
                _offset += length;
                if (_offset == block.Length) { _chunks.Dequeue(); _offset = 0; }
            }
            if (_complete) return copied;
            // A streaming voice can pause between chunks without ending playback.
            Array.Clear(buffer, offset + copied, count - copied);
            return count;
        }
    }
}

// Output only. Use the default multimedia renderer, independently of a
// voice preview, virtual microphone and the player's game-audio controls.
internal sealed class NarrationSpeaker(int volume, CancellationToken stop) : INarrationOutput
{
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly NarrationPcm _buffer = new(stop);
    private MMDevice? _endpoint;
    private WasapiOut? _sink;

    public void Write(byte[] samples)
    {
        stop.ThrowIfCancellationRequested();
        _buffer.Add(samples);
        if (_sink == null)
        {
            using var devices = new MMDeviceEnumerator();
            _endpoint = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _sink = new WasapiOut(_endpoint, AudioClientShareMode.Shared, true, 30);
            _sink.PlaybackStopped += (_, e) =>
            {
                if (e.Exception != null) _finished.TrySetException(e.Exception);
                else _finished.TrySetResult();
            };
            var samplesAtVolume = new VolumeSampleProvider(_buffer.ToSampleProvider()) { Volume = volume / 100f };
            _sink.Init(samplesAtVolume.ToWaveProvider());
            stop.ThrowIfCancellationRequested();
            _sink.Play();
        }
    }

    public async Task DrainAsync(CancellationToken cancellation)
    {
        if (_sink == null) return;
        _buffer.Complete();
        await _finished.Task.WaitAsync(TimeSpan.FromSeconds(35), cancellation).ConfigureAwait(false);
    }

    public void Dispose()
    {
        try { _sink?.Dispose(); }
        finally { _endpoint?.Dispose(); }
    }
}
