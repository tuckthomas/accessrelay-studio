using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Audio;

// Private replay fixture for Rust's ignored managed_recording_parity test.
// VoiceRecording.Capture drives VoiceSignal and VoiceEffectsProcessor in memory.
internal static class RustAudioReference
{
    internal static void Write(string path)
    {
        var flat = new VoiceSettings(VoicePreset.Clean, 0, 0, false);
        (string Name, VoiceSettings Settings)[] cases =
        [
            ("clean", flat),
            ("gain", flat with { GainDb = 6 }),
            ("muted", flat with { Muted = true, Effects = new() { Echo = 1 } }),
            ("bypass", flat with { PitchSemitones = 4, Effects = new() { Bypass = true, Robot = 1 } }),
            ("gate-compressor", flat with { Effects = new() { GateThresholdDb = -36, CompressorThresholdDb = -12, CompressorRatio = 4 } }),
            ("robot-drive", flat with { Effects = new() { Robot = .75, RobotHz = 96, Distortion = .5 } }),
            ("bitcrusher", flat with { Effects = new() { BitDepth = 6, DownsampleHz = 8000 } }),
            ("echo", flat with { Effects = new() { Echo = .75, EchoMs = 100, EchoFeedback = .5, Mix = .75 } })
        ];
        // Two broadband bursts with quiet gaps, an impulse and both limiter polarities.
        float[] input = new float[VoiceSignal.SampleRate * 2 / 5];
        uint seed = 0x78123456;
        for (int i = 0; i < input.Length; i++)
        {
            seed = unchecked(seed * 1664525u + 1013904223u);
            if (i is (>= 240 and < 3900) or (>= 9600 and < 12400))
                input[i] = ((int)(seed >> 16) - 32768) / 65536f;
        }
        input[0] = .75f;
        input[478] = 1f;
        input[480] = -1f;
        int[] batches = [13, 9600, 29, 720, 1, 511];
        using var file = new FileStream(Path.GetFullPath(path), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(file);
        writer.Write("ARAUD001"u8);
        writer.Write(VoiceSignal.SampleRate);
        writer.Write(input.Length);
        writer.Write(MemoryMarshal.AsBytes(input.AsSpan()));
        writer.Write(cases.Length);
        foreach (var (name, settings) in cases)
        {
            if (!settings.IsValid) throw new InvalidDataException($"Invalid voice fixture {name}.");
            var signal = new VoiceSignal(settings, primeMilliseconds: 0);
            var take = new VoiceRecording(maxSeconds: 1);
            for (int offset = 0, batch = 0; offset < input.Length; batch++)
            {
                int count = Math.Min(batches[batch % batches.Length], input.Length - offset);
                if (!take.Capture(signal, input.AsSpan(offset, count)))
                    throw new InvalidDataException($"Truncated voice reference {name}.");
                offset += count;
            }
            float[] output = take.Samples;
            if (signal.BufferedSamples != 0 || output.Length != input.Length ||
                output.Any(x => !float.IsFinite(x) || Math.Abs(x) > .981f) ||
                (settings.Muted ? output.Any(x => x != 0) : output.All(x => x == 0)))
                throw new InvalidDataException($"Invalid voice reference {name}.");
            byte[] header = JsonSerializer.SerializeToUtf8Bytes(new { name, settings }, JsonSerializerOptions.Web);
            writer.Write(header.Length);
            writer.Write(header);
            writer.Write(MemoryMarshal.AsBytes(output.AsSpan()));
        }
        Console.WriteLine($"Wrote {cases.Length} managed voice references, {input.Length} mono samples each.");
    }
}
