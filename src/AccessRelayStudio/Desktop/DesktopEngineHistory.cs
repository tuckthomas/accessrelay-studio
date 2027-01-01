using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
    private RustEngineSession? _nativeVision;
    private (string Run, ulong Token, object Entry)? _nativeLastEntry;

    private bool LiveFeedback => _session?.Status.Running == true &&
        (_feedbackOcr != null || _nativeVision?.HasFeedback == true);

    private void NotifyFeedbackChanged()
    {
        if (_nativeVision is { HasFeedback: true } owner)
        {
            try { owner.UpdatePreferences(_settingsProfile, _settings); }
            catch { owner.RevokeNow(); throw; }
        }
        else _feedbackOcr?.FeedbackTuningChanged(_settings);
    }

    // Called by the persistence worker. Neither the output owner nor a model worker
    // waits for JSON, disk access, notification delivery or the history database.
    private void AcceptEngineHistory(EngineHistory record)
    {
        var h = record.Header;
        var body = record.Body;
        lock (_ocrGate)
        {
            if (_nativeVision is not { } owner || owner.RunId != record.RunId ||
                record.Profile != _settingsProfile || _profile is not { } profile || profile.Id != record.Profile)
                throw new InvalidDataException("Feedback profile expired.");
            if (h.Kind == 2)
            {
                var current = owner.Read(0, [], out _);
                if (current.Armed && current.Epoch == h.Epoch && current.Token == 0)
                    QueueEnvironmentUpdate(new(body.GetProperty("control").GetString()!,
                        body.GetProperty("option").GetString()!), owner, h.Epoch);
                return;
            }
            if (h.Kind != 1) return;

            string? outcome = h.Flags.HasFlag(HistoryDisposition.Rejected) ? "rejected" : null;
            string message = body.GetProperty("message").GetString() ?? "";
            if (record.Update && h.Captured <= owner.PreferenceChange)
            {
                outcome = "preferencesChanged";
                message = "Feedback settings changed. The older grade was saved without changing your preferences.";
            }
            else if (record.Update)
            {
                if (h.Flags.HasFlag(HistoryDisposition.Timing)) _sessionCorrection = h.Timing;
                if (h.Flags.HasFlag(HistoryDisposition.Tempo)) _sessionTempoCorrection = h.Tempo;
                outcome = "sessionOnly";
                if (record.Persist)
                {
                    try
                    {
                        var changed = _settings;
                        if (h.Flags.HasFlag(HistoryDisposition.Timing)) changed = changed.WithFeedbackCorrection(record.Key, h.Timing);
                        if (h.Flags.HasFlag(HistoryDisposition.Tempo)) changed = changed.WithFeedbackTempoCorrection(record.Key, h.Tempo);
                        if (body.TryGetProperty("settings", out var combined) && combined.ValueKind == JsonValueKind.Object)
                            _settings = _settingsStore.SaveFeedback(profile, changed, combined);
                        else
                        {
                            _settingsStore.Save(profile.Id, changed);
                            _settings = changed;
                        }
                        outcome = "persisted";
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                    {
                        outcome = "saveFailed";
                        message += " Applied for this session. Saving the correction failed. " + e.Message;
                    }
                }
                _version++;
                _notice = message;
            }
            object entry = body.GetProperty("entry").Clone();
            if (record.Review && _nativeLastEntry is { } old && old.Run == record.RunId && old.Token == h.Token &&
                _ocrHistory.LastIndexOf(old.Entry) is >= 0 and var index)
                _ocrHistory[index] = entry;
            else _ocrHistory.Add(entry);
            if (_ocrHistory.Count > 100) _ocrHistory.RemoveAt(0);
            if (record.Review || body.GetProperty("completed").GetBoolean()) _nativeLastEntry = (record.RunId, h.Token, entry);
            Volatile.Write(ref _lastOcrFeedback, entry);
            var offered = History != null && _plugin is IHistoryPlugin provider
                ? History.Feedback(_plugin.Id, provider.History, entry, record.Review, record.RunId, checked((long)h.Token),
                    body.GetProperty("actualStart").GetInt64(), outcome)
                : HistoryOffer.Unavailable;
            if (offered != HistoryOffer.Queued || History?.CompareOnly == true) QueueFeedback(entry);
            if (record.Review) ShowReview(message);
            else if (body.TryGetProperty("notice", out var notice) && notice.ValueKind == JsonValueKind.String &&
                notice.GetString() is { Length: > 0 } result) ShowResult(result);
        }
    }
}
