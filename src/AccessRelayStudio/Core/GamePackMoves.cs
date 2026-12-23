using System.Collections.Immutable;

namespace AccessRelayStudio.Core;

internal sealed record GamePackMove(string Path, ControlId? Control = null);
internal sealed record GamePackMoveOption(string Path, string Label);
internal sealed record GamePackMoveUpdate(StudioProfile Profile, int Updated, int KeptEdited, int KeptMissing);

/// <summary>Adds a pack's Lua files to a profile the player already uses. Each copy records where it came from,
/// so it keeps working without the pack and can be tuned or updated later. Edited copies are never replaced.</summary>
internal static class GamePackMoves
{
    internal static ImmutableArray<GamePackMoveOption> List(GamePackDefinition pack) =>
        [.. pack.Manifest.Assets.Where(asset => asset.Kind == GamePackAssetKind.Lua).Select(asset => new GamePackMoveOption(asset.Path, Label(asset.Path)))];

    internal static StudioProfile AddMoves(this GamePackDefinition pack, StudioProfile profile, IReadOnlyList<GamePackMove> moves,
        IReadOnlyDictionary<string, double> tuning)
    {
        if (moves.Count == 0) throw new InvalidOperationException("Choose at least one move to add.");
        int excess = profile.LuaScripts.Count + moves.Count - LuaControllerScript.MaxScripts;
        if (excess > 0)
            throw new InvalidOperationException($"A controller profile can hold {LuaControllerScript.MaxScripts} scripts. Remove {excess} {(excess == 1 ? "script" : "scripts")} first.");
        var values = pack.Manifest.ResolveTuning(tuning);
        var updated = profile;
        foreach (var move in moves)
        {
            var asset = Asset(pack, move.Path) ?? throw new InvalidDataException("That move is not in this pack: " + move.Path);
            string label = Label(move.Path);
            var copies = updated.LuaScripts.Values.Where(script => IsFrom(pack, script) && script.Origin!.Path == move.Path).ToArray();
            if (copies.Any(script => !IsEdited(script)))
                throw new InvalidOperationException(label + " is already in this profile. Change its button in Button mapping.");
            var source = pack.Lua(asset, values);
            string name = $"{pack.Manifest.Name} · {label}{(copies.Length == 0 ? "" : $" ({copies.Length + 1})")}";
            var script = source with
            {
                Id = updated.LuaScripts.ContainsKey(source.Id) ? Guid.NewGuid() : source.Id,
                Name = name.Length <= 80 ? name : name[^80..],
                Origin = Origin(pack, move.Path, source)
            };
            updated = updated.WithLuaScript(script);
            if (move.Control is not { } control) continue;
            if (updated.GetBinding(control).Script != ScriptKind.Passthrough)
                throw new InvalidOperationException(ControlMap.Label(control) + " already has a mapping. Choose another button, or clear it in Button mapping first.");
            updated = updated.WithBinding(control, new(ScriptKind.Lua, Consume: true, LuaScriptId: script.Id));
        }
        updated = Tune(pack, updated, values);
        updated.Validate(); return updated;
    }

    internal static StudioProfile TuneMoves(this GamePackDefinition pack, StudioProfile profile, IReadOnlyDictionary<string, double> tuning)
    {
        var values = pack.Manifest.ResolveTuning(tuning);
        var moves = profile.LuaScripts.Values.Where(script => IsFrom(pack, script)).ToArray();
        if (moves.Length == 0) throw new InvalidOperationException("This profile has no moves from this pack.");
        if (!moves.Any(script => IsCurrent(pack, script)))
            throw new InvalidOperationException("These moves came from another version of the pack. Choose Update moves first.");
        return Tune(pack, profile, values);
    }

    internal static GamePackMoveUpdate UpdateMoves(this GamePackDefinition pack, StudioProfile profile)
    {
        int updated = 0, edited = 0, missing = 0;
        var scripts = profile.LuaScripts;
        foreach (var script in profile.LuaScripts.Values.Where(script => IsFrom(pack, script) && !IsCurrent(pack, script)))
        {
            if (GamePackVersions.Order.Compare(script.Origin!.Version, pack.Manifest.Version) > 0)
                throw new InvalidOperationException("This profile already uses a newer version of these moves.");
            if (IsEdited(script)) { edited++; continue; }
            if (Asset(pack, script.Origin.Path) is not { } asset) { missing++; continue; }
            var source = pack.Lua(asset, pack.Manifest.FitTuning(script.Tuning));
            // Keeping the ID keeps the button.
            scripts = scripts.SetItem(script.Id, script with { Source = source.Source, Tuning = source.Tuning, Origin = Origin(pack, asset.Path, source) });
            updated++;
        }
        var result = profile with { LuaScripts = scripts };
        result.Validate(); return new(result, updated, edited, missing);
    }

    internal static bool IsEdited(LuaControllerScript script) =>
        script.Origin is { } origin && !string.Equals(ReplayIdentity.SourceSha256(script), origin.SourceSha256, StringComparison.OrdinalIgnoreCase);

    internal static string Label(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path).Replace('-', ' ').Replace('_', ' ');
        return char.ToUpperInvariant(name[0]) + name[1..];
    }

    private static StudioProfile Tune(GamePackDefinition pack, StudioProfile profile, ImmutableDictionary<string, double> values) => profile with
    {
        LuaScripts = profile.LuaScripts.SetItems(profile.LuaScripts.Where(pair => IsCurrent(pack, pair.Value))
            .Select(pair => KeyValuePair.Create(pair.Key, pair.Value with { Tuning = values })))
    };
    private static GamePackAsset? Asset(GamePackDefinition pack, string path) =>
        pack.Manifest.Assets.FirstOrDefault(asset => asset.Kind == GamePackAssetKind.Lua && asset.Path == path);
    private static bool IsFrom(GamePackDefinition pack, LuaControllerScript script) => script.Origin?.PackId == pack.Manifest.Id;
    private static bool IsCurrent(GamePackDefinition pack, LuaControllerScript script) =>
        IsFrom(pack, script) && string.Equals(script.Origin!.ManifestSha256, pack.ManifestSha256, StringComparison.OrdinalIgnoreCase);
    private static LuaScriptOrigin Origin(GamePackDefinition pack, string path, LuaControllerScript source) =>
        new(pack.Manifest.Id, pack.Manifest.Version, pack.ManifestSha256, path, ReplayIdentity.SourceSha256(source));
}
