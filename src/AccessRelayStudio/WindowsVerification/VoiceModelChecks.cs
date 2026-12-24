using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using NAudio.Wave;

/// <summary>Installs real models from their publishers, then runs each one on speech the way Voice does.
/// The folder needs AccessRelay.VoiceHost.exe beside this program.</summary>
internal static class VoiceModelChecks
{
    internal static async Task RunAsync(string output, bool timed, string[] listings)
    {
        Directory.CreateDirectory(output);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new ModelHubClient(http);
        string reference = Path.Combine(output, "reference.wav"), spoken = Path.Combine(output, "spoken.wav");
        Speak(reference, 24_000, "The reference voice reads one calm sentence, so the model can learn how it sounds.");
        // Untimed models can need most of a minute per block on a processor. The short sentence still fills their whole window.
        Speak(spoken, VoiceSignal.SampleRate, timed ? "Pass the ball to the left wing, then set a screen near the top of the key." : "Pass the ball to the left wing.");
        float[] speech = Read(spoken);

        foreach (string id in listings)
        {
            var listing = AudioModelCatalog.Listings.Single(item => item.Id == id);
            await VoiceModelOption.Downloads.InstallAsync(client, listing.ToInstall(), (_, _, _) => { }, default);
            var option = VoiceModelOption.Installed().Single(item => item.Download?.Id == id);
            float[] result = await ConvertAsync(option, reference, speech);
            using (var file = new WaveFileWriter(Path.Combine(output, id + ".wav"), new WaveFormat(VoiceSignal.SampleRate, 16, 1)))
                file.WriteSamples(result, 0, result.Length);
            double level = Level(result), similarity = Similarity(speech, VoiceSignal.SampleRate, result, VoiceSignal.SampleRate);
            Console.WriteLine($"{id}: {result.Length / 48000.0:0.0} s from {speech.Length / 48000.0:0.0} s, level {level:0.000} from {Level(speech):0.000}, loudness match {similarity:0.00}");
            if (Math.Abs(result.Length - speech.Length) > VoiceSignal.SampleRate) throw new Exception(id + " returned the wrong amount of audio.");
            if (timed)
            {
                // The app's own speed test, with its normal time limits.
                var (typical, slow) = await NeuralVoiceWorker.MeasureAsync(option, default);
                Console.WriteLine($"{id}: {typical:0} ms typical and {slow:0} ms slow per 160 ms block");
            }
            if (level < 0.005 || similarity < 0.4) throw new Exception(id + " didn't return the spoken sentence.");
        }
        Console.WriteLine("PASS real voice models installed and converted speech.");
    }

    /// <summary>Installs text to speech models, then types one sentence into each, in every kind of voice it offers.</summary>
    internal static async Task SpeakAsync(string output, string[] listings)
    {
        const string words = "The reference voice reads one calm sentence, so the model can learn how it sounds.";
        Directory.CreateDirectory(output);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new ModelHubClient(http);
        string reference = Path.Combine(output, "reference.wav");
        Speak(reference, 16_000, words);
        foreach (string id in listings)
        {
            var listing = AudioModelCatalog.Listings.Single(item => item.Id == id);
            await VoiceModelOption.Downloads.InstallAsync(client, listing.ToInstall(), (_, _, _) => { }, default);
            var model = SpeechModelVoice.Installed().Single(item => item.Id == id);
            var ability = AudioModelCatalog.Family(model.Family)!.Speech!;
            foreach (bool copy in new[] { false, true })
            {
                if (copy ? !ability.SavedVoices : !ability.OwnVoice) continue;
                var clock = Stopwatch.StartNew();
                // The runner has no GPU.
                var start = SpeechModelVoice.HostCommand(model, copy ? reference : null, copy && ability.NeedsWords ? words : null);
                start.ArgumentList.Add("--backend");
                start.ArgumentList.Add("cpu");
                using var voice = await SpeechModelVoice.OpenAsync(start, default);
                float[] result = await voice.SayAsync("Pass the ball to the left wing, then set a screen near the top of the key.", default);
                string name = id + (copy ? "-copied" : "-own");
                using (var file = new WaveFileWriter(Path.Combine(output, name + ".wav"), new WaveFormat(VoiceSignal.SampleRate, 16, 1)))
                    file.WriteSamples(result, 0, result.Length);
                double seconds = result.Length / (double)VoiceSignal.SampleRate, level = Level(result);
                Console.WriteLine($"{name}: {seconds:0.0} s of speech at level {level:0.000}, after {clock.Elapsed.TotalSeconds:0} s");
                if (seconds is < 2.5 or > 12 || level < 0.005) throw new Exception(name + " didn't speak the sentence.");
            }
        }
        Console.WriteLine("PASS real text to speech models installed and spoke.");
    }

    /// <summary>Installs speech to text models, then has each one write down a spoken sentence.</summary>
    internal static async Task TranscribeAsync(string[] listings)
    {
        const string words = "The reference voice reads one calm sentence, so the model can learn how it sounds.";
        string clip = Path.Combine(Path.GetTempPath(), "AccessRelay-transcription-check-" + Guid.NewGuid().ToString("N") + ".wav");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new ModelHubClient(http);
        try
        {
            Speak(clip, 16_000, words);
            string[] expected = Words(words);
            foreach (string id in listings)
            {
                await VoiceModelOption.Downloads.InstallAsync(client, AudioModelCatalog.Listings.Single(item => item.Id == id).ToInstall(), (_, _, _) => { }, default);
                var model = VoiceModelOption.Downloads.Read().Single(item => item.Id == id);
                if (SpeechTranscriber.Installed() is null) throw new Exception("Studio doesn't see an installed speech to text model.");
                var clock = Stopwatch.StartNew();
                string heard = await SpeechTranscriber.ReadAsync(SpeechTranscriber.HostCommand(model, clip), default);
                Console.WriteLine($"{id}, after {clock.Elapsed.TotalSeconds:0.0} s: {heard}");
                // The Windows voice is synthetic, so one or two words may be heard differently.
                if (expected.Except(Words(heard)).Count() > 2) throw new Exception(id + " didn't write down the sentence.");
            }
        }
        finally { File.Delete(clip); }
        Console.WriteLine("PASS real speech to text models installed and wrote down a clip.");
    }

    private static string[] Words(string text) =>
        [.. new string([.. text.ToLowerInvariant().Where(letter => char.IsLetter(letter) || letter == ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>Runs the voice host without the app's time limits, because most models are slow on a processor.</summary>
    private static async Task<float[]> ConvertAsync(VoiceModelOption option, string reference, float[] speech)
    {
        const int block = 7680;
        var start = option.HostCommand(reference);
        start.ArgumentList.Add("--backend");
        start.ArgumentList.Add("cpu");
        start.UseShellExecute = false;
        start.RedirectStandardInput = start.RedirectStandardOutput = true;
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        try
        {
            var ready = new byte[6];
            await process.StandardOutput.BaseStream.ReadExactlyAsync(ready, limit.Token);
            if (!ready.AsSpan().SequenceEqual("READY\n"u8)) throw new Exception("The host started with " + Convert.ToHexString(ready));
            Console.WriteLine($"{option.Name}: ready after {clock.Elapsed.TotalSeconds:0.0} s");
            clock.Restart();
            var converted = new List<float>();
            int blocks = speech.Length / block + 4;
            for (int index = 0; index < blocks; index++)
            {
                var input = new float[block];
                if (index * block < speech.Length) speech.AsSpan(index * block, Math.Min(block, speech.Length - index * block)).CopyTo(input);
                await process.StandardInput.BaseStream.WriteAsync(MemoryMarshal.AsBytes(input.AsSpan()).ToArray(), limit.Token);
                await process.StandardInput.BaseStream.FlushAsync(limit.Token);
                var count = new byte[4];
                await process.StandardOutput.BaseStream.ReadExactlyAsync(count, limit.Token);
                var samples = new byte[BitConverter.ToInt32(count) * sizeof(float)];
                await process.StandardOutput.BaseStream.ReadExactlyAsync(samples, limit.Token);
                converted.AddRange(MemoryMarshal.Cast<byte, float>(samples));
            }
            Console.WriteLine($"{option.Name}: {clock.Elapsed.TotalMilliseconds / blocks:0} ms average per block");
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token);
            if (process.ExitCode != 0) throw new Exception("The host ended with code " + process.ExitCode);
            return [.. converted];
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    /// <summary>Reports how closely each converted file follows the spoken one.</summary>
    internal static void Compare(string spoken, string[] converted)
    {
        float[] speech = Read(spoken);
        foreach (string path in converted)
        {
            using var file = new WaveFileReader(path);
            float[] result = Read(path);
            Console.WriteLine($"{Path.GetFileName(path)}: level {Level(result):0.000}, loudness match {Similarity(speech, VoiceSignal.SampleRate, result, file.WaveFormat.SampleRate):0.00}");
        }
    }

    private static void Speak(string path, int rate, string text)
    {
        using var voice = new SpeechSynthesizer();
        voice.SetOutputToWaveFile(path, new SpeechAudioFormatInfo(rate, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        voice.Speak(text);
    }

    private static float[] Read(string path)
    {
        using var file = new WaveFileReader(path);
        var source = file.ToSampleProvider();
        var samples = new float[file.SampleCount];
        int count = 0, read;
        while ((read = source.Read(samples, count, samples.Length - count)) > 0) count += read;
        return samples[..count];
    }

    private static double Level(float[] samples) => Math.Sqrt(samples.Average(sample => (double)sample * sample));

    /// <summary>The best correlation between the loudness curves, over delays of up to half a second. The pauses between words must survive.</summary>
    private static double Similarity(float[] first, int firstRate, float[] second, int secondRate)
    {
        static double[] Curve(float[] samples, int step) => [.. Enumerable.Range(0, samples.Length / step).Select(index => Level(samples[(index * step)..((index + 1) * step)]))];
        double[] a = Curve(first, firstRate / 50), b = Curve(second, secondRate / 50);
        double best = 0;
        for (int delay = 0; delay <= 25; delay++)
        {
            int count = Math.Min(a.Length, b.Length - delay);
            double meanA = a.Take(count).Average(), meanB = b.Skip(delay).Take(count).Average(), ab = 0, aa = 0, bb = 0;
            for (int index = 0; index < count; index++)
            {
                double x = a[index] - meanA, y = b[index + delay] - meanB;
                ab += x * y; aa += x * x; bb += y * y;
            }
            if (aa > 0 && bb > 0) best = Math.Max(best, ab / Math.Sqrt(aa * bb));
        }
        return best;
    }
}
