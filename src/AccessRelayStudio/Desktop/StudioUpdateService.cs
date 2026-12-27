using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Http;
using AccessRelayStudio.Updates;

namespace AccessRelayStudio.Desktop;

// Only a locally enrolled installation reads main. Isolated sessions never install updates.
internal sealed class StudioUpdateService : IDisposable
{
    private readonly HttpClient _http;
    private readonly ReleaseFeed _feed;
    private readonly string _root, _installed;
    private readonly Action _changed;
    private string _phase = "waiting", _message = "Studio will check for updates when idle.";
    private readonly DevelopmentFeed? _development;
    private readonly string? _commit;
    private string? _version, _pendingCommit;
    private bool _localUpdating;
    private LocalChanges? _available;
    internal sealed record LocalChanges(string Commit, int Count);
    internal bool Development => _development is not null;
    internal bool Paused { get; private set; }
    internal bool Local => _phase == "local";
    internal static readonly TimeSpan DevelopmentInterval = TimeSpan.FromMinutes(3);
    internal bool Ready => _phase == "ready";
    internal bool Enabled => _phase is not ("disabled" or "local");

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
            var mode = DevelopmentChannel.Read(_root);
            if (mode == DevelopmentMode.Local)
            {
                _phase = "local";
                _message = "Save your work first. Studio restarts only if files need replacing.";
                _commit = DevelopmentChannel.RevisionOf(_root);
                return;
            }
            if (mode != DevelopmentMode.Off)
            {
                _development = new DevelopmentFeed(new GitHubClient());
                _commit = DevelopmentChannel.RevisionOf(_root);
                Paused = mode == DevelopmentMode.Paused;
                if (Paused) { _phase = "paused"; _message = PausedMessage; }
                else _message = "Studio will check main when idle.";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _phase = "disabled";
            _message = "Studio couldn’t access the update location. Open the app directly from its installation folder.";
        }
    }

    private const string PausedMessage = "Development updates are paused. This build will stay installed until you resume.";

    internal object State() => new
    {
        phase = _phase, message = _message, version = _version, development = Development,
        commit = _commit, paused = Paused, localUpdating = _localUpdating,
        available = _available is null ? null : new { commit = _available.Commit, count = _available.Count }
    };

    internal void StartLocalUpdate(Func<bool> idle, CancellationToken token)
    {
        if (_phase != "local") throw new InvalidOperationException("This installation does not use local builds.");
        if (_localUpdating || token.IsCancellationRequested) return;
        if (!idle()) { Set("local", LocalBusy); return; }
        var start = LocalPublisher(DevelopmentChannel.LocalSource(_root), _root);
        _localUpdating = true;
        Set("local", "Checking local files and building any changes. Keep Studio idle until the update finishes.");
        _ = RunLocalUpdateAsync(start, idle, token);
    }

    private const string LocalBusy = "Save your work and stop any active sessions before updating Studio. Then try again.";

    private async Task CheckLocalAsync(CancellationToken token)
    {
        if (_localUpdating || _commit is null) return;
        var found = await FindLocalChangesAsync(DevelopmentChannel.LocalSource(_root), _commit, token);
        if (_localUpdating || found == _available) return;
        _available = found;
        _changed();
    }

    /// <summary>Counts commits in the local checkout that would change the installed build. Never contacts a remote.</summary>
    internal static async Task<LocalChanges?> FindLocalChangesAsync(string source, string installed, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(source) || !DevelopmentChannel.ValidCommit(installed))
            throw new InvalidDataException("The local source folder or installed commit is invalid.");
        string head = await GitAsync(source, token, "rev-parse", "--verify", "HEAD");
        if (!DevelopmentChannel.ValidCommit(head)) throw new InvalidDataException("Cannot identify the Studio checkout.");
        if (head == installed) return null;
        string count = await GitAsync(source, token, ["rev-list", "--count", $"{installed}..{head}", "--", .. AppPaths]);
        return int.TryParse(count, out int changes) && changes > 0 ? new(head, changes) : null;
    }

    // Notes, tests and verification tools are not part of the app.
    private static readonly string[] AppPaths = ["src", "tools/desktop",
        ":(exclude,glob)**/*Verification/**", ":(exclude,glob)**/e2e/**", ":(exclude,glob)**/*.test.ts*", ":(exclude,glob)**/*.md"];

    /// <summary>Compares the installed local build with GitHub, only when the person opens the Change Log.</summary>
    internal async Task<object> CompareWithMainAsync(CancellationToken token)
    {
        try
        {
            if (!Local || _commit is null) throw new InvalidDataException("This is not a local build with a known commit.");
            var missing = await FindMissingFromMainAsync(DevelopmentChannel.LocalSource(_root), _commit, token);
            return new { state = missing.Count == 0 ? "current" : "behind", missing };
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            // Never report a failed check as a current build.
            Trace.TraceInformation("Studio main comparison: {0}", error.GetType().Name);
            return new { state = "unknown", missing = Array.Empty<string>() };
        }
    }

    /// <summary>Lists app commits on the remote main branch that the installed build lacks, newest first.
    /// Downloads commits without moving a branch, so it cannot disturb the checkout or a pull in progress.</summary>
    internal static async Task<IReadOnlyList<string>> FindMissingFromMainAsync(string source, string installed, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(source) || !DevelopmentChannel.ValidCommit(installed))
            throw new InvalidDataException("The local source folder or installed commit is invalid.");
        const string branch = "refs/heads/main";
        string main = (await GitAsync(source, token, "ls-remote", "--exit-code", "origin", branch)).Split('\t')[0];
        if (!DevelopmentChannel.ValidCommit(main)) throw new InvalidDataException("Cannot identify main on GitHub.");
        if (main == installed) return [];
        await GitAsync(source, token, "fetch", "--quiet", "--no-tags", "--no-write-fetch-head", "--no-auto-maintenance", "--refmap=", "origin", branch);
        string log = await GitAsync(source, token, ["log", "--no-merges", "--format=%s", $"{installed}..{main}", "--", .. AppPaths]);
        return log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static async Task<string> GitAsync(string source, CancellationToken token, params string[] arguments)
    {
        // The publisher uses Git from PATH too. Skip relative entries so the working folder cannot supply it.
        string git = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(folder => folder.Trim().Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(folder => Path.Combine(folder, "git.exe")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Git is required to check for local builds.");
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = source, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "never";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var process = Process.Start(start) ?? throw new IOException("Could not start Git.");
        try
        {
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            string output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await errors;
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) throw new IOException("Git could not read the local source folder.");
            return output.Trim();
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    internal static ProcessStartInfo LocalPublisher(string source, string install)
    {
        if (!Path.IsPathFullyQualified(source) || source.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("Studio needs a local source folder to build updates.");
        var script = Path.Combine(Path.GetFullPath(source), "scripts", "Publish-Beta.ps1");
        if (!File.Exists(script)) throw new FileNotFoundException("Studio couldn’t find the local build script. Check the enrolled source folder.");
        for (string? path = script; path != null; path = Path.GetDirectoryName(path)) StudioRelease.RejectLink(path);
        string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        if (!File.Exists(shell)) throw new FileNotFoundException("Install PowerShell 7.5 or newer to update this local build.");
        var start = new ProcessStartInfo(shell)
        {
            WorkingDirectory = source, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-File", script, "-Local", "-SkipVirtualDeviceTests", "-InstallDirectory", install }
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        return start;
    }

    private async Task RunLocalUpdateAsync(ProcessStartInfo start, Func<bool> idle, CancellationToken token)
    {
        string result;
        try
        {
            result = await PublishLocalAsync(start, idle, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            Trace.TraceError("Local Studio update: {0}", error.GetType().Name);
            result = "Studio couldn’t start or finish the local build. Check the local build tools and try again.";
        }
        _localUpdating = false;
        if (!token.IsCancellationRequested) Set("local", result);
    }

    internal static async Task<string> PublishLocalAsync(ProcessStartInfo start, Func<bool> idle, CancellationToken token)
    {
        // Recheck on the window dispatcher just before replacement. Gameplay may have started during compilation.
        string name = $"StudioUpdate-{Environment.ProcessId}-{Guid.NewGuid():N}";
        using var restart = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        start.Environment["STUDIO_LOCAL_RESTART_PIPE"] = name;
        using var worker = Process.Start(start) ?? throw new IOException("Could not start the local publisher.");
        var exited = worker.WaitForExitAsync(token);
        var request = restart.WaitForConnectionAsync(token);
        bool blocked = false;
        if (await Task.WhenAny(exited, request) == request)
        {
            await request;
            blocked = !idle();
            await restart.WriteAsync(new byte[] { blocked ? (byte)0 : (byte)1 }, token);
        }
        await exited;
        if (blocked) return LocalBusy;
        return worker.ExitCode == 0 ? "Studio matches the saved source files on this PC."
            : "The local update failed. Check the build with scripts/Publish-Beta.ps1 -Local in the Studio source folder.";
    }

    internal void SetPaused(bool paused)
    {
        if (!Development || !Enabled) throw new InvalidOperationException("This installation uses GitHub Releases.");
        DevelopmentChannel.SetPaused(_root, paused);
        Paused = paused;
        _pendingCommit = null;
        Set(paused ? "paused" : "waiting", paused ? PausedMessage : "Studio will check main when idle.");
    }

    private void Set(string phase, string message, string? version = null)
    {
        _phase = phase;
        _message = message;
        _version = version;
        _changed();
    }

    internal void Queue()
    {
        if (!Enabled || Paused || Ready || _phase is "checking" or "downloading") return;
        Set("waiting", Development ? "Studio will check main when idle." : "Studio will check for updates when idle.");
    }

    internal void Failed(Exception error)
    {
        Trace.TraceInformation("Studio update check: {0}", error.GetType().Name);
        // A local build stays usable without the notice. The idle check tries again later.
        if (Paused || Local) return;
        if (Development)
        {
            Set("retry", "Studio couldn’t check or verify a development build. Check your GitHub CLI sign-in. Studio will retry when idle.");
            return;
        }
        Set("retry", error is InvalidDataException or System.Security.Cryptography.CryptographicException
            ? "Studio couldn’t verify the update. Your current build is unchanged. Studio will retry when idle."
            : "Studio couldn’t check for or download an update. It will retry when idle.");
    }

    internal async Task CheckAsync(CancellationToken token)
    {
        if (Local) { await CheckLocalAsync(token); return; }
        if (!Enabled || Paused || (Ready && !Development)) return;
        if (!Ready) Set("checking", Development ? "Checking main for a successful build…" : "Checking for Studio updates…");
        try
        {
            string cache = StudioRelease.DirectoryUnder(_root, StudioRelease.Cache);
            using var lease = new FileStream(Path.Combine(cache, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (_development is not null)
            {
                await CheckDevelopmentAsync(_development, cache, token);
                return;
            }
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
            if (!Paused && !Ready) Set("waiting", "The update check will resume when Studio is idle.");
            throw;
        }
    }

    private async Task CheckDevelopmentAsync(DevelopmentFeed feed, string cache, CancellationToken token)
    {
        if (_commit is null) throw new InvalidDataException("Development builds must record their source revision.");
        var build = await feed.FindAsync(cache, _commit, token);
        token.ThrowIfCancellationRequested();
        DevelopmentChannel.DiscardSuperseded(cache, build?.Commit);
        if (build is null)
        {
            _pendingCommit = null;
            Set("current", "No newer successful build is available on main.");
            return;
        }
        if (Ready && _pendingCommit == build.Commit) return;
        string shortId = build.Commit[..9];
        Set("downloading", $"Downloading and verifying main build {shortId}…", shortId);
        await feed.StageAsync(build, cache, token);
        token.ThrowIfCancellationRequested();
        if (Paused) return;
        if (DevelopmentChannel.Read(_root) != DevelopmentMode.Active)
        {
            Set("disabled", "The update channel changed. Reopen Studio to use the new setting.");
            return;
        }
        _pendingCommit = build.Commit;
        var retry = File.Exists(Path.Combine(cache, DevelopmentChannel.Failure));
        Set("ready", retry
            ? $"The previous install didn’t finish. Studio will retry main build {shortId} when you close it."
            : $"Verified main build {shortId} is ready. It will install after you close Studio.", shortId);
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
        if (!Ready || Paused) return;
        if (Development && (_pendingCommit is null || DevelopmentChannel.Read(_root) != DevelopmentMode.Active)) return;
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
            if (Development)
            {
                start.ArgumentList.Add("main");
                start.ArgumentList.Add(_pendingCommit!);
            }
            using var worker = Process.Start(start);
        }
        finally { File.Delete(temp); }
    }

    private FileSystemWatcher? _closeRequests;

    internal void WatchLocalPublisher(Action dispatch)
    {
        if (!Local) return;
        try
        {
            _closeRequests = WatchCloseRequests(_root, dispatch);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Trace.TraceWarning("Local publisher listener unavailable: {0}", error.Message);
        }
    }

    internal static FileSystemWatcher WatchCloseRequests(string root, Action dispatch)
    {
        string folder = Path.Combine(root, ".studio-update");
        var watcher = new FileSystemWatcher(folder, "close.request") { NotifyFilter = NotifyFilters.FileName };
        watcher.Created += (_, _) => dispatch();
        watcher.EnableRaisingEvents = true;
        if (File.Exists(Path.Combine(folder, "close.request"))) dispatch();
        return watcher;
    }

    // Recheck on the UI thread. An abandoned file or a delayed notification must never close Studio.
    internal static bool CloseRequested(string root)
    {
        static bool Held(string path)
        {
            try
            {
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return false;
            }
            catch (IOException error) { return (error.HResult & 0xffff) == 32; }
            catch (UnauthorizedAccessException) { return false; }
        }

        string folder = Path.Combine(root, ".studio-update");
        return Held(Path.Combine(folder, "update.lock")) && Held(Path.Combine(folder, "close.request"));
    }

    public void Dispose()
    {
        _closeRequests?.Dispose();
        _http.Dispose();
    }
}
