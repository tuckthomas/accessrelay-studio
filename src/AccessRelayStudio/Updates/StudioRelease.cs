using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Updates;

// Built into Studio and the independent Windows update worker. Only the public key is distributed.
internal sealed class StudioRelease
{
    internal const string Key = "RUNTMSAAAAC57TLuDqW3ICMkDzFKff+JBv2enFzbAsbHbLB1KEJBxiLc/daNzg9GYmIwzv5hKlfQ7FRB3KTAKByrg3Zg12yV";
    internal const string Product = "AccessRelayStudio-win-x64";
    internal const string Archive = Product + ".zip";
    internal const string Descriptor = Product + ".update";
    internal const string TagPrefix = "studio-v";
    internal const string Worker = "AccessRelayUpdater.exe";
    internal const string Cache = ".studio-update";
    internal const string Failure = "apply-failed.txt";
    internal const int MaxDescriptorBytes = 1024;
    internal const long MaxDownloadBytes = 2L * 1024 * 1024 * 1024;
    private const string Header = Product + "-v1";
    private static readonly Regex Format = new Regex(
        @"\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})(?:-beta\.(0|[1-9][0-9]{0,7}))?\z",
        RegexOptions.CultureInvariant);
    internal readonly string Version, Digest;
    internal readonly long Bytes;

    private StudioRelease(string version, long bytes, string digest)
    { Version = version; Bytes = bytes; Digest = digest; }

    internal static bool Valid(string version) => version != null && version.Length <= 40 && Format.IsMatch(version);

    // A stable install never picks up a beta. Stable outranks pre-release of the same version.
    internal static bool Newer(string candidate, string installed)
    {
        if (!Valid(candidate) || !Valid(installed)) return false;
        return (!candidate.Contains("-") || installed.Contains("-")) && Order(candidate) > Order(installed);
    }

    internal static Version Order(string value)
    {
        var parts = Format.Match(value).Groups;
        int Number(int index) => int.Parse(parts[index].Value, CultureInfo.InvariantCulture);
        return new Version(Number(1), Number(2), Number(3), parts[4].Success ? Number(4) : int.MaxValue);
    }

    internal static StudioRelease Verify(byte[] descriptor)
    {
        if (descriptor.Length > MaxDescriptorBytes || Array.Exists(descriptor, b => b > 127))
            throw new InvalidDataException("Invalid Studio update descriptor.");
        var lines = Encoding.ASCII.GetString(descriptor).Split('\n');
        if (lines.Length != 6 || lines[5] != "" || lines[0] != Header || !Valid(lines[1]) ||
            !long.TryParse(lines[2], NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) ||
            bytes <= 0 || bytes > MaxDownloadBytes || !Regex.IsMatch(lines[3], @"\A[a-f0-9]{64}\z") ||
            !Regex.IsMatch(lines[4], @"\A[A-Za-z0-9+/]{86}==\z"))
            throw new InvalidDataException("The update metadata is malformed.");
        var signed = Encoding.ASCII.GetBytes(string.Join("\n", lines, 0, 4) + "\n");
        using var key = CngKey.Import(Convert.FromBase64String(Key), CngKeyBlobFormat.EccPublicBlob);
        using var verifier = new ECDsaCng(key) { HashAlgorithm = CngAlgorithm.Sha256 };
        if (!verifier.VerifyData(signed, Convert.FromBase64String(lines[4])))
            throw new InvalidDataException("The Studio update signature is invalid.");
        return new StudioRelease(lines[1], bytes, lines[3]);
    }

    internal void VerifyArchive(Stream contents)
    {
        if (contents.Length != Bytes) throw new InvalidDataException("Incomplete Studio download.");
        using var hash = SHA256.Create();
        var digest = BitConverter.ToString(hash.ComputeHash(contents)).Replace("-", "");
        if (!Digest.Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Studio update package has changed.");
    }

    internal static string DirectoryUnder(string root, string name)
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        RejectLink(path);
        return path;
    }

    internal static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Studio cannot apply an update through a file or folder link.");
    }
}
