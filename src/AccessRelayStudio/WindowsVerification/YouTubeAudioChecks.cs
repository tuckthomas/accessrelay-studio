using AccessRelayStudio.Audio;

internal static class YouTubeAudioChecks
{
    /// <summary>YouTube serves AAC in a fragmented MP4. Windows has to read it without a conversion tool.
    /// The fixture is a generated 12-second tone in the same layout.</summary>
    internal static async Task RunAsync()
    {
        string clip = Path.Combine(AppContext.BaseDirectory, "Fixtures", "youtube-layout.m4a");
        double length = VoiceProfiles.ReadDuration(clip).TotalSeconds;
        Check(length is > 11.5 and < 12.5, $"The length was read as {length:F2} s.");
        var samples = VoiceProfiles.ReadRecording(clip, 20 * SpeakerDetection.SampleRate, default);
        Check(samples.Length / (double)SpeakerDetection.SampleRate is > 11.5 and < 12.5, $"{samples.Length} samples were decoded.");
        Check(samples.Skip(10 * SpeakerDetection.SampleRate).Max() > 0.2f, "The later fragments are silent.");
        var waveform = await VoiceProfiles.ReadWaveformAsync(clip, default);
        Check(waveform.Duration.TotalSeconds is > 11.5 and < 12.5, "The waveform has the wrong length.");

        string root = Directory.CreateTempSubdirectory("studio-youtube-").FullName;
        try
        {
            var saved = await new VoiceProfiles(root).ImportAsync("Trimmed", clip, TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(11), default);
            Check(saved.Duration == TimeSpan.FromSeconds(4), "A trimmed voice could not be saved.");
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine("SUCCESS: Windows reads, trims and saves audio in YouTube's layout.");
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }
}
