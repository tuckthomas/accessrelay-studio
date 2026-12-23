namespace AccessRelayStudio.Core;

/// <summary>Scripts Studio offers in Button mapping. A profile gets its own copy when one is first assigned.</summary>
internal static class BuiltInScripts
{
    internal static LuaControllerScript ReviewLastShot { get; } = new(new("6f0c1f7e-3f5b-4d0e-9a53-5b1f8a2c7d10"), "Re-examine last shot", """
        -- Corrects the shot timing from the last shot's measured finish.
        -- It sends nothing to the game. Press it after the shot has finished.
        shot.review_last()
        """);

    internal static IReadOnlyList<LuaControllerScript> All { get; } = [ReviewLastShot];

    internal static LuaControllerScript? Find(Guid id) => All.FirstOrDefault(script => script.Id == id);

    internal static StudioProfile Include(StudioProfile profile, Guid id) =>
        Find(id) is { } script && !profile.LuaScripts.ContainsKey(id) ? profile.WithLuaScript(script) : profile;
}
