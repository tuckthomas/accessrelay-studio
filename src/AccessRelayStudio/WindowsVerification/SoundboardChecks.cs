using System.Runtime.InteropServices;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Desktop;
using NAudio.Wave;

internal static class SoundboardChecks
{
    internal static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var board = new Soundboard(directory);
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
        try
        {
            board.Bind(Soundboard.Duck, "Key Q");
            board = new Soundboard(directory);
            if (!board.ResumeShortcuts || board.Pressed(k => k == 'Q', 0)?.Id != Soundboard.Duck ||
                board.Pressed(k => k == 'Q', 0) != null || board.Pressed(_ => false, 0) != null ||
                board.Pressed(k => k == 'Q', 0)?.Id != Soundboard.Duck)
                throw new Exception("A saved shortcut must fire once per press without a controller.");
            board.SetShortcuts(false);
            if (new Soundboard(directory).ResumeShortcuts) throw new Exception("Shortcut pause did not persist.");
            board.SetShortcuts(true);
            board.Remove(Soundboard.Duck);
            board = new Soundboard(directory);
            if (board.Sounds.Count != 0 || board.ResumeShortcuts || board.Pressed(_ => true, 0) != null)
                throw new Exception("Deleted quack or shortcut returned after reload.");
            board.Add("Custom clip", samples);
            var clip = board.Sounds.Single();
            board.Bind(clip.Id, "Controller X");
            if (board.Pressed(_ => false, 0x4000)?.Id != clip.Id) throw new Exception("Controller binding failed.");
            board.Bind(clip.Id, "");
            if (board.ResumeShortcuts) throw new Exception("Unbinding the last shortcut left it active.");
            board.CreateProfile("Party");
            var party = board.Active!.Value;
            board.Add("Speech", samples[..^1], party);
            var speech = board.ActiveSounds.Single();
            board.Bind(speech.Id, "Key Q");
            board.CreateProfile("Game");
            board = new Soundboard(directory);
            if (board.Profiles.Count != 2 || board.ActiveSounds.Any() || board.Pressed(_ => true, 0) != null)
                throw new Exception("Empty profile or shortcut isolation failed.");
            board.Move(clip.Id, board.Active);
            board.Bind(clip.Id, "Key Q");
            if (board.Pressed(_ => true, 0)?.Id != clip.Id) throw new Exception("Profile shortcut failed.");
            board.SelectProfile(party);
            if (board.Pressed(_ => true, 0)?.Id != speech.Id ||
                !board.Read(speech).AsSpan(0, samples.Length - 1).SequenceEqual(samples.AsSpan(0, samples.Length - 1)))
                throw new Exception("Speech or profile shortcut failed after reload.");
            board.DeleteProfile(party);
            board = new Soundboard(directory);
            if (board.Active != null || board.ActiveSounds.Single().Id != speech.Id || board.Find(speech.Id).Binding != "")
                throw new Exception("Profile removal did not preserve speech.");
            board.Remove(speech.Id);
            board.Remove(clip.Id);
            Console.WriteLine("PASS: Keyboard and controller bindings, pause, unbind, and permanent deletion.");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        Console.WriteLine($"PASS: Duck Quack played through the wave provider ({position} bytes).");
    }
}
