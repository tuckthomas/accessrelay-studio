using System.Text.Json;
using AccessRelayStudio.Core;

/// <summary>Studio 1.9.0-beta.62 saved scripts added from a pack in profile format 8. Those profiles must keep working.</summary>
internal static class SavedMovesVerification
{
    internal static void Run()
    {
        string directory = Path.Combine(Path.GetTempPath(), "AccessRelay.SavedMoves." + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProfileStore(directory);
            var script = LuaControllerScript.Create() with
            {
                Source = "output.axis('RightX', 100) wait(tuning.get('flick-ms')) output.clear()",
                Tuning = LuaControllerScript.Create().Tuning.Add("flick-ms", 60),
                Origin = new("moves", "1.0.0", new string('a', 64), "scripts/cross.lua", new string('b', 64))
            };
            var profile = StudioProfile.CreateDefault().WithLuaScript(script)
                .WithBinding(ControlId.LargeLeft, new(ScriptKind.Lua, Consume: true, LuaScriptId: script.Id));
            store.Save(profile);
            Check(JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, profile.Id.ToString("N") + ".json"))).RootElement.GetProperty("version").GetInt32() == 8,
                "The profile format changed.");
            var restored = store.Load(profile.Id);
            Check(restored.LuaScripts[script.Id].Origin == script.Origin, "The saved origin was lost.");
            var engine = new MacroEngine(); engine.Apply(restored); engine.SetEnabled(true); engine.Tick(default, 0, true, 0);
            Check(engine.Tick(default, PaddleButtons.LargeLeft, true, 10).RightX == short.MaxValue, "The saved move did not play.");
            Check(engine.Tick(default, 0, true, 200).RightX == 0, "The saved move did not end.");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        Console.WriteLine("SUCCESS saved moves: format 8 profiles load, keep their scripts and play.");
    }

    private static void Check(bool pass, string message) { if (!pass) throw new Exception(message); }
}
