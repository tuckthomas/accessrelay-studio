using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Updates;

internal sealed class DevelopmentFeed(IGitHubClient client)
{
    internal Task<MainBuild?> FindAsync(string cache, string current, CancellationToken token) =>
        MainBuild.FindAsync(client, cache, current, token);

    internal async Task StageAsync(MainBuild build, string cache, CancellationToken token)
    {
        string directory = DevelopmentChannel.PackageDirectory(cache, build.Commit);
        string package = Path.Combine(directory, StudioRelease.Archive);
        bool cached = File.Exists(package);
        if (cached) StudioRelease.RejectLink(package);
        else await DownloadAsync(build, directory, package, token).ConfigureAwait(false);

        try
        {
            StudioRelease.RejectLink(package);
            using var lease = File.OpenRead(package);
            if (lease.Length <= 0 || lease.Length > StudioRelease.MaxDownloadBytes) throw new InvalidDataException();
            await build.VerifyAsync(client, directory, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch
        {
            // A corrupted cache entry must not trap all subsequent retries.
            File.Delete(package);
            throw;
        }
    }

    private async Task DownloadAsync(MainBuild build, string directory, string target, CancellationToken token)
    {
        string rows = await MainBuild.QueryAsync(client, directory,
            "actions/runs/" + build.RunId.ToString(CultureInfo.InvariantCulture) + "/artifacts?per_page=100",
            ".artifacts[]|[.id,.name,.expired,.size_in_bytes,.digest]|@tsv", token).ConfigureAwait(false);
        string[]? artifact = rows.Split('\n').Select(line => line.TrimEnd('\r').Split('\t'))
            .SingleOrDefault(row => row.Length == 5 && row[1] == "studio-main-" + build.Commit && row[2] == "false");
        if (artifact is null || !MainBuild.TryId(artifact[0], out long id) ||
            !MainBuild.TryId(artifact[3], out long size) || size > StudioRelease.MaxDownloadBytes ||
            !Regex.IsMatch(artifact[4], @"\Asha256:[a-f0-9]{64}\z"))
            throw new InvalidDataException("The main build is missing, expired or invalid.");

        string temp = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        await using var wrapper = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            128 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await client.RunAsync(directory, wrapper, size, token, "api", "--hostname", "github.com",
            "repos/" + DevelopmentChannel.Project + "/actions/artifacts/" + id.ToString(CultureInfo.InvariantCulture) +
            "/zip").ConfigureAwait(false);
        wrapper.Position = 0;
        if (wrapper.Length != size ||
            "sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(wrapper, token).ConfigureAwait(false)) != artifact[4])
            throw new InvalidDataException("The downloaded workflow artifact changed.");
        wrapper.Position = 0;
        using var zip = new ZipArchive(wrapper, ZipArchiveMode.Read, leaveOpen: true);
        await UnwrapAsync(zip, target, token).ConfigureAwait(false);
    }

    // Actions wraps the attested ZIP in an artifact. Never extract arbitrary paths
    // from this unauthenticated outer archive or use its contents as commands.
    internal static async Task UnwrapAsync(ZipArchive zip, string target, CancellationToken token)
    {
        if (zip.Entries.Count != 1 || zip.Entries[0].FullName != StudioRelease.Archive ||
            zip.Entries[0].Length is <= 0 or > StudioRelease.MaxDownloadBytes)
            throw new InvalidDataException("Unexpected workflow artifact contents.");
        var entry = zip.Entries[0];
        string temp = target + "." + Guid.NewGuid().ToString("N");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous))
            {
                await using var contents = entry.Open();
                var buffer = new byte[128 * 1024];
                int read;
                while ((read = await contents.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    if (output.Length + read > entry.Length) throw new InvalidDataException("Oversize update.");
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
                if (output.Length != entry.Length) throw new InvalidDataException("Incomplete update.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, target);
        }
        finally { File.Delete(temp); }
    }
}
