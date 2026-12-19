using System.Collections.Immutable;
using EliteScriptStudio.Core;

// Historical fixtures exercise old profile playback/import compatibility.
// Production CreateDefault creates an empty Lua-only controller profile.
internal static class LegacyProfiles
{
    // Synthetic complete input table. Use different durations from any shipping preset.
    internal static readonly ScriptTiming Sample = new(0, 0, 500, 80, 48, 120, 64, 240, 0, -32767);
    internal static StudioProfile CreateDefault(string name = "PC Profile") => new()
    {
        Id = Guid.NewGuid(), Name = name,
        Timings = Enum.GetValues<ShotVariant>().ToImmutableDictionary(key => key,
            key => Sample with { DownHold = 500 + (int)key }),
        Bindings = new Dictionary<ControlId, ScriptBinding>
        {
            [ControlId.LargeRight] = new(ScriptKind.Rhythm), [ControlId.LargeLeft] = new(ScriptKind.IntentionalMiss),
            [ControlId.SmallRight] = new(ScriptKind.Moving), [ControlId.SmallLeft] = new(ScriptKind.Stepback)
        }.ToImmutableDictionary()
    };
}
