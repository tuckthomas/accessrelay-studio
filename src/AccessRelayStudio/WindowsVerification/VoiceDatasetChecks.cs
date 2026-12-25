using System.Diagnostics;
using AccessRelayStudio.Audio;
using NAudio.Wave;

internal static class VoiceDatasetChecks
{
    private const int Rate = SpeakerDetection.SampleRate;

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    // Speech-like: loud syllables with short pauses over a quiet noise floor.
    private static float[] Speech(int ms, float level = 0.3f, float noise = 0.001f, int seed = 7)
    {
        var random = new Random(seed);
        var samples = new float[ms * Rate / 1000];
        for (int index = 0; index < samples.Length; index++)
        {
            bool syllable = index * 1000L / Rate % 300 < 220;
            samples[index] = (syllable ? level * MathF.Sin(index * 0.08f) : 0) + noise * (random.NextSingle() * 2 - 1);
        }
        return samples;
    }

    private static string Wave(string path, float[] samples, int rate = Rate)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, 1));
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    internal static async Task RunAsync()
    {
        CheckPieces();
        var root = Directory.CreateTempSubdirectory("studio-voice-dataset-").FullName;
        try
        {
            CheckProfile(root);
            await CheckInstallAsync(Path.Combine(root, "models"));
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine("SUCCESS: speaker overlap, recording boundaries, splitting, clarity, single-speaker selection, best-first splicing, training audio, duplication, deletion and missing model detection.");
    }

    private static void CheckPieces()
    {
        float[][] recordings = [Speech(20_000), Speech(30_000)];
        Check(SpeechPieces.Join(recordings).Length == 52 * Rate, "Recordings were not joined with a gap.");
        // The second recording begins at 21 s on the joined track.
        SpeakerTurn[] turns = [new(0, 5000, 0), new(4000, 9000, 1), new(18_000, 23_000, 0), new(25_000, 51_000, 1)];
        var pieces = SpeechPieces.Find(recordings, turns);
        var first = pieces.Where(piece => piece.Speaker == 0).ToArray();
        Check(first.Length == 3 && first[0].StartMs == 60 && first[0].EndMs == 3940, "Overlapping speech was kept.");
        Check(first[1] is { Recording: 0, EndMs: <= 20_000 } && first[2] is { Recording: 1, StartMs: < 200 }, "A turn crossed between recordings.");
        var second = pieces.Where(piece => piece is { Speaker: 1, Recording: 1 }).ToArray();
        Check(second.Length >= 3 && second.All(piece => piece.DurationMs is >= 1000 and <= 12_000), "Long speech was not split.");
        Check(second.Zip(second.Skip(1)).All(pair => pair.First.EndMs == pair.Second.StartMs), "Splitting lost speech.");

        SpeakerTurn[] all = [new(0, 5000, 0)];
        Check(SpeechPieces.Find([Speech(5000, noise: 0.2f)], all).Length == 0, "Noisy speech was accepted.");
        Check(SpeechPieces.Find([Speech(5000, level: 0.002f, noise: 0)], all).Length == 0, "Near-silent speech was accepted.");
        Check(SpeechPieces.Find([[.. Speech(5000).Select(value => Math.Clamp(value * 20, -1, 1))]], all).Length == 0, "Clipped speech was accepted.");

        SpeechPiece[] ranked = [new(0, 0, 0, 4000, 0, 15), new(1, 0, 5000, 9000, 0, 35), new(2, 0, 9000, 13_000, 0, 25)];
        var best = SpeechPieces.Best(ranked, 6000);
        Check(best.Length == 2 && best[0].Id == 1 && best[1] is { Id: 2, DurationMs: 2000 }, "The clearest speech was not chosen first.");
    }

    private static void CheckProfile(string root)
    {
        var profiles = new VoiceProfiles(Path.Combine(root, "profiles"));
        string first = Wave(Path.Combine(root, "first.wav"), Speech(60_000));
        // 48 kHz source with a distinct level, so the spliced order can be read back.
        var loud = new float[48_000 * 10];
        for (int index = 0; index < loud.Length; index++) loud[index] = 0.8f * MathF.Sin(index * 0.05f);
        string second = Wave(Path.Combine(root, "second.wav"), loud, 48_000);
        Check(VoiceProfiles.ReadRecording(second, 60 * Rate, default).Length is > 159_000 and < 161_000, "A recording was not resampled.");
        try { VoiceProfiles.ReadRecording(first, 10 * Rate, default); Check(false, "The recording limit was ignored."); }
        catch (InvalidDataException) { }

        var pieces = Enumerable.Range(0, 11).Select(index => new SpeechPiece(index, 0, index * 5000, index * 5000 + 5000, 0, 20))
            .Append(new(11, 1, 2000, 6000, 0, 40)).ToArray();
        SpeechPiece[] mixed = [pieces[0], pieces[^1] with { Speaker = 1 }, pieces[1]];
        try { profiles.CreateFromPieces("Mixed", [first, second], mixed, true, default); Check(false, "Mixed speakers were saved."); }
        catch (InvalidDataException) { }
        foreach (int[] ids in new int[][] { [0, 11], [0, 999], [] })
        {
            try { SpeechPieces.SelectSpeaker(mixed, 0, ids); Check(false, "Invalid speaker selection was accepted."); }
            catch (InvalidDataException) { }
        }
        var solo = SpeechPieces.SelectSpeaker(mixed, 0);
        Check(solo.Length == 2 && solo.All(item => item.Speaker == 0), "Other speakers were included.");
        string temporary;
        using (var track = VoiceProfiles.CreateSpeakerTrack([first, second], solo, default))
        {
            temporary = track.Path;
            var speech = VoiceProfiles.ReadRecording(temporary, 12 * Rate, default);
            Check(speech.Length == 10 * Rate + 2400 && speech.Max() < 0.5f, "The speaker preview included another voice or lost a turn.");
        }
        Check(!File.Exists(temporary), "The temporary speaker preview was left behind.");
        var saved = profiles.CreateFromPieces("Spliced", [first, second], pieces, keepTraining: true, default);
        var loaded = profiles.LoadAll().Single();
        Check(loaded.Id == saved.Id && loaded.Duration.TotalSeconds is > 28 and <= 30, "The reference is not close to 30 seconds.");
        Check(loaded.Training.TotalSeconds is > 59 and < 62, "Training speech was not kept.");
        using (var reference = new WaveFileReader(loaded.ReferencePath!))
        {
            var opening = new float[Rate];
            reference.ToSampleProvider().Read(opening, 0, opening.Length);
            Check(opening.Max() > 0.7f && Math.Abs(opening[0]) < 0.01f, "The clearest piece does not open the reference, or the splice clicks.");
        }
        using (var training = new WaveFileReader(Path.Combine(profiles.DirectoryPath, saved.Id.ToString("N"), "training.wav")))
            Check(training.WaveFormat is { SampleRate: 48_000, Channels: 1, BitsPerSample: 16 }, "Training speech has the wrong format.");

        // The model files that training leaves in a voice's folder.
        string folder = Path.Combine(profiles.DirectoryPath, saved.Id.ToString("N"));
        File.WriteAllText(Path.Combine(folder, VoiceTraining.ModelFile), "model");
        Check(profiles.LoadAll().Single().TrainedPath is null, "Half a trained model was accepted.");
        File.WriteAllText(Path.Combine(folder, VoiceTraining.SoundsFile), "sounds");
        Check(profiles.LoadAll().Single().TrainedPath == folder, "A trained model was not found.");

        var plain = profiles.CreateFromPieces("Short", [first], [pieces[0]], keepTraining: false, default);
        Check(plain.Training == TimeSpan.Zero && plain.Duration == TimeSpan.FromSeconds(5), "A short reference was changed.");
        profiles.CopyTraining(saved.Id, plain.Id);
        Check(profiles.LoadAll().Single(item => item.Id == plain.Id).Training == saved.Training &&
            File.Exists(Path.Combine(profiles.DirectoryPath, plain.Id.ToString("N"), "training.wav")), "A duplicate lost its training speech.");
        Check(profiles.LoadAll().Single(item => item.Id == plain.Id).TrainedPath is { } copied && File.ReadAllText(Path.Combine(copied, VoiceTraining.ModelFile)) == "model",
            "A duplicate lost its trained model.");
        profiles.Delete(saved.Id); profiles.Delete(plain.Id);
        Check(!Directory.EnumerateFileSystemEntries(profiles.DirectoryPath).Any(), "Deleting a voice left audio behind.");
    }

    private static async Task CheckInstallAsync(string directory)
    {
        var detection = new SpeakerDetection(directory, "missing");
        Check(!detection.IsInstalled, "Missing speaker models were accepted.");
        try { await detection.FindAsync([], _ => { }, default); Check(false, "Missing speaker detection worker ran."); }
        catch (InvalidOperationException error) when (error.Message.Contains("Reinstall Studio")) { }
        Check(!Directory.Exists(directory), "A missing model triggered an install.");
    }

    /// <summary>Runs the published worker and models on local WAV files.</summary>
    internal static async Task RunWorkerAsync(string host, string models, string output, string[] files)
    {
        var detection = new SpeakerDetection(models, Path.GetFullPath(host));
        Check(detection.IsInstalled, "The published speaker detection files are missing.");
        var recordings = files.Select(file => VoiceProfiles.ReadRecording(file, 3600 * Rate, default)).ToArray();
        var timer = Stopwatch.StartNew();
        int last = 0;
        var turns = await detection.FindAsync(SpeechPieces.Join(recordings), percent => last = percent, default);
        Console.WriteLine($"{recordings.Sum(item => item.Length) / (double)Rate:F0} s of audio in {timer.Elapsed.TotalSeconds:F1} s, {last}%");
        var pieces = SpeechPieces.Find(recordings, turns);
        foreach (var speaker in pieces.GroupBy(piece => piece.Speaker).OrderBy(group => group.Key))
            Console.WriteLine($"Speaker {speaker.Key}: {speaker.Sum(piece => piece.DurationMs) / 1000d:F1} s in {speaker.Count()} pieces, recordings {string.Join(',', speaker.Select(piece => piece.Recording).Distinct())}, clarity {speaker.Average(piece => piece.Clarity):F0} dB");
        var profiles = new VoiceProfiles(output);
        foreach (var speaker in pieces.GroupBy(piece => piece.Speaker))
            profiles.CreateFromPieces("Speaker " + speaker.Key, files, [.. speaker], keepTraining: true, default);

        using var stop = new CancellationTokenSource(300);
        timer.Restart();
        try { await detection.FindAsync(SpeechPieces.Join(recordings), _ => { }, stop.Token); Check(false, "Cancel did not stop the worker."); }
        catch (OperationCanceledException) { }
        Check(timer.Elapsed.TotalSeconds < 5, "Cancel was slow.");
        Console.WriteLine("SUCCESS: real speaker detection, saved voices and cancellation.");
    }
}
