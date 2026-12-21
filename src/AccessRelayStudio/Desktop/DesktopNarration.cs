using System.Text.Json;
using AccessRelayStudio.Audio;

namespace AccessRelayStudio.Desktop;

/// <summary>Workspace settings are separate from the microphone profile and
/// from Windows Narrator. A session is only allocated for an enabled mode.</summary>
internal sealed class DesktopNarration : IAsyncDisposable
{
    private readonly NarrationStore _store = new(DesktopEnvironment.DataDirectory("Preferences") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Preferences"));
    private readonly string _pack = Path.Combine(AppContext.BaseDirectory, "Narration");
    private NarrationSession? _session;
    private NarrationVoices? _voices;
    private NarrationSettings _settings;
    private Task _retiring = Task.CompletedTask;

    internal DesktopNarration()
    {
        _settings = _store.Load();
        if (_settings.Mode != NarrationMode.Off) Apply(_settings);
    }

    private NarrationVoices Voices => _voices ??= new(
        new VoiceProfiles(DesktopEnvironment.DataDirectory("VoiceProfiles")), _pack);

    internal object Snapshot() => new { settings = _settings, status = _session?.Status };
    internal NarrationStatus? Status => _session?.Status;

    private void Apply(NarrationSettings settings, bool resume = false)
    {
        _settings = settings;
        if (settings.Mode == NarrationMode.Off)
        {
            if (_session != null) _retiring = Task.WhenAll(_retiring, _session.DisposeAsync().AsTask());
            _session = null;
            return;
        }
        if (_session == null)
        {
            var previous = _retiring;
            var voices = Voices;
            _session = new(async (options, stop) =>
            {
                await previous.WaitAsync(stop).ConfigureAwait(false);
                return await voices.OpenAsync(options, stop).ConfigureAwait(false);
            }, (volume, stop) => new NarrationSpeaker(volume, stop), NarrationVoices.NarratorRunning);
        }
        _session.Configure(settings, resume);
    }

    internal void Announce(string message) => _session?.Say(NarrationCue.Status, message);
    internal void Focus(string label) => _session?.Say(NarrationCue.Focus, label);
    internal void Interrupt(bool pause = false) => _session?.Interrupt(pause);
    internal void ProfileRemoved(Guid id)
    {
        if (_settings.ProfileId != id) return;
        Interrupt(pause: true);
        var settings = _settings with { Voice = "windows" };
        Apply(settings);
        _store.Save(settings);
    }

    internal async Task<object?> CommandAsync(string action, JsonElement args, bool presenting)
    {
        switch (action)
        {
            case "choices":
                var voices = Voices;
                return await Task.Run(voices.Choices);
            case "configure":
                var settings = args.Read<NarrationSettings>();
                settings.Validate();
                if (settings.Mode != NarrationMode.Off && settings.Neural && (!NeuralNarrationVoice.IsInstalled(_pack)
                    || (settings.ProfileId.HasValue && !NeuralNarrationVoice.HasProfiles(_pack))))
                {
                    if (_settings.Mode != NarrationMode.Off)
                        throw new InvalidDataException("Install the English voice pack or choose a Windows voice.");
                    settings = settings with { Voice = "windows" };
                }
                _store.Save(settings);
                Apply(settings);
                return Snapshot();
            case "preview":
                if (presenting) _session?.Say(NarrationCue.Preview, "Welcome to Access Relay Studio. This is your narration voice.");
                return null;
            case "pause":
                Interrupt(pause: true);
                return null;
            case "resume":
                Apply(_settings, resume: true);
                return null;
            case "interrupt":
                Interrupt();
                return null;
            case "speak":
                if (!presenting || _session == null) return null;
                var message = args.Text("text");
                if (message.Length > 240) return null;
                if (args.Text("kind") == "focus") _session.Say(NarrationCue.Focus, message);
                else if (args.Text("kind") == "status") Announce(message);
                return null;
            default: throw new InvalidDataException("Unknown narration command.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_session != null) await _session.DisposeAsync();
        await _retiring;
    }
}
