using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;

internal static class GamePackMovesVerification
{
    private const string Flick = "output.axis('RightX', 100) wait(tuning.get('flick-ms')) output.clear()";
    private static readonly Dictionary<string, double> Defaults = [];

    internal static void Run()
    {
        string directory = Path.Combine(Path.GetTempPath(), "AccessRelay.Moves." + Guid.NewGuid().ToString("N"));
        try
        {
            AddsToExistingProfile(directory);
            RefusesUnsafeAdds(directory);
            SurvivesPackRemoval(directory);
            TunesOnePack(directory);
            UpdatesOnlyUntouchedMoves(directory);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        Console.WriteLine("SUCCESS pack moves: profile merge, button conflicts, tuning, updates, edits and pack removal.");
    }

    private static void AddsToExistingProfile(string directory)
    {
        var pack = Pack(directory, "moves", "1.0.0", 20, ("cross", Flick), ("between-legs", Flick + " -- two"));
        var trainer = new GamePackReference("trainer", "2.0.0", new string('a', 64), ImmutableDictionary<string, double>.Empty);
        var own = LuaControllerScript.Create();
        var profile = StudioProfile.CreateDefault("Mine").WithLuaScript(own)
            .WithBinding(ControlId.Y, new(ScriptKind.Lua, LuaScriptId: own.Id)) with { GamePack = trainer };
        var added = pack.AddMoves(profile, [new("scripts/cross.lua", ControlId.LargeLeft), new("scripts/between-legs.lua")],
            new Dictionary<string, double> { ["flick-ms"] = 40 });
        Equal(profile.Id, added.Id); Equal(trainer, added.GamePack); Equal(own, added.LuaScripts[own.Id]);
        Equal(profile.Bindings[ControlId.Y], added.Bindings[ControlId.Y]);
        Equal(3, added.LuaScripts.Count); Equal(2, added.Bindings.Count); Equal(false, added.ScriptsEnabled);
        var cross = Move(added, "scripts/cross.lua");
        Equal(new ScriptBinding(ScriptKind.Lua, Consume: true, LuaScriptId: cross.Id), added.Bindings[ControlId.LargeLeft]);
        Equal(40d, cross.Tuning["flick-ms"]); Equal(Flick, cross.Source);
        Equal("moves pack · Between legs", Move(added, "scripts/between-legs.lua").Name);
        Equal(true, pack.Manifest.HasMoves); Equal("Cross", GamePackMoves.List(pack)[0].Label);
        Equal(false, (pack.Manifest with { TrainingAdapter = "other" }).HasMoves);
        Equal(false, (pack.Manifest with { Runtime = new("a", "b", "c", "d", "e") }).HasMoves);
        Equal(false, (pack.Manifest with { Assets = [] }).HasMoves);
        Equal(true, pack.AddMoves(profile with { ScriptsEnabled = true }, [new("scripts/cross.lua")], Defaults).ScriptsEnabled);
    }

    private static void RefusesUnsafeAdds(string directory)
    {
        var pack = Pack(directory, "refuse", "1.0.0", 20, ("cross", Flick), ("spin", Flick), ("hop", Flick));
        var own = LuaControllerScript.Create();
        var profile = StudioProfile.CreateDefault().WithLuaScript(own).WithBinding(ControlId.LargeLeft, new(ScriptKind.Lua, LuaScriptId: own.Id));
        Expect("Lower left paddle", () => pack.AddMoves(profile, [new("scripts/cross.lua", ControlId.LargeLeft)], Defaults));
        Expect("Lower right paddle", () => pack.AddMoves(profile,
            [new("scripts/cross.lua", ControlId.LargeRight), new("scripts/spin.lua", ControlId.LargeRight)], Defaults));
        Expect("Choose at least one move", () => pack.AddMoves(profile, [], Defaults));
        Expect("not in this pack", () => pack.AddMoves(profile, [new("scripts/none.lua")], Defaults));
        Expect("already in this profile", () => pack.AddMoves(pack.AddMoves(profile, [new("scripts/cross.lua")], Defaults), [new("scripts/cross.lua")], Defaults));
        Expect("already in this profile", () => pack.AddMoves(profile, [new("scripts/cross.lua"), new("scripts/cross.lua")], Defaults));
        for (int i = 1; i < LuaControllerScript.MaxScripts - 1; i++) profile = profile.WithLuaScript(LuaControllerScript.Create());
        Expect("Remove 2 scripts", () => pack.AddMoves(profile, [new("scripts/cross.lua"), new("scripts/spin.lua"), new("scripts/hop.lua")], Defaults));
        Equal(LuaControllerScript.MaxScripts, pack.AddMoves(profile, [new("scripts/cross.lua")], Defaults).LuaScripts.Count);
    }

    private static void SurvivesPackRemoval(string directory)
    {
        var first = Pack(directory, "gone-one", "1.0.0", 20, ("cross", Flick));
        var second = Pack(directory, "gone-two", "1.0.0", 20, ("cross", Flick.Replace("100", "-100")));
        var store = new ProfileStore(Path.Combine(directory, "profiles"));
        var plain = StudioProfile.CreateDefault(); store.Save(plain);
        Equal(6, FormatVersion(store, plain.Id));
        var profile = first.AddMoves(plain, [new("scripts/cross.lua", ControlId.LargeLeft)], Defaults);
        profile = second.AddMoves(profile, [new("scripts/cross.lua", ControlId.LargeRight)], Defaults);
        store.Save(profile);
        Equal(8, FormatVersion(store, plain.Id));
        Directory.Delete(first.DirectoryPath, true); Directory.Delete(second.DirectoryPath, true);
        var restored = store.Load(plain.Id);
        Equal(Move(profile, "scripts/cross.lua", "gone-one").Origin, Move(restored, "scripts/cross.lua", "gone-one").Origin);
        var engine = new MacroEngine(); engine.Apply(restored); engine.SetEnabled(true); engine.Tick(default, 0, true, 0);
        Equal(short.MaxValue, engine.Tick(default, PaddleButtons.LargeLeft, true, 10).RightX);
        engine.Tick(default, 0, true, 200);
        Equal(true, engine.Tick(default, PaddleButtons.LargeRight, true, 210).RightX < -32000);
    }

    private static void TunesOnePack(string directory)
    {
        var dribble = Pack(directory, "tune-one", "1.0.0", 20, ("cross", Flick), ("spin", Flick));
        var post = Pack(directory, "tune-two", "1.0.0", 20, ("cross", Flick));
        var profile = post.AddMoves(dribble.AddMoves(StudioProfile.CreateDefault(), [new("scripts/cross.lua")], Defaults), [new("scripts/cross.lua")], Defaults);
        var edited = Move(profile, "scripts/cross.lua", "tune-one") with { Source = "wait(tuning.get('flick-ms'))" };
        var tuned = dribble.TuneMoves(profile.WithLuaScript(edited), new Dictionary<string, double> { ["flick-ms"] = 80 });
        Equal(80d, Move(tuned, "scripts/cross.lua", "tune-one").Tuning["flick-ms"]);
        Equal(edited.Source, Move(tuned, "scripts/cross.lua", "tune-one").Source);
        Equal(60d, Move(tuned, "scripts/cross.lua", "tune-two").Tuning["flick-ms"]);
        // Every move of one pack shares its tuning, so adding another keeps them in step.
        var more = dribble.AddMoves(tuned, [new("scripts/spin.lua")], new Dictionary<string, double> { ["flick-ms"] = 100 });
        Equal(100d, Move(more, "scripts/cross.lua", "tune-one").Tuning["flick-ms"]);
        // An edited move stays; adding it again gives a fresh copy beside it.
        var copied = dribble.AddMoves(tuned, [new("scripts/cross.lua")], Defaults);
        var copies = copied.LuaScripts.Values.Where(script => script.Origin?.PackId == "tune-one").ToArray();
        Equal(2, copies.Length); Equal(1, copies.Count(script => script.Source == Flick)); Equal(1, copies.Count(script => script.Source == edited.Source));
        Equal(2, copies.Select(script => script.Name).Distinct().Count());
        Expect("no moves from this pack", () => dribble.TuneMoves(StudioProfile.CreateDefault(), Defaults));
    }

    private static void UpdatesOnlyUntouchedMoves(string directory)
    {
        var old = Pack(directory, "update", "1.0.0", 20, ("cross", Flick), ("spin", Flick), ("removed", Flick));
        var next = Pack(directory, "update", "1.1.0", 50, ("cross", Flick + " -- better"), ("spin", Flick + " -- better"));
        var profile = old.AddMoves(StudioProfile.CreateDefault(), [new("scripts/cross.lua", ControlId.LargeLeft), new("scripts/spin.lua", ControlId.LargeRight),
            new("scripts/removed.lua", ControlId.SmallLeft)], new Dictionary<string, double> { ["flick-ms"] = 22 });
        var edited = Move(profile, "scripts/spin.lua") with { Source = "wait(5)" };
        profile = profile.WithLuaScript(edited);
        var update = next.UpdateMoves(profile);
        Equal((1, 1, 1), (update.Updated, update.KeptEdited, update.KeptMissing));
        var cross = Move(update.Profile, "scripts/cross.lua");
        Equal(Flick + " -- better", cross.Source); Equal("1.1.0", cross.Origin!.Version);
        Equal(50d, cross.Tuning["flick-ms"]);
        Equal(true, profile.Bindings.OrderBy(b => b.Key).SequenceEqual(update.Profile.Bindings.OrderBy(b => b.Key)));
        Equal(edited, Move(update.Profile, "scripts/spin.lua"));
        Equal(Move(profile, "scripts/removed.lua"), Move(update.Profile, "scripts/removed.lua"));
        Expect("newer", () => old.UpdateMoves(update.Profile));
        Expect("Update moves", () => next.TuneMoves(profile, Defaults));
        // The range moves off the old steps: 2 ms steps from 20 become 2 ms steps from 21.
        var shifted = Pack(directory, "update", "1.2.0", 21, ("cross", Flick));
        var snapped = shifted.UpdateMoves(old.AddMoves(StudioProfile.CreateDefault(), [new("scripts/cross.lua")], new Dictionary<string, double> { ["flick-ms"] = 40 }));
        Equal(41d, Move(snapped.Profile, "scripts/cross.lua").Tuning["flick-ms"]);
    }

    private static LuaControllerScript Move(StudioProfile profile, string path, string? pack = null) =>
        profile.LuaScripts.Values.Single(script => script.Origin?.Path == path && (pack is null || script.Origin.PackId == pack));
    private static int FormatVersion(ProfileStore store, Guid id) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(store.DirectoryPath, id.ToString("N") + ".json"))).RootElement.GetProperty("version").GetInt32();

    private static GamePackDefinition Pack(string root, string id, string version, int minimum, params (string Name, string Source)[] scripts)
    {
        string folder = Path.Combine(root, id + "@" + version); Directory.CreateDirectory(Path.Combine(folder, "scripts"));
        var assets = scripts.Select(script =>
        {
            byte[] bytes = Encoding.UTF8.GetBytes(script.Source); File.WriteAllBytes(Path.Combine(folder, "scripts", script.Name + ".lua"), bytes);
            return new GamePackAsset("scripts/" + script.Name + ".lua", GamePackAssetKind.Lua, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        });
        var manifest = new GamePackManifest { Id = id, Version = version, Name = id + " pack", Description = "Test moves.", License = "0BSD", GameId = "test-game",
            Assets = [.. assets], Tuning = [new("flick-ms", "Flick length", GamePackTuningKind.Range, minimum, minimum + 180, 2, minimum + 40, [])] };
        string path = Path.Combine(folder, "pack.json"); File.WriteAllText(path, JsonSerializer.Serialize(manifest, GamePackDefinition.Json));
        return GamePackDefinition.Read(path);
    }

    private static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}; got {actual}."); }
    private static void Expect(string message, Action action)
    {
        try { action(); }
        catch (InvalidOperationException error) when (error.Message.Contains(message, StringComparison.Ordinal)) { return; }
        catch (InvalidDataException error) when (error.Message.Contains(message, StringComparison.Ordinal)) { return; }
        throw new Exception("Expected a message containing: " + message);
    }
}
