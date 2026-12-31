using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using Microsoft.UI;

namespace AccessRelayStudio.Desktop;

/// <summary>UI-independent voice routes and local profile preparation. No browser audio processing.</summary>
internal sealed partial class DesktopVoiceService : IDesktopModule
{
    private readonly WindowId _owner;
    private readonly VoiceSession _session = new();
    private readonly VoiceProfiles _profiles = new(DesktopEnvironment.DataDirectory("VoiceProfiles"));
    private VoiceDevices _devices = new([], []);
    private VoiceModelOption[] _models = [];
    private IReadOnlyList<VoiceProfile> _availableProfiles = [];
    private VoiceSettings _settings = new(VoicePreset.Clean, 0, 0, false);
    private string? _microphoneId, _outputId, _selectedProfileId;
    private string _selectedModelId = "builtin", _destination = "xbox";
    private string _message = "Choose a microphone and voice, then choose where to send it.";
    private CancellationTokenSource? _operation;
    private string? _operationName;
    private bool _disposed;
    private string? _source;
    private string _clipName = "", _clipId = "";
    private VoiceWaveform? _waveform;
    private int _startMs, _endMs;
    private VoiceTrimPreview? _clipPreview;
    private TemporaryVoiceClip? _cleaned, _speakerClip;
    private int _cleanedStartMs, _cleanedEndMs;
    private int _previewOffsetMs;
    private readonly Func<StudioRuntime?> _runtime;
    private readonly VoiceCommandStore _commandStore = new(DesktopEnvironment.DataDirectory("VoiceCommands")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "VoiceCommands"));
    private VoiceCommandSettings _commandSettings = new();
    private Guid _commandProfile;
    private VoiceCommandSession? _commandSession;
    private RustEngineSpeech.Listener? _nativeCommands;
    private CancellationTokenSource? _commandStartup;
    private VoiceRecognitionStatus? CommandRecognition => _nativeCommands?.Read().Recognition ?? _commandSession?.Status;
    private CancellationTokenSource? _commandLearning;
    private long _commandGeneration;
    private Task _commandRetiring = Task.CompletedTask;
    private bool _commandStarting;
    private string? _commandLoadError;
    internal bool AssistantVoiceActive => _session.Status.IsRunning || _operation is not null;
    internal bool AssistantCommandsActive => CommandRecognition?.Running == true || _commandLearning is not null || _commandStarting;

    private void RefreshCommandProfile()
    {
        var profile = _runtime()?.ActiveProfileId ?? Guid.Empty;
        if (profile == _commandProfile) return;
        StopCommands(); _commandProfile = profile; _commandLoadError = null;
        try { _commandSettings = _commandStore.Load(profile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { _commandSettings = new(); _commandLoadError = "Voice commands could not be loaded: " + error.Message; }
    }
    private void StopCommands()
    {
        _runtime()?.StopVoiceCommands(); _commandLearning?.Cancel(); _commandStartup?.Cancel();
        var native = Interlocked.Exchange(ref _nativeCommands, null);
        if (native is not null) { native.Dispose(); _commandRetiring = native.Retirement; }
        var previous = Interlocked.Exchange(ref _commandSession, null);
        if (previous is not null) { previous.Dispose(); _commandRetiring = previous.Completion; }
    }

    private readonly Func<IAiProviderPlugin?> _activeAiProvider;

    private (IAiProviderPlugin Plugin, IAiProviderVoiceOffload Offload)? ActiveVoiceProvider(bool training = false, bool speech = false)
    {
        if (_activeAiProvider() is not (IAiProviderPlugin plugin and IAiProviderVoiceOffload offload)) return null;
        if (training && !offload.SupportsVoiceTraining) return null;
        if (speech && !offload.SupportsSpeechSynthesis) return null;
        return (plugin, offload);
    }

    /// <param name="changed">Called when a background job changes the saved voices.</param>
    /// <param name="audioSources">The installed add-ons that supply audio.</param>
    /// <param name="xbox">The open Xbox player session, if any.</param>
    /// <param name="activeAiProvider">The currently selected AI provider add-on, if any.</param>
    internal DesktopVoiceService(WindowId owner, Func<StudioRuntime?> runtime, Action changed, Func<IReadOnlyList<IAudioSourcePlugin>> audioSources,
        Func<XboxRemoteConnection?> xbox, Func<IAiProviderPlugin?>? activeAiProvider = null)
    {
        _xbox = new(xbox);
        _audioSources = audioSources;
        _changed = changed;
        _runtime = runtime;
        _owner = owner;
        _activeAiProvider = activeAiProvider ?? (() => null);
        try { if (_engineBoard is not null || _board.ResumeShortcuts) EnableBoard(_board.ResumeShortcuts); }
        catch (Exception error) { _boardError = error.Message; }
    }

    private readonly XboxVoiceRoute _xbox;
    private bool SendsToXbox => _destination == "xbox" && _session.Status is { IsRunning: true, IsRecording: false };

    private bool _prepared;
    internal void Prepare()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_prepared) return;
        using var timing = BenchmarkTrace.Measure("voice.discover");
        try
        {
            Refresh();
            var selection = _profiles.LoadSelection();
            var selected = _availableProfiles.FirstOrDefault(profile => profile.Id == selection?.ProfileId);
            _selectedProfileId = selected?.Id.ToString();
            var saved = _models.FirstOrDefault(model => model.SelectionKey == selection?.ModelPackage);
            _selectedModelId = (saved is not null && (selected is null || Fits(saved, selected)) ? saved : selected is { Effects: null } ? ModelFor(selected) : null)?.SelectionKey ?? "builtin";
            if ((selected?.Effects ?? selected?.Processing) is { } settings) _settings = settings with { Muted = false };
        }
        catch (Exception error) { _message = "Voice setup could not be loaded. " + error.Message; }
        _prepared = true;
    }

    public object GetState() => GetState(includeSounds: false);

    internal object GetState(bool includeSounds)
    {
        if (!_prepared) return new { prepared = false, status = GetStatus(), soundboard = includeSounds ? BoardState() : null };
        RefreshCommandProfile();
        return new
    {
        commands = new { profileId = _commandProfile, profileName = _runtime()?.ActiveProfileName, settings = _commandSettings, engines = VoiceCommandSession.Engines(), error = _commandLoadError },
        devices = _devices,
        models = _models.Select(model => new { id = ModelId(model), model.Name, model.Description, model.UsesReference, model.IsAvailable, trained = model.Trainer is not null,
            clip = model.Download is { } download ? AudioModelCatalog.ClipFor(download)?.View : null }),
        profiles = _availableProfiles.Select(profile => new { profile.Id, profile.Name, durationMs = profile.Duration.TotalMilliseconds,
            kind = profile.Effects is null ? "reference" : "effects", profile.Effects,
            trainingMs = profile.Training.TotalMilliseconds, trained = profile.TrainedPath is not null }),
        selectedProfileId = _selectedProfileId, selectedModelId = _selectedModelId,
        microphoneId = _microphoneId, outputId = _outputId, destination = _destination, settings = _settings,
        musicRemovalAvailable = VoiceMusicRemoval.IsAvailable, profileDirectory = _profiles.DirectoryPath,
        virtualMicIssue = VirtualMicPipe.SetupIssue,
        clip = _source is null ? null : new
        {
            id = _clipId, name = _clipName, fromSpeaker = _speakerClip is not null, durationMs = _waveform?.Duration.TotalMilliseconds ?? 0,
            startMs = _startMs, endMs = _endMs,
            waveform = _waveform?.Bins.Select(bin => new { bin.Minimum, bin.Maximum })
        },
        dataset = DatasetState(), training = TrainingState(), speech = SpeechState(),
        audioSources = SourceState(), soundboard = BoardState(),
        status = GetStatus()
    };
    }

    public object GetStatus()
    {
        var status = _session.Status;
        var xbox = _xbox.State;
        var command = _nativeCommands?.Read();
        var recognition = command?.Recognition ?? _commandSession?.Status;
        if (_commandLearning is null && recognition is { Running: false })
            _runtime()?.StopVoiceCommands(_commandGeneration);
        return new
        {
            commands = new { recognition, output = command?.Output ?? _runtime()?.VoiceCommandStatus, error = _commandLoadError },
            status.IsRunning, isStarting = _operationName is "start" or "switch",
            busy = _operation is not null, operation = _operationName,
            message = status.Error ?? (status.IsPlayingRecording && _operation is null ? "Playing your recording." : _operation is not null || !status.IsRunning ? _message
                : SendsToXbox ? XboxVoiceRoute.Describe(xbox) : status.Message),
            xboxPlayerConnected = xbox != XboxVoiceState.NoPlayer,
            status.IsRecording, recordedMs = status.RecordedMilliseconds, status.HasRecording, recordingPlaying = status.IsPlayingRecording,
            status.Error,
            status.InputPeak, status.OutputPeak, status.BufferedMilliseconds, destination = _destination,
            clipPlaying = _clipPreview?.IsPlaying == true,
            clipPositionMs = (_clipPreview?.Position.TotalMilliseconds ?? 0) + _previewOffsetMs,
            clipError = _clipPreview?.ErrorMessage,
            training = TrainingStatus(), speech = SpeechStatus(),
            soundboard = BoardStatus(),
            playingSpeaker = _datasetPreview?.IsPlaying == true ? _playingSpeaker : null,
            datasetPiece = _datasetPreview?.IsPlaying == true ? _datasetPiece : null, datasetError = _datasetPreview?.ErrorMessage
        };
    }

    public async Task<object?> InvokeAsync(string action, JsonElement args)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            if (action != "stop") Prepare();
            if (action.StartsWith("sound", StringComparison.Ordinal)) return await BoardAsync(action, args);
            switch (action)
            {
                case "prepare": Prepare(); return null;
                case "refreshDevices": RequireIdle(); Refresh(); return null;
                case "routeSave":
                    RequireStopped();
                    string microphone = args.Text("microphoneId");
                    string destination = args.Text("destination", "xbox");
                    string output = args.Text("outputId");
                    if (!_devices.Microphones.Any(item => item.Id == microphone))
                        throw new InvalidDataException("Choose an available microphone.");
                    if (destination is not ("xbox" or "virtual" or "headphones")) throw new InvalidDataException("Choose a supported destination.");
                    if (destination == "headphones" && !_devices.Outputs.Any(item => item.Id == output))
                        throw new InvalidDataException("Choose your headphones or speakers.");
                    _microphoneId = microphone; _outputId = output; _destination = destination;
                    ConfigureEngineBoard(BoardEnabled);
                    _message = "Voice route saved. Nothing is recording or transmitting until you start it.";
                    return null;
                case "modelSelect":
                    var newModel = FindModel(args.Text("id"));
                    StopPreviewForVoiceChange();
                    RequireStopped();
                    _selectedModelId = newModel.SelectionKey ?? "builtin";
                    if (SelectedProfile is { } profile && !Fits(newModel, profile))
                        _selectedProfileId = null;
                    SaveSelection(); return null;
                case "profileSelect": await SelectProfileAsync(args.Id()); return null;
                case "profileClear":
                    StopPreviewForVoiceChange();
                    RequireStopped(); _selectedProfileId = null; _selectedModelId = "builtin"; SaveSelection(); return null;
                case "start": await StartAsync(); return null;
                case "recordStart": await StartAsync(record: true); return null;
                case "recordStop":
                    await RunAsync("recordFinish", "Finishing your recording…", async token =>
                    {
                        await _session.FinishRecordingAsync(token);
                        // Stop All during the finish keeps the take but must not start playback.
                        token.ThrowIfCancellationRequested();
                    });
                    PlayRecording(); return null;
                case "recordPlay": RequireStopped(); PlayRecording(); return null;
                case "recordPause": _session.StopRecordingPlayback(); return null;
                case "commandsSave":
                {
                    RefreshCommandProfile();
                    if (_commandLearning is not null || _commandStarting) throw new InvalidOperationException("Finish or stop template recording/recognizer startup before saving commands.");
                    StopCommands(); var settings = args.GetProperty("settings").Read<VoiceCommandSettings>(); settings.Validate();
                    _commandStore.Save(_commandProfile, settings); _commandSettings = settings; _commandLoadError = null; return null;
                }
                case "commandsStart":
                {
                    if (_commandLearning is not null || _commandStarting) throw new InvalidOperationException("Finish or stop template recording/recognizer startup before listening for commands.");
                    RefreshCommandProfile(); StopCommands();
                    if (!_commandRetiring.IsCompleted) throw new InvalidOperationException("The previous local recognizer is still stopping. Try again shortly.");
                    var runtime = _runtime() ?? throw new InvalidOperationException("Controller runtime is unavailable.");
                    if (_commandSettings.Bindings.Length == 0 || _commandSettings.Bindings.Any(binding => binding.Phrase.Length == 0 && binding.Templates.Length == 0))
                        throw new InvalidOperationException("Each command needs a phrase or at least one recorded personal sound.");
                    _commandStarting = true;
                    using var startup = new CancellationTokenSource();
                    _commandStartup = startup;
                    try
                    {
                        var owner = RustEngineSpeech.Enabled ? await runtime.RequireNativeEngineAsync(startup.Token) : null;
                        startup.Token.ThrowIfCancellationRequested();
                        long generation = runtime.ActivateVoiceCommands(_commandSettings); _commandGeneration = generation;
                        if (owner is not null)
                        {
                            var listener = new RustEngineSpeech.Listener(owner, args.Text("microphoneId"), _commandSettings, generation, false);
                            runtime.StartNativeVoiceCommands(owner, listener, generation);
                            _nativeCommands = listener;
                            await listener.WaitAsync(false, startup.Token);
                            return null;
                        }
                        var session = new VoiceCommandSession(args.Text("microphoneId"), _commandSettings,
                            () => runtime.VoiceCommandStatus is { Enabled: true } output && output.Generation == generation,
                            observation => runtime.EnqueueVoiceCommand(generation, observation), onStopped: () => runtime.StopVoiceCommands(generation));
                        _commandSession = session;
                        await session.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    catch { StopCommands(); throw; }
                    finally { _commandStartup = null; _commandStarting = false; }
                    return null;
                }
                case "commandsStop": StopCommands(); return null;
                case "commandLearn":
                {
                    RefreshCommandProfile();
                    if (_commandLearning is not null || _commandStarting) throw new InvalidOperationException("Finish or stop the current sound recording/recognizer startup.");
                    StopCommands(); Guid recordingProfile = _commandProfile, id = args.Id();
                    if (!_commandRetiring.IsCompleted) throw new InvalidOperationException("The previous local recognizer is still stopping. Try again shortly.");
                    if (!_commandSettings.Bindings.Any(binding => binding.Id == id)) throw new InvalidDataException("Save the command before recording a template.");
                    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10)); _commandLearning = cancellation;
                    try
                    {
                        AcousticTemplate template;
                        if (RustEngineSpeech.Enabled)
                        {
                            var listener = new RustEngineSpeech.Listener(null, args.Text("microphoneId"), _commandSettings, 0, true);
                            _nativeCommands = listener;
                            listener.Start();
                            template = await listener.WaitAsync(true, cancellation.Token, () => _runtime()?.ActiveProfileId == recordingProfile)
                                ?? throw new InvalidDataException("No personal sound was recorded.");
                        }
                        else
                        {
                            using var session = new VoiceCommandSession(args.Text("microphoneId"), _commandSettings,
                                () => _runtime()?.ActiveProfileId == recordingProfile && !cancellation.IsCancellationRequested, null, learning: true);
                            _commandSession = session;
                            template = await session.Learned.WaitAsync(cancellation.Token);
                        }
                        cancellation.Token.ThrowIfCancellationRequested();
                        if (_runtime()?.ActiveProfileId != recordingProfile) throw new InvalidOperationException("Controller setup changed during recording; template discarded.");
                        var settings = _commandSettings with { Bindings = [.. _commandSettings.Bindings.Select(binding => binding.Id == id
                            ? binding with { Templates = [.. binding.Templates.TakeLast(2), template] } : binding)] };
                        _commandStore.Save(recordingProfile, settings); _commandSettings = settings;
                        return new { message = "Personal sound saved locally. Test with background speech before enabling gameplay." };
                    }
                    finally
                    {
                        _commandLearning = null; _commandSession = null;
                        var listener = Interlocked.Exchange(ref _nativeCommands, null);
                        if (listener is not null) { listener.Dispose(); _commandRetiring = listener.Retirement; }
                    }
                }
                case "stop":
                    StopCommands(); StopSpeech(); EnableBoard(false); StopBoard();
                    _operation?.Cancel(); _clipPreview?.Pause(); _datasetPreview?.Pause(); _session.Stop();
                    _message = "Voice processing stopped."; return null;
                case "cancel":
                    _operation?.Cancel(); _clipPreview?.Pause(); _datasetPreview?.Pause(); _message = "Cancelling the current voice operation…"; return null;
                case "settingsSave":
                    _settings = ReadSettings(args.TryGetProperty("settings", out var config) ? config : args);
                    _session.SetSettings(EffectiveSettings()); return null;
                case "muteSet":
                    _settings = _settings with { Muted = args.Flag("muted") };
                    _session.SetSettings(EffectiveSettings()); return null;
                case "profileSaveProcessing":
                    RequireIdle();
                    var referenceProfile = SelectedProfile ?? throw new InvalidOperationException("Choose a saved reference voice first.");
                    if (referenceProfile.ReferencePath is null) throw new InvalidOperationException("Choose a reference voice.");
                    UpdateMetadata(referenceProfile.Id, referenceProfile.Name, null, _settings with { Muted = false });
                    ReloadProfiles(); _message = "Voice settings saved."; return null;
                case "profileSaveEffects":
                    RequireIdle();
                    var effects = args.TryGetProperty("settings", out var value) ? ReadSettings(value) : _settings;
                    string name = ValidName(args.Text("name"));
                    if (_session.Status.IsRunning && SelectedModel.UsesReference)
                    {
                        StopPreviewForVoiceChange();
                        RequireStopped();
                    }
                    if (Guid.TryParse(args.Text("id"), out Guid effectsId))
                    {
                        if (FindProfile(effectsId).Effects is null) throw new InvalidDataException("Choose a built-in effects profile to update.");
                        UpdateMetadata(effectsId, name, effects with { Muted = false });
                        ReloadProfiles(effectsId);
                    }
                    else ReloadProfiles(_profiles.SaveEffects(name, effects).Id);
                    _selectedModelId = "builtin"; _settings = effects; _session.SetSettings(EffectiveSettings()); SaveSelection();
                    _message = "Effects profile saved."; return null;
                case "profileRename":
                    RequireStopped(); UpdateMetadata(args.Id(), ValidName(args.Text("name")), null);
                    ReloadProfiles(); _message = "Voice profile renamed."; return null;
                case "profileWords":
                {
                    RequireIdle();
                    var voice = FindProfile(args.Id());
                    if (voice.ReferencePath is null) throw new InvalidDataException("Choose a saved voice that was made from a clip.");
                    _profiles.SaveTranscript(voice.Id, args.Text("text")); _message = "The words in the clip were saved."; return new { voice.Id };
                }
                case "profileTranscribe":
                {
                    RequireIdle();
                    var voice = FindProfile(args.Id());
                    string heard = await TranscribeAsync(SpeechTranscriber.Installed() ?? throw new InvalidOperationException("Get a speech to text model in Marketplace first."), voice);
                    _message = "The words in the clip were written down."; return new { text = heard };
                }
                case "profileDuplicate":
                    RequireStopped();
                    var original = FindProfile(args.Id());
                    string copyName = ValidName(args.Text("name", original.Name + " copy"));
                    var copy = original.Effects is { } originalEffects ? _profiles.SaveEffects(copyName, originalEffects)
                        : await RunAsync("save", "Duplicating the voice profile…", token => _profiles.ImportAsync(copyName, original.ReferencePath!, token));
                    if (original.Processing is { } processing) { ReloadProfiles(); UpdateMetadata(copy.Id, copyName, null, processing); }
                    if (_profiles.Transcript(original.Id) is { Length: > 0 } words) _profiles.SaveTranscript(copy.Id, words);
                    if (original.Training > TimeSpan.Zero) await RunAsync("save", "Copying the training speech…", token => Task.Run(() => _profiles.CopyTraining(original.Id, copy.Id), token));
                    ReloadProfiles(); _message = "Voice profile duplicated."; return new { copy.Id };
                case "profileDelete":
                    RequireStopped(); var deleted = FindProfile(args.Id());
                    if (IsTraining(deleted.Id)) throw new InvalidOperationException("Stop training this voice before deleting it.");
                    _clipPreview?.Pause(); _profiles.Delete(deleted.Id);
                    if (_selectedProfileId == deleted.Id.ToString()) _selectedProfileId = null;
                    ReloadProfiles(); SaveSelection(); _message = "Voice profile deleted."; return null;
                case "clipOpenProfile":
                    RequireIdle(); var reference = FindProfile(args.Id());
                    if (reference.ReferencePath is null) throw new InvalidDataException("This profile uses built-in effects and has no reference clip.");
                    await LoadClipAsync(reference.ReferencePath, reference.Name); return null;
                case "clipTrim":
                    RequireIdle(); RequireClip();
                    int startMs = args.Number("startMs"), endMs = args.Number("endMs");
                    ValidateRange(startMs, endMs, 300_000);
                    _startMs = startMs; _endMs = endMs;
                    _clipPreview?.Pause(); return null;
                case "clipPlay":
                    RequireIdle(); RequireClip(); ValidateRange(_startMs, _endMs, 300_000);
                    _session.StopRecordingPlayback();
                    var (previewPath, offset) = await PrepareSelectionAsync(args.Flag("isolateDialogue", true));
                    _clipPreview = new VoiceTrimPreview(previewPath);
                    _previewOffsetMs = offset;
                    int position = Math.Clamp(args.Number("positionMs", _startMs), _startMs, _endMs);
                    await RunAsync("audition", "Preparing the selected audio…", token => _clipPreview!.PlayAsync(
                        TimeSpan.FromMilliseconds(_startMs - offset), TimeSpan.FromMilliseconds(_endMs - offset),
                        TimeSpan.FromMilliseconds(position - offset), token));
                    _message = "Playing the selected reference audio through the Windows default playback device."; return null;
                case "clipPause": _clipPreview?.Pause(); return null;
                case "clipSave":
                    RequireIdle(); RequireClip(); ValidateRange(_startMs, _endMs, 30_000);
                    string clipName = ValidName(args.Text("name"));
                    var (savedPath, savedOffset) = await PrepareSelectionAsync(args.Flag("isolateDialogue", true));
                    var saved = await RunAsync("save", "Saving the trimmed reference voice…", token => _profiles.ImportAsync(clipName,
                        savedPath, TimeSpan.FromMilliseconds(_startMs - savedOffset), TimeSpan.FromMilliseconds(_endMs - savedOffset), token));
                    if (_speakerClip is not null) ClearRecordings();
                    else ClearClip();
                    SelectSaved(saved); _message = $"Saved {saved.Name} ({saved.Duration.TotalSeconds:0.000} seconds).";
                    await AddWordsAsync(saved); return new { saved.Id };
                case "clipClear": RequireIdle(); ClearClip(); _message = "Reference editor cleared."; return null;
                case "sourceSetUp" or "datasetFetch": return await SourceAsync(action, args);
                case var speech when speech.StartsWith("speech", StringComparison.Ordinal): return await SpeechAsync(speech, args);
                case var train when train.StartsWith("train", StringComparison.Ordinal): return await TrainingAsync(train, args);
                case var dataset when dataset.StartsWith("dataset", StringComparison.Ordinal): return await DatasetAsync(dataset, args);
                default: throw new InvalidOperationException("This voice command is not supported.");
            }
        }
        catch (OperationCanceledException)
        {
            if (!_disposed) _message = "Voice operation cancelled.";
            return null;
        }
        catch (Exception error)
        {
            if (!_disposed) _message = error.Message;
            throw;
        }
    }

    private void SelectSaved(VoiceProfile saved)
    {
        ReloadProfiles();
        if (ModelFor(_availableProfiles.FirstOrDefault(profile => profile.Id == saved.Id) ?? saved) is { } installed)
        { _selectedModelId = ModelId(installed); _selectedProfileId = saved.Id.ToString(); }
        SaveSelection();
    }

    private void Refresh()
    {
        _devices = VoiceSession.Discover(); _models = InstalledModels();
        _microphoneId = Pick(_devices.Microphones, _microphoneId)?.Id;
        var output = Pick(_devices.Outputs, _outputId)?.Id;
        if (_outputId != output) { _outputId = output; ConfigureEngineBoard(BoardEnabled); }
        ReloadProfiles();
    }

    /// <summary>Picks up models that were added or removed in Marketplace.</summary>
    internal void ModelsChanged()
    {
        if (_disposed || !_prepared) return;
        _models = InstalledModels();
        if (_models.Any(model => ModelId(model) == _selectedModelId)) return;
        _selectedModelId = SelectedProfile is { Effects: null } reference ? ModelFor(reference)?.SelectionKey ?? "builtin" : "builtin";
        if (_selectedModelId == "builtin" && SelectedProfile is { Effects: null }) _selectedProfileId = null;
        SaveSelection();
    }

    private void PlayRecording()
    {
        _message = "Recording ready. Select Play recording to hear it again.";
        _clipPreview?.Pause();
        _session.PlayRecording(_outputId ?? throw new InvalidDataException("Choose headphones or speakers first."));
    }

    private async Task StartAsync(bool record = false)
    {
        RequireStopped();
        if (!_devices.Microphones.Any(item => item.Id == _microphoneId)) throw new InvalidDataException("Choose a microphone first.");
        var model = SelectedModel;
        var profile = SelectedProfile;
        if (model.UsesReference && model.Source(profile) is null) throw new InvalidDataException("Choose a reference voice profile for this model.");
        RequireGraphicsCardFor(model);
        if (record && _destination != "headphones")
            throw new InvalidOperationException("Choose headphones or speakers as the destination before recording.");
        if (_destination == "headphones" && !_devices.Outputs.Any(item => item.Id == _outputId))
            throw new InvalidDataException("Choose headphones or speakers first.");
        _clipPreview?.Pause();
        // Typed speech uses the same Xbox chat, virtual microphone and graphics card.
        StopSpeech(); StopBoard();
        if (model.UsesReference && !SpeechActive) UnloadSpeech();
        await RunAsync("start", model.UsesReference ? "Loading the reference model and voice profile…" : "Starting the voice route…", async token =>
        {
            if (record)
                await _session.StartRecordingAsync(_microphoneId!, EffectiveSettings(), model, profile, token);
            else if (_destination == "headphones")
                await _session.StartPreviewAsync(_microphoneId!, _outputId!, EffectiveSettings(), model, profile, token);
            else if (_destination == "xbox")
            {
                _xbox.Begin();
                await _session.StartDirectAsync(_microphoneId!, "Xbox player", _xbox.Send, EffectiveSettings(), model, profile, token);
            }
            else
            {
                // Driver setup is an explicit Settings action. Starting audio never silently installs software.
                if (VirtualMicPipe.SetupIssue is { } issue) throw new InvalidOperationException(issue);
                await _session.StartVirtualAsync(_microphoneId!, EffectiveSettings(), model, profile, token);
            }
            if (!_disposed) _session.SetSettings(EffectiveSettings());
        });
        _message = _session.Status.Message;
    }

    private bool StopPreviewForVoiceChange()
    {
        RequireIdle();
        if (_destination != "headphones" || !_session.Status.IsRunning) return false;
        // Only stop local monitoring. Voice commands and a virtual mic can be in use independently.
        _session.Stop();
        _message = "Preview stopped.";
        return true;
    }

    private async Task SelectProfileAsync(Guid id)
    {
        RequireIdle();
        var profile = FindProfile(id);
        var model = profile.Effects is not null ? _models.FirstOrDefault(item => !item.UsesReference)
            : ModelFor(profile);
        if (model is null) throw new InvalidOperationException("No installed reference-voice model is available. The saved profile is retained.");
        bool stoppedPreview = StopPreviewForVoiceChange();
        if (_session.Status.IsRunning)
        {
            if (SelectedModel.UsesReference != model.UsesReference)
                throw new InvalidOperationException("Stop voice before switching between built-in effects and a reference model.");
            if (model.UsesReference)
            {
                RequireGraphicsCardFor(model);
                await RunAsync("switch", $"Loading {profile.Name}…", token => _session.SwitchVirtualProfileAsync(model, profile, token));
            }
        }
        _selectedModelId = ModelId(model); _selectedProfileId = id.ToString();
        var profileSettings = profile.Effects ?? profile.Processing ?? new VoiceSettings(VoicePreset.Clean, 0, 0, false);
        _settings = profileSettings with { Muted = _settings.Muted };
        _session.SetSettings(EffectiveSettings()); SaveSelection();
        if (!stoppedPreview) _message = _session.Status.Message;
    }

    private static string[] DroppedClips(JsonElement args)
    {
        string[] files = args.GetProperty("files").Read<string[]>();
        if (files.Length == 0) throw new InvalidDataException("Windows didn't share where that file is. Choose Browse files instead.");
        return files.FirstOrDefault(path => !File.Exists(path) || !VoiceProfiles.ClipExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) is { } other
            ? throw new InvalidDataException($"Studio can't use {Path.GetFileName(other)}. Drop a file of one of these types: {string.Join(", ", VoiceProfiles.ClipExtensions.Select(type => type.TrimStart('.').ToUpperInvariant()))}.")
            : files;
    }

    private async Task LoadClipAsync(string path, string? displayName = null)
    {
        RequireIdle(); ClearClip();
        var waveform = await RunAsync("analysis", "Reading the audio track…", token => VoiceProfiles.ReadWaveformAsync(path, token));
        if (waveform.Duration < TimeSpan.FromSeconds(1)) throw new InvalidDataException("Choose a clip with at least one second of audio.");
        _source = path; _clipName = displayName ?? Path.GetFileNameWithoutExtension(path); _clipId = Guid.NewGuid().ToString("N");
        if (waveform.Duration.TotalMilliseconds > int.MaxValue) throw new InvalidDataException("Choose an audio track shorter than 24 days.");
        _waveform = waveform;
        _startMs = 0; _endMs = (int)Math.Min(15_000, waveform.Duration.TotalMilliseconds);
        _message = "Select 1–30 seconds of clean speech, audition it, then save the reference voice.";
    }

    private async Task RunAsync(string name, string message, Func<CancellationToken, Task> action)
    {
        await RunAsync(name, message, async token => { await action(token); return true; });
    }

    private async Task<T> RunAsync<T>(string name, string message, Func<CancellationToken, Task<T>> action)
    {
        RequireIdle();
        using var operation = new CancellationTokenSource();
        _operation = operation; _operationName = name; _message = message;
        try
        {
            SyncEngineBoard();
            T result = await action(operation.Token);
            if ((operation.IsCancellationRequested || _disposed) && result is IDisposable disposable)
            {
                disposable.Dispose();
                operation.Token.ThrowIfCancellationRequested();
            }
            // A completed profile/stream transaction is committed. A late cancel must not
            // leave the selected profile describing the retired worker after a hot switch.
            ObjectDisposedException.ThrowIf(_disposed, this);
            return result;
        }
        finally
        {
            if (ReferenceEquals(_operation, operation)) { _operation = null; _operationName = null; SyncEngineBoard(); }
        }
    }

    private void ReloadProfiles(Guid? select = null)
    {
        _availableProfiles = _profiles.LoadAll();
        if (select is { } id) _selectedProfileId = id.ToString();
        if (_selectedProfileId is not null && !_availableProfiles.Any(profile => profile.Id.ToString() == _selectedProfileId))
            _selectedProfileId = null;
    }

    private VoiceProfile FindProfile(Guid id) => _availableProfiles.FirstOrDefault(profile => profile.Id == id)
        ?? throw new InvalidDataException("That voice profile is no longer available. Refresh the library.");
    private VoiceProfile? SelectedProfile => _availableProfiles.FirstOrDefault(profile => profile.Id.ToString() == _selectedProfileId);
    private VoiceModelOption SelectedModel => FindModel(_selectedModelId);
    private VoiceModelOption FindModel(string id) => _models.FirstOrDefault(model => ModelId(model) == id)
        ?? throw new InvalidDataException("Choose an installed voice model.");
    private static string ModelId(VoiceModelOption model) => model.SelectionKey ?? "builtin";
    private static VoiceEndpoint? Pick(VoiceEndpoint[] endpoints, string? id) => endpoints.FirstOrDefault(item => item.Id == id)
        ?? endpoints.FirstOrDefault(item => item.IsDefault) ?? endpoints.FirstOrDefault();
    private VoiceSettings EffectiveSettings() => _settings;
    private void SaveSelection() => _profiles.SaveSelection(Guid.TryParse(_selectedProfileId, out Guid id) ? id : null,
        _selectedModelId == "builtin" ? null : _selectedModelId);

    private void RequireIdle()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_operation is not null) throw new InvalidOperationException("Finish or cancel the current voice operation first.");
    }
    internal bool BusyForUpdates => _operation is not null || _session.Status.IsRunning || _boardStop is not null || _engineBoard?.Status()?.Busy == true;
    private void RequireStopped()
    {
        RequireIdle();
        if (_session.Status.IsRunning) throw new InvalidOperationException("Stop voice processing before changing this setting.");
    }
    private void RequireClip()
    {
        if (_source is null || _waveform is null) throw new InvalidOperationException("Choose an audio or video clip first.");
    }
    private void ValidateRange(int start, int end, int maximum)
    {
        if (start < 0 || end <= start || end > (_waveform?.Duration.TotalMilliseconds ?? 0) || end - start < 1000 || end - start > maximum)
            throw new InvalidDataException(maximum == 30_000 ? "Choose between 1 and 30 seconds of speech to save a reference voice."
                : "Choose between 1 second and 5 minutes to audition or clean.");
    }
    // Preview and save must use the same choice, even when the trim changes or the user saves without playing.
    private async Task<(string Path, int OffsetMs)> PrepareSelectionAsync(bool isolateDialogue)
    {
        ResetPreview();
        if (_speakerClip is not null || !isolateDialogue) return (_source!, 0);
        if (_cleaned is null || _startMs < _cleanedStartMs || _endMs > _cleanedEndMs)
        {
            var cleaned = await RunAsync("cleanup", "Isolating dialogue on this PC.", token => VoiceMusicRemoval.RemoveAsync(
                _source!, TimeSpan.FromMilliseconds(_startMs), TimeSpan.FromMilliseconds(_endMs), token));
            _cleaned?.Dispose();
            _cleaned = cleaned;
            _cleanedStartMs = _startMs;
            _cleanedEndMs = _endMs;
        }
        return (_cleaned.Path, _cleanedStartMs);
    }

    private void ResetPreview()
    {
        _clipPreview?.Dispose();
        _clipPreview = null;
        _previewOffsetMs = 0;
    }

    private void ClearClip()
    {
        var preview = _clipPreview;
        var cleaned = _cleaned;
        var speakerClip = _speakerClip;
        // Detach/reset first so repeated cleanup remains safe even if a native device
        // or temporary-file cleanup reports an error.
        _clipPreview = null; _cleaned = _speakerClip = null;
        _source = null; _waveform = null; _clipName = _clipId = "";
        _startMs = _endMs = _cleanedStartMs = _cleanedEndMs = _previewOffsetMs = 0;
        try { preview?.Dispose(); }
        finally { cleaned?.Dispose(); speakerClip?.Dispose(); }
    }
    private static string ValidName(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 80 || name.Any(char.IsControl)) throw new InvalidDataException("Enter a voice name of 1–80 readable characters.");
        return name;
    }
    private static VoiceSettings ReadSettings(JsonElement args)
    {
        var settings = args.Read<VoiceSettings>();
        if (!settings.IsValid) throw new InvalidDataException("Choose voice effect values within the supported ranges.");
        return settings with { Effects = settings.Effects.Snapshot() };
    }

    private void UpdateMetadata(Guid id, string name, VoiceSettings? effects, VoiceSettings? processing = null)
    {
        _ = FindProfile(id);
        string directory = Path.Combine(_profiles.DirectoryPath, id.ToString("N"));
        string path = Path.Combine(directory, "profile.json");
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Voice metadata cannot redirect outside its profile.");
        byte[] original = File.ReadAllBytes(path);
        if (original.Length is <= 0 or > 4096) throw new InvalidDataException("Voice metadata is invalid.");
        var node = JsonNode.Parse(original) as JsonObject ?? throw new InvalidDataException("Voice metadata is invalid.");
        node["name"] = name;
        if (effects is not null) node["effects"] = JsonSerializer.SerializeToNode(effects, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (processing is not null) node["processing"] = JsonSerializer.SerializeToNode(processing, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        string temporary = Path.Combine(directory, ".edit-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(temporary, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            if (!SHA256.HashData(original).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))))
                throw new InvalidOperationException("This voice profile changed in another window. Refresh it before saving.");
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void SetVisible(bool visible) { if (!visible) { _clipPreview?.Pause(); _datasetPreview?.Pause(); } }
    public DesktopMedia? ReadMedia(string path) => null;
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EnableBoard(false); StopBoard();
        _engineBoard?.Dispose();
        _trainingStop?.Cancel();
        _speechIdleStop?.Cancel();
        StopSpeech();
        _engineSpeaker?.Dispose();
        if (!SpeechActive) UnloadSpeech();
        StopCommands();
        try { _operation?.Cancel(); }
        finally
        {
            try { ClearBoardClip(); ClearRecordings(); ClearClip(); }
            finally { _session.Dispose(); }
        }
    }
}
