using System.IO;

namespace AccessRelayStudio.Core;

// Contract 28. Installed actions and profile-scoped settings.
public interface IProfiledAutopilot
{
    void SelectControllerProfile(Guid profileId);
}

// Contract 40. Setup and background persistence for a verified native policy.
// The buffer belongs to Studio and expires when the call returns.
public interface INativePolicySession
{
    System.Text.Json.JsonElement ExportNativeSettings();
    void AcceptPolicyEvent(ulong owner, long captureTicks, ReadOnlySpan<byte> record);
}

// Sessions declare a finite set of installed actions. Only Studio resolves source and timings.
// Synthetic input is visible to Lua alone and never passes through to the controller.
public sealed record AutopilotActionSpec(string Key, string PluginId, string ActionId,
    IReadOnlyDictionary<string, double> Parameters, string? HoldTiming = null);
public sealed record AutopilotActionRequest(long Sequence, string Key, int Direction);
public enum AutopilotActionOutcome { Completed, Cancelled, Unavailable, Failed }
public sealed record AutopilotActionResult(long Sequence, AutopilotActionOutcome Outcome, long Ticks);

public interface IAutopilotActionSession
{
    IEnumerable<AutopilotActionSpec> RequestedActions { get; }
    void SetAvailableActions(IReadOnlySet<string> keys);
    void ActionFinished(AutopilotActionResult result);
    // Read on the HUD worker immediately after OCR, without waiting for another pose.
    string? AbortReason { get; }
    bool CancelPendingAction { get; }
}

internal sealed class AutopilotActions
{
    private sealed record Prepared(LuaControllerProgram Program, int HoldMs);
    private readonly Dictionary<string, Prepared> _actions = new();
    private Prepared? _active;
    private AutopilotActionRequest? _request;
    private long _started, _lastSequence;
    internal volatile AutopilotActionResult? Result;
    internal ControllerState Output { get; private set; }
    internal bool Running => _active != null;

    // Compiling Lua and consulting plugins must stay outside the controller polling lock.
    internal static AutopilotActions? Prepare(IVisionAutopilotSession owner, StudioProfile profile,
        IReadOnlyList<IVisionGamePlugin> plugins)
    {
        if (owner is not IAutopilotActionSession session) return null;
        var bank = new AutopilotActions();
        foreach (var spec in session.RequestedActions)
        {
            var plugin = plugins.FirstOrDefault(p => p.Id == spec.PluginId);
            if (plugin?.ControllerActions.FirstOrDefault(a => a.Id == spec.ActionId &&
                a.Kind == PluginControllerActionKind.LuaScript)?.Script is not { } installed) continue;
            var saved = profile.LuaScripts.GetValueOrDefault(installed.Id);
            var tuning = installed.Tuning;
            foreach (var (key, value) in tuning)
                tuning = tuning.SetItem(key, saved?.Tuning.GetValueOrDefault(key, value) ?? value);
            if (spec.Parameters.Keys.Any(key => !tuning.ContainsKey(key))) continue;
            tuning = tuning.SetItems(spec.Parameters);
            int hold = spec.HoldTiming is { } timing ? (int)Math.Clamp(tuning.GetValueOrDefault(timing), 0, 1000) : 0;
            try
            {
                bank._actions[spec.Key] = new(new LuaControllerProgram(installed with { Tuning = tuning }), hold);
            }
            catch (InvalidDataException) { /* A malformed optional action stays unavailable. */ }
        }
        session.SetAvailableActions(bank._actions.Keys.ToHashSet());
        return bank;
    }

    internal void Cancel(long now)
    {
        if (_active != null) Finish(AutopilotActionOutcome.Cancelled, now);
    }

    private void Finish(AutopilotActionOutcome outcome, long now)
    {
        _active?.Program.Reset();
        _active = null;
        Output = default;
        Result = new(_lastSequence, outcome, now);
    }

    internal void Poll(AutopilotActionRequest request, long now, long frequency)
    {
        if (_active != null && request != _request)
        {
            Cancel(now);
            return;
        }
        if (_active == null)
        {
            if (request.Sequence <= _lastSequence) return;
            _lastSequence = request.Sequence;
            if (!_actions.TryGetValue(request.Key, out _active) || request.Direction is < -1 or > 1)
            {
                Finish(AutopilotActionOutcome.Unavailable, now);
                return;
            }
            _started = now;
            _request = request;
            _active.Program.Start(ControlId.A, 0);
        }
        long elapsed = (now - _started) * 1000 / frequency;
        if (elapsed >= 1500)
        {
            Finish(AutopilotActionOutcome.Failed, now);
            return;
        }
        var input = default(ControllerState) with
        {
            LeftX = (short)(request.Direction * short.MaxValue),
            Buttons = elapsed < _active.HoldMs ? (ushort)ControlId.A : (ushort)0
        };
        Output = _active.Program.Tick(input, default, default, elapsed, out var error);
        if (!_active.Program.IsRunning)
            Finish(error == null ? AutopilotActionOutcome.Completed : AutopilotActionOutcome.Failed, now);
    }
}
