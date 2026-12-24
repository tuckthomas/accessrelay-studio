namespace AccessRelayStudio.Core;

/// <summary>An installed add-on that supplies audio for a voice, as another choice beside the file picker.
/// Requires runtime contract 21 and a package without a game.</summary>
public interface IAudioSourcePlugin
{
    /// <summary>The package's id.</summary>
    string Id { get; }
    AudioSourceForm Form { get; }
    /// <summary>What the user has to agree to before the first use, or null when the source is ready.</summary>
    AudioSourceSetup? Setup { get; }
    /// <summary>Identifies the audio the user asked for. Throws <see cref="InvalidDataException"/> with a reason the user can read.</summary>
    string Key(string input);
    /// <summary>Runs only after the user chooses to set the source up.</summary>
    Task SetUpAsync(Action<string> status, CancellationToken cancellation);
    /// <summary>Writes the audio to <paramref name="folder"/>, which starts empty and which Studio deletes.</summary>
    Task<AudioSourceClip> FetchAsync(string key, string folder, TimeSpan longest, Action<string> status, CancellationToken cancellation);
}

/// <summary>The input Studio shows for a source.</summary>
public sealed record AudioSourceForm(string Label, string Placeholder, string Hint);
public sealed record AudioSourceSetup(string Title, string Details);
public sealed record AudioSourceClip(string Path, string Title, TimeSpan Duration);

/// <summary>The entry point of a package that supplies audio.</summary>
public interface IAudioSourceFactory
{
    IAudioSourcePlugin Create(AudioSourceContext context);
}

/// <param name="DataDirectory">Where the add-on can keep its own files. It may not exist yet.</param>
public sealed record AudioSourceContext(string PackageDirectory, string DataDirectory)
{
    // Contract 22.
    public IPluginNotifications Notifications { get; init; } = NoPluginNotifications.Instance;
}

/// <summary>Owns the files that audio sources supply. A file the user chose is never touched.</summary>
internal sealed class AudioSourceFiles
{
    private readonly string _root;

    internal AudioSourceFiles(string? root = null)
    {
        _root = Path.GetFullPath(root ?? Path.Combine(Path.GetTempPath(), "AccessRelayStudio.AudioSources"));
        RemoveAbandoned();
    }

    internal async Task<AudioSourceClip> FetchAsync(IAudioSourcePlugin source, string key, TimeSpan longest, Action<string> status, CancellationToken cancellation)
    {
        string folder = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        bool complete = false;
        try
        {
            var clip = await source.FetchAsync(key, folder, longest, status, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            string path = Path.GetFullPath(clip.Path);
            if (!string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new InvalidDataException("The add-on didn't supply an audio file.");
            clip = new(path, Title(clip.Title), clip.Duration > TimeSpan.Zero ? clip.Duration : TimeSpan.Zero);
            complete = true;
            return clip;
        }
        finally { if (!complete) Delete(folder); }
    }

    /// <summary>Deletes a file that a source supplied.</summary>
    internal void Discard(string? path)
    {
        if (path is null || Path.GetDirectoryName(Path.GetFullPath(path)) is not { } folder) return;
        if (string.Equals(Path.GetDirectoryName(folder), _root, StringComparison.OrdinalIgnoreCase)) Delete(folder);
    }

    /// <summary>A title that is also a valid voice name.</summary>
    private static string Title(string? title)
    {
        title = new string([.. (title ?? "").Where(value => !char.IsControl(value))]).Trim();
        if (title.Length > 80) title = title[..(char.IsHighSurrogate(title[79]) ? 79 : 80)].Trim();
        return title.Length == 0 ? "Recording" : title;
    }

    // A crash can leave audio behind. Another copy of Studio may still be using anything recent.
    private void RemoveAbandoned()
    {
        try
        {
            if (!Directory.Exists(_root)) return;
            foreach (string folder in Directory.GetDirectories(_root))
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) > TimeSpan.FromDays(1)) Delete(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void Delete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
