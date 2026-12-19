using System.Diagnostics;
using System.Net.Http;
using EliteScriptStudio.Updates;

namespace EliteScriptStudio.Desktop;

// A normal release checks its own fixed feed. Development, fixture and verification builds never install.
internal sealed class StudioUpdateService : IDisposable
{
    private readonly HttpClient _http;
    private readonly ReleaseFeed _feed;
    private readonly string _root, _installed;
    private readonly Action _changed;
    private string _phase = "waiting", _message = "Studio will check for updates when idle.";
    private string? _version;
    internal bool Ready => _phase == "ready";
    internal bool Enabled => _phase != "disabled";

    internal StudioUpdateService(string root, string installed, bool isolated, Action changed, HttpClient? client = null)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _installed = installed;
        _changed = changed;
        _http = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _feed = new ReleaseFeed(_http);
        if (isolated || !StudioRelease.Valid(installed) || !File.Exists(Path.Combine(_root, StudioRelease.Worker)))
        {
            _phase = "disabled";
            _message = "Automatic updates are disabled in this test or development build.";
            return;
        }
        // A shortcut may point at a directory junction. Never let an inaccessible link block startup.
        try
        {
            if (new DirectoryInfo(_root).ResolveLinkTarget(true) is { } resolved) _root = resolved.FullName;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _phase = "disabled";
            _message = "Studio couldn’t access the update location. Open the app directly from its installation folder.";
        }
    }

    internal object State() => new { phase = _phase, message = _message, version = _version };

    private void Set(string phase, string message, string? version = null)
    {
        _phase = phase;
        _message = message;
        _version = version;
        _changed();
    }

    internal void Queue()
    {
        if (!Enabled || Ready || _phase is "checking" or "downloading") return;
        Set("waiting", "Studio will check for updates when idle.");
    }

    internal void Failed(Exception error)
    {
        Trace.TraceInformation("Studio update check: {0}", error.GetType().Name);
        Set("retry", error is InvalidDataException or System.Security.Cryptography.CryptographicException
            ? "Studio couldn’t verify the update. Your current build is unchanged. Studio will retry when idle."
            : "Studio couldn’t check for or download an update. It will retry when idle.");
    }

    internal async Task CheckAsync(CancellationToken token)
    {
        if (!Enabled || Ready) return;
        Set("checking", "Checking for Studio updates…");
        try
        {
            string cache = StudioRelease.DirectoryUnder(_root, StudioRelease.Cache);
            using var lease = new FileStream(Path.Combine(cache, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var staged = await ReadPendingAsync(cache, token);
            if (staged is not null)
            {
                ReadyToApply(staged.Version, File.Exists(Path.Combine(cache, StudioRelease.Failure)));
                return;
            }
            string? version = await _feed.FindAsync(_installed, token);
            if (version is null)
            {
                Set("current", "Studio is up to date.");
                return;
            }
            Set("downloading", $"Downloading Studio {version}…", version);
            await _feed.DownloadReleaseAsync(version, cache, token);
            ReadyToApply(version, false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Set("waiting", "The update check will resume when Studio is idle.");
            throw;
        }
    }

    private async Task<StudioRelease?> ReadPendingAsync(string cache, CancellationToken token)
    {
        string descriptor = Path.Combine(cache, StudioRelease.Descriptor);
        string package = Path.Combine(cache, StudioRelease.Archive);
        if (!File.Exists(descriptor)) return null;
        try
        {
            StudioRelease.RejectLink(descriptor);
            StudioRelease.RejectLink(package);
            if (new FileInfo(descriptor).Length > StudioRelease.MaxDescriptorBytes) throw new InvalidDataException();
            var release = StudioRelease.Verify(await File.ReadAllBytesAsync(descriptor, token));
            if (StudioRelease.Newer(release.Version, _installed))
            {
                await using var contents = File.OpenRead(package);
                await ReleaseFeed.VerifyPackageAsync(contents, release, token);
                return release;
            }
        }
        catch (Exception error) when (error is InvalidDataException or System.Security.Cryptography.CryptographicException or FileNotFoundException)
        {
            Trace.TraceInformation("Discarding an invalid staged Studio update.");
        }
        // Only discard the two updater-owned files. Never enumerate user-installed resources.
        File.Delete(descriptor);
        File.Delete(package);
        return null;
    }

    private void ReadyToApply(string version, bool retry)
    {
        Set("ready", retry
            ? $"The previous install did not finish. Studio {version} will retry after all Studio windows close."
            : $"Studio {version} is ready. It will install after you close Studio.", version);
    }

    internal void ApplyAfterExit()
    {
        if (!Ready) return;
        string cache = StudioRelease.DirectoryUnder(_root, StudioRelease.Cache);
        string original = Path.Combine(_root, StudioRelease.Worker);
        StudioRelease.RejectLink(original);
        string staged = Path.Combine(cache, StudioRelease.Worker);
        string temp = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(original, temp);
            File.Move(temp, staged, true);
            var start = new ProcessStartInfo(staged)
            {
                WorkingDirectory = cache, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
            };
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var worker = Process.Start(start);
        }
        finally { File.Delete(temp); }
    }

    public void Dispose() => _http.Dispose();
}
