using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using Microsoft.Windows.Storage.Pickers;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AccessRelayStudio.Desktop;

/// <summary>Speaks typed text with a downloaded model, to headphones, the Xbox chat or the virtual microphone.</summary>
internal sealed partial class DesktopVoiceService
{
    // A large model holds gigabytes of video memory that the game stream may want back.
    private static readonly TimeSpan SpeechIdle = TimeSpan.FromMinutes(5);
    private const string SpeechFile = "speech.json";
    private SpeechChoice? _speechChoice;
    private SpeechModelVoice? _speechVoice;
    private readonly RustEngineSpeech.Speaker? _engineSpeaker = RustEngineSpeech.Enabled ? new() : null;
    private string? _speechKey;
    private CancellationTokenSource? _speechStop, _speechIdleStop;
    private Task _speechTask = Task.CompletedTask;
    private volatile string _speechStage = "idle";
    private string? _speechError;
    private float[]? _speechAudio;

    private sealed record SpeechChoice(string? ModelId, Guid? ProfileId, string Destination = "headphones");

    private bool SpeechActive => _speechStop is not null;
    /// <summary>Live voice and typed speech would talk over each other on these.</summary>
    private bool SpeechNeedsLiveVoiceOff(string destination) => destination != "headphones" && _session.Status.IsRunning && _destination == destination;

    private object SpeechState()
    {
        var choice = LoadSpeechChoice();
        if (ActiveVoiceProvider(speech: true) is { } rp)
        {
            var status = rp.Offload.GetVoiceOffloadStatus();
            return new
            {
                models = rp.Offload.ListSpeechModels().Select(m => new
                {
                    id = m.Id, name = m.Name, ownVoice = m.OwnVoice, savedVoices = m.SavedVoices, needsWords = m.NeedsWords, clip = (object?)null
                }),
                provider = new { id = rp.Plugin.Id, name = rp.Plugin.Name, ready = status.Ready, statusMessage = status.StatusMessage },
                choice.ModelId, choice.ProfileId, choice.Destination, maxText = SpeechModelVoice.MaxText,
                canTranscribe = SpeechTranscriber.Installed() is not null,
                transcripts = _availableProfiles.Where(profile => profile.ReferencePath is not null)
                    .Select(profile => new { profile.Id, text = _profiles.Transcript(profile.Id) }).Where(item => item.text.Length > 0)
            };
        }
        return new
        {
            models = SpeechModelVoice.Installed().Select(model =>
            {
                var ability = AudioModelCatalog.Family(model.Family)!.Speech!;
                return new { model.Id, model.Name, ability.OwnVoice, ability.SavedVoices, ability.NeedsWords, clip = AudioModelCatalog.ClipFor(model)?.View };
            }),
            provider = (object?)null,
            choice.ModelId, choice.ProfileId, choice.Destination, maxText = SpeechModelVoice.MaxText,
            canTranscribe = SpeechTranscriber.Installed() is not null,
            transcripts = _availableProfiles.Where(profile => profile.ReferencePath is not null)
                .Select(profile => new { profile.Id, text = _profiles.Transcript(profile.Id) }).Where(item => item.text.Length > 0)
        };
    }

    private object SpeechStatus()
    {
        var native = _engineSpeaker?.Status();
        int count = native?.Samples ?? _speechAudio?.Length ?? 0;
        return new { stage = native?.Stage ?? _speechStage, error = _speechError, hasAudio = count != 0,
            durationMs = (count * 1000L + VoiceSignal.SampleRate - 1) / VoiceSignal.SampleRate };
    }

    private async Task<object?> SpeechAsync(string action, JsonElement args)
    {
        switch (action)
        {
            case "speechSay":
            {
                string text = CleanSpeech(args.Text("text")), destination = SpeechDestination(args);
                if (ActiveVoiceProvider(speech: true) is { } rp)
                {
                    var remoteModel = rp.Offload.ListSpeechModels().FirstOrDefault(item => item.Id == args.Text("modelId"))
                        ?? throw new InvalidDataException("Choose a text to speech model.");
                    var remoteStatus = rp.Offload.GetVoiceOffloadStatus();
                    if (!remoteStatus.Ready) throw new InvalidOperationException(remoteStatus.StatusMessage);
                    var remoteProfile = Guid.TryParse(args.Text("profileId"), out Guid rid) ? FindProfile(rid) : null;
                    if (remoteProfile is { ReferencePath: null }) throw new InvalidDataException("Choose a saved voice that was made from a clip.");
                    if (remoteProfile is null && !remoteModel.OwnVoice) throw new InvalidDataException("This model has no voice of its own. Choose one of your saved voices.");
                    if (remoteProfile is not null && !remoteModel.SavedVoices) throw new InvalidDataException("This model speaks only in its own voice.");
                    RequireSpeechRoute(destination);
                    string remoteTranscript = remoteProfile is null ? "" : _profiles.Transcript(remoteProfile.Id);
                    var remoteWriter = remoteProfile is not null && remoteModel.NeedsWords && remoteTranscript.Length == 0 ? SpeechTranscriber.Installed()
                        ?? throw new InvalidOperationException("This model needs the words in the clip. Add them in Your voices, or get a speech to text model in Marketplace.") : null;
                    SaveSpeechChoice(new(remoteModel.Id, remoteProfile?.Id, destination));
                    string? remoteOutput = _outputId;
                    RunSpeech(async token =>
                    {
                        if (remoteWriter is not null)
                        {
                            _speechStage = "listening";
                            remoteTranscript = await SpeechTranscriber.ReadAsync(SpeechTranscriber.HostCommand(remoteWriter, remoteProfile!.ReferencePath!), token).ConfigureAwait(false);
                            _profiles.SaveTranscript(remoteProfile.Id, remoteTranscript);
                        }
                        _speechStage = "generating";
                        byte[] wav = await rp.Offload.SynthesizeSpeechWavAsync(
                            new(remoteModel.Id, text, remoteProfile?.ReferencePath, remoteTranscript), token).ConfigureAwait(false);
                        float[] audio = DecodeRemoteSpeechWav(wav);
                        if (_engineSpeaker is null) _speechAudio = audio;
                        await PlaySpeechAsync(audio, destination, remoteOutput, token).ConfigureAwait(false);
                    });
                    return null;
                }
                var model = SpeechModelVoice.Installed().FirstOrDefault(item => item.Id == args.Text("modelId"))
                    ?? throw new InvalidDataException("Choose an installed text to speech model.");
                var profile = Guid.TryParse(args.Text("profileId"), out Guid id) ? FindProfile(id) : null;
                if (profile is { ReferencePath: null }) throw new InvalidDataException("Choose a saved voice that was made from a clip.");
                var ability = AudioModelCatalog.Family(model.Family)!.Speech!;
                if (profile is null && !ability.OwnVoice) throw new InvalidDataException("This model has no voice of its own. Choose one of your saved voices.");
                if (profile is not null && !ability.SavedVoices) throw new InvalidDataException("This model speaks only in its own voice.");
                if (TrainingActive) throw new InvalidOperationException("Training is using the graphics card. Wait for it to finish or stop it.");
                RequireSpeechRoute(destination);
                string transcript = profile is null ? "" : _profiles.Transcript(profile.Id);
                var writer = profile is not null && ability.NeedsWords && transcript.Length == 0 ? SpeechTranscriber.Installed()
                    ?? throw new InvalidOperationException("This model needs the words in the clip. Add them in Your voices, or get a speech to text model in Marketplace.") : null;
                SaveSpeechChoice(new(model.Id, profile?.Id, destination));
                string? output = _outputId;
                RunSpeech(async token =>
                {
                    if (writer is not null)
                    {
                        _speechStage = "listening";
                        transcript = await SpeechTranscriber.ReadAsync(SpeechTranscriber.HostCommand(writer, profile!.ReferencePath!), token).ConfigureAwait(false);
                        _profiles.SaveTranscript(profile.Id, transcript);
                    }
                    if (_engineSpeaker is not null)
                    {
                        if (SpeechNeedsLiveVoiceOff(destination))
                            throw new InvalidOperationException("Live voice started, so the message was not sent.");
                        await _engineSpeaker.SayAsync(SpeechModelVoice.HostCommand(model, profile?.ReferencePath, transcript),
                            text, destination, output, token).ConfigureAwait(false);
                        return;
                    }
                    string key = string.Join('\n', model.Id, profile?.Id, transcript);
                    if (_speechVoice is null || _speechVoice.Exited || _speechKey != key)
                    {
                        _speechStage = "loading";
                        UnloadSpeech();
                        _speechVoice = await SpeechModelVoice.OpenAsync(SpeechModelVoice.HostCommand(model, profile?.ReferencePath, transcript), token).ConfigureAwait(false);
                        _speechKey = key;
                    }
                    _speechStage = "generating";
                    float[] audio = await _speechVoice.SayAsync(text, token).ConfigureAwait(false);
                    _speechAudio = audio;
                    await PlaySpeechAsync(audio, destination, output, token).ConfigureAwait(false);
                });
                return null;
            }
            case "speechReplay":
            {
                string destination = SpeechDestination(args);
                RequireSpeechRoute(destination);
                string? output = _outputId;
                if (_engineSpeaker is not null)
                {
                    if (_engineSpeaker.Status().Samples == 0) throw new InvalidOperationException("Speak a message first.");
                    RunSpeech(token => _engineSpeaker.SendAsync(null, destination, output, token));
                }
                else
                {
                    float[] audio = _speechAudio ?? throw new InvalidOperationException("Speak a message first.");
                    RunSpeech(token => PlaySpeechAsync(audio, destination, output, token));
                }
                return null;
            }
            case "speechStop": StopSpeech(); return null;
            case "speechSaveSound":
            {
                if (SpeechActive) throw new InvalidOperationException("Wait for speech to finish or stop it first.");
                float[] audio = _engineSpeaker is { } speaker ? await Task.Run(speaker.Snapshot) :
                    _speechAudio ?? throw new InvalidOperationException("Speak a message first.");
                if (audio.Length > 30 * VoiceSignal.SampleRate)
                {
                    int start = args.Number("startMs"), end = args.Number("endMs");
                    if (start < 0 || end > (audio.Length + 47) / 48 || end - start is < 100 or > 30000)
                        throw new InvalidDataException("Select 0.1 to 30 seconds of speech.");
                    audio = audio[(start * 48)..Math.Min(end * 48, audio.Length)];
                }
                _board.Add(ValidName(args.Text("name")), audio, BoardProfile(args));
                ConfigureEngineBoard(BoardEnabled);
                return new { message = "Speech saved to Soundboard." };
            }
            case "speechSave":
            {
                float[] audio = _engineSpeaker is { } speaker ? await Task.Run(speaker.Snapshot) :
                    _speechAudio ?? throw new InvalidOperationException("Speak a message first.");
                var picker = new FileSavePicker(_owner) { SuggestedStartLocation = PickerLocationId.MusicLibrary, SuggestedFileName = "AccessRelay speech" };
                picker.FileTypeChoices.Add("WAV audio", [".wav"]);
                if (await picker.PickSaveFileAsync() is not { } file) return null;
                await Task.Run(() =>
                {
                    using var writer = new WaveFileWriter(file.Path, new WaveFormat(VoiceSignal.SampleRate, 16, 1));
                    writer.WriteSamples(audio, 0, audio.Length);
                });
                return null;
            }
            default: throw new InvalidOperationException("This voice command is not supported.");
        }
    }

    internal static float[] DecodeRemoteSpeechWav(byte[] wav)
    {
        const int MaxWavBytes = 20 * 1024 * 1024;
        const int MaxSamples = 60 * VoiceSignal.SampleRate;
        if (wav is null || wav.Length <= 44 || wav.Length > MaxWavBytes)
            throw new InvalidDataException("The AI provider returned an invalid or oversized WAV audio file.");
        using var stream = new MemoryStream(wav, writable: false);
        WaveFileReader reader;
        try { reader = new WaveFileReader(stream); }
        catch (Exception error) when (error is FormatException or EndOfStreamException or InvalidDataException)
        {
            throw new InvalidDataException("The AI provider returned malformed WAV audio.", error);
        }
        using (reader)
        {
            if (reader.WaveFormat.Encoding is not (WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat))
                throw new InvalidDataException("The AI provider returned an unsupported WAV encoding.");
            if (reader.WaveFormat.Channels is < 1 or > 2 || reader.WaveFormat.SampleRate is < 8_000 or > 96_000)
                throw new InvalidDataException("The AI provider returned an unsupported WAV channel count or sample rate.");
            ISampleProvider provider = reader.ToSampleProvider();
            if (provider.WaveFormat.Channels == 2)
                provider = new StereoToMonoSampleProvider(provider) { LeftVolume = 0.5f, RightVolume = 0.5f };
            if (provider.WaveFormat.SampleRate != VoiceSignal.SampleRate)
                provider = new WdlResamplingSampleProvider(provider, VoiceSignal.SampleRate);
            var samples = new List<float>();
            var buffer = new float[4096];
            int read;
            while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (samples.Count + read > MaxSamples)
                    throw new InvalidDataException("The AI provider returned audio longer than 60 seconds.");
                for (int i = 0; i < read; i++)
                {
                    float s = buffer[i];
                    samples.Add(float.IsFinite(s) ? Math.Clamp(s, -1f, 1f) : 0f);
                }
            }
            if (samples.Count == 0)
                throw new InvalidDataException("The AI provider returned empty speech audio.");
            return samples.ToArray();
        }
    }

    /// <summary>Writes down the words in a new voice's clip. The voice is already saved, so a problem here only changes the message.</summary>
    private async Task AddWordsAsync(VoiceProfile saved)
    {
        if (SpeechTranscriber.Installed() is not { } writer) return;
        string done = _message;
        try { _profiles.SaveTranscript(saved.Id, await TranscribeAsync(writer, saved)); _message = done + " The words in it were written down."; }
        catch (Exception error) when (error is not ObjectDisposedException)
        { _message = done + (error is OperationCanceledException ? " The words in it were not written down." : " The words in it could not be written down: " + error.Message); }
    }

    private Task<string> TranscribeAsync(InstalledAudioModel writer, VoiceProfile profile)
    {
        string clip = FindProfile(profile.Id).ReferencePath ?? throw new InvalidDataException("Choose a saved voice that was made from a clip.");
        return RunAsync("transcribe", "Writing down the words in the clip…", token => SpeechTranscriber.ReadAsync(SpeechTranscriber.HostCommand(writer, clip), token));
    }

    private static string CleanSpeech(string text)
    {
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) throw new InvalidDataException("Type something to say.");
        if (text.Length > SpeechModelVoice.MaxText) throw new InvalidDataException($"Use {SpeechModelVoice.MaxText} characters or fewer at a time.");
        return text;
    }

    private static string SpeechDestination(JsonElement args) => args.Text("destination") is "xbox" or "virtual" or "headphones"
        ? args.Text("destination") : throw new InvalidDataException("Choose where to send the speech.");

    private void RequireSpeechRoute(string destination)
    {
        if (SpeechNeedsLiveVoiceOff(destination)) throw new InvalidOperationException("Stop live voice first. It is using the same destination.");
        if (destination == "headphones" && !_devices.Outputs.Any(item => item.Id == _outputId)) throw new InvalidDataException("No headphones or speakers were found.");
        if (destination == "xbox" && _xbox.State == RemotePlay.XboxVoiceState.NoPlayer) throw new InvalidOperationException("Connect Studio’s Xbox player in Capture first.");
        if (destination == "virtual" && VirtualMicPipe.SetupIssue is { } issue) throw new InvalidOperationException(issue);
    }

    private async Task PlaySpeechAsync(float[] audio, string destination, string? output, CancellationToken token)
    {
        _speechStage = "speaking";
        if (SpeechNeedsLiveVoiceOff(destination)) throw new InvalidOperationException("Live voice started, so the message was not sent.");
        if (_engineSpeaker is not null) { await _engineSpeaker.SendAsync(audio, destination, output, token).ConfigureAwait(false); return; }
        await (destination switch
        {
            "xbox" => SpeechPlayback.SendToXboxAsync(audio, _xbox, token),
            "virtual" => SpeechPlayback.SendToVirtualMicAsync(audio, token),
            _ => SpeechPlayback.PlayAsync(audio, output!, token)
        }).ConfigureAwait(false);
    }

    private async void RunSpeech(Func<CancellationToken, Task> work)
    {
        StopBoard();
        if (SpeechActive) throw new InvalidOperationException("Wait for the current message to finish, or stop it.");
        using var stop = new CancellationTokenSource();
        _speechStop = stop; _speechError = null; _speechStage = "loading";
        SyncEngineBoard();
        _speechIdleStop?.Cancel();
        try
        {
            var task = Task.Run(() => work(stop.Token));
            _speechTask = task;
            await task;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) { _speechError = error.Message; }
        finally { _speechStop = null; _speechStage = "idle"; SyncEngineBoard(); }
        if (_disposed) { UnloadSpeech(); return; }
        if (_engineSpeaker is not null) return; // Native idle eviction owns the model cache.
        using var idle = new CancellationTokenSource();
        _speechIdleStop = idle;
        try { await Task.Delay(SpeechIdle, idle.Token); if (!SpeechActive) UnloadSpeech(); }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(_speechIdleStop, idle)) _speechIdleStop = null; }
    }

    private void StopSpeech() => _speechStop?.Cancel();

    private void UnloadSpeech()
    {
        _engineSpeaker?.Unload();
        _speechKey = null;
        Interlocked.Exchange(ref _speechVoice, null)?.Dispose();
    }

    /// <summary>Unloads an idle text to speech model, so that its file or the graphics card is free. Returns whether Voice still uses a model.</summary>
    internal bool HoldsModels()
    {
        if (!SpeechActive) UnloadSpeech();
        return SpeechActive || BusyForUpdates;
    }

    private SpeechChoice LoadSpeechChoice()
    {
        if (_speechChoice is not null) return _speechChoice;
        try
        {
            var file = new FileInfo(Path.Combine(_profiles.DirectoryPath, SpeechFile));
            if (file is { Exists: true, Length: <= 4096 })
                _speechChoice = JsonSerializer.Deserialize<SpeechChoice>(File.ReadAllBytes(file.FullName), JsonSerializerOptions.Web);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return _speechChoice ??= new(null, null);
    }

    private void SaveSpeechChoice(SpeechChoice choice)
    {
        if (choice == _speechChoice) return;
        _speechChoice = choice;
        // Remembering the choice is a convenience. It must not stop the message.
        try
        {
            Directory.CreateDirectory(_profiles.DirectoryPath);
            File.WriteAllBytes(Path.Combine(_profiles.DirectoryPath, SpeechFile), JsonSerializer.SerializeToUtf8Bytes(choice, JsonSerializerOptions.Web));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
