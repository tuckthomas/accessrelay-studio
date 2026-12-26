using System.Runtime.InteropServices;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Desktop;
using NAudio.Wave;

internal static class SoundboardChecks
{
    internal static void Run()
    {
        var board = new Soundboard(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        float[] samples = board.Read(board.Find(Soundboard.Duck));
        if (samples.Length == 0 || !samples.Any(s => Math.Abs(s) > .01f))
            throw new Exception("The built-in quack is silent.");

        // The speech resampler also reads directly into real float arrays.
        var floats = new float[66];
        var reader = new SpeechModelVoice.Samples(samples, VoiceSignal.SampleRate);
        if (reader.Read(floats, 1, 64) != 64 || !floats.AsSpan(1, 64).SequenceEqual(samples.AsSpan(0, 64)))
            throw new Exception("Incorrect float output for resampling.");

        // Exercise the byte-backed output buffers used by the WASAPI playback path.
        var source = new SpeechModelVoice.Samples(samples, VoiceSignal.SampleRate).ToWaveProvider();
        var expected = MemoryMarshal.AsBytes(samples.AsSpan());
        byte[] buffer = new byte[4104];
        int position = 0;
        while (position < expected.Length)
        {
            int read = source.Read(buffer, 4, 4096);
            if (read != Math.Min(4096, expected.Length - position) ||
                !buffer.AsSpan(4, read).SequenceEqual(expected.Slice(position, read)))
                throw new Exception($"Incorrect soundboard output at byte {position}.");
            position += read;
        }
        if (source.Read(buffer, 0, 4096) != 0) throw new Exception("Playback did not finish.");
        Console.WriteLine($"PASS: Duck Quack played through the wave provider ({position} bytes).");
    }
}
