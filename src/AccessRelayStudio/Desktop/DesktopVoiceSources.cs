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

        bool dataset = action == "datasetFetch";
        string key = source.Key(args.Text("input")), origin = source.Id + ":" + key;
        if (dataset && _recordings.Any(item => item.Origin == origin)) throw new InvalidDataException("That recording is already in the list.");
        if (dataset && _recordings.Count >= MaxRecordings) throw new InvalidDataException($"Use up to {MaxRecordings} recordings at a time.");
        var room = TimeSpan.FromMinutes(SpeakerDetection.MaxMinutes);
        if (dataset) room -= TimeSpan.FromMilliseconds(_recordings.Sum(item => (long)item.DurationMs));
        if (room < TimeSpan.FromSeconds(1)) throw new InvalidDataException("There is no room left for another recording. Remove one first.");

        var clip = await RunAsync("fetch", "Getting the audio…", token => _sourceFiles.FetchAsync(source, key, room, message => _message = message, token));
        bool used = false;
        try
        {
            if (dataset) await AddRecordingsAsync([clip.Path], args.Flag("isolateDialogue", true), clip, origin);
            else await LoadClipAsync(clip.Path, clip.Title);
            used = true;
        }
        finally { if (!used) _sourceFiles.Discard(clip.Path); }
        return new { added = true };
    }
}
