using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AccessRelayStudio.Audio;

internal static class VoiceMusicRemoval
{
    public static bool IsAvailable => DialogueSeparatorModel.IsAvailable;

    public static Task<TemporaryVoiceClip> RemoveAsync(string sourcePath, TimeSpan start, TimeSpan end, CancellationToken cancellation) =>
        Task.Run(() => Remove(sourcePath, start, end, cancellation), cancellation);

    private static TemporaryVoiceClip Remove(string sourcePath, TimeSpan start, TimeSpan end, CancellationToken cancellation)
    {
        const int rate = VoiceProfiles.ReferenceSampleRate;
        var input = VoiceProfiles.ReadSelection(sourcePath, start, end, DialogueSeparatorModel.SampleRate, cancellation);
        var dialogue = DialogueSeparatorModel.Separate(input, cancellation);
        int expected = (int)Math.Round((end - start).TotalSeconds * rate);
        var samples = new WdlResamplingSampleProvider(new DialogueSamples(dialogue), rate);
        return WriteTemporary(rate, write =>
        {
            var buffer = new float[4096];
            for (int remaining = expected; remaining > 0;)
            {
                cancellation.ThrowIfCancellationRequested();
                int count = samples.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                if (count == 0) throw new InvalidDataException("The cleaned dialogue could not be resampled.");
                write(buffer, count);
                remaining -= count;
            }
        }, cancellation);
    }

    // Keep the model's full sample rate for training and decode to EOF, including fragmented video.
    internal static Task<TemporaryVoiceClip> RemoveRecordingAsync(string path, int maxMs, Action<int> progress, CancellationToken cancellation) =>
        Task.Run(() => WriteTemporary(DialogueSeparatorModel.SampleRate, write =>
            VoiceProfiles.IsolateRecording(path, maxMs, write, progress, cancellation), cancellation), cancellation);

    private static TemporaryVoiceClip WriteTemporary(int rate, Action<Action<float[], int>> produce, CancellationToken cancellation)
    {
        return TemporaryVoiceClip.Create(rate, stream =>
        {
            int written = 0;
            using var writer = new WaveFileWriter(stream, new WaveFormat(rate, 16, 1));
            float peak = 0;
            produce((buffer, count) =>
            {
                cancellation.ThrowIfCancellationRequested();
                for (int index = 0; index < count; index++)
                {
                    float value = buffer[index];
                    buffer[index] = float.IsFinite(value) ? Math.Clamp(value, -1, 1) : 0;
                    peak = Math.Max(peak, Math.Abs(buffer[index]));
                }
                writer.WriteSamples(buffer, 0, count);
                written += count;
            });
            if (peak <= 0.0001f)
                throw new InvalidDataException("No audible dialogue was found. Try another recording or uncheck Isolate dialogue.");
            return written;
        }, cancellation);
    }

    private sealed class DialogueSamples(float[] samples) : ISampleProvider
    {
        private int _position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(DialogueSeparatorModel.SampleRate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            int available = Math.Min(count, samples.Length - _position);
            samples.AsSpan(_position, available).CopyTo(buffer.AsSpan(offset));
            // Let the resampler finish the exact selected duration using silence beyond the endpoint.
            buffer.AsSpan(offset + available, count - available).Clear();
            _position += available;
            return count;
        }
    }
}
