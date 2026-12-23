using System.Diagnostics;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;

internal static class FragmentedAudioChecks
{
    /// <summary>Streaming sites serve AAC in a fragmented MP4, so an audio add-on can supply one. Windows has to read it
    /// without a conversion tool. The fixture is a generated 12-second tone.</summary>
    internal static async Task RunAsync()
    {
        string clip = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fragmented.m4a");
        // Windows versions disagree on this layout's length: 0 s on Server 2025, and 10 s of 12 on a Windows 11 PC.
        // Studio uses the length the add-on gives, so only decoding has to be complete.
        Console.WriteLine($"Windows reports {VoiceProfiles.ReadDuration(clip).TotalSeconds:F2} s for the 12-second fixture.");
        var samples = VoiceProfiles.ReadRecording(clip, 20 * SpeakerDetection.SampleRate, default);
        Check(samples.Length / (double)SpeakerDetection.SampleRate is > 11.5 and < 12.5, $"{samples.Length} samples were decoded.");
        Check(samples.Skip(10 * SpeakerDetection.SampleRate).Max() > 0.2f, "The later fragments are silent.");
        var waveform = await VoiceProfiles.ReadWaveformAsync(clip, default);
        Check(waveform.Duration.TotalSeconds is > 11.5 and < 12.5, "The waveform has the wrong length.");

        string root = Directory.CreateTempSubdirectory("studio-fragmented-").FullName;
        try
        {
            var saved = await new VoiceProfiles(root).ImportAsync("Trimmed", clip, TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(11), default);
            Check(saved.Duration == TimeSpan.FromSeconds(4), "A trimmed voice could not be saved.");
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine("SUCCESS: Windows reads, trims and saves fragmented MP4 audio.");
    }

    /// <summary>Loads an installed-format package, gets real audio with it, reads it and deletes it.
    /// Only use audio you have permission to use.</summary>
    internal static async Task RunSourceAsync(string manifest, string root, string input)
    {
        string library = Path.Combine(root, "library");
        new GamePackLibrary(library).Import(Path.GetFullPath(manifest), default);
        var plugins = new InstalledGamePlugins(library, part => Path.Combine(root, part));
        plugins.Reload();
        Check(plugins.Errors.Length == 0, string.Join("\n", plugins.Errors));
        var source = plugins.AudioSources.Single();
        if (source.Setup is not null) await source.SetUpAsync(_ => { }, default);
        Check(source.Setup is null, "The add-on is not ready after its setup.");
        var files = new AudioSourceFiles(Path.Combine(root, "files"));
        var timer = Stopwatch.StartNew();
        var clip = await files.FetchAsync(source, source.Key(input), TimeSpan.FromMinutes(SpeakerDetection.MaxMinutes), _ => { }, default);
        Console.WriteLine($"{Path.GetExtension(clip.Path)}, {new FileInfo(clip.Path).Length / 1e6:F1} MB in {timer.Elapsed.TotalSeconds:F1} s: {clip.Title}");
        double expected = clip.Duration.TotalSeconds;
        double decoded = (await VoiceProfiles.ReadWaveformAsync(clip.Path, default)).Duration.TotalSeconds;
        Check(decoded > 1 && Math.Abs(expected - decoded) < 2, $"The add-on gave the length as {expected:F1} s but {decoded:F1} s were decoded.");
        files.Discard(clip.Path);
        Check(!File.Exists(clip.Path), "The audio was not deleted.");
        Console.WriteLine($"SUCCESS: {decoded:F1} s of real audio was read and deleted.");
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }
}
