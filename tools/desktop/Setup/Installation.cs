using AccessRelayStudio.RemotePlay;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;

namespace AccessRelayStudioSetup;

// No SDK, PowerShell, web view, or network is needed to run this installer.
internal static class Installation
{
    private const string WebView = "MicrosoftEdgeWebView2RuntimeInstallerX64.exe";
    private const string VisualCpp = "vc_redist.x64.exe";
    private const string Media = "gstreamer-1.0-msvc-x86_64-1.26.10.msi";
    private const string Archive = "Studio.zip";
    private const string Host = "AccessRelayStudio.exe";
    private static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
    internal static readonly string Programs = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "AccessRelay Studio");

    private static string Expected(string file)
    {
        var hash = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == file)?.Value;
        if (hash?.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Use the complete Windows setup package built with New-WindowsSetup.ps1.");
        return hash;
    }

    private static FileStream OpenPackage(string file)
    {
        var path = Path.Combine(Root, file);
        if (!File.Exists(path)) throw new FileNotFoundException($"Extract the whole setup folder first. It is missing {file}.");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            using var sha = SHA256.Create();
            if (!string.Equals(BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", ""), Expected(file),
                StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{file} does not match this setup. Extract a fresh copy of the complete package.");
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static bool HasWebView()
    {
        const string key = @"\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        foreach (var root in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node", @"HKEY_CURRENT_USER\Software" })
            if (Version.TryParse(Registry.GetValue(root + key, "pv", null) as string, out var version)
                && version > new Version(0, 0, 0, 0)) return true;
        return false;
    }

    private static bool HasVisualCpp()
    {
        const string key = @"\Microsoft\VisualStudio\14.0\VC\Runtimes\x64";
        foreach (var root in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node" })
        {
            var installed = (Registry.GetValue(root + key, "Version", "") as string)?.TrimStart('v', 'V');
            if (Registry.GetValue(root + key, "Installed", null) is int flag && flag == 1
                && Version.TryParse(installed, out var version) && version >= new Version(14, 44)
                && new[] { "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll" }
                    .All(file => File.Exists(Path.Combine(Environment.SystemDirectory, file)))) return true;
        }
        return false;
    }

    // Only run package files bound to this build. Hold the read handle across
    // launch. Windows Installer and the Microsoft packages handle elevation.
    private static bool InstallRuntime(string file, string options, string title)
    {
        using var package = OpenPackage(file);
        var msi = file == Media;
        var start = new ProcessStartInfo
        {
            FileName = msi ? Path.Combine(Environment.SystemDirectory, "msiexec.exe") : package.Name,
            Arguments = msi ? $"/i \"{package.Name}\" {options}" : options,
            WorkingDirectory = Root,
            UseShellExecute = true
        };
        using var process = Process.Start(start) ?? throw new IOException($"Windows could not start {title} setup.");
        process.WaitForExit();
        if (process.ExitCode == 3010) return true;
        if (process.ExitCode != 0 && !(file == VisualCpp && process.ExitCode == 1638 && HasVisualCpp())
            && !(file == WebView && HasWebView()))
            throw new IOException($"{title} installation stopped with Windows code {process.ExitCode}. You can retry setup.");
        return false;
    }

    internal static string Install(bool media, IProgress<string> progress, CancellationToken token, out bool reboot)
    {
        reboot = false;
        if (!Environment.Is64BitProcess || Environment.OSVersion.Version < new Version(10, 0, 19041))
            throw new PlatformNotSupportedException("Studio requires Windows 10 version 2004 or later on an x64 PC.");
        progress.Report("Checking the Studio package…");
        using var payload = OpenPackage(Archive);
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read);
        var destination = Path.Combine(Programs, Expected(Archive).Substring(0, 16));
        var executable = Path.Combine(destination, Host);
        if (Directory.Exists(destination) && !File.Exists(executable))
            throw new IOException("The destination already contains an incomplete copy. No existing files were changed.");
        Directory.CreateDirectory(Programs);
        if (!File.Exists(executable) && new DriveInfo(Path.GetPathRoot(Programs)).AvailableFreeSpace < zip.Entries.Sum(e => e.Length))
            throw new IOException("There is not enough free space on the Windows profile drive to install Studio.");

        token.ThrowIfCancellationRequested();
        if (!HasVisualCpp())
        {
            progress.Report("Installing the Microsoft Visual C++ runtime…");
            reboot |= InstallRuntime(VisualCpp, "/install /passive /norestart", "Visual C++");
        }
        token.ThrowIfCancellationRequested();
        if (!HasWebView())
        {
            progress.Report("Installing Microsoft Edge WebView2…");
            reboot |= InstallRuntime(WebView, "/silent /install", "WebView2");
        }
        token.ThrowIfCancellationRequested();
        if (media && WindowsMediaRuntime.FindBin() == null)
        {
            progress.Report("Installing the Remote Play media runtime…");
            reboot |= InstallRuntime(Media, "ADDLOCAL=ALL /passive /norestart", "GStreamer");
        }
        token.ThrowIfCancellationRequested();
        if (!reboot)
        {
            if (!HasVisualCpp()) throw new IOException("The x64 Visual C++ runtime is unavailable. Repair it and retry setup.");
            if (!HasWebView()) throw new IOException("WebView2 is unavailable. Repair it and retry setup.");
            if (media && WindowsMediaRuntime.FindBin() == null)
                throw new IOException("The complete GStreamer runtime was not found. Repair GStreamer or clear Include Xbox Remote Play to install Studio alone.");
        }
        if (!File.Exists(executable))
        {
            progress.Report("Installing AccessRelay Studio for your Windows account…");
            var staging = Path.Combine(Programs, ".install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    var path = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                    if (!path.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Unexpected path in the Studio archive.");
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    if (entry.Name.Length != 0) entry.ExtractToFile(path);
                }
                if (!File.Exists(Path.Combine(staging, Host))) throw new InvalidDataException("Studio is missing from the archive.");
                Directory.Move(staging, destination);
            }
            finally
            {
                if (Directory.Exists(staging) && Path.GetDirectoryName(Path.GetFullPath(staging)) == Programs &&
                    (File.GetAttributes(staging) & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(staging, recursive: true);
            }
        }
        return executable;
    }

    internal static bool AddStartMenuShortcut(string executable)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "AccessRelay Studio.lnk");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
        dynamic shortcut = shell.CreateShortcut(path);
        if (File.Exists(path) && !((string)shortcut.TargetPath).StartsWith(Programs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return false;
        shortcut.TargetPath = executable;
        shortcut.WorkingDirectory = Path.GetDirectoryName(executable);
        shortcut.IconLocation = executable + ",0";
        shortcut.Save();
        return true;
    }
}
