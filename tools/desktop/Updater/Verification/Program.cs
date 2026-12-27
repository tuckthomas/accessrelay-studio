using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;
using AccessRelayStudio.Updates;

internal static class Program
{
    internal static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static async Task Throws<T>(Func<Task> task) where T : Exception
    {
        try { await task(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static async Task Main(string[] args)
    {
        if (args is ["--stage-main", var currentCommit, var expectedCommit, var target])
        {
            string cache = Path.GetFullPath(target);
            if (!DevelopmentChannel.ValidCommit(currentCommit) || !DevelopmentChannel.ValidCommit(expectedCommit))
                throw new ArgumentException("Supply both full Studio source revisions.");
            Directory.CreateDirectory(cache);
            StudioRelease.RejectLink(cache);
            var feed = new DevelopmentFeed(new GitHubClient());
            var build = await feed.FindAsync(cache, currentCommit, default);
            Require(build?.Commit == expectedCommit, "Unexpected main revision.");
            Console.WriteLine($"Verified main workflow selection {build!.RunId}, commit {build.Commit}.");
            await feed.StageAsync(build, cache, default);
            Require(await feed.FindAsync(cache, expectedCommit, default) is null, "Offered the installed commit.");
            Console.WriteLine("PASS verified GitHub development artifact, workflow identity, revision and no repeat.");
            return;
        }
        if (args is ["--verify", var folder])
        {
            var release = StudioRelease.Verify(File.ReadAllBytes(Path.Combine(folder, StudioRelease.Descriptor)));
            using var archive = File.OpenRead(Path.Combine(folder, StudioRelease.Archive));
            release.VerifyArchive(archive);
            archive.Position = 0;
            await ReleaseFeed.VerifyPackageAsync(archive, release, default);
            Console.WriteLine($"PASS Studio {release.Version}, signed metadata and {release.Bytes} archive bytes.");
            return;
        }
        if (args is ["--live", var previous, var expected, var output])
        {
            if (Directory.Exists(output)) throw new InvalidOperationException("Choose a new verification directory.");
            Directory.CreateDirectory(output);
            string install = StudioRelease.DirectoryUnder(Path.GetFullPath(output), "stage-" + Guid.NewGuid().ToString("N"));
            string cache = Path.Combine(install, StudioRelease.Cache);
            // A placeholder enables the release path. This test never launches an executable.
            File.WriteAllText(Path.Combine(install, StudioRelease.Worker), "verification");
            try
            {
                using var client = new StudioUpdateService(install, previous, false, () => { });
                await client.CheckAsync(default);
                Require(client.Ready, "The previous build did not stage a release.");
                var release = StudioRelease.Verify(File.ReadAllBytes(Path.Combine(cache, StudioRelease.Descriptor)));
                Require(release.Version == expected, "Unexpected published version.");

                var offline = new TestFeed();
                using var resumed = new StudioUpdateService(install, previous, false, () => { }, new HttpClient(offline));
                await resumed.CheckAsync(default);
                Require(resumed.Ready && offline.Requests.Count == 0, "Offline restart lost a verified update.");
                foreach (string name in new[] { StudioRelease.Archive, StudioRelease.Descriptor })
                    File.Move(Path.Combine(cache, name), Path.Combine(output, name));

                using var current = new StudioUpdateService(install, expected, false, () => { });
                await current.CheckAsync(default);
                Require(!current.Ready, "Current version offered a second update.");
                Console.WriteLine($"PASS live channel {previous} to {release.Version}, offline recovery, no repeat, SHA-256 {release.Digest}.");
            }
            finally { Directory.Delete(install, recursive: true); }
            return;
        }
        bool publisherOnly = args is ["--local-publisher"];
        bool localAddOnsOnly = args is ["--local-add-ons"];
        bool catalogOnly = args is ["--catalog"];
        if (args.Length != 0 && !publisherOnly && !localAddOnsOnly && !catalogOnly) throw new ArgumentException("Unexpected verification arguments.");
        string root = Directory.CreateTempSubdirectory("AccessRelay-Updates-").FullName;
        try
        {
            if (publisherOnly) { await CheckBackgroundCloseAsync(root); return; }
            if (catalogOnly) { await CatalogChecks.RunAsync(root); return; }
            if (localAddOnsOnly) { await LocalAddOnChecks.RunAsync(root); return; }
            CheckSchedule();
            await DevelopmentChecks.RunAsync(root);
            await CatalogChecks.RunAsync(root);
            await LocalAddOnChecks.RunAsync(root);
            await CheckFeedAsync(root);
            await CheckLocalAsync(root);
            await CheckBackgroundCloseAsync(root);
            await CheckLocalChangesAsync(root);
            CheckArchivePaths(root);
            TransactionChecks.Run(root);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CheckSchedule()
    {
        var ticks = new Queue<TaskCompletionSource>();
        var intervals = new List<TimeSpan>();
        Task Delay(TimeSpan interval, CancellationToken token)
        {
            intervals.Add(interval);
            var t = new TaskCompletionSource();
            token.Register(() => t.TrySetCanceled(token));
            ticks.Enqueue(t);
            return t.Task;
        }
        using var lifetime = new CancellationTokenSource();
        bool idle = false;
        int calls = 0, failures = 0;
        Task Check(CancellationToken token)
        {
            calls++;
            if (calls is 1 or 2) throw new HttpRequestException();
            return Task.CompletedTask;
        }
        var loop = new IdleUpdateCheck(() => idle, Check, _ => failures++, lifetime.Token, Delay);
        loop.Start(TimeSpan.FromSeconds(5));
        ticks.Dequeue().SetResult();
        Require(calls == 0 && intervals.Last() == IdleUpdateCheck.WhenBusy, "Busy startup must defer.");
        idle = true;
        ticks.Dequeue().SetResult();
        Require(failures == 1 && intervals.Last() == TimeSpan.FromMinutes(1), "Missing network retry.");
        ticks.Dequeue().SetResult();
        Require(failures == 2 && intervals.Last() == TimeSpan.FromMinutes(2), "Missing retry backoff.");
        ticks.Dequeue().SetResult();
        Require(calls == 3 && intervals.Last() == IdleUpdateCheck.NormalInterval, "No periodic refresh after recovery.");
        loop.RetryLater();
        Require(intervals.Last() == TimeSpan.FromMinutes(1), "Failure backoff was not reset.");
        lifetime.Cancel();
        Require(ticks.All(t => t.Task.IsCanceled), "A refresh survived shutdown.");

        using var closing = new CancellationTokenSource();
        ticks.Clear();
        int started = 0;
        var paused = new IdleUpdateCheck(() => true, async token =>
        {
            if (++started != 1) return;
            var active = new TaskCompletionSource();
            token.Register(() => active.TrySetCanceled(token));
            await active.Task;
        }, _ => failures++, closing.Token, Delay);
        paused.Start(TimeSpan.Zero);
        ticks.Dequeue().SetResult();
        paused.CheckSoon();
        Require(started == 1 && ticks.Count == 0, "A second check overlapped the first.");
        paused.PauseActive();
        Require(intervals.Last() == IdleUpdateCheck.WhenBusy, "Cancelled check was lost.");
        ticks.Dequeue().SetResult();
        Require(started == 2 && failures == 2, "Cancelled check did not retry.");
        paused.SetSuspended(true);
        Require(ticks.Dequeue().Task.IsCanceled, "A background timer survived a user pause.");
        paused.CheckSoon();
        Require(ticks.Count == 0, "Manual check bypassed the pause.");
        paused.SetSuspended(false);
        Require(intervals.Last() == TimeSpan.Zero, "Resume did not request an immediate idle check.");
        ticks.Dequeue().SetResult();
        Require(started == 3, "The development channel did not resume.");
        closing.Cancel();
        Console.WriteLine("PASS busy, offline, cancellation, backoff, recovery, pause, resume, deduplication and shutdown.");
    }

    private static async Task CheckFeedAsync(string root)
    {
        Require(StudioRelease.Newer("1.9.0-beta.10", "1.9.0-beta.9") &&
            StudioRelease.Newer("1.9.0", "1.9.0-beta.10") && !StudioRelease.Newer("2.0.0-beta.1", "1.9.0") &&
            !StudioRelease.Newer("1.9.0-beta.9", "1.9.0-beta.10") && !StudioRelease.Newer("../file", "1.0.0"),
            "Studio version ordering failed.");
        byte[] list = """[{"tag_name":"studio-v1.9.0-beta.35","draft":true,"prerelease":true},{"tag_name":"studio-v1.9.0-beta.11","draft":false,"prerelease":true},{"tag_name":"studio-v1.9.0-beta.9","draft":false,"prerelease":true}]"""u8.ToArray();
        var fake = new TestFeed { Data = { [ReleaseFeed.Index] = list } };
        using var http = new HttpClient(fake);
        var client = new ReleaseFeed(http);
        Require(await client.FindAsync("1.9.0-beta.8", default) == "1.9.0-beta.11", "Wrong release chosen.");
        Require(await client.FindAsync("1.9.0-beta.11", default) is null, "Downgrade offered.");
        string asset = "https://github.com/tuckthomas/accessrelay-studio/releases/download/studio-v1.9.0-beta.11/" + StudioRelease.Descriptor;
        fake.Data[asset] = Encoding.ASCII.GetBytes("AccessRelayStudio-win-x64-v1\n1.9.0-beta.11\n13\n" +
            new string('0', 64) + "\n" + Convert.ToBase64String(new byte[64]) + "\n");
        await Throws<InvalidDataException>(() => client.DownloadReleaseAsync("1.9.0-beta.11", root, default));
        Require(fake.Requests.Last() == asset && !File.Exists(Path.Combine(root, StudioRelease.Archive)), "Untrusted metadata reached package download.");
        fake.Redirect = new Uri("https://example.org/other");
        await Throws<InvalidDataException>(() => client.FindAsync("1.9.0-beta.8", default));
        int count = fake.Requests.Count;
        File.WriteAllText(Path.Combine(root, StudioRelease.Worker), "fixture");
        using var isolated = new StudioUpdateService(root, "1.9.0-beta.8", true, () => { }, http);
        await isolated.CheckAsync(default);
        Require(!isolated.Enabled && fake.Requests.Count == count, "Test sessions attempted a self-update.");
        await Throws<InvalidOperationException>(() =>
        {
            isolated.StartLocalUpdate(() => true, default);
            return Task.CompletedTask;
        });
        Console.WriteLine("PASS channel ordering, draft filtering, signature rejection, redirects and isolated launches.");
    }

    private static async Task CheckLocalAsync(string root)
    {
        // Exercise the real restart check against a disposable publisher. Never start or close Studio.
        string source = Directory.CreateDirectory(Path.Combine(root, "working copy")).FullName;
        string install = Directory.CreateDirectory(Path.Combine(root, "local installation")).FullName;
        string scripts = Directory.CreateDirectory(Path.Combine(source, "scripts")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "StudioLocal.ps1"), Path.Combine(scripts, "StudioLocal.ps1"));
        File.WriteAllText(Path.Combine(scripts, "Publish-Beta.ps1"), $$"""
            param([switch]$Local, [switch]$SkipVirtualDeviceTests, [string]$InstallDirectory)
            $ErrorActionPreference = 'Stop'
            if (!$Local -or !$SkipVirtualDeviceTests -or $InstallDirectory -ne (Join-Path $PWD.Path '..\local installation' -Resolve)) { exit 9 }
            . (Join-Path $PSScriptRoot 'StudioLocal.ps1')
            if (Test-Path -LiteralPath (Join-Path $InstallDirectory 'current')) { exit 0 }
            try { Confirm-StudioRestart $env:STUDIO_LOCAL_RESTART_PIPE {{Environment.ProcessId}} }
            catch { exit 1 }
            Set-Content -LiteralPath (Join-Path $InstallDirectory 'approved') 'yes'
            """);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        int checks = 0;
        async Task<string> Run(bool idle)
        {
            var start = StudioUpdateService.LocalPublisher(source, install);
            Require(!start.UseShellExecute && start.CreateNoWindow, "Publisher would open a console.");
            return await StudioUpdateService.PublishLocalAsync(start, () => { checks++; return idle; }, timeout.Token);
        }
        string approval = Path.Combine(install, "approved");
        Require((await Run(false)).Contains("active sessions") && checks == 1 && !File.Exists(approval), "A busy session approved restart.");
        Require((await Run(true)).Contains("matches") && checks == 2 && File.Exists(approval), "Idle restart was not approved.");
        File.WriteAllText(Path.Combine(install, "current"), "");
        Require((await Run(true)).Contains("matches") && checks == 2, "A current installation requested a restart.");
        Console.WriteLine("PASS local publisher paths, busy session protection, idle restart approval and unchanged builds.");
    }

    private static async Task CheckBackgroundCloseAsync(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "background publisher")).FullName;
        string install = Directory.CreateDirectory(Path.Combine(root, "background installation")).FullName;
        string scripts = Directory.CreateDirectory(Path.Combine(source, "scripts")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "StudioLocal.ps1"), Path.Combine(scripts, "StudioLocal.ps1"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // Simulate a desktop process outside the publisher's process list.
        string folder = Directory.CreateDirectory(Path.Combine(install, ".studio-update")).FullName;
        string host = Path.Combine(install, "AccessRelayStudio.exe");
        using var held = File.Open(host, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var lease = File.Open(Path.Combine(folder, "update.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var request = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = StudioUpdateService.WatchCloseRequests(install, () =>
        {
            if (StudioUpdateService.CloseRequested(install)) request.TrySetResult();
        });
        File.WriteAllText(Path.Combine(scripts, "Publish-Beta.ps1"), """
            param([switch]$Local, [switch]$SkipVirtualDeviceTests, [string]$InstallDirectory)
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PSScriptRoot 'StudioLocal.ps1')
            (Lock-StudioHost (Join-Path $InstallDirectory 'AccessRelayStudio.exe') 8000 -RequestClose).Dispose()
            exit 0
            """);
        var start = StudioUpdateService.LocalPublisher(source, install);
        start.RedirectStandardError = true;
        using var worker = System.Diagnostics.Process.Start(start)!;
        var errors = worker.StandardError.ReadToEndAsync();
        await request.Task.WaitAsync(TimeSpan.FromSeconds(10));
        held.Dispose();
        await worker.WaitForExitAsync(timeout.Token);
        Require(worker.ExitCode == 0 && !StudioUpdateService.CloseRequested(install) &&
            !File.Exists(Path.Combine(folder, "close.request")), $"Publisher exit {worker.ExitCode}, signal present {File.Exists(Path.Combine(folder, "close.request"))}. " + await errors);
        Console.WriteLine("PASS background shutdown request, host lock handoff and cleanup.");
    }

    private static async Task CheckLocalChangesAsync(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "local checkout")).FullName;
        string Git(params string[] arguments)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = source, RedirectStandardOutput = true };
            foreach (string argument in (string[])["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", .. arguments])
                start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Require(process.ExitCode == 0, "Could not prepare the test checkout.");
            return output.Trim();
        }
        string Commit(string file)
        {
            string path = Path.Combine(source, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, "change\n");
            Git("add", ".");
            Git("commit", "-q", "-m", file);
            return Git("rev-parse", "HEAD");
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<StudioUpdateService.LocalChanges?> Find(string commit) => StudioUpdateService.FindLocalChangesAsync(source, commit, timeout.Token);
        Git("init", "-q");
        string first = Commit("src/app.cs");
        Require(await Find(first) is null, "The installed commit was offered again.");
        Commit("docs/note.md");
        Commit("src/App/WindowsVerification/check.cs");
        string tests = Commit("src/ui/App.test.tsx");
        Require(await Find(first) is null, "Notes or tests alone were offered as an update.");
        Commit("src/app.cs");
        string last = Commit("tools/desktop/worker.cs");
        Require(await Find(first) == new StudioUpdateService.LocalChanges(last, 2), "Newer local commits were not offered.");
        Git("checkout", "-q", tests);
        Require(await Find(last) is null, "An older checkout was offered.");
        await Throws<IOException>(() => Find(new string('0', 40)));
        await Throws<InvalidDataException>(() => Find("HEAD"));

        Task<IReadOnlyList<string>> Missing(string commit) => StudioUpdateService.FindMissingFromMainAsync(source, commit, timeout.Token);
        await Throws<IOException>(() => Missing(last));
        string remote = Path.Combine(root, "remote.git");
        Git("init", "-q", "--bare", remote);
        Git("remote", "add", "origin", remote);
        Git("push", "-q", "origin", $"{last}:refs/heads/main");
        Require((await Missing(last)).Count == 0, "A build of main was reported as behind.");
        Git("checkout", "-q", last);
        Commit("docs/later.md");
        string newest = Commit("src/later.cs");
        Git("push", "-q", "origin", $"{newest}:refs/heads/main");
        Git("update-ref", "refs/remotes/origin/main", last);
        Git("checkout", "-q", last);
        Require((await Missing(last)).SequenceEqual(["src/later.cs"]), "A build behind main did not list the missing app commit.");
        Require(Git("rev-parse", "refs/remotes/origin/main") == last && Git("rev-parse", "HEAD") == last, "The comparison moved a branch.");
        foreach (string file in Directory.GetFiles(remote, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        // Git marks its objects read-only, which blocks removal of the test folder.
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Console.WriteLine("PASS local build notices ignore notes, tests and older checkouts, and compare with main without moving a branch.");
    }

    private static void CheckArchivePaths(string root)
    {
        foreach (var name in new[] { "../app.dll", "C:/file", "/file", "path\\file", "app.dll:stream", "a//b",
            "NUL.txt", "dir./a", "InstalledPacks/file", "VirtualMicrophone/AccessRelay.VirtualMicUsbId.txt",
            "CudaRuntime/foo", "NeuralVoice/x", "NeuralVoice/Models/mine/model.gguf", "DialogueSeparation/mrx.int8.onnx", "TrainingData/take", ".studio-update/x" })
        {
            try { InstallTransaction.Destination(root, name); }
            catch (InvalidDataException) { continue; }
            throw new Exception("Unexpected release path accepted: " + name);
        }
        Require(InstallTransaction.Destination(root, "DesktopUi/index.html") == Path.Combine(root, "DesktopUi", "index.html"),
            "Valid resource rejected.");
        Console.WriteLine("PASS updater path containment and local data protection.");
    }
}

internal sealed class TestFeed : HttpMessageHandler
{
    internal Dictionary<string, byte[]> Data { get; } = [];
    internal List<string> Requests { get; } = [];
    internal Uri? Redirect;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string url = request.RequestUri!.AbsoluteUri;
        Requests.Add(url);
        if (Redirect is not null)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = Redirect } });
        if (!Data.TryGetValue(url, out var bytes)) throw new HttpRequestException("Unexpected download.");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }
}
