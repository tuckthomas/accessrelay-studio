using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using NAudio.Wave;

internal static class VoiceTrainingChecks
{
    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    internal static void Run()
    {
        Check(VoiceTraining.RateGpu("8192, 900, 7.5, NVIDIA GeForce RTX 2070\n") is { Supported: true, Reason: null }, "A supported card was refused.");
        Check(VoiceTraining.RateGpu("8192, 5000, 7.5, NVIDIA GeForce RTX 2070") is { Supported: true, Reason: not null }, "Busy graphics memory was not mentioned.");
        Check(VoiceTraining.RateGpu("4096, 100, 7.5, NVIDIA GeForce GTX 1650") is { Supported: false }, "A 4 GB card was accepted.");
        Check(VoiceTraining.RateGpu("16303, 100, 12.0, NVIDIA GeForce RTX 5080") is { Supported: false }, "A card without a matching PyTorch build was accepted.");
        Check(VoiceTraining.RateGpu("4096, 1, 7.5, Small\r\n12288, 1, 8.6, Large\r\n") is { Supported: true, Name: "Large" }, "The larger card was not chosen.");
        Check(VoiceTraining.RateGpu("No devices were found") is null, "A missing card was rated.");

        Check(VoiceTraining.ReadProgress("""{"stage":"train","done":5,"total":20}""") is { Stage: "train", Percent: 25 }, "Progress was not read.");
        foreach (string line in (string[])["", "Loading…", "[1]", "null", """{"stage":"other","done":1,"total":2}""", """{"stage":"train","done":1}""", """{"stage":"train","done":1,"total":0}"""])
            Check(VoiceTraining.ReadProgress(line) is null, "Other output was read as progress: " + line);

        var pc = new PcHardware("NVIDIA GeForce RTX 2070", 8L << 30, 0, 16L << 30, 8, 0, true);
        Check(VoiceTrainingPackage.Rate(pc, 100L << 30).Level == "good" && VoiceTrainingPackage.Rate(pc, null).Level == "good", "Marketplace refused a supported PC.");
        Check(VoiceTrainingPackage.Rate(pc, 1L << 30).Level == "no", "Marketplace ignored a full drive.");
        Check(new[] { pc with { GpuName = null }, pc with { GpuName = "AMD Radeon RX 7800 XT" }, pc with { GpuBytes = 4L << 30 }, pc with { GpuName = "NVIDIA GeForce RTX 5070 Ti" } }
            .All(other => VoiceTrainingPackage.Rate(other, null).Level == "no"), "Marketplace offered training to an unsupported card.");

        string root = Directory.CreateTempSubdirectory("studio-voice-training-").FullName;
        try
        {
            var trainer = new VoiceTraining(Path.Combine(root, "tools"));
            Check(!trainer.IsInstalled && !trainer.HasFiles, "Missing tools were reported as installed.");
            Directory.CreateDirectory(Path.Combine(root, "tools", "env", "Scripts"));
            File.WriteAllText(Path.Combine(root, "tools", "env", "Scripts", "python.exe"), "");
            File.WriteAllText(Path.Combine(root, "tools", "setup.txt"), "an older setup");
            Check(!trainer.IsInstalled && trainer.HasFiles, "An older setup was not replaced.");
            var removal = trainer.Remove();
            Check(!trainer.HasFiles, "The tools were still listed after removal.");
            removal.GetAwaiter().GetResult();
            Check(!Directory.EnumerateFileSystemEntries(root).Any(), "The tools were left behind.");
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine("SUCCESS: training graphics card rules, progress and tool removal.");
    }

    /// <summary>Downloads the real tools, trains one short round on the processor and converts speech with the result.
    /// One round is far too little to sound right. This only shows that every step works on Windows.</summary>
    /// <param name="recording">Speech for a full training run on this PC's graphics card, instead of the short one.</param>
    /// <param name="source">The speech to convert after that run.</param>
    internal static async Task RunRealAsync(string root, string scripts, string? recording = null, string? source = null)
    {
        // Shows the whole output of a step that fails.
        Trace.Listeners.Add(new ConsoleTraceListener());
        var trainer = new VoiceTraining(Path.Combine(root, "tools"), Path.GetFullPath(scripts)) { AllowProcessor = recording is null };
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
        var clock = Stopwatch.StartNew();
        string stage = "";
        double reported = 0;
        void Report(string next)
        {
            if (stage == next) return;
            stage = next;
            Console.WriteLine($"{clock.Elapsed.TotalSeconds:0} s: {stage}");
        }
        await trainer.InstallAsync(new ModelHubClient(http), (next, done, all) =>
        {
            Report(next);
            // The start check comes last and has no size.
            if (next == "setup" && clock.Elapsed.TotalSeconds >= reported) { reported = clock.Elapsed.TotalSeconds + 20; Console.WriteLine($"{clock.Elapsed.TotalSeconds:0} s: {done / 1e9:0.0} of {all / 1e9:0.0} GB"); }
        }, default);
        Check(trainer.IsInstalled, "Setup finished without the tools.");
        long size = new DirectoryInfo(Path.Combine(root, "tools")).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);
        Console.WriteLine($"{clock.Elapsed.TotalSeconds:0} s: installed, {size / 1e9:0.00} GB");
        Check(size < VoiceTraining.InstalledBytes * 1.05, "The tools take more space than Studio says.");

        string spoken = Path.Combine(root, "spoken.wav");
        if (recording is not null) spoken = recording;
        else using (var voice = new SpeechSynthesizer())
        {
            voice.SetOutputToWaveFile(spoken, new SpeechAudioFormatInfo(VoiceSignal.SampleRate, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            for (int index = 0; index < 14; index++)
                voice.Speak($"Sentence {index}. Pass the ball to the left wing, then set a screen near the top of the key and wait.");
        }
        int length;
        using (var file = new WaveFileReader(spoken)) length = (int)(Math.Min(file.TotalTime.TotalMilliseconds, VoiceProfiles.MaxTrainingMinutes * 60_000) / 5000);
        var profiles = new VoiceProfiles(Path.Combine(root, "voices"));
        var pieces = Enumerable.Range(0, length).Select(index => new SpeechPiece(index, 0, index * 5000, index * 5000 + 5000, 0, 20)).ToArray();
        var profile = profiles.CreateFromPieces("Test", [spoken], pieces, keepTraining: true, default);
        clock.Restart();
        await profiles.TrainAsync(profile.Id, trainer, recording is null ? 1 : 20, step => Report(step.Stage), default);
        Console.WriteLine($"{clock.Elapsed.TotalSeconds:0} s: trained");
        profile = profiles.LoadAll().Single();
        Check(profile.TrainedPath is not null && Directory.GetDirectories(profiles.DirectoryPath).Length == 1, "The trained voice was not saved cleanly.");

        var start = VoiceModelOption.Trained(trainer).HostCommand(profile.TrainedPath!);
        start.UseShellExecute = false;
        start.RedirectStandardInput = start.RedirectStandardOutput = true;
        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            var ready = new byte[6];
            await process.StandardOutput.BaseStream.ReadExactlyAsync(ready, limit.Token);
            Check(ready.AsSpan().SequenceEqual("READY\n"u8), "The trained voice printed something before it was ready.");
            const int block = 7680;
            using var file = new WaveFileReader(source ?? spoken);
            Check(file.WaveFormat is { SampleRate: VoiceSignal.SampleRate, Channels: 1 }, "Use a 48 kHz mono recording.");
            var speech = file.ToSampleProvider();
            using var output = new WaveFileWriter(Path.Combine(root, "converted.wav"), new WaveFormat(VoiceSignal.SampleRate, 16, 1));
            int blocks = source is null ? 20 : (int)(file.SampleCount / block);
            var times = new List<double>();
            double energy = 0;
            for (int index = 0; index < blocks; index++)
            {
                var input = new float[block];
                speech.Read(input, 0, block);
                clock.Restart();
                await process.StandardInput.BaseStream.WriteAsync(MemoryMarshal.AsBytes(input.AsSpan()).ToArray(), limit.Token);
                await process.StandardInput.BaseStream.FlushAsync(limit.Token);
                var count = new byte[4];
                await process.StandardOutput.BaseStream.ReadExactlyAsync(count, limit.Token);
                Check(BitConverter.ToInt32(count) == block, "A converted block has the wrong length.");
                var samples = new byte[block * sizeof(float)];
                await process.StandardOutput.BaseStream.ReadExactlyAsync(samples, limit.Token);
                times.Add(clock.Elapsed.TotalMilliseconds);
                foreach (float sample in MemoryMarshal.Cast<byte, float>(samples)) { energy += sample * sample; output.WriteSample(sample); }
            }
            double level = Math.Sqrt(energy / ((double)blocks * block));
            times.Sort();
            Console.WriteLine($"Converted level {level:0.000}, {times[times.Count / 2]:0} ms typical and {times[^1]:0} ms slowest per 160 ms block");
            Check(level is > 0.005 and < 1, "The trained voice returned no usable sound.");
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token);
            Check(process.ExitCode == 0, "The trained voice ended with code " + process.ExitCode);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        await trainer.Remove();
        Check(!trainer.HasFiles && Directory.GetDirectories(root).Length == 1, "The training tools were not removed.");
        Console.WriteLine("SUCCESS: real training setup, one training round, conversion and removal.");
    }
}
