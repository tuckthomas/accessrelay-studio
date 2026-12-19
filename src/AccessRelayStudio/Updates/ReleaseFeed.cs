using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace EliteScriptStudio.Updates;

internal sealed class ReleaseFeed(HttpClient http)
{
    private const string Project = "tuckthomas/accessrelay-studio";
    internal const string Index = "https://api.github.com/repos/" + Project + "/releases?per_page=30";

    internal async Task<string?> FindAsync(string installed, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        await DownloadAsync(Index, buffer, 2 * 1024 * 1024, token).ConfigureAwait(false);
        using var page = JsonDocument.Parse(buffer.ToArray());
        var versions = new List<string>();
        foreach (var item in page.RootElement.EnumerateArray())
        {
            if (item.GetProperty("draft").GetBoolean()) continue;
            string? tag = item.GetProperty("tag_name").GetString();
            if (tag?.StartsWith(StudioRelease.TagPrefix, StringComparison.Ordinal) != true) continue;
            string version = tag[StudioRelease.TagPrefix.Length..];
            if (!StudioRelease.Newer(version, installed)) continue;
            if (item.GetProperty("prerelease").GetBoolean() && !installed.Contains('-')) continue;
            versions.Add(version);
        }
        return versions.OrderByDescending(StudioRelease.Order).FirstOrDefault();
    }

    internal async Task<StudioRelease> DownloadReleaseAsync(string version, string cache, CancellationToken token)
    {
        if (!StudioRelease.Valid(version)) throw new InvalidDataException("Invalid release version.");
        string source = $"https://github.com/{Project}/releases/download/{StudioRelease.TagPrefix}{version}/";
        using var metadata = new MemoryStream();
        await DownloadAsync(source + StudioRelease.Descriptor, metadata, StudioRelease.MaxDescriptorBytes, token).ConfigureAwait(false);
        byte[] descriptor = metadata.ToArray();
        var release = StudioRelease.Verify(descriptor);
        if (release.Version != version) throw new InvalidDataException("The release and descriptor versions differ.");

        string temp = Path.Combine(cache, Guid.NewGuid().ToString("N"));
        string pending = temp + ".update";
        try
        {
            await using (var package = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await DownloadAsync(source + StudioRelease.Archive, package, release.Bytes, token).ConfigureAwait(false);
                package.Position = 0;
                await VerifyPackageAsync(package, release, token).ConfigureAwait(false);
            }
            await File.WriteAllBytesAsync(pending, descriptor, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // The descriptor is the commit marker. The worker verifies both files again after Studio exits.
            File.Move(temp, Path.Combine(cache, StudioRelease.Archive), true);
            File.Move(pending, Path.Combine(cache, StudioRelease.Descriptor), true);
            return release;
        }
        finally { File.Delete(temp); File.Delete(pending); }
    }

    internal static async Task VerifyPackageAsync(FileStream package, StudioRelease release, CancellationToken token)
    {
        if (package.Length != release.Bytes ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(package, token).ConfigureAwait(false)) != release.Digest)
            throw new InvalidDataException("The downloaded Studio package is incomplete or has changed.");
    }

    private async Task DownloadAsync(string source, Stream destination, long limit, CancellationToken token)
    {
        var url = new Uri(source);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stall = TimeSpan.FromSeconds(45);
        for (int redirect = 0; redirect <= 3; redirect++)
        {
            timeout.CancelAfter(stall);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("AccessRelayStudio-Windows-Updater/1");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                if (location is null || !location.IsAbsoluteUri || location.Scheme != Uri.UriSchemeHttps ||
                    !location.IsDefaultPort || location.UserInfo.Length != 0 ||
                    location.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("Unexpected Studio package redirect.");
                url = location;
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Update data exceeds the size limit.");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            byte[] buffer = new byte[128 * 1024];
            while (true)
            {
                timeout.CancelAfter(stall);
                int read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0) return;
                if (destination.Length + read > limit) throw new InvalidDataException("Update data exceeds the size limit.");
                await destination.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
            }
        }
        throw new InvalidDataException("Too many Studio package redirects.");
    }
}
