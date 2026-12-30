using AccessRelayStudio.Core;
using System.Text.Json;

/// <summary>An action can move from a retired add-on to another one. Saved buttons and macros must not notice.</summary>
internal static class MovedActionVerification
{
    private sealed class Signal(int side) : IControllerPoseSignal
    {
        internal int Side => side;
        public void Observe(in VisionSceneInput frame, VisionScenePerson subject, long source) { }
        public double Read(long ticks) => side;
    }

    private sealed class Addon(string id, int side, params PluginControllerAction[] actions) : IVisionGamePlugin, IControllerPoseProvider
    {
        public string Id => id;
        public string Name => id;
        public string OutputContract => "none";
        public IReadOnlyList<PluginControllerAction> ControllerActions => actions;
        public IControllerPoseSignal? CreateSignal(string actionId) => actionId == "stop" ? new Signal(side) : null;
        public IReadOnlyList<string> CameraViews => [];
        public IReadOnlyList<IVisionCaptureProfile> Profiles => [];
        public IVisionCaptureProfile? SelectedProfile => null;
        public void SelectProfile(Guid id) => throw new NotSupportedException();
        public void DeleteProfile(Guid id) => throw new NotSupportedException();
        public IVisionCaptureProfile SaveProfile(JsonElement profile, string fingerprint) => throw new NotSupportedException();
        public IVisionCaptureProfile DuplicateProfile(Guid id, string name) => throw new NotSupportedException();
    }

    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    internal static void Run()
    {
        var id = Guid.Parse("11111111-2222-4333-8444-555555555555");
        PluginControllerAction Action(string source, string? former = null, string name = "stop", Guid? script = null) =>
            new(name, name, PluginControllerActionKind.LuaScript, new LuaControllerScript(script ?? id, name, source)) { FormerPluginId = former };
        var old = new Addon("old-addon", -1, Action("wait(1)"));
        var current = new Addon("new-addon", 1, Action("wait(2)", "old-addon"), Action("wait(3)", name: "spin", script: Guid.NewGuid()));

        const string chain = """
            -- @accessrelay-chain: [{"kind":"pluginLua","pluginId":"old-addon","actionId":"stop"},{"kind":"pluginLua","pluginId":"old-addon","actionId":"spin"}]
            -- Built with AccessRelay Studio Script Builder.

            -- Step 1: Stop
            do
                wait(9)
            end

            -- Step 2: Spin
            do
                wait(9)
            end
            """;
        var macro = new LuaControllerScript(Guid.NewGuid(), "Macro", chain);
        var direct = new LuaControllerScript(id, "Stop", "wait(8)");
        var profile = StudioProfile.CreateDefault().WithLuaScript(macro).WithLuaScript(direct);

        // Both orders, because the retired add-on can still be installed.
        foreach (var plugins in new IVisionGamePlugin[][] { [current], [old, current], [current, old] })
        {
            var resolved = ControllerActionResolver.Resolve(profile, plugins).LuaScripts;
            var step = resolved[macro.Id];
            Check(step.Source.Contains("wait(2)") && !step.Source.Contains("wait(1)"), "A saved macro did not follow its moved action.");
            Check(step.Source.Contains("action.unavailable()") && !step.Source.Contains("wait(3)"), "An action that never moved answered to the old add-on.");
            Check(step.PoseSignals!.Keys.SequenceEqual(["new-addon"]) && step.PoseSignals["new-addon"] is Signal { Side: 1 }, "The macro kept the retired signal.");
            Check(resolved[id].Source == "wait(2)" && resolved[id].PoseSignals!.ContainsKey("new-addon"), "A direct button did not follow its moved action.");
            Check(ControllerActionResolver.Actions(plugins).Count(a => a.Action.Id == "stop") == 1, "The moved action is listed twice.");
            Check(ControllerActionResolver.Steps(chain, plugins).Select(s => s.PluginId).SequenceEqual(["new-addon", "old-addon"]), "Saved steps name the wrong owner.");
        }
        var before = ControllerActionResolver.Resolve(profile, [old]).LuaScripts;
        Check(before[id].Source == "wait(1)" && before[macro.Id].Source.Contains("wait(1)") && ControllerActionResolver.Actions([old]).Count() == 1,
            "The original add-on stopped working by itself.");
        Check(profile.LuaScripts[macro.Id] == macro && profile.LuaScripts[id] == direct, "Resolving changed the saved profile.");
        Console.WriteLine("PASS moved add-on actions keep saved macros and buttons working.");
    }
}
