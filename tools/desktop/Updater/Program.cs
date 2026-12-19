using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using EliteScriptStudio.Updates;

internal static class Program
{
    // Never accept an installation path, arbitrary download URL or executable as a command argument.
    private static int Main(string[] args)
    {
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        string cache = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        if (Path.GetFileName(cache) != StudioRelease.Cache || args.Length != 1 ||
            !int.TryParse(args[0], out int parent) || parent < 0) return 2;
        var root = Directory.GetParent(cache).FullName;
        string failure = Path.Combine(cache, StudioRelease.Failure);
        try
        {
            StudioRelease.RejectLink(root);
            StudioRelease.RejectLink(cache);
            if (parent > 0 && !WaitForExit(parent)) return 3;
            using var lease = new FileStream(Path.Combine(cache, "update.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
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
