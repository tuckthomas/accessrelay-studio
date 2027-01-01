using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;

internal static class CaptionModelChecks
{
    private static void Require(bool pass, string name)
    {
        if (!pass) throw new InvalidOperationException("Caption model check failed: " + name);
    }

    // A separate short-lived worker for transport tests. Never signal any installed host or Studio process.
    internal static void Probe()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return;
        using var input = new BinaryReader(Console.OpenStandardInput());
        using var output = new BinaryWriter(Console.OpenStandardOutput());
        output.Write("READY\n"u8);
        output.Flush();
        while (true)
        {
            int action;
            try { action = input.ReadInt32(); }
            catch (EndOfStreamException) { return; }
            if (action == 1) return;
            if (action == 2) Thread.Sleep(TimeSpan.FromSeconds(15));
            output.Write(Environment.ProcessId);
            output.Flush();
        }
    }

    internal static async Task RunAsync(bool vulkan = false)
    {
        if (RustEngineCaptions.Experimental) VerifyNativeDocument();
        Require(CaptionModels.CleanText("thanks for watching", [23, 25]) == "", "noise");
        Require(CaptionModels.CleanText("cut", [0, 0]) == "", "silence");
        Require(CaptionModels.CleanText("switch left switch left switch left switch left", [234, 256]) == "", "phrase loop");
        Require(CaptionModels.CleanText("go go go", [234, 256]) == "go go go", "short callout");
        Require(!AudioModelCatalog.RunsAudio(AudioModelCatalog.SpeakerFamilyId), "ONNX excluded from GGUF search");
        await TransportAsync();
        Console.WriteLine("PASS caption worker framing, recovery, cancellation, idle, shutdown and speech guards.");
        if (CaptionModels.SpeakerModels().Length == 0 && CaptionModels.SpeechModels().Length == 0)
        {
            Console.WriteLine("SKIP native caption probes. Supply isolated hosts, Assets/SpeakerDetection and NeuralVoice beside the verifier.");
            return;
        }
        short[] pcm = Speech();
        using var models = new CaptionModels("", "auto", "", benchmarkVulkan: vulkan);
        if (CaptionModels.SpeakerModels().Length > 0)
        {
            var a = await models.EmbedAsync(pcm, true, default);
            var b = await models.EmbedAsync(pcm, false, default);
            Require(a.Vector.Length > 0 && a.Vector.Length == b.Vector.Length &&
                a.Vector.Zip(b.Vector).Sum(pair => pair.First * pair.Second) > 0.99, "repeated normalized embedding");
            Require(a.Turns.Length > 0 && b.Turns.Length == 0, "optional turn segmentation");
            Require((await models.EmbedAsync(pcm[..8000], false, default)).Vector.Length == 0, "short audio");
            Console.WriteLine($"PASS resident speaker host, {a.Vector.Length} features, {a.Turns.Length} turns.");
            await CustomImportAsync();
        }
        else Console.WriteLine("SKIP speaker model unavailable.");
        if (CaptionModels.SpeechModels().Length > 0)
        {
            var partial = await models.TranscribeAsync(pcm[..(pcm.Length * 2 / 3)], default);
            var final = await models.TranscribeAsync(pcm, default);
            Require(partial.Text.Length > 0 && final.Text.Contains("left", StringComparison.OrdinalIgnoreCase), "ASR partial/final");
            Console.WriteLine($"PASS {CaptionModels.SpeechModels()[0].Name} {(vulkan ? "Vulkan" : "CPU")} partial {partial.InferenceMs:F0} ms and final {final.InferenceMs:F0} ms (synthetic, inference only).");
        }
        else Console.WriteLine("SKIP speech model unavailable.");
    }

    internal static void VerifyNativeDocument()
    {
        using var doc = new RustEngineCaptions([new("profile-1", "North", [1, 0, 0])]);
        Require(doc.Speakers is [{ Name: "North", Pinned: true, CanPin: true }], "native speaker import");
        int id = doc.Speakers.Single().Id;
        Require(doc.Manage("rename", id, "Player", 0), "native pinned rename");
        Require(doc.Poll(null) && !doc.Poll(null), "native snapshot revision");
        Require(doc.PinnedForStorage() is [{ Name: "Player", Vector.Length: 3 }], "native persistence boundary");
        Require(doc.Manage("pin", id, "", 0) && doc.PinnedForStorage().Length == 0, "native unpin");
        doc.Reset([]);
        Require(doc.Speakers.Length == 0 && doc.Lines.Length == 0, "native model reset");
    }

    private static async Task CustomImportAsync()
    {
        string testRoot = Directory.CreateTempSubdirectory("caption-import-").FullName;
        var store = new InstalledAudioModels(testRoot);
        var bundled = AudioModelCatalog.BundledSpeaker;
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "SpeakerDetection", bundled.File.Path);
        try
        {
            try
            {
                await CaptionModels.ImportSpeakerAsync(path, new string('0', 64), bundled.License, default, store);
                throw new Exception("Mismatched speaker SHA-256 was accepted.");
            }
            catch (InvalidDataException) { }
            Require(store.Read().Length == 0, "failed import cleanup");
            string id = await CaptionModels.ImportSpeakerAsync(path, bundled.File.Sha256, bundled.License, default, store);
            var model = store.Read().Single();
            Require(model.Id == id && model.File.Sha256 == bundled.File.Sha256 && model.License == bundled.License &&
                store.WeightsPath(model).EndsWith(".onnx") && !store.HasEngine, "custom ONNX metadata");
            store.Remove(id);
            Require(store.Read().Length == 0, "custom ONNX removal");
            Console.WriteLine("PASS verified custom ONNX import, mismatch rejection, and removal.");
        }
        finally { Directory.Delete(testRoot, true); }
    }

    private static short[] Speech()
    {
        using var raw = new MemoryStream();
        using var synth = new SpeechSynthesizer();
        synth.SetOutputToAudioStream(raw, new SpeechAudioFormatInfo(16_000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        synth.Speak("Pass the ball to the left wing.");
        return MemoryMarshal.Cast<byte, short>(raw.ToArray().AsSpan()).ToArray();
    }

    private static async Task TransportAsync()
    {
        static ProcessStartInfo Start()
        {
            string executable = Environment.ProcessPath!;
            var start = new ProcessStartInfo(executable);
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(CaptionModelChecks).Assembly.Location);
            start.ArgumentList.Add("--caption-models-probe");
            return start;
        }
        using var pipe = new CaptionModelPipe(Start, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(400));
        Task<int> Exchange(int action = 0, CancellationToken token = default) => pipe.RequestAsync((input, output) =>
        {
            input.Write(action);
            input.Flush();
            return output.ReadInt32();
        }, token);
        using var first = Process.GetProcessById(await Exchange());
        Require(first.Id == await Exchange(), "resident reuse");
        try { await Exchange(1); throw new Exception("Expected crash."); } catch (InvalidOperationException) { }
        Require(first.WaitForExit(1000), "crash cleanup");
        using var restarted = Process.GetProcessById(await Exchange());
        try { await Exchange(2); throw new Exception("Expected timeout."); } catch (TimeoutException) { }
        Require(restarted.WaitForExit(1000), "timeout cleanup");
        using var third = Process.GetProcessById(await Exchange());
        using var cancel = new CancellationTokenSource(60);
        try { await Exchange(2, cancel.Token); throw new Exception("Expected cancellation."); } catch (OperationCanceledException) { }
        Require(third.WaitForExit(1000), "cancellation cleanup");
        using var idle = Process.GetProcessById(await Exchange());
        Require(idle.WaitForExit(3000), "idle unload");
        using var last = Process.GetProcessById(await Exchange());
        pipe.Dispose();
        Require(last.WaitForExit(1000), "shutdown");
    }
}
