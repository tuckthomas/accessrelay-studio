using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json.Nodes;
using AccessRelayStudio.Core;

internal static class LuaVerification
{
    internal static void Run()
    {
        TimedOutputs();
        LiveInputsAndState();
        CancellationAndTakeover();
        ShotReview();
        InvalidPrograms();
        Persistence();
        PluginActions();
        SoundOnPaddle();
        Benchmark();
    }

    private static (MacroEngine Engine, StudioProfile Profile, LuaControllerScript Script) Setup(string source)
    {
        var script = new LuaControllerScript(Guid.NewGuid(), "Verification", source);
        var profile = (StudioProfile.CreateDefault() with { ScriptsEnabled = true }).WithLuaScript(script)
            .WithBinding(ControlId.LargeRight, new(ScriptKind.Lua, LuaScriptId: script.Id));
        var engine = new MacroEngine();
        engine.Apply(profile);
        engine.Tick(default, PaddleButtons.None, true, 0);
        return (engine, profile, script);
    }

    private static void TimedOutputs()
    {
        var (engine, _, _) = Setup("""
            output.button("A", true)
            output.axis("RightY", -100)
            output.axis("LeftTrigger", 50)
            wait(10)
            output.button("A", false)
            output.release("RightY")
            wait(10)
            """);
        var physical = new ControllerState((ushort)ControlId.B, 8, 31, 10000, -12000, 4321, 12345);
        var first = engine.Tick(physical, PaddleButtons.LargeRight, true, 1);
        Equal((ushort)((ushort)ControlId.A | (ushort)ControlId.B), first.Buttons);
        Equal((short)-32767, first.RightY);
        Equal((byte)128, first.LeftTrigger);
        Equal(physical.LeftX, first.LeftX);
        Equal(physical.RightX, first.RightX);
        Equal(first, engine.Tick(physical, PaddleButtons.None, true, 10));
        var second = engine.Tick(physical, PaddleButtons.None, true, 11);
        Equal(physical.Buttons, second.Buttons);
        Equal(physical.RightY, second.RightY);
        Equal((byte)128, second.LeftTrigger);
        Equal(physical, engine.Tick(physical, PaddleButtons.None, true, 21));
        Check(!engine.Status.IsActive && engine.Status.Error is null, "Completion releases channels.");
    }

    private static void LiveInputsAndState()
    {
        var (engine, _, _) = Setup("""
            state.set("count", state.get("count") + 1)
            local offsets = { 1, 2 }
            local sum = 0
            for _, value in ipairs(offsets) do sum = sum + value end
            local function movement()
                return math.min(100, state.get("count") * 10 + sum)
            end
            output.axis("RightX", movement())
            while input.down(input.trigger()) do
                output.axis("RightY", input.axis("LeftY"))
                output.button("X", input.down("B"))
                wait(0)
            end
            """);
        var physical = new ControllerState((ushort)ControlId.B, 0, 0, 0, 15000, 0, 0);
        var output = engine.Tick(physical, PaddleButtons.LargeRight, true, 1);
        Equal((short)Math.Round(32767 * .13), output.RightX);
        Equal(physical.LeftY, output.RightY);
        Check((output.Buttons & (ushort)ControlId.X) != 0, "Reads buttons.");
        physical = physical with { Buttons = 0, LeftY = -20000 };
        output = engine.Tick(physical, PaddleButtons.LargeRight, true, 2);
        Equal(physical.LeftY, output.RightY);
        Equal((ushort)0, output.Buttons);
        Equal(physical, engine.Tick(physical, PaddleButtons.None, true, 3));
        output = engine.Tick(physical, PaddleButtons.LargeRight, true, 4);
        Equal((short)Math.Round(32767 * .23), output.RightX);
        engine.Tick(default, PaddleButtons.None, false, 5);
        engine.Tick(default, PaddleButtons.None, true, 6);
        output = engine.Tick(default, PaddleButtons.LargeRight, true, 7);
        Equal((short)Math.Round(32767 * .13), output.RightX);
    }

    private static void CancellationAndTakeover()
    {
        var (engine, profile, _) = Setup("output.axis('RightY', 100) wait(10000)");
        var takeoverScript = new LuaControllerScript(Guid.NewGuid(), "Takeover", "output.axis('RightY', -100) wait(80)");
        profile = profile.WithLuaScript(takeoverScript).WithBinding(ControlId.SmallLeft, new(ScriptKind.Lua, LuaScriptId: takeoverScript.Id));
        engine.Apply(profile); engine.Tick(default, PaddleButtons.None, true, 0);
        engine.Tick(default, PaddleButtons.LargeRight, true, 1);
        Check(engine.Status.IsActive, "Lua starts.");
        var takeover = engine.Tick(default, PaddleButtons.SmallLeft, true, 2);
        Equal(ScriptKind.Lua, engine.Status.Script);
        Equal("Takeover", engine.Status.RecordingName);
        Check(takeover.RightY < 0, "Another Lua script takes over.");
        engine.Apply(profile);
        engine.Tick(default, PaddleButtons.None, true, 3);
        engine.Tick(default, PaddleButtons.LargeRight, true, 4);
        engine.Stop();
        Equal(default(ControllerState), engine.Tick(default, PaddleButtons.None, true, 5));
        engine.Apply(profile);
        engine.Tick(default, PaddleButtons.None, true, 6);
        engine.Tick(default, PaddleButtons.LargeRight, true, 7);
        Equal(default(ControllerState), engine.Tick(default, PaddleButtons.None, false, 8));
        engine.Tick(default, PaddleButtons.None, true, 9);
        Equal(default(ControllerState), engine.Tick(default, PaddleButtons.None, true, 10));
        engine.Tick(default, PaddleButtons.LargeRight, true, 11);
        engine.Apply(profile);
        Equal(default(ControllerState), engine.Tick(default, PaddleButtons.None, true, 12));

        var (repeatEngine, _, _) = Setup("while true do wait(1000) end");
        repeatEngine.Tick(default, PaddleButtons.LargeRight, true, 1);
        repeatEngine.Tick(default, PaddleButtons.None, true, 60001);
        Check(repeatEngine.Status.Error?.Contains("60 seconds") == true, "Long-running scripts stop.");
    }

    // The built-in script asks Studio for a review and never touches the controller.
    private static void ShotReview()
    {
        var script = BuiltInScripts.ReviewLastShot;
        script.Validate();
        Equal(script, BuiltInScripts.Find(script.Id));
        Check(BuiltInScripts.Find(Guid.NewGuid()) is null, "Only built-in scripts are found by ID.");
        var profile = BuiltInScripts.Include(StudioProfile.CreateDefault() with { ScriptsEnabled = true }, script.Id)
            .WithBinding(ControlId.LargeRight, new(ScriptKind.Lua, LuaScriptId: script.Id));
        profile.Validate();
        var renamed = profile.WithLuaScript(script with { Name = "My review" });
        Equal(renamed, BuiltInScripts.Include(renamed, script.Id));
        var engine = new MacroEngine();
        engine.Apply(profile); engine.Tick(default, PaddleButtons.None, true, 0);
        Equal(0L, engine.ShotReviewRequests);
        var physical = new ControllerState((ushort)ControlId.B, 8, 31, 10000, -12000, 4321, 12345);
        Equal(physical, engine.Tick(physical, PaddleButtons.LargeRight, true, 1));
        Equal(1L, engine.ShotReviewRequests);
        Check(!engine.Status.IsActive && engine.Status.Error is null, "The review leaves nothing running.");
        // Holding the button does not repeat it, and a shot ignores the press.
        engine.Tick(physical, PaddleButtons.LargeRight, true, 2);
        engine.Tick(physical, PaddleButtons.None, true, 3);
        Equal(1L, engine.ShotReviewRequests);
        Equal(physical, engine.Tick(physical, PaddleButtons.LargeRight, true, 4, yieldToShot: true));
        engine.Tick(physical, PaddleButtons.LargeRight, true, 5);
        Equal(1L, engine.ShotReviewRequests);
        engine.Tick(physical, PaddleButtons.None, true, 6);
        engine.Tick(physical, PaddleButtons.LargeRight, true, 7);
        Equal(2L, engine.ShotReviewRequests);
    }

    private static void InvalidPrograms()
    {
        foreach (string source in new[]
        {
            "output.axis('RightY', 80) while true do end",
            "output.axis('RightY', 80) output.axis('RightY', 101)",
            "output.axis('RightY', 80) wait(-1)",
            "output.button('A', 1)",
            "output.axis('Missing', 0)",
            "output.axis('RightY', 0/0)",
            "io.open('blocked.txt', 'w')",
            "os.execute('blocked')",
            "require('blocked')",
            "load('while true do end')()",
            "coroutine.create(function() end)",
            "collectgarbage()"
        })
        {
            var (engine, _, _) = Setup(source);
            Equal(default(ControllerState), engine.Tick(default, PaddleButtons.LargeRight, true, 1));
            Check(engine.Status.Error is not null && !engine.Status.IsActive, "Invalid scripts report an error and release outputs: " + source);
            engine.Tick(default, PaddleButtons.None, true, 2);
            Check(engine.Status.Error is not null, "Errors remain visible.");
            engine.SetEnabled(false);
            Check(engine.Status.Error is null, "Stop clears errors.");
        }
        bool rejected = false;
        try { Setup("if then"); }
        catch (System.IO.InvalidDataException) { rejected = true; }
        Check(rejected, "Syntax errors are rejected without execution.");
    }

    private static void Persistence()
    {
        string directory = Path.Combine(Path.GetTempPath(), "AccessRelay.Lua." + Guid.NewGuid().ToString("N"));
        try
        {
            var (_, profile, script) = Setup("output.button('A', true) wait(10)");
            var store = new ProfileStore(directory);
            store.Save(profile);
            string path = Path.Combine(directory, profile.Id.ToString("N") + ".json");
            Equal(6, JsonNode.Parse(File.ReadAllText(path))!["version"]!.GetValue<int>());
            var loaded = store.Load(profile.Id);
            Equal(script, loaded.LuaScripts[script.Id]);
            Equal(script.Id, loaded.GetBinding(ControlId.LargeRight).LuaScriptId!.Value);
            string export = Path.Combine(directory, "export.json");
            store.Export(loaded, export);
            var imported = store.Import(export);
            Equal(script, imported.LuaScripts[script.Id]);
            Check(imported.Id != loaded.Id, "Import uses a new profile ID.");
            var removed = loaded.WithoutLuaScript(script.Id);
            Equal(ScriptKind.Passthrough, removed.GetBinding(ControlId.LargeRight).Script);
            store.Save(removed);
            Equal(0, store.Load(profile.Id).LuaScripts.Count);
            bool rejected = false;
            try { (profile with { LuaScripts = ImmutableDictionary<Guid, LuaControllerScript>.Empty }).Validate(); }
            catch (System.IO.InvalidDataException) { rejected = true; }
            Check(rejected, "Missing bound script IDs are rejected.");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
                Directory.Delete(directory);
            }
        }
    }

    private static void SoundOnPaddle()
    {
        var id = Guid.NewGuid();
        var second = Guid.NewGuid();
        var script = new LuaControllerScript(Guid.NewGuid(), "Sound", $"action.sound(\"{id}\")\naction.sound(\"{second}\")");
        var profile = (StudioProfile.CreateDefault() with { ScriptsEnabled = true })
            .WithLuaScript(script).WithBinding(ControlId.LargeRight, new(ScriptKind.Lua, LuaScriptId: script.Id));
        var engine = new MacroEngine();
        var played = new List<Guid>();
        engine.SoundRequested += played.Add;
        engine.Apply(profile);
        engine.Tick(default, PaddleButtons.None, true, 0);
        engine.Tick(default, PaddleButtons.LargeRight, true, 1);
        engine.Tick(default, PaddleButtons.LargeRight, true, 2);
        Equal(true, played.SequenceEqual([id, second]));
        engine.Tick(default, PaddleButtons.None, true, 3);
        engine.Tick(default, PaddleButtons.LargeRight, true, 4);
        Equal(true, played.SequenceEqual([id, second, id, second]));
    }

    private static void PluginActions()
    {
        string directory = Path.Combine(Path.GetTempPath(), "AccessRelay.PluginAction." + Guid.NewGuid().ToString("N"));
        try
        {
            var binding = new ScriptBinding(ScriptKind.PluginAction, Enabled: true, Consume: false,
                PluginId: "sample-plugin", PluginActionId: "sample-trigger");
            var profile = (StudioProfile.CreateDefault() with { ScriptsEnabled = true })
                .WithBinding(ControlId.LargeRight, binding);
            profile.Validate();
            var migrated = LuaProfileMigration.Convert(profile);
            Equal(ScriptKind.PluginAction, migrated.GetBinding(ControlId.LargeRight).Script);

            var store = new ProfileStore(directory);
            store.Save(profile);
            string path = Path.Combine(directory, profile.Id.ToString("N") + ".json");
            Equal(9, JsonNode.Parse(File.ReadAllText(path))!["version"]!.GetValue<int>());
            var loaded = store.Load(profile.Id);
            Equal(binding, loaded.GetBinding(ControlId.LargeRight));

            var engine = new MacroEngine();
            engine.Apply(loaded);
            engine.Tick(default, PaddleButtons.None, true, 0);
            var physical = new ControllerState((ushort)ControlId.A, 0, 0, 0, 0, 0, 0);
            var result = engine.Tick(physical, PaddleButtons.LargeRight, true, 10);
            Equal(physical, result);
            Check(!engine.Status.IsActive, "MacroEngine must ignore PluginAction bindings.");

            // ControllerOutputArbiter: TriggerControlsMask triggers when assigned; unassigned ControllerActionPluginId never falls back to RS down.
            var arbiter = new ControllerOutputArbiter(Stopwatch.Frequency);
            var unassigned = new VisionControllerAction
            {
                Kind = VisionActionKind.RightStickStroke,
                ControllerActionPluginId = "sample-plugin",
                ControllerActionId = "sample-trigger"
            };
            unassigned.Validate();
            arbiter.Configure(VisionSettings.Default, unassigned);
            arbiter.BeginSession();
            arbiter.Sample(default, default, true, true, false, 1);
            Check(arbiter.SetArmed(true), "Arm unassigned action for check.");
            var rsDown = new ControllerState(0, 0, 0, 0, 0, 0, short.MinValue);
            arbiter.Sample(rsDown, rsDown, true, true, false, 10);
            Check(arbiter.Status.ShotToken == 0, "Unassigned plugin action must not trigger on RS down.");

            var assigned = unassigned with { TriggerControlsMask = (uint)ControlId.LargeLeft };
            assigned.Validate();
            arbiter.UpdateAction(assigned);
            arbiter.Sample(default, default, true, true, false, 20, heldPaddles: PaddleButtons.LargeLeft);
            Check(arbiter.Status.ShotToken != 0, "Assigned TriggerControlsMask must trigger shot token.");
            Check(arbiter.ClaimsShot(default, PaddleButtons.LargeLeft, PaddleButtons.None), "Armed TriggerControlsMask must claim shot.");

            // Virtual action.trigger(...) chaining from Lua scripts
            const string chainedSource = """
                action.trigger("sample-plugin", "sample-trigger", true)
                wait(40)
                output.clear()
                """;
            var refs = LuaControllerScript.ReferencedPluginActions(chainedSource);
            Equal(1, refs.Count);
            Equal("sample-plugin", refs[0].PluginId);
            Equal("sample-trigger", refs[0].ActionId);
            var program = new LuaControllerProgram(new(Guid.NewGuid(), "Chain check", chainedSource));
            program.Start(ControlId.LargeLeft, 0);
            program.Tick(default, PaddleButtons.LargeLeft, default, 0, out var luaErr);
            Check(luaErr is null, "Chained Lua tick failed: " + luaErr);
            Equal(("sample-plugin", "sample-trigger"), program.ActivePluginTrigger!.Value);
            program.Tick(default, PaddleButtons.LargeLeft, default, 50, out luaErr);
            Check(luaErr is null && program.ActivePluginTrigger is null, "output.clear() must clear ActivePluginTrigger.");

            var virtualArbiter = new ControllerOutputArbiter(Stopwatch.Frequency);
            var virtualAction = unassigned with { AllowVirtualTrigger = true };
            virtualAction.Validate();
            virtualArbiter.Configure(VisionSettings.Default, virtualAction);
            virtualArbiter.BeginSession();
            virtualArbiter.Sample(default, default, true, true, false, 1);
            Check(virtualArbiter.SetArmed(true), "Arm virtual action for check.");
            virtualArbiter.Sample(default, default, true, true, false, 10, virtualTriggerHeld: true);
            Check(virtualArbiter.Status.ShotToken != 0, "Virtual trigger must open shot token.");
            virtualArbiter.Sample(default, default, true, true, false, 20, virtualTriggerHeld: false);
            Check(virtualArbiter.Status.ShotToken == 0, "Releasing virtual trigger must cancel pending shot token.");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
                Directory.Delete(directory);
            }
        }
    }

    private static void Benchmark()
    {
        var (engine, _, _) = Setup("while true do output.axis('RightY', input.axis('LeftY')) wait(0) end");
        var physical = new ControllerState(0, 0, 0, 0, 20000, 0, 0);
        engine.Tick(physical, PaddleButtons.LargeRight, true, 1);
        for (int i = 2; i < 2002; i++) engine.Tick(physical, PaddleButtons.LargeRight, true, i);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        for (int i = 2002; i < 12002; i++) engine.Tick(physical, PaddleButtons.LargeRight, true, i);
        watch.Stop();
        Check(engine.Status.IsActive && engine.Status.Error is null, "Benchmark script stays active.");
        Console.WriteLine($"Lua CPU-only loop: {watch.Elapsed.TotalMilliseconds * 1000 / 10000:F2} us/tick, "
            + $"{(GC.GetAllocatedBytesForCurrentThread() - before) / 10000} allocated bytes/tick; excludes hardware, scheduling and output transport.");
    }

    private static void Equal<T>(T expected, T actual) => Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}, got {actual}.");
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
