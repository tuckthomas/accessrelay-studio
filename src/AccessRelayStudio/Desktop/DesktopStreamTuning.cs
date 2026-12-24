using AccessRelayStudio.Application;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Desktop;

/// <summary>Offers the player's own video settings and recent measurements to the reviewed assistant workflow.</summary>
internal sealed partial class DesktopVisionService
{
    internal const string StreamTuningId = "xboxStreaming";
    private const int KeptStreams = 6;
    private readonly List<XboxStreamSummary> _recentStreams = []; // Newest first, until Studio closes.

    private void RememberStream(XboxRemoteConnection connection)
    {
        if (connection.Measurements.Summary(live: false) is not { } summary) return;
        _recentStreams.Insert(0, summary);
        if (_recentStreams.Count > KeptStreams) _recentStreams.RemoveAt(KeptStreams);
    }

    // The open player keeps its own copy of these settings and could write it back.
    private string? StreamTuningLock => _disposed ? "Studio is closing."
        : _xbox is not null || _xboxPlayer is not null ? "Finish your game and close the Xbox player before changing streaming settings."
        : AssistantBusy ? "Wait for the current Capture or Xbox operation to finish." : null;

    internal TunableGroup ReadStreamTuning()
    {
        var saved = _selection.LoadVideo();
        var defaults = new XboxVideoPreferences();
        var sessions = _recentStreams.ToList();
        if (_xbox?.Measurements.Summary(live: true) is { } live) sessions.Insert(0, live);
        return new(StreamTuningId, "Xbox streaming", "Takes effect the next time you connect to the Xbox.", StreamTuningLock,
            XboxVideoChoice.All.Select(choice => new TunableSetting(choice.Id, choice.Title, choice.Hint, choice.Selected(saved).Value,
                choice.Selected(defaults).Value, choice.Options.Select(option => new SettingChoice(option.Value, option.Label)).ToArray())).ToArray(),
            new
            {
                sessions = sessions.Select(session => new
                {
                    session.StartedAtUtc, session.Live, session.MeasuredSeconds,
                    settings = XboxVideoChoice.All.ToDictionary(choice => choice.Id, choice => choice.Selected(session.Video).Value),
                    session.Fps, session.LongestGapMs, session.RttMs, session.JitterMs, session.DecodeMs,
                    session.Packets, session.LostPackets, session.LatePackets, session.RepairedPackets, session.DisplayOverruns
                })
            });
    }

    /// <summary>Runs on the window's thread, so a player cannot open between the checks and the save.</summary>
    internal void ApplyStreamTuning(IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> values)
    {
        if (StreamTuningLock is { } reason) throw new AssistantException("settingsLocked", reason);
        var saved = _selection.LoadVideo();
        if (!XboxVideoChoice.Matches(saved, expected))
            throw new AssistantException("staleContext", "These settings changed after the suggestion was made. Ask for a new one.");
        var next = XboxVideoChoice.With(saved, values) ?? throw new AssistantException("invalidValue", "A streaming setting is unavailable.");
        if (!_selection.SaveVideo(next)) throw new AssistantException("saveFailed", "Studio could not save the streaming settings. Nothing changed.");
    }
}
