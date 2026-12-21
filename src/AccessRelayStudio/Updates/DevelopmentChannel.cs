#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AccessRelayStudio.Updates;

// Enrollment lives outside the installation. Copying the program, the ZIP or a
// profile to another machine (or just another folder) never enables this feed.
internal enum DevelopmentMode { Off, Active, Paused, Local }

internal static class DevelopmentChannel
{
    private const string Key = @"Software\AccessRelay Studio\DevelopmentUpdates";
    internal const string Folder = "main";
    internal const string Failure = "main-failed.txt";
    internal const string Project = "tuckthomas/accessrelay-studio";
    internal const string Workflow = ".github/workflows/build.yml";

    internal static DevelopmentMode Read(string root)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            if (!Matches(key, root)) return DevelopmentMode.Off;
            if (key!.GetValue("Channel") is "Local") return DevelopmentMode.Local;
            return key.GetValue("Paused") is 0 ? DevelopmentMode.Active : DevelopmentMode.Paused;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            return DevelopmentMode.Off;
        }
    }

    private static bool Matches(RegistryKey? key, string root) => key != null &&
        string.Equals(key.GetValue("Machine") as string, Environment.MachineName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(key.GetValue("Directory") as string, root, StringComparison.OrdinalIgnoreCase);

    internal static string LocalSource(string root)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        if (!Matches(key, root) || key!.GetValue("Channel") is not "Local")
            throw new InvalidOperationException("The local build setting changed. Reopen Studio and try again.");
        var source = key.GetValue("SourceDirectory") as string;
        // Match Get-StudioLocalEnrollment for older checkouts enrolled before SourceDirectory.
        if (string.IsNullOrEmpty(source) && string.Equals(Path.GetFileName(root), "AccessRelayStudio-Beta", StringComparison.OrdinalIgnoreCase))
            source = Path.GetDirectoryName(root);
        return source ?? "";
    }

    // The UI can pause a locally enrolled installation but cannot enroll a new one.
    internal static void SetPaused(string root, bool paused)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key, writable: true);
        if (!Matches(key, root)) throw new InvalidOperationException("Development updates are not enabled for this installation.");
        key!.SetValue("Paused", paused ? 1 : 0, RegistryValueKind.DWord);
    }

    internal static bool ValidCommit(string? value) => value != null && value.Length == 40 &&
        Regex.IsMatch(value, @"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant);

    internal static string? RevisionOf(string directory, string file = "AccessRelayStudio.dll")
    {
        string path = Path.Combine(directory, file);
        StudioRelease.RejectLink(path);
        string[] parts = (FileVersionInfo.GetVersionInfo(path).ProductVersion ?? "").Split('+');
        return parts.Length == 2 && StudioRelease.Valid(parts[0]) && ValidCommit(parts[1]) ? parts[1] : null;
    }

    // A paused or interrupted check can leave a complete package. Retain only
    // the selected commit. Never traverse a link or remove unrelated files.
    internal static void DiscardSuperseded(string cache, string? keep)
    {
        try
        {
            string releases = Path.Combine(cache, Folder);
            if (!Directory.Exists(releases)) return;
            StudioRelease.RejectLink(releases);
            foreach (string dir in Directory.GetDirectories(releases))
            {
                string revision = Path.GetFileName(dir);
                if (!ValidCommit(revision) || revision == keep) continue;
                StudioRelease.RejectLink(dir);
                string file = Path.Combine(dir, StudioRelease.Archive);
                if (File.Exists(file))
                {
                    StudioRelease.RejectLink(file);
                    File.Delete(file);
                }
                if (Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Trace.TraceInformation("A prior development download is still in use.");
        }
    }

    internal static string PackageDirectory(string cache, string commit)
    {
        if (!ValidCommit(commit)) throw new InvalidDataException("Invalid Studio source revision.");
        return StudioRelease.DirectoryUnder(StudioRelease.DirectoryUnder(cache, Folder), commit);
    }
}
