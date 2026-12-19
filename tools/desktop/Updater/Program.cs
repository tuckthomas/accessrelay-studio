using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading;
using EliteScriptStudio.Updates;

internal static class Program
{
    // Never accept an installation path, arbitrary download URL or executable as a command argument.
    private static int Main(string[] args)
    {
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        string cache = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        bool development = args.Length == 3 && args[1] == "main" && DevelopmentChannel.ValidCommit(args[2]);
        if (Path.GetFileName(cache) != StudioRelease.Cache || (args.Length != 1 && !development) ||
            !int.TryParse(args[0], out int parent) || parent < 0) return 2;
        var root = Directory.GetParent(cache).FullName;
        string failure = Path.Combine(cache, development ? DevelopmentChannel.Failure : StudioRelease.Failure);
        try
        {
            StudioRelease.RejectLink(root);
            StudioRelease.RejectLink(cache);
            if (parent > 0 && !WaitForExit(parent)) return 3;
            using var lease = new FileStream(Path.Combine(cache, "update.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            var mode = DevelopmentChannel.Read(root);
            if (development)
            {
                if (mode != DevelopmentMode.Active) return 5;
                return InstallMain(root, cache, args[2], failure);
            }
            if (mode != DevelopmentMode.Off) return 5;
            string archive = Path.Combine(cache, StudioRelease.Archive);
            string descriptor = Path.Combine(cache, StudioRelease.Descriptor);
            StudioRelease.RejectLink(descriptor);
            StudioRelease.RejectLink(archive);
            if (new FileInfo(descriptor).Length > StudioRelease.MaxDescriptorBytes) throw new InvalidDataException();
            var release = StudioRelease.Verify(File.ReadAllBytes(descriptor));
            string current = InstallTransaction.VersionOf(root);
            if (!StudioRelease.Newer(release.Version, current)) return 4;
            using (var stream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                release.VerifyArchive(stream);
                stream.Position = 0;
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
                InstallTransaction.Apply(zip, root, cache, release.Version, current);
            }
            File.Delete(failure);
            File.Delete(descriptor);
            File.Delete(archive);
            return 0;
        }
        catch (Exception error)
        {
            // No potentially private paths or release URLs in the error marker.
            try
            {
                StudioRelease.RejectLink(cache);
                using var file = new StreamWriter(new FileStream(failure, FileMode.CreateNew, FileAccess.Write));
                file.WriteLine(error.GetType().Name);
                file.WriteLine(error.HResult);
                file.WriteLine(error.TargetSite?.Name);
            }
            catch { }
            return 1;
        }
    }

    private static int InstallMain(string root, string cache, string requested, string failure)
    {
        string current = DevelopmentChannel.RevisionOf(root) ?? throw new InvalidDataException();
        var client = new GitHubClient();
        // Re-check the branch after exit. A newer green push supersedes a queued update.
        var build = MainBuild.FindAsync(client, cache, current, CancellationToken.None).GetAwaiter().GetResult();
        if (build == null || build.Commit != requested) return 4;
        string directory = DevelopmentChannel.PackageDirectory(cache, requested);
        string archive = Path.Combine(directory, StudioRelease.Archive);
        StudioRelease.RejectLink(archive);
        using (var stream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length <= 0 || stream.Length > StudioRelease.MaxDownloadBytes) throw new InvalidDataException();
            build.VerifyAsync(client, directory, CancellationToken.None).GetAwaiter().GetResult();
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            InstallTransaction.ApplyDevelopment(zip, root, cache, current, requested);
        }
        DevelopmentChannel.DiscardSuperseded(cache, null);
        try { File.Delete(failure); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return 0;
    }

    private static bool WaitForExit(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit(90_000);
        }
        catch (ArgumentException) { return true; }
    }
}
