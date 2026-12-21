using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
    private readonly DesktopControllerService? _luaController;
    private ControlId _luaControl = ControlId.LargeRight;
    private string? _luaTrialContext;
    private bool _luaFeedbackSaved;
    private string _luaAdjustment = "";
    private readonly Dictionary<string, List<string>> _luaConfirmations = [];
    private bool _luaHistoryLoaded;
    private StudioProfile? _luaChoicesProfile;
    private IReplayPractice? _choicePolicy;
    private IReplayPractice Practice => _plugin?.ReplayPractice
        ?? throw new InvalidOperationException("The active add-on does not provide replay practice.");
    private sealed record LuaChoice(string Control, string Name, string ScriptName);
    private LuaChoice[] _luaChoices = [];

    private LuaChoice[] LuaChoices()
    {
        var profile = _activeProfile();
        if (_plugin?.ReplayPractice is not { } policy) return [];
        if (!ReferenceEquals(profile, _luaChoicesProfile) || !ReferenceEquals(policy, _choicePolicy))
        {
            _choicePolicy = policy;
            _luaChoicesProfile = profile;
            _luaChoices = profile.Bindings.Where(pair => pair.Value.Enabled && pair.Value.Script == ScriptKind.Lua
                && pair.Value.LuaScriptId is { } id && profile.LuaScripts.TryGetValue(id, out var script)
                && policy.Accepts(script))
                .Select(pair => new LuaChoice(pair.Key.ToString(), pair.Key switch {
                    ControlId.LargeRight => "P4 · lower right paddle", ControlId.SmallRight => "P2 · upper right paddle",
                    ControlId.LargeLeft => "P3 · lower left paddle", ControlId.SmallLeft => "P1 · upper left paddle",
                    _ => pair.Key.ToString() }, profile.LuaScripts[pair.Value.LuaScriptId!.Value].Name)).ToArray();
        }
        return _luaChoices;
    }

    private LuaControllerScript SelectedLua()
    {
        if (_plugin?.ReplayPractice is null || _luaController is null || !LuaChoices().Any(c => c.Control == _luaControl.ToString()))
            throw new InvalidOperationException("Assign a recorded replay to a button or paddle first.");
        var profile = _activeProfile();
        return profile.LuaScripts[profile.GetBinding(_luaControl).LuaScriptId!.Value];
    }

    private string LuaContext()
    {
        var profile = _activeProfile(); var script = SelectedLua(); var capture = _session?.Status;
        var value = $"{_plugin?.Id}|{_profile?.ConfigurationFingerprint}|{_selectedSourceId}|{capture?.CaptureWidth}|{capture?.CaptureHeight}|{ReplayIdentity.ConfigurationKey(profile.Id, _luaControl, script)}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private object LuaCalibrationSnapshot()
    {
        var choices = LuaChoices();
        if (_luaController is null || _plugin?.ReplayPractice is null || choices.Length == 0) return new { available = false };
        if (!choices.Any(c => c.Control == _luaControl.ToString())) _luaControl = Enum.Parse<ControlId>(choices[0].Control);
        var script = SelectedLua(); var training = Practice.Describe(script);
        var runtime = _runtime();
        if ((runtime?.LuaCalibrationArmed == true || runtime?.LuaCalibrationPickupActive == true) && (_session?.Status is not { Running: true, SourceStale: false, CaptureFailed: false }
            || _luaTrialContext != LuaContext())) runtime.PauseLuaCalibrationTrial();
        LoadLuaHistory();
        int required = Math.Clamp(Practice.RequiredConfirmations, 1, 64);
        int count = _luaConfirmations.TryGetValue(LuaContext(), out var receipts) ? Math.Min(required, receipts.Count) : 0;
        return new { available = true, controls = choices, selectedControl = _luaControl.ToString(), scriptName = script.Name,
            holdMs = training.HoldMs, tempoMs = training.TempoMs, armed = runtime?.LuaCalibrationArmed == true,
            pickupActive = runtime?.LuaCalibrationPickupActive == true,
            message = runtime?.LuaCalibrationMessage ?? "Controller unavailable.", lastAction = runtime?.LastLuaCalibrationAction,
            feedbackSaved = _luaFeedbackSaved, excellentCount = count, confirmed = count >= required, lastAdjustment = _luaAdjustment };
    }

    private object? InvokeLuaCalibration(string action, JsonElement args)
    {
        var runtime = _runtime() ?? throw new InvalidOperationException("Controller monitoring is unavailable.");
        if (action == "luaCalibrationPause") { runtime.PauseLuaCalibrationTrial(); return LuaCalibrationSnapshot(); }
        if (AssistantBusy) throw new InvalidOperationException("Wait for the current Live action to finish.");
        if (action == "luaCalibrationSelect")
        {
            runtime.PauseLuaCalibrationTrial();
            if (!Enum.TryParse<ControlId>(args.Text("control"), true, out var control) || !LuaChoices().Any(c => c.Control == control.ToString()))
                throw new InvalidOperationException("Choose a mapped replay.");
            _luaControl = control; _luaTrialContext = null; _luaFeedbackSaved = true; _luaAdjustment = "";
            return LuaCalibrationSnapshot();
        }
        if (action is "luaCalibrationTrial" or "luaCalibrationPickup")
        {
            if (_session?.Status is not { Running: true, SourceStale: false, CaptureFailed: false, CaptureWidth: > 0, CaptureHeight: > 0 }
                || _session.IsRecordingTraining)
                throw new InvalidOperationException("Start a fresh gameplay preview before a Lua practice trial.");
            var practice = Practice;
            var script = SelectedLua(); _luaTrialContext = LuaContext();
            if (action == "luaCalibrationPickup")
            {
                var input = practice.Preparation ?? throw new InvalidOperationException("No preparation input is configured.");
                runtime.SchedulePracticeInput(input, practice.DelayMs);
                _luaFeedbackSaved = true; return LuaCalibrationSnapshot();
            }
            runtime.StartLuaCalibrationTrial(_luaControl, args.Flag("automatic"),
                ReplayIdentity.ConfigurationKey(_activeProfile().Id, _luaControl, script), practice.DelayMs);
            _luaFeedbackSaved = false; _luaAdjustment = "";
            return LuaCalibrationSnapshot();
        }
        if (action != "luaCalibrationFeedback") throw new InvalidOperationException("Unknown Lua calibration command.");
        var receipt = runtime.LastLuaCalibrationAction ?? throw new InvalidOperationException("Complete the full paddle-script trial first.");
        if (runtime.LuaCalibrationArmed || _luaFeedbackSaved || _luaTrialContext != LuaContext()
            || args.GetProperty("receiptId").GetInt64() != receipt.Id || args.Text("runId") != receipt.RunId || args.Text("key") != receipt.Key)
            throw new InvalidOperationException("This result is stale or already saved. Run a new paddle-script trial.");
        var profile = _activeProfile(); var original = SelectedLua();
        if (receipt.Key != ReplayIdentity.ConfigurationKey(profile.Id, _luaControl, original))
            throw new InvalidOperationException("The script changed after this trial. Run another trial before saving.");
        var adjustment = Practice.Adjust(original, args.GetProperty("feedback"));
        ReplayIdentity.ValidateAdjustment(original, adjustment.Script);
        string context = _luaTrialContext;
        _luaController!.SaveCalibratedLua(profile.Id, _luaControl, receipt.Key, adjustment.Script);
        _luaFeedbackSaved = true;
        LoadLuaHistory();
        if (!_luaConfirmations.TryGetValue(context, out var confirmations)) _luaConfirmations[context] = confirmations = [];
        if (adjustment.Confirmed)
        {
            string identity = receipt.RunId + ":" + receipt.Id;
            if (!confirmations.Contains(identity) && confirmations.Count < 64) confirmations.Add(identity);
        }
        else confirmations.Clear();
        _luaAdjustment = adjustment.Message;
        try { SaveLuaHistory(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _luaAdjustment += " Script timing was saved, but confirmation history could not be written."; }
        return LuaCalibrationSnapshot();
    }

    private string LuaHistoryPath => Path.Combine(DesktopEnvironment.DataDirectory("Vision") ?? Path.Combine(AppContext.BaseDirectory, "Vision"), "lua-calibration-results.json");
    private void LoadLuaHistory()
    {
        if (_luaHistoryLoaded) return; _luaHistoryLoaded = true;
        if (!File.Exists(LuaHistoryPath)) return;
        try { foreach (var pair in JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(LuaHistoryPath)) ?? [])
                if (pair.Key.Length == 64 && pair.Value is not null) _luaConfirmations[pair.Key] = pair.Value.Where(v => !string.IsNullOrEmpty(v)).Distinct().Take(64).ToList(); }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        { /* Unreadable history cannot establish a confirmed result. */ }
    }
    private void SaveLuaHistory()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LuaHistoryPath)!);
        string temporary = LuaHistoryPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_luaConfirmations.TakeLast(64).ToDictionary(p => p.Key, p => p.Value)));
        File.Move(temporary, LuaHistoryPath, true);
    }
}
