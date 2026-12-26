using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

/// <summary>Offers installed audio add-ons wherever the Voice page accepts a clip.</summary>
internal sealed partial class DesktopVoiceService
{
    private readonly Func<IReadOnlyList<IAudioSourcePlugin>> _audioSources;
    private readonly AudioSourceFiles _sourceFiles = new(DesktopEnvironment.DataDirectory("AudioSources"));

    private object SourceState() => _audioSources().Select(source => new { source.Id, source.Form, source.Setup });

    private async Task<object?> SourceAsync(string action, JsonElement args)
    {
        RequireIdle();
        string sourceId = args.Text("source");
        var source = _audioSources().FirstOrDefault(item => item.Id == sourceId)
            ?? throw new InvalidOperationException("That add-on is no longer installed.");
        if (action == "sourceSetUp")
        {
            await RunAsync("download", "Setting up the add-on…", token => source.SetUpAsync(message => _message = message, token));
            _message = "The add-on is ready to use.";
            return null;
        }

        string key = source.Key(args.Text("input")), origin = source.Id + ":" + key;
        if (action == "soundFetch")
        {
            AudioSourceClip? download = null;
            try
            {
                await RunAsync("fetch", "Getting the audio.", async token =>
                {
                    download = await _sourceFiles.FetchAsync(source, key, TimeSpan.FromMinutes(SpeakerDetection.MaxMinutes),
                        message => _message = message, token);
                    token.ThrowIfCancellationRequested();
                });
                await LoadBoardClipAsync(download!.Path, download.Title);
                return new { added = true };
            }
            catch { _sourceFiles.Discard(download?.Path); throw; }
        }
        if (_recordings.Any(item => item.Origin == origin)) throw new InvalidDataException("That recording is already in the list.");
        if (_recordings.Count >= MaxRecordings) throw new InvalidDataException($"Use up to {MaxRecordings} recordings at a time.");
        var room = TimeSpan.FromMinutes(SpeakerDetection.MaxMinutes);
        room -= TimeSpan.FromMilliseconds(_recordings.Sum(item => (long)item.DurationMs));
        if (room < TimeSpan.FromSeconds(1)) throw new InvalidDataException("There is no room left for another recording. Remove one first.");

        var clip = await RunAsync("fetch", "Getting the audio…", token => _sourceFiles.FetchAsync(source, key, room, message => _message = message, token));
        try { await AddRecordingsAsync([clip.Path], args.Flag("isolateDialogue", true), clip, origin); }
        finally
        {
            // Analysis can fail or be cancelled after the recording was added. Keep it available for a retry.
            if (!_recordings.Any(item => item.Path == clip.Path)) _sourceFiles.Discard(clip.Path);
        }
        return new { added = true };
    }
}
