namespace AccessRelayStudio.Audio;

/// <summary>A cleaned recording or a single speaker's splice, owned until the import is cleared.</summary>
internal sealed class TemporaryVoiceClip : IDisposable
{
    private int _disposed;
    internal string Path { get; }
    internal TimeSpan Duration { get; }

    private TemporaryVoiceClip(string path, TimeSpan duration) => (Path, Duration) = (path, duration);

    internal static TemporaryVoiceClip Create(int rate, Func<Stream, int> writeSamples, CancellationToken cancellation)
    {
        string path = System.IO.Path.Combine(Core.StudioDataPaths.TemporaryDirectory, $"AccessRelay-voice-{Guid.NewGuid():N}.wav");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        try
        {
            int count = writeSamples(stream);
            cancellation.ThrowIfCancellationRequested();
            return new(path, TimeSpan.FromSeconds((double)count / rate));
        }
        catch
        {
            stream.Dispose();
            DeleteTemporary(path);
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) DeleteTemporary(Path);
    }

    private static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { _ = RetryDeleteAsync(path); }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task RetryDeleteAsync(string path)
    {
        // A canceled preview can still be closing its reader when the temporary clip is released.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            await Task.Delay(150).ConfigureAwait(false);
            try { File.Delete(path); return; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { return; }
        }
    }
}
