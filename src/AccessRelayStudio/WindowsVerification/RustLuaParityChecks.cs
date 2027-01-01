using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using AccessRelayStudio.Application;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

// Fixed, local examples only. No StudioRuntime, installed profiles, plug-in
// assemblies, controller routes, live clocks, audio devices or board playback.
internal sealed class RustLuaParityChecks
{
    private const uint Claim = 1, Reset = 2, Disabled = 4, StopExternal = 8, Calibrating = 16;
    private static readonly Guid ScriptId = new("e1f81870-f9b8-4a84-824a-556f10c78f1c");
    private static readonly VisionControllerAction Action = new()
    {
        ControllerActionPluginId = "fixture", ControllerActionId = "pulse"
    };
    private sealed record Corpus(int DurationMs, SimulationEvent[] Events, Case[] Cases);
    private sealed record Case(string Name, string Source, Probe[] Probes);
    private sealed record Probe(int TimeMs, ControllerState Output, bool Active = false, bool Completed = false,
        bool Failed = false, bool Review = false, bool Hold = false, Guid[]? Sounds = null);

    private readonly Func<StudioProfile, VisionControllerAction, ScriptTick[], ScriptOutcome[]> _run;
    private int _scenarios, _samples;

    private RustLuaParityChecks(Func<StudioProfile, VisionControllerAction, ScriptTick[], ScriptOutcome[]> run) => _run = run;

    // The normal media ABI probe enumerates hardware decode tiers. This opt-in
    // entry uses only the stateless, size-checked rehearsal export from the DLL
    // beside this verifier. Keep the production DLL resolver and ABI unchanged.
    internal static unsafe void RunIsolated()
    {
        var file = new FileInfo(Path.Combine(AppContext.BaseDirectory, "AccessRelay.MediaEngine.dll"));
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Place the matching Experimental engine beside WindowsVerification.");
        nint library = NativeLibrary.Load(file.FullName);
        try
        {
            nint entry = NativeLibrary.GetExport(library, "ar_engine_rehearse_v1");
            ScriptOutcome[] Rehearsal(StudioProfile profile, VisionControllerAction action, ScriptTick[] ticks)
            {
                var invoke = (delegate* unmanaged[Cdecl]<byte*, nuint, ScriptTick*, nuint, ScriptOutcome*, nuint, nuint, int>)entry;
                byte[] config = ScriptProfile(profile, action);
                var outcomes = new ScriptOutcome[ticks.Length];
                fixed (byte* profileBytes = config)
                fixed (ScriptTick* inputs = ticks)
                fixed (ScriptOutcome* outputs = outcomes)
                {
                    int result = invoke(profileBytes, (nuint)config.Length, inputs, (nuint)sizeof(ScriptTick),
                        outputs, (nuint)sizeof(ScriptOutcome), (nuint)ticks.Length);
                    if (result != 0) throw new InvalidDataException($"Rehearsal rejected a profile or layout (code {result}).");
                }
                return outcomes;
            }
            new RustLuaParityChecks(Rehearsal).Run();
        }
        finally { NativeLibrary.Free(library); }
    }

    // Keep the same cases in the broader controller suite through its standard wrapper.
    internal static void RunWithControlChecks() => new RustLuaParityChecks(Rehearse).Run();

    private void Run()
    {
        using var data = typeof(RustLuaParityChecks).Assembly.GetManifestResourceStream("Studio.LuaParity.json")
            ?? throw new InvalidDataException("Missing embedded Lua examples.");
        var corpus = JsonSerializer.Deserialize<Corpus>(data, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException("Invalid Lua examples.");
        if (corpus.Cases.Length == 0 || corpus.Cases.Any(c => c.Probes.Length == 0))
            throw new InvalidDataException("Each example needs expected results.");
        foreach (var example in corpus.Cases)
            CompareScript(example.Name, new(ScriptId, example.Name, example.Source), corpus.Events, corpus.DurationMs, example.Probes);

        // Use only our checked-in synthetic .json file with ProfileStore's real
        // deserializer. Never enumerate profiles, select a live one or save changes.
        var saved = new ProfileStore(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Lua"))
            .Load(new Guid("94ee044f-eb87-469c-a52a-f32a21eaeb0c"));
        var counter = corpus.Cases.Single(c => c.Name == "state and same-tick retrigger");
        if (saved.LuaScripts.Count != 1 || saved.LuaScripts[ScriptId].Source != counter.Source ||
            saved.Bindings.Count != 1 || saved.GetBinding(ControlId.A).LuaScriptId != ScriptId)
            throw new InvalidDataException("Unexpected saved Lua fixture.");
        CompareScript("saved counter", saved.LuaScripts[ScriptId], corpus.Events, corpus.DurationMs, counter.Probes, saved);
        foreach (var script in BuiltInScripts.All)
            CompareScript(script.Name, script, corpus.Events, corpus.DurationMs);
        CompareScript("new script template", LuaControllerScript.Create(), BuiltinEvents(), 320);
        SavedSequences();
        PracticeAndCancellation();
        MovedAction();
        Console.WriteLine($"SUCCESS {_scenarios} offline script comparisons over {_samples} controller samples.");
    }

    private static StudioProfile Profile(LuaControllerScript script, ControlId trigger = ControlId.A, bool consume = false) =>
        (StudioProfile.CreateDefault("Offline parity") with { ScriptsEnabled = true })
            .WithLuaScript(script).WithBinding(trigger, new(ScriptKind.Lua, Consume: consume, LuaScriptId: script.Id));

    private static unsafe ScriptTick Tick(long ms, ControllerState input = default, PaddleButtons held = default,
        bool connected = true, uint flags = 0, ControlId? external = null, PaddleButtons taps = default,
        ControllerState? manual = null, double signal = 0)
    {
        var row = new ScriptTick
        {
            Ms = ms, Manual = new(manual ?? input), Flags = flags, External = (uint)(external ?? default),
            Input = new() { At = ms * 10_000, Pad = new(input), Held = (byte)held, Taps = (byte)taps,
                Connected = connected ? (byte)1 : (byte)0 }
        };
        row.Signals[0] = signal;
        return row;
    }

    private static ScriptTick[] Tape(SimulationEvent[] events, int durationMs)
    {
        List<ScriptTick> rows = [];
        int index = 0;
        for (int ms = 0; ms <= durationMs; ms += 4)
        {
            while (index + 1 < events.Length && events[index + 1].TimeMs <= ms) ++index;
            var e = events[index];
            rows.Add(Tick(ms, e.Input, e.Paddles, e.Connected));
        }
        return rows.ToArray();
    }

    private ScriptOutcome[] CompareScript(string name, LuaControllerScript script, SimulationEvent[] events,
        int durationMs, Probe[]? probes = null, StudioProfile? saved = null)
    {
        var expected = LuaSimulation.Run(new(script.Source, DurationMs: durationMs, Events: events));
        bool rejected = probes?.Any(p => p.Failed) == true;
        if (expected.Valid == rejected || expected.TraceTruncated || !expected.StopPreservesManual ||
            !expected.DisconnectNeutral || expected.SafetyCertified || (expected.Error is not null) != rejected)
            throw new InvalidDataException($"{name} has unexpected rehearsal status. {expected.Error}");
        return Compare(name, saved ?? Profile(script), Tape(events, durationMs), expected, probes);
    }

    private ScriptOutcome[] Compare(string name, StudioProfile profile, ScriptTick[] tape,
        LuaSimulationResult? simulation = null, Probe[]? probes = null, Signal? signal = null)
    {
        var engine = new MacroEngine();
        List<Guid> sounds = [];
        engine.SoundRequested += sounds.Add;
        engine.Apply(profile);
        var manual = new ControllerState(0x2000, 0, 0, 1234, -2345, 0, 0);
        ScriptTick[] ticks = [.. tape, Tick(tape[^1].Ms + 4, manual, flags: Disabled),
            Tick(tape[^1].Ms + 8, manual, connected: false, flags: Disabled)];
        var actual = _run(profile, Action, ticks);
        int checkedProbes = 0, trace = 0;
        bool started = false;
        for (int i = 0; i < tape.Length; ++i)
        {
            var t = tape[i];
            var row = actual[i];
            long at = t.Ms;
            void Require(bool condition, string field)
            {
                if (!condition) throw new InvalidDataException($"{name} differs at {at} ms for {field}.");
            }
            if ((t.Flags & Reset) != 0) engine.Apply(profile);
            engine.SetEnabled((t.Flags & Disabled) == 0);
            if ((t.Flags & StopExternal) != 0) engine.CancelExternal();
            if (signal is not null) { unsafe { signal.Value = t.Signals[0]; } }
            var prior = engine.LastLuaCompletion?.Id;
            long reviews = engine.ShotReviewRequests;
            sounds.Clear();
            var pad = engine.Tick(t.Input.Pad.Value, (PaddleButtons)t.Input.Held, t.Input.Connected != 0, t.Ms,
                (PaddleButtons)t.Input.Taps, t.Manual.Value, t.External == 0 ? null : (ControlId)t.External,
                yieldToShot: (t.Flags & (Claim | Calibrating)) == Claim);
            var status = engine.Status;
            started |= status.Script == ScriptKind.Lua;
            bool error = status.Error is not null;
            var completion = engine.LastLuaCompletion;
            uint completed = completion is not null && prior != completion.Id ? (uint)completion.Control : 0;
            bool review = engine.ShotReviewRequests != reviews;
            bool hold = engine.ActivePluginTrigger is { } trigger &&
                trigger.PluginId == Action.ControllerActionPluginId && trigger.ActionId == Action.ControllerActionId;
            Require(row.Pad.Value == pad, $"controller output, managed {pad}, native {row.Pad.Value}");
            Require(row.Control == (uint)(status.Control ?? default), "running control");
            Require(row.Completed == completed && (row.Failed != 0) == error, "completion or failure");
            Require(((row.Flags & 2) != 0) == hold && ((row.Flags & 4) != 0) == review, "action and review");
            // v1 exposes the latest sound. The native corpus checks the full FIFO.
            Require(row.SoundId() == sounds.LastOrDefault(), "sound ID");
            if (status.IsActive)
            {
                Require(row.Kind == (uint)status.Script && row.Phase == status.PhaseIndex, "kind and phase");
                Require(row.Elapsed == status.ElapsedMs && row.Duration == status.TotalMs, "elapsed and duration");
                Require(((row.Flags & 1) != 0) == status.LateMiss, "alternating sequence");
            }
            if (simulation is not null && !error)
            {
                while (trace + 1 < simulation.Trace.Length && simulation.Trace[trace + 1].TimeMs <= t.Ms) ++trace;
                var point = simulation.Trace[trace];
                Require(point.TimeMs <= t.Ms && point.Output == row.Pad.Value, "editor and MCP trace");
                if (point.TimeMs == t.Ms)
                    Require(point.Input == t.Input.Pad.Value && point.SequenceActive == status.IsActive, "trace event");
            }
            if (probes is not null && checkedProbes < probes.Length && probes[checkedProbes].TimeMs == t.Ms)
            {
                var p = probes[checkedProbes++];
                Require(p.Output == pad && p.Active == status.IsActive && p.Completed == (completed != 0) &&
                    p.Failed == error && p.Review == review && p.Hold == hold && sounds.SequenceEqual(p.Sounds ?? []),
                    "known output and effects");
            }
            ++_samples;
            if (error)
            {
                Require(simulation is { Valid: false } && row.Failed == (uint)ControlId.A, "expected rejection");
                break;
            }
        }
        if (checkedProbes != (probes?.Length ?? 0) || simulation is not null && simulation.Started != started)
            throw new InvalidDataException($"{name} missed an expected result or trigger.");
        engine.Stop();
        if (engine.Tick(manual, default, true, ticks[^2].Ms) != manual || actual[^2].Pad.Value != manual ||
            engine.Tick(manual, default, false, ticks[^1].Ms) != default || actual[^1].Pad.Value != default ||
            actual[^2].Control != 0 || actual[^1].Control != 0)
            throw new InvalidDataException($"{name} failed stop or disconnect.");
        ++_scenarios;
        return actual;
    }

    private static SimulationEvent[] BuiltinEvents()
    {
        ControllerState manual = new(0x2000, 23, 255, -32768, 32767, 777, -444);
        var down = manual with { Buttons = 0x3000 };
        return [new(0, manual), new(8, down), new(12, manual), new(112, down), new(116, manual),
            new(208, down, Connected: false), new(212, manual), new(220, down), new(224, manual)];
    }

    private void SavedSequences()
    {
        var events = BuiltinEvents();
        var tape = Tape(events, 320);
        void CompareMigration(string name, StudioProfile saved)
        {
            var original = Compare(name, saved, tape);
            var migrated = LuaProfileMigration.Convert(saved);
            var generated = migrated.LuaScripts[migrated.GetBinding(ControlId.A).LuaScriptId!.Value];
            var lua = CompareScript(name + " converted to Lua", generated, events, 320, saved: migrated);
            for (int i = 0; i < tape.Length; ++i)
                if (original[i].Pad.Value != lua[i].Pad.Value || original[i].Control != lua[i].Control)
                    throw new InvalidDataException($"{name} conversion changed sample {tape[i].Ms} ms.");
        }
        var profile = StudioProfile.CreateDefault("Saved timings") with { ScriptsEnabled = true };
        foreach (var variant in Enum.GetValues<ShotVariant>())
            profile = profile.WithTiming(variant, new(4, 7, 8 + (int)variant * 4, 11, 12, 8, 8, 6, 1200, -14000));
        foreach (var kind in Enum.GetValues<ScriptKind>().Where(kind =>
            kind is not (ScriptKind.Passthrough or ScriptKind.Recorded or ScriptKind.Lua or ScriptKind.PluginAction)))
            CompareMigration(kind.ToString(), profile.WithBinding(ControlId.A, new(kind)));

        var recording = new MacroRecording(ScriptId, "Saved overlay",
            RecordingChannels.LeftStickX | RecordingChannels.RightStickY | RecordingChannels.RightTrigger | RecordingChannels.X,
            [new(0, new(0x4000, 0, 0, -32768, 0, 0, 42)),
             new(7, new(0, 0, 254, 32767, 0, 0, -32768)), new(15, default)], 21);
        CompareMigration(recording.Name, (StudioProfile.CreateDefault() with { ScriptsEnabled = true })
            .WithRecording(recording).WithBinding(ControlId.A, new(ScriptKind.Recorded, RecordingId: recording.Id)));
    }

    private void PracticeAndCancellation()
    {
        const string source = "state.set('n',state.get('n')+1) output.axis_raw('RightY',state.get('n')) wait(20)";
        var script = new LuaControllerScript(ScriptId, "Practice and manual priority", source);
        var profile = Profile(script, consume: true)
            .WithBinding(ControlId.SmallLeft, new(ScriptKind.Lua, LuaScriptId: ScriptId));
        ControllerState a = new(0x1000, 0, 0, 42, 0, 0, 0);
        ScriptTick[] tape =
        [
            Tick(0, taps: PaddleButtons.SmallLeft),
            Tick(4, a, external: ControlId.SmallLeft),
            Tick(8, flags: Claim),
            Tick(12, flags: Claim | Calibrating, external: ControlId.A),
            Tick(16, flags: StopExternal),
            Tick(20, external: ControlId.A),
            Tick(24, a, PaddleButtons.SmallLeft),
            Tick(28, flags: StopExternal, manual: new ControllerState { LeftY = -100 }),
            Tick(32, flags: Disabled), Tick(36, a, flags: Disabled), Tick(40, a),
            Tick(44), Tick(48, a), Tick(52, a, flags: Reset),
            Tick(56, a, connected: false), Tick(60, taps: PaddleButtons.SmallLeft),
            Tick(64), Tick(68, taps: PaddleButtons.SmallLeft)
        ];
        var result = Compare(script.Name, profile, tape);
        if (result[0].Control != (uint)ControlId.SmallLeft || result[1].Control != (uint)ControlId.A ||
            (result[1].Flags & 8) != 0 || (result[3].Flags & 8) == 0 || result[4].Control != 0 ||
            result[6].Control != (uint)ControlId.SmallLeft || (result[6].Flags & 8) != 0 ||
            result[7].Pad.LeftY != -100 || result[9].Pad.Value != a || result[10].Control != 0 ||
            result[12].Pad.RightY != 1 || result[15].Control != 0 || result[17].Pad.RightY != 1)
            throw new InvalidDataException("Practice, manual priority, paddle or reset semantics changed.");

        SimulationEvent[] edges = [new(0, default), new(4, new ControllerState { RightTrigger = 29 }),
            new(8, new ControllerState { RightTrigger = 30 }), new(12, new ControllerState { RightTrigger = 255 }),
            new(24, default), new(28, new ControllerState { RightTrigger = 30 })];
        var simulation = LuaSimulation.Run(new(source, ControlId.RightTrigger, 64, edges));
        if (!simulation.Valid) throw new InvalidDataException("Unexpected trigger rehearsal rejection.");
        var threshold = Compare("analog trigger boundary", Profile(script, ControlId.RightTrigger), Tape(edges, 64), simulation);
        if (threshold[1].Control != 0 || threshold[2].Control != (uint)ControlId.RightTrigger || threshold[7].Pad.RightY != 2)
            throw new InvalidDataException("Analog trigger rising edge changed.");
    }

    private sealed class Signal : IControllerPoseSignal
    {
        public double Value;
        public double Read(long ticks) => Value; // Only the supplied sample affects this signal.
        public void Observe(in VisionSceneInput frame, VisionScenePerson subject, long source) =>
            throw new InvalidOperationException("Offline examples cannot consume a live scene.");
    }

    private sealed class Pack(string id, PluginControllerAction action, Signal signal) : IVisionGamePlugin, IControllerPoseProvider
    {
        public string Id => id;
        public string Name => id;
        public string OutputContract => "synthetic";
        public IReadOnlyList<PluginControllerAction> ControllerActions => [action];
        public IControllerPoseSignal? CreateSignal(string actionId) => actionId == action.Id ? signal : null;
        public IReadOnlyList<string> CameraViews => [];
        public IReadOnlyList<IVisionCaptureProfile> Profiles => [];
        public IVisionCaptureProfile? SelectedProfile => null;
        public void SelectProfile(Guid id) => throw new NotSupportedException();
        public IVisionCaptureProfile SaveProfile(JsonElement profile, string expectedFingerprint) => throw new NotSupportedException();
        public IVisionCaptureProfile DuplicateProfile(Guid id, string name) => throw new NotSupportedException();
        public void DeleteProfile(Guid id) => throw new NotSupportedException();
    }

    private void MovedAction()
    {
        const string chain = """
            -- @accessrelay-chain: [{"kind":"pluginLua","pluginId":"old-fixture","actionId":"pulse"}]
            -- Step 1: saved action
            do
                action.unavailable()
            end
            """;
        var original = new LuaControllerScript(ScriptId, "Saved chain", chain)
        {
            Tuning = System.Collections.Immutable.ImmutableDictionary<string, double>.Empty.Add("offset", 7)
        };
        var installed = new LuaControllerScript(new("3f4b9b34-98bb-4167-be33-e80438879e48"), "Current action", """
            action.trigger('fixture','pulse')
            output.axis_raw('RightX',input.signal('fixture')+tuning.get('offset'))
            wait(4)
            output.axis_raw('RightX',input.signal('fixture'))
            action.trigger('fixture','pulse',false)
            wait(4)
            """) { Tuning = original.Tuning.SetItem("offset", 1) };
        var action = new PluginControllerAction("pulse", "Synthetic pulse", PluginControllerActionKind.LuaScript, installed);
        var signal = new Signal();
        IVisionGamePlugin[] plugins =
        [
            new Pack("old-fixture", action with { Script = installed with { Source = "action.unavailable()" } }, new Signal()),
            new Pack("fixture", action with { FormerPluginId = "old-fixture" }, signal)
        ];
        var saved = Profile(original);
        var mapped = ControllerActionResolver.Resolve(saved, plugins);
        if (ControllerActionResolver.Steps(chain, plugins).Single().PluginId != "fixture" ||
            saved.LuaScripts[ScriptId].Source != chain || !SignalKeys(mapped).SequenceEqual(["fixture"]))
            throw new InvalidDataException("Moved action resolution changed the saved source or selected the wrong provider.");
        var rows = Compare(original.Name, mapped, [Tick(0), Tick(4, new ControllerState { Buttons = 0x1000 }, signal: 100),
            Tick(8, signal: -90), Tick(12)], signal: signal);
        if (rows[1].Pad.RightX != 107 || (rows[1].Flags & 2) == 0 ||
            rows[2].Pad.RightX != -90 || (rows[2].Flags & 2) != 0 || rows[3].Completed != (uint)ControlId.A)
            throw new InvalidDataException("Moved action lost its saved tuning, sampled signal or hold lifetime.");
    }
}
