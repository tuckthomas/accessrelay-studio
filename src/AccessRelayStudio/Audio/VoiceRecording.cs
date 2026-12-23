using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AccessRelayStudio.Audio;

/// <summary>One processed voice take, held in memory until the next recording or until Studio closes.</summary>
internal sealed class VoiceRecording(int maxSeconds = VoiceRecording.MaxSeconds)
{
    internal const int MaxSeconds = 300;
    private readonly int _capacity = maxSeconds * VoiceSignal.SampleRate;
    private readonly float[] _block = new float[VoiceSignal.SampleRate / 100];
    private readonly List<float> _samples = [];
    private int _count;

    public int Milliseconds => (int)(Volatile.Read(ref _count) * 1000L / VoiceSignal.SampleRate);
    public float[] Samples => [.. _samples];

    /// <summary>Runs the input through the live effects chain and keeps the result. Returns false once the take is full.</summary>
    public bool Capture(VoiceSignal signal, ReadOnlySpan<float> input)
    {
        // Small writes keep the live queue from dropping samples when the microphone delivers a large batch.
        while (!input.IsEmpty)
        {
            int count = Math.Min(input.Length, _block.Length);
            signal.Write(input[..count]);
            input = input[count..];
            while (signal.TryReadBlock(_block))
            {
                int kept = Math.Min(_block.Length, _capacity - _samples.Count);
                _samples.AddRange(_block.AsSpan(0, kept));
                Volatile.Write(ref _count, _samples.Count);
                if (kept < _block.Length)
                    return false;
            }
        }
        return true;
    }
}

internal sealed class VoiceRecordingPlayback : IDisposable
{
    private readonly MMDevice _device;
    private readonly WasapiOut _output;
    private string? _errorMessage;
    private int _complete;

    public VoiceRecordingPlayback(VoiceRecording recording, string outputId)
    {
        using var devices = new MMDeviceEnumerator();
        _device = devices.GetDevice(outputId);
        WasapiOut? output = null;
        try
        {
            if (_device.DataFlow != DataFlow.Render)
                throw new InvalidOperationException("Choose a playback device for the recording.");
            output = new WasapiOut(_device, AudioClientShareMode.Shared, true, 20);
            output.Init(new RecordedSamples(recording.Samples));
            output.PlaybackStopped += Stopped;
            _output = output;
            _output.Play();
        }
        catch
        {
            try { output?.Dispose(); }
            finally { _device.Dispose(); }
            throw;
        }
    }

    public bool IsPlaying => Volatile.Read(ref _complete) == 0;
    public string? ErrorMessage => Volatile.Read(ref _errorMessage);

    private void Stopped(object? sender, StoppedEventArgs args)
    {
        if (args.Exception is { } error)
            Volatile.Write(ref _errorMessage, VoiceSession.DescribeAudioError(error));
        Volatile.Write(ref _complete, 1);
    }

    public void Dispose()
    {
        _output.PlaybackStopped -= Stopped;
        try { _output.Dispose(); }
        finally { _device.Dispose(); }
    }

    private sealed class RecordedSamples(float[] samples) : IWaveProvider
    {
        private int _position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(VoiceSignal.SampleRate, 1);

        public int Read(byte[] buffer, int offset, int count)
        {
            int read = Math.Min(count / sizeof(float), samples.Length - _position);
            Buffer.BlockCopy(samples, _position * sizeof(float), buffer, offset, read * sizeof(float));
            _position += read;
            return read * sizeof(float);
        }
    }
}
