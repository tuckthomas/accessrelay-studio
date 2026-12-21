#nullable enable
using System;
using System.IO;
using System.Linq;

namespace AccessRelayStudio.RemotePlay;

// Shared between the .NET Framework bootstrapper and the self-contained Studio runtime.
// A just-finished MSI can update Windows without updating the parent setup process.
internal static class WindowsMediaRuntime
{
    private const string Variable = "GSTREAMER_1_0_ROOT_MSVC_X86_64";
    private static readonly string[] Libraries = {
        @"bin\gstreamer-1.0-0.dll", @"bin\gstwebrtc-1.0-0.dll", @"bin\gstsdp-1.0-0.dll",
        @"bin\gstvideo-1.0-0.dll", @"bin\gstapp-1.0-0.dll", @"lib\gstreamer-1.0\gstwebrtc.dll",
        @"lib\gstreamer-1.0\gstnice.dll", @"lib\gstreamer-1.0\gstopus.dll",
        @"lib\gstreamer-1.0\gstdtls.dll", @"lib\gstreamer-1.0\gstrtpmanager.dll", @"lib\gstreamer-1.0\gstsrtp.dll"
    };

    internal static string? FindBin(string? bundledRoot = null)
    {
        var roots = new[] {
            Environment.GetEnvironmentVariable(Variable), bundledRoot,
            Environment.GetEnvironmentVariable(Variable, EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable(Variable, EnvironmentVariableTarget.Machine),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"gstreamer\1.0\msvc_x86_64"),
            Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, @"gstreamer\1.0\msvc_x86_64")
        };
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || root!.Length < 3 || root[1] != ':' ||
                (root[2] != '\\' && root[2] != '/') || root.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
            if (Libraries.All(file => File.Exists(Path.Combine(root, file)))) return Path.Combine(root, "bin");
        }
        return null;
    }
}
