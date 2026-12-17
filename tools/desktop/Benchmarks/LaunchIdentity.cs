using System.IO;
using System.Security.Cryptography;
using System.Text;

// Do this after shutdown. Local builds can share ProductVersion while the host or JS changed.
// Do not include personal profile data, installation paths or account identifiers.
internal static class LaunchIdentity
{
    internal static string Studio(string executable, bool nativeHome)
    {
        string root = Path.GetDirectoryName(executable)!;
        var files = new List<string> { executable };
        files.AddRange(Directory.EnumerateFiles(root, "AccessRelayStudio*.dll"));
        files.Add(Path.Combine(root, "AccessRelayStudio.pri"));
        if (!nativeHome)
        {
            var ui = Path.Combine(root, "DesktopUi");
            files.Add(Path.Combine(ui, "index.html"));
            files.AddRange(Directory.EnumerateFiles(Path.Combine(ui, "assets"), "*", SearchOption.AllDirectories));
        }
        var contents = new StringBuilder();
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            using var stream = File.OpenRead(file);
            contents.Append(Path.GetRelativePath(root, file)).Append('\0').Append(Convert.ToHexString(SHA256.HashData(stream))).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contents.ToString())));
    }
}
