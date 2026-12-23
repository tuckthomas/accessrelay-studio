using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

/// <summary>Uses the audio of a YouTube video wherever the Voice page accepts a clip.</summary>
internal sealed partial class DesktopVoiceService
{
    private readonly YouTubeAudio _youTube = new(DownloadHttp, DesktopEnvironment.DataDirectory("YouTubeAudio"));

    private object LinkState() => new { installed = _youTube.IsInstalled, downloadMegabytes = YouTubeAudio.DownloadMegabytes };

    private async Task<object?> LinkAsync(string action, JsonElement args)
    {
        RequireIdle();
        if (action == "linkInstall")
        {
            await RunAsync("download", "Downloading the YouTube tools…", token => _youTube.InstallAsync(
                percent => _message = $"Downloading the YouTube tools… {percent}%", token));
            _message = "YouTube links are ready to use.";
            return null;
        }

        string id = YouTubeAudio.VideoId(args.Text("url"));
        bool dataset = action == "datasetLink";
        if (dataset && _recordings.Any(item => _youTube.Owns(item.Path) && Path.GetFileNameWithoutExtension(item.Path) == id))
            throw new InvalidDataException("That video is already in the list.");
        if (dataset && _recordings.Count >= MaxRecordings) throw new InvalidDataException($"Use up to {MaxRecordings} recordings at a time.");
        var room = TimeSpan.FromMinutes(SpeakerDetection.MaxMinutes);
        if (dataset) room -= TimeSpan.FromMilliseconds(_recordings.Sum(item => (long)item.DurationMs));

        var clip = await RunAsync("link", "Finding the video…", token => _youTube.FetchAsync(id, room, message => _message = message, token));
        bool used = false;
        try
        {
            if (dataset) await AddRecordingsAsync([clip.Path], clip.Title);
            else await LoadClipAsync(clip.Path, clip.Title);
            used = true;
        }
        finally { if (!used) _youTube.Discard(clip.Path); }
        return new { added = true };
    }
}
