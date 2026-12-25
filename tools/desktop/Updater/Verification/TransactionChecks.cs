using System.Diagnostics;
using System.IO.Compression;
using AccessRelayStudio.Core;
using AccessRelayStudio.Updates;
using static Program;

internal static class TransactionChecks
{
    internal static void Run(string scratch)
    {
        // Exercise replacement and rollback without a network connection or the release signing key.
        string root = StudioRelease.DirectoryUnder(scratch, "Existing installation");
        string cache = StudioRelease.DirectoryUnder(root, StudioRelease.Cache);
        string assets = StudioRelease.DirectoryUnder(StudioRelease.DirectoryUnder(root, "DesktopUi"), "assets");
        const string model = "Assets/DialogueSeparation/mrx.int8.onnx";
        string bundled = Path.Combine(root, model);
        string downloaded = Path.Combine(StudioRelease.DirectoryUnder(root, "DialogueSeparation"), "mrx.int8.onnx");
        string previous = Path.Combine(root, "AccessRelayStudio.dll");
        string host = Path.Combine(root, "AccessRelayStudio.exe");
        string stale = Path.Combine(assets, "index-123abcde.js");
        string custom = Path.Combine(assets, "custom.js");
        string pack = Path.Combine(StudioRelease.DirectoryUnder(root, "InstalledPacks"), "example");
        File.Copy(typeof(Program).Assembly.Location, previous);
        foreach (var file in new[] { host, stale, custom, pack, downloaded }) File.WriteAllText(file, "keep");
        string oldVersion = InstallTransaction.VersionOf(root);
        string nextAssembly = typeof(GamePackDefinition).Assembly.Location;
        string version = FileVersionInfo.GetVersionInfo(nextAssembly).ProductVersion!.Split('+')[0];
        Require(StudioRelease.Newer(version, oldVersion), "The upgrade fixture must contain a newer build.");

        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntryFromFile(nextAssembly, "AccessRelayStudio.dll");
            foreach (string name in new[] {
                "AccessRelayStudio.exe", "AccessRelayStudio.Engine.dll", "AccessRelayStudio.Runtime.dll",
                "AccessRelayStudio.Application.dll", "AccessRelayStudio.deps.json", "AccessRelayStudio.runtimeconfig.json",
                model, "Assets/DialogueSeparation/MRX.LICENSE.txt",
                "DesktopUi/index.html", "DesktopUi/preferences.html", "DesktopUi/assets/index-456bcdef.js",
                "coreclr.dll", "Mcp/AccessRelayStudio.Mcp.exe", "WebView2Loader.dll", "Microsoft.WindowsAppRuntime.dll",
                "Microsoft.UI.Xaml.dll", StudioRelease.Worker })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write("next");
            }
        }
        bytes.Position = 0;
        using var package = new ZipArchive(bytes, ZipArchiveMode.Read);
        using (File.OpenRead(stale))
        {
            // Retiring this locked chunk fails after all dependencies have been replaced.
            try
            {
                InstallTransaction.Apply(package, root, cache, version, oldVersion);
                throw new InvalidOperationException("A locked obsolete interface file should prevent the commit.");
            }
            catch (IOException) { }
        }
        Require(InstallTransaction.VersionOf(root) == oldVersion && File.ReadAllText(host) == "keep" &&
            !File.Exists(bundled) && File.ReadAllText(downloaded) == "keep" &&
            File.ReadAllText(stale) == "keep" && !File.Exists(Path.Combine(root, StudioRelease.Worker)) &&
            !File.Exists(Path.Combine(assets, "index-456bcdef.js")), "Rollback left a partial installation.");
        InstallTransaction.Apply(package, root, cache, version, oldVersion);
        Require(InstallTransaction.VersionOf(root) == version && File.ReadAllText(host) == "next" &&
            File.ReadAllText(bundled) == "next" && File.ReadAllText(downloaded) == "keep" &&
            !File.Exists(stale) && File.ReadAllText(custom) == "keep" && File.ReadAllText(pack) == "keep" &&
            !Directory.EnumerateFileSystemEntries(cache).Any(), "Retry changed user data or left stale files.");
        Console.WriteLine("PASS late failure rollback, clean retry and installed data preservation.");
    }
}
