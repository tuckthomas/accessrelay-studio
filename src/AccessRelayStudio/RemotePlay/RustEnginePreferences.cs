using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_engine_preferences_v1(ulong id, ulong generation, ulong lease,
        in byte data, nuint bytes, out long at);
}

internal sealed partial class RustEngineSession
{
    private readonly object _preferenceGate = new();
    private ulong _nextCapture, _feedbackLease;
    private long _preferenceChange;
    private byte[]? _savedPreferences;
    private Guid? _feedbackProfile;
    internal long PreferenceChange => Volatile.Read(ref _preferenceChange);
    // The profile survives a movement restage. Accept edits for the same run
    // between leases and deliver them to the replacement grading worker.
    internal bool HasFeedback { get { lock (_preferenceGate) return _feedbackProfile.HasValue; } }

    private ulong PrepareCapture(EngineVisionPlan plan, IVisionCaptureProfile? profile)
    {
        lock (_preferenceGate)
        {
            string run = plan.RunId == null ? Guid.NewGuid().ToString("N") : Guid.ParseExact(plan.RunId, "N").ToString("N");
            if (RunId != run)
            {
                RunId = run;
                _savedPreferences = null;
                Volatile.Write(ref _preferenceChange, 0);
            }
            _feedbackProfile = plan.Feedback ? profile?.Id : null;
            _feedbackLease = 0;
            return checked(++_nextCapture);
        }
    }

    private void ActivateFeedback(ulong id, ulong lease)
    {
        lock (_preferenceGate)
        {
            if (!_feedbackProfile.HasValue) return;
            _feedbackLease = lease;
            if (_savedPreferences != null) PublishPreferences(id, _savedPreferences);
        }
    }

    private void DetachFeedback()
    {
        lock (_preferenceGate) _feedbackLease = 0;
    }

    private void PublishPreferences(ulong id, byte[] payload)
    {
        ThrowIfFailed(ar_engine_preferences_v1(id, _generation, _feedbackLease, in payload[0], (nuint)payload.Length,
            out long at), nameof(ar_engine_preferences_v1));
        Volatile.Write(ref _preferenceChange, at);
    }

    internal void UpdatePreferences(Guid profile, VisionSettings settings)
    {
        settings.Validate();
        if (settings.PluginAssistance is not { ValueKind: JsonValueKind.Object } preferences)
            throw new InvalidOperationException("The current profile has no live feedback configuration.");
        lock (_preferenceGate)
        {
            if (_feedbackProfile != profile) throw new InvalidOperationException("The feedback profile has changed.");
            var payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                runId = RunId, profileId = profile, actionKey = _settings.Action.ConfigurationKey ?? "",
                pluginAssistance = preferences
            });
            if (payload.Length > 512 * 1024) throw new InvalidDataException("Feedback settings exceed the native limit.");
            _savedPreferences = payload;
            if (_feedbackLease != 0) PublishPreferences(Id, payload);
        }
    }
}
