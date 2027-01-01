using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using Microsoft.Windows.Storage.Pickers;

namespace AccessRelayStudio.Desktop;

/// <summary>Builds one voice from several recordings: find the people, pick one, splice their clean speech.</summary>
internal sealed partial class DesktopVoiceService
{
    private const int MaxRecordings = 50;
    private const int RecommendedTrainingMs = 10 * 60_000;
    private sealed record DatasetRecording(Guid Id, string Path, string Name, int DurationMs, string? Origin, bool IsolateDialogue)
    {
        internal TemporaryVoiceClip? Cleaned { get; set; }
        internal string AudioPath => Cleaned?.Path ?? Path;
    }
    private static readonly HttpClient DownloadHttp = new();
    private readonly SpeakerDetection _detection = new();
    private readonly List<DatasetRecording> _recordings = [];
    private SpeechPiece[]? _pieces;
    private VoiceTrimPreview? _datasetPreview;
    private int? _datasetPiece, _playingSpeaker;
    private TemporaryVoiceClip? _speakerPreview;
    private Guid _analysisId;

    /// <summary>Downloads for this page that Marketplace lists with the voice models.</summary>
    internal IVoiceModelPackage[] ModelPackages() => [
        new VoiceTrainingPackage(_trainer, DownloadHttp, () => TrainingActive ? "A voice is training. Wait for it to finish or stop it in Audio & Captions."
            : BusyForUpdates ? "Stop voice processing first." : null)
    ];

    private object DatasetState() => new
    {
        analysisId = _analysisId,
        maxMinutes = SpeakerDetection.MaxMinutes, referenceMs = 30_000,
        trainingMs = RecommendedTrainingMs, maxTrainingMs = VoiceProfiles.MaxTrainingMinutes * 60_000,
        recordings = _recordings.Select(item => new { item.Id, item.Name, item.DurationMs, item.IsolateDialogue }),
        pieces = _pieces?.Select(piece => new { piece.Id, piece.Recording, piece.StartMs, piece.DurationMs, piece.Speaker, piece.Clarity })
    };

    private async Task<object?> DatasetAsync(string action, JsonElement args)
    {
        if (action == "datasetPause") { _datasetPreview?.Pause(); return null; }
        RequireIdle();
        if (action is "datasetPlay" or "datasetPlaySpeaker" or "datasetTrim" or "datasetSave")
        {
            if (_pieces is null || args.Text("analysisId") != _analysisId.ToString())
                throw new InvalidOperationException("The recordings changed. Choose the speaker again.");
        }
        switch (action)
        {
            case "datasetAdd":
                var picker = new FileOpenPicker(_owner) { SuggestedStartLocation = PickerLocationId.MusicLibrary };
                foreach (string extension in VoiceProfiles.ClipExtensions) picker.FileTypeFilter.Add(extension);
                var chosen = await RunAsync("browse", "Choose audio or video recordings…", async token =>
                {
                    var files = await picker.PickMultipleFilesAsync();
                    token.ThrowIfCancellationRequested();
                    return files.Select(file => file.Path).ToArray();
                });
                await AddRecordingsAsync(chosen, args.Flag("isolateDialogue", true));
                return null;
            case "datasetDrop": await AddRecordingsAsync(DroppedClips(args), args.Flag("isolateDialogue", true)); return null;
            case "datasetIsolation":
                int index = _recordings.FindIndex(item => item.Id == args.Id());
                if (index < 0) throw new InvalidDataException("That recording was removed.");
                var recording = _recordings[index];
                bool enabled = args.Flag("enabled");
                if (recording.IsolateDialogue == enabled) return null;
                ResetPieces();
                recording.Cleaned?.Dispose();
                _recordings[index] = recording with { IsolateDialogue = enabled, Cleaned = null };
                await AnalyzeAsync();
                return null;
            case "datasetRemove":
                if (_recordings.FirstOrDefault(item => item.Id == args.Id()) is { } removed)
                {
                    _recordings.Remove(removed); ResetPieces(); removed.Cleaned?.Dispose(); _sourceFiles.Discard(removed.Path);
                    if (_recordings.Count > 0) await AnalyzeAsync();
                }
                return null;
            case "datasetClear": ClearRecordings(); return null;
            case "datasetAnalyze": await AnalyzeAsync(); return null;
            case "datasetPlay":
                var piece = Pieces.FirstOrDefault(item => item.Id == args.Number("piece", -1)) ?? throw new InvalidDataException("Choose a piece of speech to play.");
                _clipPreview?.Pause(); _session.StopRecordingPlayback(); ResetDatasetPreview();
                _datasetPreview = new(_recordings[piece.Recording].AudioPath); _datasetPiece = piece.Id;
                await RunAsync("audition", "Preparing the selected speech…", token => _datasetPreview.PlayAsync(
                    TimeSpan.FromMilliseconds(piece.StartMs), TimeSpan.FromMilliseconds(piece.EndMs), TimeSpan.FromMilliseconds(piece.StartMs), token));
                _message = "Playing the selected speech through the Windows default playback device."; return null;
            case "datasetPlaySpeaker":
            case "datasetTrim":
            {
                int speaker = args.Number("speaker", -1);
                bool trim = action == "datasetTrim";
                var speech = SpeechPieces.SelectSpeaker(Pieces, speaker, trim ? args.GetProperty("pieces").Read<int[]>() : null);
                string[] audio = [.. _recordings.Select(item => item.AudioPath)];
                _clipPreview?.Pause(); _session.StopRecordingPlayback(); ResetDatasetPreview();
                var track = await RunAsync("splice", "Joining this speaker's speech.", token =>
                    Task.Run(() => VoiceProfiles.CreateSpeakerTrack(audio, speech, token), token));
                try
                {
                    if (trim)
                    {
                        await LoadClipAsync(track.Path, Path.GetFileNameWithoutExtension(_recordings[speech[0].Recording].Name));
                        _speakerClip = track;
                        return new { ready = true };
                    }
                    _datasetPreview = new(track.Path);
                    _datasetPreview.PlayTrack();
                    _speakerPreview = track;
                    _playingSpeaker = speaker;
                    _message = "Playing this speaker's speech.";
                    return null;
                }
                catch { track.Dispose(); throw; }
            }
            case "datasetSave":
                string name = ValidName(args.Text("name"));
                var selected = SpeechPieces.SelectSpeaker(Pieces, args.Number("speaker", -1), args.GetProperty("pieces").Read<int[]>());
                bool keepTraining = args.Flag("keepTraining");
                string[] paths = [.. _recordings.Select(item => item.AudioPath)];
                _datasetPreview?.Pause();
                var saved = await RunAsync("save", "Splicing the chosen speech…", token =>
                    Task.Run(() => _profiles.CreateFromPieces(name, paths, selected, keepTraining, token), token));
                SelectSaved(saved); ClearRecordings();
                _message = $"Saved {saved.Name} ({saved.Duration.TotalSeconds:0.0} seconds of reference speech).";
                await AddWordsAsync(saved); return new { saved.Id };
            default: throw new InvalidOperationException("This voice command is not supported.");
        }
    }

    private SpeechPiece[] Pieces => _pieces ?? throw new InvalidOperationException("Find the speakers first.");

    private async Task AddRecordingsAsync(string[] paths, bool isolateDialogue, AudioSourceClip? supplied = null, string? origin = null)
    {
        string[] added = [.. paths.Where(path => !_recordings.Any(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))];
        if (added.Length == 0) return;
        if (_recordings.Count + added.Length > MaxRecordings) throw new InvalidDataException($"Use up to {MaxRecordings} recordings at a time.");
        var read = await RunAsync("analysis", "Reading the recordings…", token => Task.Run(() => added.Select(path =>
        {
            token.ThrowIfCancellationRequested();
            string name = supplied?.Title ?? Path.GetFileName(path);
            double length;
            try { length = VoiceProfiles.ReadDuration(path).TotalMilliseconds; }
            catch (InvalidDataException error) { throw new InvalidDataException($"{name}: {error.Message}", error); }
            // Windows can report too short a length, or none, for a fragmented MP4.
            if (supplied is not null) length = Math.Max(length, supplied.Duration.TotalMilliseconds);
            if (length < 1000) throw new InvalidDataException($"{name} is shorter than one second.");
            return new DatasetRecording(Guid.NewGuid(), path, name, (int)Math.Min(length, int.MaxValue), origin, isolateDialogue);
        }).ToArray(), token));
        if (_recordings.Concat(read).Sum(item => (long)item.DurationMs) > SpeakerDetection.MaxMinutes * 60_000L)
            throw new InvalidDataException($"Keep all the recordings together under {SpeakerDetection.MaxMinutes} minutes.");
        _recordings.AddRange(read);
        await AnalyzeAsync();
    }

    private async Task AnalyzeAsync()
    {
        if (_recordings.Count == 0) throw new InvalidOperationException("Add at least one recording first.");
        ResetPieces();
        // Keep the full-rate result for audition and training. Rechecking speakers can reuse it.
        int remainingMs = (SpeakerDetection.MaxMinutes + 1) * 60_000;
        foreach (var item in _recordings)
        {
            if (item.IsolateDialogue && item.Cleaned is null)
            {
                item.Cleaned = await RunAsync("cleanup", $"Isolating dialogue in {item.Name}.", token =>
                    VoiceMusicRemoval.RemoveRecordingAsync(item.Path, remainingMs,
                        ms => _message = $"Isolating dialogue in {item.Name}. {Math.Min(100, ms * 100L / item.DurationMs)}%", token));
            }
            remainingMs -= (int)(item.Cleaned?.Duration.TotalMilliseconds ?? item.DurationMs);
        }
        string[] paths = [.. _recordings.Select(item => item.AudioPath)];
        var pieces = await RunAsync("speakers", "Reading the recordings…", token => Task.Run(async () =>
        {
            // Allow for containers that round their length down.
            int room = (SpeakerDetection.MaxMinutes * 60 + 60) * SpeakerDetection.SampleRate;
            var recordings = new List<float[]>();
            foreach (string path in paths)
            {
                recordings.Add(VoiceProfiles.ReadRecording(path, room, token));
                room -= recordings[^1].Length;
            }
            _message = "Finding the speakers…";
            var turns = await _detection.FindAsync(SpeechPieces.Join(recordings), percent => _message = $"Finding the speakers… {percent}%", token).ConfigureAwait(false);
            return SpeechPieces.Find(recordings, turns);
        }, token));
        if (pieces.Length == 0)
            throw new InvalidDataException("No clean speech was found. Try recordings with less background sound, or with one person talking at a time.");
        _analysisId = Guid.NewGuid();
        _pieces = pieces;
        _message = "Choose whose voice you want.";
    }

    private void ClearRecordings()
    {
        ResetPieces();
        foreach (var item in _recordings)
        {
            item.Cleaned?.Dispose();
            _sourceFiles.Discard(item.Path);
        }
        _recordings.Clear();
    }

    private void ResetDatasetPreview()
    {
        _datasetPreview?.Dispose();
        _speakerPreview?.Dispose();
        _datasetPreview = null; _speakerPreview = null; _datasetPiece = _playingSpeaker = null;
    }

    private void ResetPieces()
    {
        ResetDatasetPreview();
        if (_speakerClip is not null) ClearClip();
        _pieces = null;
    }
}
