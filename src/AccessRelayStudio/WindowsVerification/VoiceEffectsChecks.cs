using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Desktop;

internal static class VoiceEffectsChecks
{
    internal static void Run()
    {
        var flat = new VoiceSettings(VoicePreset.Clean, 0, 0, false);
        var legacy = JsonSerializer.Deserialize<VoiceSettings>("{\"Preset\":0,\"PitchSemitones\":0,\"GainDb\":0,\"Muted\":false}")!;
        Check(legacy.IsValid && legacy.Effects.Mix == 1, "Old voices no longer load with neutral effects.");
        Check(!(flat with { Effects = new() { PreEqDb = [0] } }).IsValid, "Invalid EQ accepted.");
        Check(!(flat with { Effects = new() { EchoFeedback = double.NaN } }).IsValid, "Nonfinite effect accepted.");
        float[] input = Tone(220, 48000);
        float[] neutral = Render(input, flat);
        Check(Difference(input, neutral) < 1e-6, "Neutral effects change the original voice.");
        var effects = new Dictionary<string, VoiceEffects>
        {
            ["timbre"] = new() { FormantSemitones = 5 }, ["pre EQ"] = new() { PreEqDb = [0, 0, 0, 12, 0, 0, 0, 0, 0, 0] },
            ["post EQ"] = new() { PostEqDb = [0, 0, 0, -12, 0, 0, 0, 0, 0, 0] }, ["low cut"] = new() { LowCutHz = 350 },
            ["gate"] = new() { GateThresholdDb = -10 }, ["compressor"] = new() { CompressorThresholdDb = -35, CompressorRatio = 8 },
            ["noise reduction"] = new() { NoiseReduction = 1 }, ["robot"] = new() { Robot = 1 }, ["distortion"] = new() { Distortion = .8 },
            ["bitcrusher"] = new() { BitDepth = 4, DownsampleHz = 4000 }, ["chorus"] = new() { Chorus = .7 },
            ["phaser"] = new() { Phaser = .8 }, ["vibrato"] = new() { Vibrato = .8 }, ["tremolo"] = new() { Tremolo = .8 },
            ["gapper"] = new() { Gapper = 1 }, ["growl"] = new() { Growl = .8 }, ["nasal"] = new() { Nasal = .8 },
            ["breathy"] = new() { Breathy = .8 }, ["underwater"] = new() { Underwater = .8 },
            ["harmony"] = new() { Harmony = .8 }, ["detune"] = new() { Detune = .8 },
            ["echo"] = new() { Echo = .8 }, ["reverb"] = new() { Reverb = .8 },
            ["monotone"] = new() { Monotone = .8 }, ["expressive pitch"] = new() { Hypertone = .8 },
            ["diode"] = new() { Diode = .8 }, ["animal"] = new() { Animal = .8 }
        };
        foreach (var (name, effect) in effects)
        {
            Check(effect.IsValid, $"Default {name} configuration is invalid.");
            var rendered = Render(input, flat with { Effects = effect });
            Check(rendered.All(value => float.IsFinite(value) && Math.Abs(value) <= .981f), $"{name} produced invalid or unclipped audio.");
            Check(Difference(neutral, rendered) > 1e-4, $"{name} does not process audio.");
        }
        CheckEqualizers(flat);
        CheckCleanup(flat);
        CheckCharacterAndSpace(flat);
        float[] sibilant = Tone(6500, 48000, .4f);
        Check(Energy(Render(sibilant, flat with { Effects = new() { DeEsser = 1 } })) < Energy(sibilant) * .8,
            "De-esser did not attenuate high-frequency speech.");
        float[] hum = Tone(60, 48000);
        Check(Energy(Render(hum, flat with { Effects = new() { HumHz = 60 } })) < Energy(hum) * .05,
            "Hum filter did not remove mains noise.");
        float[] pitched = Render(input, flat with { PitchSemitones = 12 });
        Check(PowerAt(pitched, 440) > PowerAt(pitched, 220) * 4, "Pitch does not shift the fundamental independently.");
        float[] formanted = Render(input, flat with { Effects = new() { FormantSemitones = 5 } });
        Check(PowerAt(formanted, 220) > PowerAt(formanted, 440) * 4, "Timbre control changes the fundamental pitch.");
        var noiseSource = new Random(17);
        float[] noise = Enumerable.Range(0, 144000).Select(_ => (noiseSource.NextSingle() * 2 - 1) * .03f).ToArray();
        Check(Energy(Render(noise, flat with { Effects = new() { NoiseReduction = 1 } })) < Energy(noise) * .9,
            "Adaptive reduction did not attenuate stationary noise.");
        float[] impulse = new float[24000]; impulse[0] = .4f;
        float[] echo = Render(impulse, flat with { Effects = new() { Echo = 1, EchoMs = 100, EchoFeedback = .5 } });
        Check(echo.Skip(4700).Take(300).Max(Math.Abs) > .1 && echo.Skip(9500).Take(300).Max(Math.Abs) > .05,
            "Echo does not produce timed, decaying repetitions.");
        float[] octave = Render(input, flat with { Effects = new() { Diode = 1, OctaveUp = true } });
        Check(PowerAt(octave, 440) > PowerAt(octave, 220) * 4, "Diode octave-up mode does not double the register.");
        var monotone = new VoiceProsody(); var expressive = new VoiceProsody();
        double monoCorrection = 0, expressiveCorrection = 0;
        double phase = 0;
        for (int i = 0; i < 100; i++)
        {
            float[] changingPitch = new float[480];
            for (int frame = 0; frame < changingPitch.Length; frame++)
            {
                changingPitch[frame] = .2f * (float)Math.Sin(phase);
                phase = (phase + Math.Tau * (i < 60 ? 180 : 270) / 48000) % Math.Tau;
            }
            float[] other = (float[])changingPitch.Clone();
            monoCorrection = monotone.Process(changingPitch, 480, 1, 0);
            expressiveCorrection = expressive.Process(other, 480, 0, 1);
        }
        Check(monoCorrection < -1 && expressiveCorrection > 1, "Pitch variation modes do not flatten/expand detected intonation.");

        using var samples = new VoiceTestBuffer(flat);
        var live = samples.Signal;
        live.SetSettings(flat with { Effects = new() { Robot = 1 } });
        Check(Difference(samples.Read(input), neutral) > .01, "Live edits require restarting the audio path.");
        live.SetSettings(flat with { Effects = new() { Bypass = true, Echo = 1, Reverb = 1, FormantSemitones = 9 }, PitchSemitones = 12 });
        Check(Difference(samples.Read(input), input) < 1e-6, "Bypass still processes the voice.");
        live.SetSettings(flat with { Muted = true, Effects = new() { Echo = 1, Reverb = 1 } });
        Check(samples.Read(input).All(value => value == 0), "Mute leaked audio.");
        live.SetSettings(flat with { Effects = new() { Echo = 1, Reverb = 1 } });
        Check(samples.Read(new float[48000]).All(value => value == 0), "Unmute replayed speech from the muted interval.");

        // Microphone batches can exceed the 60 ms live queue. A recorded take must keep every sample of them.
        var recording = new VoiceRecording();
        var recorded = new VoiceSignal(flat, primeMilliseconds: 0);
        for (int at = 0; at < input.Length; at += 9600)
            Check(recording.Capture(recorded, input.AsSpan(at, 9600)), "A short recording reported that it was full.");
        Check(recording.Milliseconds == 1000 && Difference(recording.Samples, input) < 1e-6, "Recording lost or changed the processed voice.");
        var affected = new VoiceRecording();
        affected.Capture(new VoiceSignal(flat with { Effects = new() { Robot = 1 } }, primeMilliseconds: 0), input);
        Check(affected.Samples.Length == input.Length && Difference(affected.Samples, input) > .01, "Recording bypassed the voice effects.");
        var limited = new VoiceRecording(maxSeconds: 1);
        var limitedSignal = new VoiceSignal(flat, primeMilliseconds: 0);
        Check(limited.Capture(limitedSignal, input) && !limited.Capture(limitedSignal, input) && limited.Samples.Length == 48000,
            "Recording did not stop at its length limit.");

        string directory = Path.Combine(Path.GetTempPath(), "AccessRelayVoiceEffects-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new VoiceProfiles(directory);
            var profile = store.SaveEffects("Live FX check", flat with { Effects = new() { Echo = .6, FormantSemitones = 3, PostEqDb = [1, 2, 3, 4, 5, -1, -2, -3, -4, -5] } });
            var restored = store.LoadAll().Single(item => item.Id == profile.Id).Effects!;
            Check(restored.Effects.Echo == .6 && restored.Effects.FormantSemitones == 3 && restored.Effects.PostEqDb[9] == -5,
                "Saved voices lost the effects chain.");
            store.Delete(profile.Id); File.Delete(Path.Combine(directory, "selection.json")); Directory.Delete(directory);
        }
        finally { if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory); }
        Console.WriteLine("SUCCESS: live DSP, both 10-band EQs, cleanup, character, space, pitch/timbre, bypass, mute, recorded takes and profile persistence.");
    }

    private static void CheckEqualizers(VoiceSettings flat)
    {
        int[] frequencies = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
        using var live = new VoiceTestBuffer(flat);
        double worstError = 0;
        foreach (bool pre in new[] { true, false })
        {
            for (int i = 0; i < frequencies.Length; i++)
            {
                var tone = Tone(frequencies[i], 24000, .03f);
                foreach (int gain in new[] { 12, -12 })
                {
                    double[] curve = new double[10];
                    curve[i] = gain;
                    live.Signal.SetSettings(flat with { Effects = pre ? new() { PreEqDb = curve } : new() { PostEqDb = curve } });
                    double measured = 10 * Math.Log10(Energy(live.Read(tone)) / Energy(tone));
                    worstError = Math.Max(worstError, Math.Abs(measured - gain));
                    Check(Math.Abs(measured - gain) < .15, $"EQ at {frequencies[i]} Hz requested {gain} dB, measured {measured:F2} dB.");
                }
            }
        }
        using var request = JsonDocument.Parse("""
            {"preset":"clean","pitchSemitones":0,"gainDb":0,"muted":false,"effects":{
              "preEqDb":[0,0,0,0,0,-12,0,0,0,0],"postEqDb":[0,0,0,0,0,6,0,0,0,0],"bypassPreEq":true}}
            """);
        var config = request.RootElement.Read<VoiceSettings>();
        var reference = Tone(1000, 24000, .03f);
        foreach (var (pre, post, gain) in new[] { (true, false, 6), (false, true, -12), (false, false, -6), (true, true, 0) })
        {
            live.Signal.SetSettings(config with { Effects = config.Effects with { BypassPreEq = pre, BypassPostEq = post } });
            double db = 10 * Math.Log10(Energy(live.Read(reference)) / Energy(reference));
            Check(Math.Abs(db - gain) < .1, "Live EQ comparison lost a curve or affected the other EQ.");
        }
        Console.WriteLine($"Pre/post EQ at +/-12 dB: worst center gain error {worstError:F3} dB.");
    }

    private static void CheckCleanup(VoiceSettings flat)
    {
        float[] Apply(float[] source, VoiceEffects fx) => Render(source, flat with { Effects = fx });
        var quiet = Tone(200, 48000, .004f);
        var speech = Tone(200, 48000, .08f);
        foreach (int hz in new[] { 50, 60 })
        {
            var buzz = Tone(hz, 48000).Zip(Tone(hz * 2, 48000), (a, b) => a + b).ToArray();
            Check(Energy(Apply(buzz, new() { HumHz = hz })) < .01 * Energy(buzz), $"Hum reduction left the {hz} Hz fundamental or harmonic.");
        }
        var rumble = Tone(40, 48000);
        Check(Energy(Apply(rumble, new() { LowCutHz = 80 })) < .1 * Energy(rumble), "Low cut did not remove rumble.");
        var gate = new VoiceEffects { GateThresholdDb = -45, Breathy = .5 };
        Check(Apply(quiet, gate).All(x => x == 0), "Breathy regenerated sound behind a closed gate.");
        Check(Energy(Apply(speech, gate with { Breathy = 0 })) > .98 * Energy(speech), "Gate chopped voiced input.");
        var compressor = new VoiceEffects { CompressorThresholdDb = -32, CompressorRatio = 3 };
        double compression = 10 * Math.Log10(Energy(Apply(speech, compressor)) / Energy(speech));
        Check(compression is > -7 and < -6 && Difference(Apply(quiet, compressor), quiet) < 1e-6, "Compressor threshold or ratio is incorrect.");
        var hiss = Tone(6500, 48000, .04f).Zip(Tone(500, 48000, .04f), (a, b) => a + b).ToArray();
        var deEssed = Apply(hiss, new() { DeEsser = .5 });
        double essDb = 10 * Math.Log10(PowerAt(deEssed, 6500) / PowerAt(hiss, 6500));
        Check(essDb < -4 && PowerAt(deEssed, 500) > .95 * PowerAt(hiss, 500), "De-esser missed quiet sibilance or ducked the entire voice.");
        Console.WriteLine($"De-esser at 50%: {essDb:F2} dB at 6500 Hz.");

        var random = new Random(17);
        var noise = Enumerable.Range(0, 144000).Select(_ => random.NextSingle() * .01f - .005f).ToArray();
        var voiced = Tone(200, noise.Length, .04f);
        var noisy = voiced.Zip(noise, (a, b) => a + b).ToArray();
        double last = 0;
        foreach (double amount in new[] { .5, 1.0 })
        {
            var cleaned = Apply(noisy, new() { NoiseReduction = amount });
            // Compare like samples after buffering. A mere time shift must not pass.
            var residual = cleaned.Skip(SpectralVoiceFilter.LatencySamples).Zip(voiced, (a, b) => a - b).ToArray();
            double db = 10 * Math.Log10(Energy(residual[24000..]) / Energy(noise[24000..]));
            Check(db < last - 4 && PowerAt(cleaned, 200) > .95 * PowerAt(voiced, 200), "Noise reduction failed to separate a voiced tone from stationary noise.");
            Console.WriteLine($"Noise reduction at {amount:P0}: residual {db:F2} dB.");
            last = db;
        }
        float[] harmonics = Enumerable.Range(0, 96000).Select(i => (float)Enumerable.Range(1, 10)
            .Sum(h => .008 * Math.Sin(Math.Tau * 180 * h * i / 48000) / Math.Sqrt(h))).ToArray();
        var retained = Apply(harmonics, new() { NoiseReduction = 1 });
        Check(Energy(retained) > .9 * Energy(harmonics), "Sustained harmonics were learned as noise.");
        // A brief, loud unvoiced consonant should not raise the floor over the following softer sound.
        var burst = (float[])noise.Clone();
        for (int i = 48000; i < 52800; i++) burst[i] *= 30;
        for (int i = 52800; i < 62400; i++) burst[i] *= 5;
        var reduced = Apply(burst, new() { NoiseReduction = 1 })[SpectralVoiceFilter.LatencySamples..];
        double retainedPower = reduced[55200..61200].Sum(x => x * x) / burst[55200..61200].Sum(x => x * x);
        Check(retainedPower > .7, "A loud consonant caused the following softer sound to be suppressed.");
    }

    private static void CheckCharacterAndSpace(VoiceSettings flat)
    {
        var quiet = Tone(200, 48000, .008f);
        float[] Apply(VoiceEffects fx) => Render(quiet, flat with { Effects = fx });
        double fundamental = PowerAt(quiet, 200);
        var animal = Apply(new() { Animal = .7, AnimalDelayMs = 200 });
        Check(quiet.AsSpan(0, 9600).SequenceEqual(animal.AsSpan(0, 9600)) && PowerAt(animal, 224) > .1 * fundamental,
            "Animal failed to modulate quiet speech at the specified onset.");
        var distorted = Apply(new() { Distortion = .4, Drive = 4 });
        Check(PowerAt(distorted, 600) > .01 * fundamental && Energy(distorted) < 2 * Energy(quiet), "Distortion only increased volume.");
        var crushed = Apply(new() { BitDepth = 4 });
        Check(Energy(crushed) > .7 * Energy(quiet) && Difference(crushed, quiet) > .0001, "Bit reduction silenced quiet audio or had no effect.");
        Check(PowerAt(Apply(new() { Growl = .5 }), 232) > .02 * fundamental, "Growl lacks modulation.");
        Check(PowerAt(Apply(new() { Harmony = .5 }), 300) > .02 * fundamental, "Harmony lacks the selected fifth.");
        Check(PowerAt(Apply(new() { Robot = .8 }), 280) > .1 * fundamental, "Robot lacks its upper sideband.");
        Check(PowerAt(Apply(new() { Detune = .4 }), 202) > .05 * fundamental, "Detune lacks a second voice.");
        Check(PowerAt(Apply(new() { Vibrato = .4 }), 205) > .05 * fundamental, "Vibrato lacks pitch modulation.");
        Check(PowerAt(Apply(new() { Tremolo = .5 }), 205) > .01 * fundamental, "Tremolo lacks amplitude modulation.");
        Check(Apply(new() { Gapper = 1 }).Count(x => x == 0) >= 23990, "Gapper left audio in the gaps.");
        Check(PowerAt(Apply(new() { Phaser = .5 }), 200) < .9 * fundamental, "Phaser missed the vocal range.");
        Check(PowerAt(Apply(new() { Chorus = .4 }), 200) < .8 * fundamental, "Chorus lacks a modulated voice.");
        var nasal = Tone(1250, 48000, .01f);
        Check(Energy(Render(nasal, flat with { Effects = new() { Nasal = .4 } })) > 4 * Energy(nasal), "Nasal failed to emphasize vocal mids.");
        var upper = Tone(4000, 48000, .04f);
        Check(Energy(Render(upper, flat with { Effects = new() { Underwater = .8 } })) < .15 * Energy(upper), "Underwater left the upper range intact.");
        var held = Apply(new() { DownsampleHz = 4000 });
        Check(held.Zip(held.Skip(1), (a, b) => a == b).Count(equal => equal) >= 44000, "Resampling failed to hold samples.");
        float[] impulse = new float[48000]; impulse[0] = .25f;
        var echo = Render(impulse, flat with { Effects = new() { Echo = .5, EchoMs = 100, EchoFeedback = .5 } });
        Check(echo[4800] == .125f && echo[9600] == .0625f, "Echo delay or feedback drifts between repeats.");
        var small = Render(impulse, flat with { Effects = new() { Reverb = .4, ReverbSize = .15 } });
        var large = Render(impulse, flat with { Effects = new() { Reverb = .4, ReverbSize = .85 } });
        Check(large.Skip(12000).Count(x => Math.Abs(x) > 1e-5) > 4000 && Energy(large) > Energy(small) * 10,
            "Reverb has a sparse tail or the room size fails to change the decay.");
        using var live = new VoiceTestBuffer(flat);
        var chain = flat with { Preset = VoicePreset.Warm, Effects = new() { LowCutHz = 80, HumHz = 60, Echo = .5, Reverb = .4,
            PreEqDb = [0, 0, 0, 12, 0, 0, 0, 0, 0, 0], PostEqDb = [0, 0, 0, 0, -8, 0, 0, 0, 0, 0] } };
        live.Signal.SetSettings(chain);
        live.Read(quiet);
        live.Signal.SetSettings(chain with { Muted = true });
        live.Read(quiet);
        live.Signal.SetSettings(chain);
        Check(live.Read(new float[48000]).All(x => x == 0), "Filters or delay lines replayed old samples after mute.");
    }

    private sealed class VoiceTestBuffer(VoiceSettings settings) : IDisposable
    {
        public VoiceSignal Signal { get; } = new(settings, bufferMilliseconds: 80, primeMilliseconds: 0);
        public float[] Read(float[] input)
        {
            float[] output = new float[input.Length];
            for (int at = 0; at < input.Length; at += 480)
            {
                int count = Math.Min(480, input.Length - at);
                Signal.Write(input.AsSpan(at, count)); Signal.Read(output, at, count);
            }
            return output;
        }
        public void Dispose() { }
    }
    private static float[] Render(float[] input, VoiceSettings settings) { using var test = new VoiceTestBuffer(settings); return test.Read(input); }
    private static float[] Tone(double frequency, int count, float amplitude = .2f) => Enumerable.Range(0, count).Select(i => amplitude * (float)Math.Sin(Math.Tau * frequency * i / 48000)).ToArray();
    private static double Difference(float[] a, float[] b) => a.Zip(b, (x, y) => Math.Abs(x - y)).Average();
    private static double Energy(float[] samples) => samples.Skip(12000).Select(value => value * (double)value).Average();
    private static double PowerAt(float[] samples, double frequency)
    {
        double real = 0, imaginary = 0;
        for (int i = 12000; i < samples.Length; i++) { real += samples[i] * Math.Cos(Math.Tau * frequency * i / 48000); imaginary += samples[i] * Math.Sin(Math.Tau * frequency * i / 48000); }
        return real * real + imaginary * imaginary;
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
