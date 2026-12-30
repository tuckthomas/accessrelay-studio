using System.Text.Json;
using AccessRelayStudio.Audio;

namespace AccessRelayStudio.Desktop;

/// <summary>Trains a saved voice in the background. It takes minutes, so the rest of the Voice page stays usable.</summary>
internal sealed partial class DesktopVoiceService
{
    // In Studio's test voice, most of the likeness was there after 10 rounds.
    private const int StandardRounds = 20, LongRounds = 60;
    private readonly VoiceTraining _trainer = new(DesktopEnvironment.DataDirectory("VoiceTraining"));
    private readonly Action _changed;
    private TrainingGpu? _trainingGpu;
    private TrainingJob? _training;
    private CancellationTokenSource? _trainingStop;

    private sealed class TrainingJob(Guid profile, string name)
    {
        internal readonly Guid Profile = profile;
        internal readonly string Name = name;
        internal volatile string Stage = "start";
        internal volatile int Percent;
        internal string? Error;
        internal bool Running = true, Stopping;
    }

    internal bool TrainingActive => _training?.Running == true;
    private bool IsTraining(Guid id) => TrainingActive && _training!.Profile == id;

    private static object BuildRemoteProviderView(AccessRelayStudio.Core.IAiProviderPlugin plugin, AccessRelayStudio.Core.IAiProviderVoiceOffload offload)
    {
        var st = offload.GetVoiceOffloadStatus();
        return new { id = plugin.Id, name = plugin.Name, ready = st.Ready, statusMessage = st.StatusMessage };
    }

    private object TrainingState() => new
    {
        installed = _trainer.IsInstalled, minimumMs = VoiceTraining.MinimumMs, goalMs = RecommendedTrainingMs, gpu = _trainingGpu,
        remoteProvider = ActiveVoiceProvider(training: true) is { } rp ? BuildRemoteProviderView(rp.Plugin, rp.Offload) : null
    };

    private object? TrainingStatus() => _training is { } job
        ? new { profileId = job.Profile, job.Name, job.Stage, job.Percent, job.Running, job.Stopping, job.Error } : null;

    private VoiceModelOption[] InstalledModels() => _trainer.IsInstalled
        ? [.. VoiceModelOption.Installed(), VoiceModelOption.Trained(_trainer)] : VoiceModelOption.Installed();

    private static bool Fits(VoiceModelOption model, VoiceProfile profile) =>
        model.UsesReference ? model.Source(profile) is not null : profile.Effects is not null;

    /// <summary>A trained voice uses its own model. Other voices keep the chosen model, or use the first that fits.</summary>
    private VoiceModelOption? ModelFor(VoiceProfile profile)
    {
        var fitting = _models.Where(model => model.UsesReference && Fits(model, profile)).ToArray();
        return fitting.FirstOrDefault(model => model.Trainer is not null)
            ?? fitting.FirstOrDefault(model => ModelId(model) == _selectedModelId) ?? fitting.FirstOrDefault();
    }

    private void RequireGraphicsCardFor(VoiceModelOption model)
    {
        if (model.UsesReference && TrainingActive)
            throw new InvalidOperationException("Training is using the graphics card. Wait for it to finish or stop it, or use built-in effects.");
    }

    private async Task<object?> TrainingAsync(string action, JsonElement args)
    {
        switch (action)
        {
            case "trainPrepare": _trainingGpu = await VoiceTraining.ReadGpuAsync(CancellationToken.None); return null;
            case "trainStart":
                if (ActiveVoiceProvider(training: true) is { } rp)
                {
                    RequireStopped();
                    if (TrainingActive) throw new InvalidOperationException("Another voice is training. Wait for it to finish or stop it.");
                    var remoteProfile = FindProfile(args.Id());
                    if (remoteProfile.Training.TotalMilliseconds < VoiceTraining.MinimumMs)
                        throw new InvalidOperationException("Training needs at least one minute of clean speech. Build this voice from more recordings first.");
                    var remoteStatus = rp.Offload.GetVoiceOffloadStatus();
                    if (!remoteStatus.Ready) throw new InvalidOperationException(remoteStatus.StatusMessage);
                    string scriptPath = Path.Combine(AppContext.BaseDirectory, "VoiceTraining", "studio_voice.py");
                    if (!File.Exists(scriptPath))
                        throw new InvalidOperationException("Studio's voice training script (studio_voice.py) is missing from the installation.");
                    RunTrainingCore(new(remoteProfile.Id, remoteProfile.Name), args.Flag("longer") ? LongRounds : StandardRounds,
                        (id, rounds, progress, token) => _profiles.TrainWithAsync(id,
                            (audio, output, epochs, onProg, ct) => rp.Offload.TrainVoiceAsync(
                                new(audio, scriptPath, output, epochs),
                                step => onProg(new(step.Stage, step.Percent)), ct),
                            rounds, progress, token));
                    return null;
                }
                if (!_trainer.IsInstalled) throw new InvalidOperationException("Get RVC voice training in Marketplace first.");
                RequireStopped();
                if (TrainingActive) throw new InvalidOperationException("Another voice is training. Wait for it to finish or stop it.");
                var profile = FindProfile(args.Id());
                if (profile.Training.TotalMilliseconds < VoiceTraining.MinimumMs)
                    throw new InvalidOperationException("Training needs at least one minute of clean speech. Build this voice from more recordings first.");
                _trainingGpu = await VoiceTraining.ReadGpuAsync(CancellationToken.None);
                if (!_trainingGpu.Supported) throw new InvalidOperationException(_trainingGpu.Reason);
                // Reading the graphics card took a moment, so look again.
                RequireStopped();
                if (TrainingActive) throw new InvalidOperationException("Another voice is training. Wait for it to finish or stop it.");
                RunTraining(new(profile.Id, profile.Name), args.Flag("longer") ? LongRounds : StandardRounds);
                return null;
            case "trainCancel":
                if (_training is { Running: true } job) job.Stopping = true;
                _trainingStop?.Cancel(); return null;
            case "trainDismiss": if (!TrainingActive) _training = null; return null;
            default: throw new InvalidOperationException("This voice command is not supported.");
        }
    }

    private void RunTraining(TrainingJob job, int rounds) =>
        RunTrainingCore(job, rounds, (id, epochs, progress, token) => _profiles.TrainAsync(id, _trainer, epochs, progress, token));

    private async void RunTrainingCore(TrainingJob job, int rounds,
        Func<Guid, int, Action<TrainingProgress>, CancellationToken, Task> execute)
    {
        using var stop = new CancellationTokenSource();
        _training = job; _trainingStop = stop;
        try
        {
            await Task.Run(async () =>
            {
                void Progress(TrainingProgress step) { job.Percent = step.Percent; job.Stage = step.Stage; }
                await execute(job.Profile, rounds, Progress, stop.Token).ConfigureAwait(false);
            }, stop.Token);
            job.Stage = "done";
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { _training = null; }
        catch (Exception error) { job.Error = error.Message; }
        finally { job.Running = false; _trainingStop = null; }
        if (_disposed) return;
        try
        {
            ModelsChanged(); ReloadProfiles();
            // Start using the new model, unless the person moved on to another voice.
            if (job.Stage == "done" && _selectedProfileId == job.Profile.ToString() && _operation is null && !_session.Status.IsRunning
                && SelectedProfile is { } trained && ModelFor(trained) is { } model)
            {
                _selectedModelId = ModelId(model); SaveSelection();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _message = error.Message; }
        _changed();
    }
}
