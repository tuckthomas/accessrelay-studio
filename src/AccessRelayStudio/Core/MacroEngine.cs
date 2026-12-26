namespace AccessRelayStudio.Core;

public readonly record struct MacroStatus(
    ScriptKind Script, ControlId? Control, bool LateMiss, int PhaseIndex,
    int ElapsedMs, int TotalMs, StickPhase? Phase, string? RecordingName = null, string? Error = null)
{
    public bool IsActive => Control.HasValue;
}

public sealed record LuaCompletionReceipt(long Id, string RunId, ControlId Control, Guid ScriptId,
    string SourceSha256, long StartedAtMs, long CompletedAtMs);

public sealed class MacroEngine
{
    private sealed record Plan(IReadOnlyList<StickPhase> Phases, int TotalMs, MacroRecording? Recording = null);
    private sealed record Run(ControlId Control, ScriptKind Script, bool LateMiss, Plan Plan, long StartedAtMs);

    private readonly object _sync = new();
    private StudioProfile _profile = StudioProfile.CreateDefault();
    private Dictionary<ScriptKind, (Plan Primary, Plan? Alternate)> _plans = [];
    private Dictionary<Guid, Plan> _recordingPlans = [];
    private Dictionary<Guid, LuaControllerProgram> _luaPrograms = [];
    private Dictionary<Guid, string> _luaSourceHashes = [];
    private LuaControllerProgram? _lua;
    private ControlId? _luaControl;
    private Guid? _luaScriptId;
    private long _luaStarted;
    private long _completionId;
    private LuaCompletionReceipt? _lastLuaCompletion;
    public string RunId { get; } = Guid.NewGuid().ToString("N");
    public LuaCompletionReceipt? LastLuaCompletion { get { lock (_sync) return _lastLuaCompletion; } }
    private Run? _active;
    private MacroStatus _status;
    private uint _consume;
    private uint _previous;
    private bool _hasSample;
    private bool _acceptInitialPaddleEdges;
    private bool _enabled;
    private bool? _enabledOverride;
    private bool _nextAlternate;
    private bool _externalRun;
    internal event Action<Guid>? SoundRequested;
    private long _shotReviewRequests;

    /// <summary>How many times a script has asked to re-examine the last shot. The feedback reader watches for a change.</summary>
    internal long ShotReviewRequests => Interlocked.Read(ref _shotReviewRequests);

    internal (string PluginId, string ActionId)? ActivePluginTrigger { get { lock (_sync) return _lua?.ActivePluginTrigger; } }
    internal ControlId? ActiveLuaControl { get { lock (_sync) return _luaControl; } }

    internal void CancelExternal()
    {
        lock (_sync)
        {
            if (_externalRun) CancelRunning();
        }
    }

    private void CancelRunning()
    {
        _lua?.Cancel(); _lua = null; _luaControl = null; _luaScriptId = null;
        _lastLuaCompletion = null; _active = null; _status = default; _externalRun = false;
    }

    internal void CancelLua(ControlId control)
    {
        lock (_sync)
        {
            if (_luaControl != control) return;
            _lua?.Cancel(); _lua = null; _luaControl = null; _luaScriptId = null;
            _lastLuaCompletion = null; _status = default; _externalRun = false;
        }
    }

    public MacroStatus Status
    {
        get { lock (_sync) return _status; }
    }

    internal bool ScriptsEnabled
    {
        get { lock (_sync) return _enabled; }
    }

    public void Apply(StudioProfile profile)
    {
        profile.Validate();
        Plan Decode(ScriptKind kind, bool alternate)
        {
            var phases = Trajectory.Build(profile, kind, alternate);
            return new(phases, phases.Sum(phase => phase.DurationMs));
        }
        var plans = profile.Bindings.Values.Select(b => b.Script)
            .Where(kind => kind is not (ScriptKind.Passthrough or ScriptKind.Recorded or ScriptKind.Lua or ScriptKind.PluginAction))
            .Distinct().ToDictionary(kind => kind, kind => (Decode(kind, false),
                Trajectory.Alternates(kind) ? Decode(kind, true) : null));
        var recordingPlans = profile.Recordings.ToDictionary(
            entry => entry.Key, entry => new Plan([], entry.Value.DurationMs, entry.Value));
        var luaPrograms = profile.LuaScripts.ToDictionary(entry => entry.Key, entry => new LuaControllerProgram(entry.Value, id => SoundRequested?.Invoke(id)));
        var luaSourceHashes = profile.LuaScripts.ToDictionary(entry => entry.Key, entry => ReplayIdentity.SourceSha256(entry.Value));
        uint consume = 0;
        foreach (var (control, binding) in profile.Bindings)
        {
            if (binding.Enabled && binding.Consume && binding.Script is not (ScriptKind.Passthrough or ScriptKind.PluginAction))
                consume |= (uint)control;
        }

        lock (_sync)
        {
            _lua?.Cancel();
            _profile = profile;
            _plans = plans;
            _recordingPlans = recordingPlans;
            _luaPrograms = luaPrograms;
            _luaSourceHashes = luaSourceHashes;
            _consume = consume;
            _enabled = _enabledOverride ?? profile.ScriptsEnabled;
            Reset();
            _acceptInitialPaddleEdges = true;
        }
    }

    internal void SetEnabled(bool enabled)
    {
        lock (_sync)
        {
            _enabledOverride = enabled;
            if (_enabled == enabled)
                return;
            _enabled = enabled;
            Reset();
            _acceptInitialPaddleEdges = enabled;
        }
    }

    /// <summary>Cancel the active sequence and inhibit script triggers until Apply or SetEnabled.</summary>
    public void Stop()
    {
        lock (_sync)
        {
            _enabled = false;
            Reset();
        }
    }

    /// <summary>Sample at a monotonic time in milliseconds, such as Environment.TickCount64.
    /// While yielding to a shot, sequences stop and presses do not start new ones.</summary>
    public ControllerState Tick(ControllerState input, PaddleButtons paddles, bool connected, long timestampMs,
        PaddleButtons tapEdges = PaddleButtons.None, ControllerState? manualOutput = null, ControlId? externalTrigger = null, bool yieldToShot = false)
    {
        lock (_sync)
        {
            if (!connected)
            {
                Reset();
                return default;
            }

            uint pressed = ControlMap.PressedMask(input, paddles);
            // Raw paddle edges are fresh events even on the first sample after a settings apply.
            // A held level still requires a previously observed neutral sample.
            uint rising = (_hasSample ? pressed & ~_previous : 0)
                | (_hasSample || _acceptInitialPaddleEdges ? ControlMap.PressedMask(default, tapEdges) : 0);
            _acceptInitialPaddleEdges = false;
            _previous = pressed;
            _hasSample = true;
            bool externalEdge = rising == 0 && externalTrigger is { } && Enum.IsDefined(externalTrigger.Value);
            if (externalEdge) rising = (uint)externalTrigger!.Value;
            if (!_enabled)
                return manualOutput ?? input;
            if (yieldToShot)
            {
                if (_lua is not null || _active is not null) CancelRunning();
                return ControlMap.Consume(manualOutput ?? input, _consume);
            }

            if (_active is { } existing && Elapsed(existing, timestampMs) >= existing.Plan.TotalMs)
            {
                if (_plans.TryGetValue(existing.Script, out var pair) && pair.Alternate is not null)
                    _nextAlternate = !existing.LateMiss;
                _active = null;
            }

            ControllerState output = ControlMap.Consume(manualOutput ?? input, _consume);
            ControllerState advancedOutput = output;
            bool advancedLua = _lua is not null;
            if (advancedLua) advancedOutput = TickLua(input, paddles, output, timestampMs);
            // Complete the old coroutine before considering this sample's press. Otherwise a
            // fresh tap arriving on its completion tick is swallowed by the old trigger guard.
            bool started = rising != 0 && StartPressedSequence(rising, timestampMs, externalEdge);
            if (_lua is not null)
            {
                return started || !advancedLua ? TickLua(input, paddles, output, timestampMs) : advancedOutput;
            }
            if (_active is not { } active)
            {
                if (_status.Error is null)
                    _status = default;
                return output;
            }

            int elapsed = (int)Elapsed(active, timestampMs);
            if (active.Plan.Recording is { } recording)
            {
                int index = recording.FrameIndexAt(elapsed);
                _status = new(active.Script, active.Control, false, index, elapsed, active.Plan.TotalMs, null, recording.Name);
                return RecordingFilter.Overlay(recording.Channels, output, recording.Frames[index].State);
            }

            int boundary = 0;
            for (int i = 0; i < active.Plan.Phases.Count; i++)
            {
                StickPhase phase = active.Plan.Phases[i];
                boundary += phase.DurationMs;
                if (elapsed < boundary)
                {
                    _status = new(active.Script, active.Control, active.LateMiss, i, elapsed, active.Plan.TotalMs, phase);
                    return output with { RightY = phase.RightY, RightX = phase.RightX ?? output.RightX };
                }
            }
            throw new InvalidOperationException("A running sequence must contain a phase for its elapsed time.");
        }
    }

    private ControllerState TickLua(ControllerState input, PaddleButtons paddles, ControllerState output, long timestampMs)
    {
        var lua = _lua!;
        output = lua.Tick(input, paddles, output, timestampMs, out var error);
        if (lua.ReviewRequested)
        {
            // At most one request per sample, however often a script calls it.
            lua.ReviewRequested = false;
            Interlocked.Increment(ref _shotReviewRequests);
        }
        _status = new(ScriptKind.Lua, lua.IsRunning ? _luaControl : null, false, 0,
            (int)Math.Min(int.MaxValue, Math.Max(0, timestampMs - _luaStarted)), 0, null, lua.Name, error);
        if (!lua.IsRunning)
        {
            if (error is null && _luaControl is { } control && _luaScriptId is { } scriptId)
                _lastLuaCompletion = new(++_completionId, RunId, control, scriptId, _luaSourceHashes[scriptId], _luaStarted, timestampMs);
            _lua = null; _luaControl = null; _luaScriptId = null; _externalRun = false;
        }
        return output;
    }

    private bool StartPressedSequence(uint rising, long timestampMs, bool external = false)
    {
        foreach (var control in ControlMap.TriggerOrder)
        {
            if ((rising & (uint)control) == 0 || _active?.Control == control || _luaControl == control)
                continue;
            var binding = _profile.GetBinding(control);
            if (!binding.Enabled || binding.Script is ScriptKind.Passthrough or ScriptKind.PluginAction)
                continue;
            _externalRun = external;
            _lua?.Cancel();
            _lua = null;
            _luaControl = null;
            _luaScriptId = null;
            _lastLuaCompletion = null;
            _active = null;
            _status = default;
            if (binding.Script == ScriptKind.Lua)
            {
                _lua = _luaPrograms[binding.LuaScriptId!.Value];
                _luaControl = control;
                _luaScriptId = binding.LuaScriptId.Value;
                _luaStarted = timestampMs;
                _lua.Start(control, timestampMs);
                return true;
            }
            bool late = false;
            Plan plan;
            if (binding.Script == ScriptKind.Recorded) plan = _recordingPlans[binding.RecordingId!.Value];
            else
            {
                var pair = _plans[binding.Script];
                late = pair.Alternate is not null && _nextAlternate;
                plan = late ? pair.Alternate! : pair.Primary;
            }
            _active = new(control, binding.Script, late, plan, timestampMs);
            return true;
        }
        return false;
    }

    private static long Elapsed(Run active, long timestampMs) => Math.Max(0, timestampMs - active.StartedAtMs);

    private void Reset()
    {
        foreach (var program in _luaPrograms.Values)
            program.Reset();
        _lua = null;
        _luaControl = null;
        _luaScriptId = null;
        _lastLuaCompletion = null;
        _active = null;
        _status = default;
        _previous = 0;
        _hasSample = false;
        _acceptInitialPaddleEdges = false;
        _nextAlternate = false;
        _externalRun = false;
    }
}
