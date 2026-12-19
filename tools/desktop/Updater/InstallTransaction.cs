#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using EliteScriptStudio.Updates;

internal static class InstallTransaction
{
    private const string Host = "AccessRelayStudio.exe";
    private const long MaxExpanded = 4L * 1024 * 1024 * 1024;
    private static readonly HashSet<string> Protected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        StudioRelease.Cache, "InstalledPacks", "MarketplaceCache", "GamePacks", "Plugins", "TrainingResults",
        "TrainingData", "TrainingPython", "CaptureModels", "ControllerProfiles", "VoiceProfiles", "CudaRuntime",
        "NeuralVoice", "Narration", "Preferences", "Profiles", "Diagnostics", "WebCache", "diagnostics-contact.txt"
    };
    private static readonly string[] Required =
    {
        Host, "AccessRelayStudio.dll", "AccessRelayStudio.Engine.dll", "AccessRelayStudio.Runtime.dll",
        "AccessRelayStudio.Application.dll", "AccessRelayStudio.deps.json", "AccessRelayStudio.runtimeconfig.json",
        "DesktopUi/index.html", "DesktopUi/preferences.html", "coreclr.dll", "Mcp/AccessRelayStudio.Mcp.exe",
        "WebView2Loader.dll", "Microsoft.WindowsAppRuntime.dll", "Microsoft.UI.Xaml.dll", StudioRelease.Worker
    };

    private static readonly Regex Chunk = new Regex(@"\A([a-zA-Z0-9_.-]+)-[a-zA-Z0-9_-]{8}\.(?:js|css)\z", RegexOptions.CultureInvariant);

    internal static string VersionOf(string directory)
    {
        string assembly = Path.Combine(directory, "AccessRelayStudio.dll");
        StudioRelease.RejectLink(assembly);
        return (FileVersionInfo.GetVersionInfo(assembly).ProductVersion ?? "").Split('+')[0];
    }

    internal static string Destination(string root, string relative)
    {
        string[] parts = relative.Split('/');
        if (relative.Length > 240 || parts.Any(p => p.Length == 0 || p.EndsWith(".", StringComparison.Ordinal) ||
            p.EndsWith(" ", StringComparison.Ordinal) || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(p, @"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|\z)", RegexOptions.IgnoreCase)) ||
            Protected.Contains(parts[0]) ||
            relative.Equals("VirtualMicrophone/AccessRelay.VirtualMicUsbId.txt", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith("RemotePlay/GStreamer/", StringComparison.OrdinalIgnoreCase) ||
            (parts[0].Equals("DialogueSeparation", StringComparison.OrdinalIgnoreCase) &&
                !relative.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
                !relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Unexpected application resource.");

        string path = root;
        foreach (string part in parts)
        {
            path = Path.Combine(path, part);
            if (File.Exists(path) || Directory.Exists(path)) StudioRelease.RejectLink(path);
        }
        string full = Path.GetFullPath(path);
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Resource outside the installation.");
        return full;
    }

    internal static void Apply(ZipArchive zip, string root, string cache, string targetVersion, string originalVersion) =>
        ApplyCore(zip, root, cache, targetVersion, originalVersion, null, null);

    internal static void ApplyDevelopment(ZipArchive zip, string root, string cache, string current, string next)
    {
        if (!DevelopmentChannel.ValidCommit(current) || !DevelopmentChannel.ValidCommit(next) || current == next)
            throw new InvalidDataException("Invalid development revisions.");
        ApplyCore(zip, root, cache, null, VersionOf(root), current, next);
    }

    private static void ApplyCore(ZipArchive zip, string root, string cache, string? targetVersion, string originalVersion,
        string? currentCommit, string? nextCommit)
    {
        string work = StudioRelease.DirectoryUnder(cache, "apply-" + Guid.NewGuid().ToString("N").Substring(0, 16));
        string next = StudioRelease.DirectoryUnder(work, "new");
        string old = StudioRelease.DirectoryUnder(work, "old");
        var committed = new Stack<(string Target, string? Backup)>();
        bool keepBackup = false;
        try
        {
            var names = Extract(zip, next);
            if (Required.Any(name => !names.Contains(name))) throw new InvalidDataException("Incomplete Studio build.");
            if (nextCommit != null)
            {
                // A development commit can share the marketing version of the installed build.
                // Both the host and its managed entry point must identify the attested source.
                targetVersion = VersionOf(next);
                if (DevelopmentChannel.RevisionOf(next) != nextCommit ||
                    DevelopmentChannel.RevisionOf(next, Host) != nextCommit ||
                    (targetVersion != originalVersion && !StudioRelease.Newer(targetVersion, originalVersion)))
                    throw new InvalidDataException("Wrong Studio development build.");
            }
            else if (targetVersion == null || VersionOf(next) != targetVersion ||
                !StudioRelease.Newer(targetVersion, originalVersion)) throw new InvalidDataException("Wrong Studio release.");
            // Keep the executable exclusively locked until all dependencies have been replaced.
            // An already running instance prevents the entire operation, before the first write.
            string host = Destination(root, Host);
            using (var lease = new FileStream(host, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (VersionOf(root) != originalVersion || (currentCommit != null &&
                    (DevelopmentChannel.RevisionOf(root) != currentCommit || DevelopmentChannel.Read(root) != DevelopmentMode.Active)))
                    throw new InvalidOperationException("Installation changed or development updates were paused.");
                foreach (string name in names)
                {
                    string target = Destination(root, name);
                    if (Directory.Exists(target)) throw new IOException("A folder occupies an application file.");
                    if (!name.Equals(Host, StringComparison.OrdinalIgnoreCase) && File.Exists(target))
                    {
                        using var probe = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    }
                }
                foreach (string name in names.Where(n => !n.Equals(Host, StringComparison.OrdinalIgnoreCase)))
                    Replace(name);
                // Retire previous Vite chunks only for modules shipped by this release. Unknown files stay put.
                var assets = Destination(root, "DesktopUi/assets");
                var modules = names.Where(n => n.StartsWith("DesktopUi/assets/", StringComparison.OrdinalIgnoreCase))
                    .Select(n => Chunk.Match(Path.GetFileName(n))).Where(m => m.Success)
                    .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string path in Directory.GetFiles(assets))
                {
                    string name = Path.GetFileName(path);
                    var match = Chunk.Match(name);
                    if (!match.Success || !modules.Contains(match.Groups[1].Value) || names.Contains("DesktopUi/assets/" + name)) continue;
                    StudioRelease.RejectLink(path);
                    string retired = Path.Combine(old, "retired-" + name);
                    File.Move(path, retired);
                    committed.Push((path, retired));
                }
            }
            Replace(Host);
            if (VersionOf(root) != targetVersion || (nextCommit != null &&
                (DevelopmentChannel.RevisionOf(root) != nextCommit || DevelopmentChannel.RevisionOf(root, Host) != nextCommit)))
                throw new InvalidDataException("Installed build mismatch.");
        }
        catch
        {
            while (committed.Count > 0)
            {
                var file = committed.Pop();
                try
                {
                    if (file.Backup is null) File.Delete(file.Target);
                    else if (File.Exists(file.Target)) File.Replace(file.Backup, file.Target, null);
                    else File.Move(file.Backup, file.Target);
                }
                catch { keepBackup = true; }
            }
            throw;
        }
        finally
        {
            // Only a fresh, uniquely named child of the updater cache can be removed.
            if (!keepBackup && Directory.GetParent(work)?.FullName == cache && Path.GetFileName(work).StartsWith("apply-", StringComparison.Ordinal))
            {
                try { StudioRelease.RejectLink(work); Directory.Delete(work, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        void Replace(string name)
        {
            string target = Destination(root, name);
            string staged = Destination(next, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (File.Exists(target))
            {
                string backup = Destination(old, name);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Replace(staged, target, backup);
                committed.Push((target, backup));
            }
            else
            {
                File.Move(staged, target);
                committed.Push((target, null));
            }
        }
    }

    private static HashSet<string> Extract(ZipArchive zip, string next)
    {
        if (zip.Entries.Count > 12000) throw new InvalidDataException("Too many package files.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        byte[] buffer = new byte[128 * 1024];
        long remaining = MaxExpanded;
        foreach (var entry in zip.Entries)
        {
            if (!names.Add(entry.FullName) || entry.Length < 0 || entry.Length > remaining ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("Invalid archive entry.");
            string target = Destination(next, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var input = entry.Open();
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (file.Length + count > entry.Length) throw new InvalidDataException("Oversized package resource.");
                file.Write(buffer, 0, count);
            }
            if (file.Length != entry.Length) throw new InvalidDataException("Incomplete package resource.");
            remaining -= file.Length;
        }
        return names;
    }
}
