using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Core;

/// <summary>The audio of one video, in a temporary folder that <see cref="YouTubeAudio.Discard"/> removes.</summary>
internal sealed record YouTubeClip(string Path, string Title, TimeSpan Duration);

/// <summary>Gets the audio track of one public YouTube video with yt-dlp, which needs Deno to read YouTube's player.
/// Both are an optional download from their own GitHub releases. Nothing signs in or works around a restriction.</summary>
internal sealed partial class YouTubeAudio
{
    internal const int DownloadMegabytes = 68;
    // Deno is pinned. yt-dlp is not, because YouTube changes stop old versions from working.
    private const string DenoVersion = "2.9.10";
    private const string DenoSha256 = "A450F28DE01BCAD49005EB4A1963883E871C19A0A1F642292882E5D079F3482D";
    private const string DenoUrl = "https://github.com/denoland/deno/releases/download/v" + DenoVersion + "/deno-x86_64-pc-windows-msvc.zip";
    private const string ToolUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    private const string ToolFile = "yt-dlp.exe";
    private const long DenoBytes = 44_231_544, ToolBytes = 23_676_803, MaxToolBytes = 200_000_000;
    // Windows reads AAC in MP4 without another tool. The second choice is a small video that includes sound.
    private const string Format = "ba[ext=m4a][protocol=https]/b[ext=mp4][protocol=https]";
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromDays(7);

    private readonly HttpClient _http;
    private readonly string _tools, _downloads, _tool, _program, _deno, _checked;

    internal YouTubeAudio(HttpClient http, string? tools = null, string? downloads = null, string? program = null)
    {
        _http = http;
        _tools = Path.GetFullPath(tools ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "YouTubeAudio"));
        _downloads = Path.GetFullPath(downloads ?? Path.Combine(Path.GetTempPath(), "AccessRelayStudio.YouTubeAudio"));
        _tool = Path.Combine(_tools, ToolFile);
        _program = program ?? _tool;
        _deno = Path.Combine(_tools, "deno-" + DenoVersion, "deno.exe");
        _checked = Path.Combine(_tools, "last-update-check");
        RemoveAbandoned();
    }

    internal bool IsInstalled => File.Exists(_tool) && File.Exists(_deno);

    /// <summary>Reads the video from any common YouTube link. Only this ID ever reaches yt-dlp.</summary>
    internal static string VideoId(string link)
    {
        link = link.Trim();
        if (!link.Contains("://", StringComparison.Ordinal)) link = "https://" + link;
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new InvalidDataException("Paste a YouTube video link.");
        string host = uri.IdnHost.ToLowerInvariant();
        string[] path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? id = null;
        if (host is "youtu.be" or "www.youtu.be") id = path.FirstOrDefault();
        else if (host is "youtube.com" or "youtube-nocookie.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal)
            || host.EndsWith(".youtube-nocookie.com", StringComparison.Ordinal))
        {
            id = path is ["shorts" or "live" or "embed" or "v", var direct, ..] ? direct
                : uri.Query.TrimStart('?').Split('&').FirstOrDefault(part => part.StartsWith("v=", StringComparison.Ordinal))?[2..];
            if (id is null && path is ["playlist", ..])
                throw new InvalidDataException("That link is a whole playlist. Open one video in it and paste that link.");
        }
        else throw new InvalidDataException("Only YouTube links work here. For anything else, download the file and add it.");
        return id is not null && VideoIdPattern().IsMatch(id) ? id
            : throw new InvalidDataException("That link doesn't open a YouTube video. Copy the link from the video's Share button.");
    }

    internal async Task InstallAsync(Action<int> progress, CancellationToken cancellation)
    {
        Directory.CreateDirectory(_tools);
        const long total = DenoBytes + ToolBytes;
        if (!File.Exists(_deno))
            await DownloadAsync(DenoUrl, DenoSha256, DenoBytes, bytes => progress((int)(100 * bytes / total)), archive =>
            {
                string folder = Path.Combine(_tools, ".extract-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(folder);
                    using (var zip = ZipFile.OpenRead(archive))
                        (zip.GetEntry("deno.exe") ?? throw new InvalidDataException("The Deno download is incomplete."))
                            .ExtractToFile(Path.Combine(folder, "deno.exe"));
                    cancellation.ThrowIfCancellationRequested();
                    foreach (string old in Directory.GetDirectories(_tools, "deno-*")) DeleteFolder(old);
                    Directory.Move(folder, Path.GetDirectoryName(_deno)!);
                }
                finally { DeleteFolder(folder); }
            }, cancellation).ConfigureAwait(false);
        await UpdateToolAsync(bytes => progress((int)Math.Min(100, 100 * (DenoBytes + bytes) / total)), cancellation).ConfigureAwait(false);
        progress(100);
    }

    /// <summary>Downloads the audio of one video that is no longer than <paramref name="longest"/>.</summary>
    internal async Task<YouTubeClip> FetchAsync(string id, TimeSpan longest, Action<string> status, CancellationToken cancellation)
    {
        if (!VideoIdPattern().IsMatch(id)) throw new ArgumentException("A YouTube video ID is required.", nameof(id));
        if (!IsInstalled) throw new InvalidOperationException("Download the YouTube tools first.");
        if (!File.Exists(_checked) || DateTime.UtcNow - File.GetLastWriteTimeUtc(_checked) > UpdateInterval)
        {
            status("Checking for a newer yt-dlp…");
            await TryUpdateAsync(cancellation).ConfigureAwait(false);
        }
        string folder = Path.Combine(_downloads, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        bool complete = false;
        try
        {
            YouTubeClip clip;
            try { clip = await DownloadVideoAsync(id, folder, longest, status, cancellation).ConfigureAwait(false); }
            catch (ToolException)
            {
                status("Checking for a newer yt-dlp…");
                if (!await TryUpdateAsync(cancellation).ConfigureAwait(false)) throw;
                clip = await DownloadVideoAsync(id, folder, longest, status, cancellation).ConfigureAwait(false);
            }
            complete = true;
            return clip;
        }
        finally { if (!complete) DeleteFolder(folder); }
    }

    internal bool Owns(string path) =>
        Path.GetFullPath(path).StartsWith(_downloads + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Deletes a downloaded clip. A file the user chose is never touched.</summary>
    internal void Discard(string? path)
    {
        if (path is not null && Owns(path)) DeleteFolder(Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    private async Task<YouTubeClip> DownloadVideoAsync(string id, string folder, TimeSpan longest, Action<string> status, CancellationToken cancellation)
    {
        status("Finding the video…");
        var output = new StringBuilder();
        await RunAsync(["--dump-single-json", "--no-playlist", "--", "https://www.youtube.com/watch?v=" + id],
            line => output.AppendLine(line), cancellation).ConfigureAwait(false);
        string json = output.ToString(), title;
        double seconds;
        try
        {
            using var document = JsonDocument.Parse(json);
            var video = document.RootElement;
            if (Text(video, "live_status") is "is_live" or "is_upcoming" or "post_live")
                throw new InvalidDataException("That is a live stream. Try again once YouTube has the finished recording.");
            if (!video.TryGetProperty("duration", out var length) || !length.TryGetDouble(out seconds) || seconds <= 0)
                throw new InvalidDataException("YouTube didn't say how long that video is, so Studio can't use it.");
            if (seconds > longest.TotalSeconds)
                throw new InvalidDataException(longest < TimeSpan.FromMinutes(1) ? "There is no room left for another recording. Remove one first."
                    : $"That video is {Minutes(seconds)} minutes long. There is room for {(int)longest.TotalMinutes} minutes.");
            title = Title(Text(video, "title"), id);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { throw new ToolException(error); }

        // The second step reuses what the first one found, so YouTube is only asked once.
        string info = Path.Combine(folder, "info.json");
        await File.WriteAllTextAsync(info, json, cancellation).ConfigureAwait(false);
        status("Getting the audio from YouTube…");
        await RunAsync(["--load-info-json", info, "--output", Path.Combine(folder, id + ".%(ext)s"), "--fixup", "never", "--no-mtime",
            "--newline", "--progress", "--progress-template", "download:studio %(progress.downloaded_bytes)s %(progress.total_bytes)s"], line =>
        {
            if (line.Split(' ') is ["studio", var done, var all] && double.TryParse(done, CultureInfo.InvariantCulture, out double received)
                && double.TryParse(all, CultureInfo.InvariantCulture, out double size) && size > 0)
                status($"Getting the audio from YouTube… {(int)Math.Clamp(100 * received / size, 0, 100)}%");
        }, cancellation).ConfigureAwait(false);
        File.Delete(info);
        string path = Directory.EnumerateFiles(folder, id + ".*").FirstOrDefault(file => Path.GetExtension(file) is ".m4a" or ".mp4")
            ?? throw new ToolException();
        return new(path, title, TimeSpan.FromSeconds(seconds));

        static string? Text(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static int Minutes(double seconds) => (int)Math.Ceiling(seconds / 60);
    }

    /// <summary>A video title that is also a valid voice name.</summary>
    private static string Title(string? title, string id)
    {
        title = new string([.. (title ?? "").Where(value => !char.IsControl(value))]).Trim();
        if (title.Length > 80) title = title[..(char.IsHighSurrogate(title[79]) ? 79 : 80)].Trim();
        return title.Length == 0 ? "YouTube " + id : title;
    }

    private async Task RunAsync(string[] arguments, Action<string> output, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo(_program)
        {
            WorkingDirectory = _tools, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in (string[])["--ignore-config", "--no-plugin-dirs", "--no-remote-components", "--no-cache-dir", "--encoding", "utf-8",
            "--color", "never", "--socket-timeout", "20", "--js-runtimes", "deno:" + _deno, "--format", Format, .. arguments])
            start.ArgumentList.Add(argument);
        cancellation.ThrowIfCancellationRequested();
        Process? started;
        try { started = Process.Start(start); }
        catch (ExternalException error) { throw new InvalidOperationException("Windows blocked yt-dlp from starting. Check Windows Security, then try again.", error); }
        using var process = started ?? throw new InvalidOperationException("Windows could not start yt-dlp.");
        // yt-dlp runs as two processes and starts Deno, so the whole tree has to stop.
        using var registration = cancellation.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or ExternalException or AggregateException) { }
        });
        string? failure = null;
        async Task ReadErrorsAsync()
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                if (line.StartsWith("ERROR:", StringComparison.Ordinal)) failure = line;
        }
        var errors = ReadErrorsAsync();
        while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line) output(line);
        await errors.ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw Explain(failure ?? "");
    }

    /// <summary>Says what stopped the download. Anything unrecognized is treated as an outdated yt-dlp.</summary>
    internal static Exception Explain(string error)
    {
        bool Has(params string[] parts) => parts.Any(part => error.Contains(part, StringComparison.OrdinalIgnoreCase));
        string? reason =
            Has("not a bot", "HTTP Error 429", "Too Many Requests") ? "YouTube is refusing downloads from this connection right now. Try again later, or add a file instead."
            : Has("confirm your age", "age-restricted", "inappropriate for some users") ? "That video is age-restricted, so Studio can't get it."
            : Has("Private video", "video is private") ? "That video is private, so Studio can't get it."
            : Has("members-only", "members only", "channel's members", "requires payment", "Music Premium") ? "That video is only for paying members, so Studio can't get it."
            : Has("live event will begin", "Premieres in", "live stream recording is not available") ? "That video isn't ready yet. Try again after the stream or premiere has finished."
            : Has("in your country", "from your location", "geo restriction") ? "That video isn't available in your country."
            : Has("DRM protected") ? "That video is copy-protected, so Studio can't get it."
            : Has("Video unavailable", "video is unavailable", "has been removed", "is not available", "no longer available", "account associated") && !Has("Requested format")
                ? "That video isn't available. It may have been removed."
            : Has("getaddrinfo", "timed out", "Failed to establish", "Unable to connect to proxy", "Connection refused", "Connection reset", "Network is unreachable", "Failed to resolve", "CERTIFICATE_VERIFY_FAILED")
                ? "Studio couldn't reach YouTube. Check your internet connection and try again."
            : Has("No space left") ? "There isn't enough free disk space for this video." : null;
        return reason is null ? new ToolException(new InvalidOperationException(error)) : new InvalidDataException(reason);
    }

    private async Task<bool> TryUpdateAsync(CancellationToken cancellation)
    {
        // The installed version may still work, so a failed check never stops a download.
        try { return await UpdateToolAsync(_ => { }, cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException) { return false; }
    }

    /// <summary>Installs the newest yt-dlp if it differs from the one here.</summary>
    private async Task<bool> UpdateToolAsync(Action<long> progress, CancellationToken cancellation)
    {
        string sums = await _http.GetStringAsync(ToolUrl + "SHA2-256SUMS", cancellation).ConfigureAwait(false);
        string hash = sums.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(parts => parts is [{ Length: 64 }, ToolFile])?[0]
            ?? throw new InvalidDataException("The yt-dlp release has no checksum for Windows. Try again later.");
        bool current = false;
        if (File.Exists(_tool))
        {
            await using var installed = File.OpenRead(_tool);
            current = Convert.ToHexString(await SHA256.HashDataAsync(installed, cancellation).ConfigureAwait(false)).Equals(hash, StringComparison.OrdinalIgnoreCase);
        }
        if (!current) await DownloadAsync(ToolUrl + ToolFile, hash, null, progress, file => File.Move(file, _tool, overwrite: true), cancellation).ConfigureAwait(false);
        await File.WriteAllTextAsync(_checked, "", cancellation).ConfigureAwait(false);
        File.SetLastWriteTimeUtc(_checked, DateTime.UtcNow);
        return !current;
    }

    private async Task DownloadAsync(string url, string sha256, long? bytes, Action<long> progress, Action<string> install, CancellationToken cancellation)
    {
        string partial = Path.Combine(_tools, ".download-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                await using var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
                {
                    received += read;
                    if (received > (bytes ?? MaxToolBytes)) break;
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                    progress(received);
                }
                if ((bytes is { } expected && received != expected)
                    || !Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The download did not match the expected file. Try again.");
            }
            install(partial);
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    // A crash can leave audio behind. Another copy of Studio may still be using anything recent.
    private void RemoveAbandoned()
    {
        try
        {
            if (!Directory.Exists(_downloads)) return;
            foreach (string folder in Directory.GetDirectories(_downloads))
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) > TimeSpan.FromDays(1)) DeleteFolder(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void DeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed class ToolException(Exception? inner = null) : InvalidOperationException(
        "Studio couldn't get audio from that video. YouTube may have changed something that yt-dlp doesn't support yet. Try again later, or add a file instead.", inner);

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant)]
    private static partial Regex VideoIdPattern();
}
