using System.Text.Json;

namespace AccessRelayStudio.Core;

public interface IControllerPoseProvider
{
    IControllerPoseSignal? CreateSignal(string actionId);
}

public interface IControllerPoseSignal
{
    void Observe(in VisionSceneInput frame, VisionScenePerson subject, long source);
    double Read(long ticks);
}

// Resolve only Studio-generated step bodies. Never rewrite a saved profile on disk.
internal static class ControllerActionResolver
{
    private const string Header = "-- @accessrelay-chain: ";
    internal static IReadOnlyList<(int Number, string PluginId, string ActionId)> Steps(string source)
    {
        var result = new List<(int, string, string)>();
        if (!source.StartsWith(Header, StringComparison.Ordinal)) return result;
        try
        {
            using var doc = JsonDocument.Parse(source.Split('\n', 2)[0][Header.Length..]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            int number = 0;
            foreach (var step in doc.RootElement.EnumerateArray())
            {
                number++;
                if (step.ValueKind == JsonValueKind.Object && step.TryGetProperty("kind", out var kind)
                        && kind.ToString() == "pluginLua" && step.TryGetProperty("pluginId", out var id)
                    && step.TryGetProperty("actionId", out var action)) result.Add((number, id.ToString(), action.ToString()));
            }
        }
        catch (JsonException) { }
        return result;
    }

    /// <summary>Every installed action once. A moved action hides the copy in the add-on it came from.</summary>
    internal static IEnumerable<(IVisionGamePlugin Plugin, PluginControllerAction Action)> Actions(IReadOnlyList<IVisionGamePlugin> plugins)
    {
        var all = plugins.SelectMany(p => p.ControllerActions.Select(a => (Plugin: p, Action: a))).ToArray();
        return all.Where(old => !all.Any(moved => moved.Action.FormerPluginId == old.Plugin.Id && moved.Action.Id == old.Action.Id));
    }

    private static bool Owns(IVisionGamePlugin plugin, PluginControllerAction action, string pluginId, string actionId) =>
        action.Id == actionId && (plugin.Id == pluginId || action.FormerPluginId == pluginId);

    /// <summary>The saved steps with the add-on that supplies each one now.</summary>
    internal static IEnumerable<(string PluginId, string ActionId)> Steps(string source, IReadOnlyList<IVisionGamePlugin> plugins)
    {
        var actions = Actions(plugins).ToArray();
        return Steps(source).Select(step => (actions.FirstOrDefault(a => Owns(a.Plugin, a.Action, step.PluginId, step.ActionId)).Plugin?.Id
            ?? step.PluginId, step.ActionId));
    }

    internal static StudioProfile Resolve(StudioProfile profile, IReadOnlyList<IVisionGamePlugin> plugins)
    {
        var actions = Actions(plugins).Where(a => a.Action.Script != null)
            .Select(a => (a.Plugin, a.Action, Script: a.Action.Script!)).ToArray();
        var result = profile;
        foreach (var script in profile.LuaScripts.Values)
        {
            var signals = new Dictionary<string, IControllerPoseSignal>();
            var tuning = script.Tuning;
            string Use(IVisionGamePlugin plugin, string action, LuaControllerScript installed)
            {
                if (plugin is IControllerPoseProvider provider && provider.CreateSignal(action) is { } signal)
                    signals[plugin.Id] = signal;
                var settings = profile.LuaScripts.GetValueOrDefault(installed.Id)?.Tuning;
                foreach (var (key, value) in installed.Tuning)
                    tuning = tuning.SetItem(key, settings?.GetValueOrDefault(key, tuning.GetValueOrDefault(key, value))
                        ?? tuning.GetValueOrDefault(key, value));
                return installed.Source;
            }

            string source = script.Source;
            var direct = actions.FirstOrDefault(a => a.Script.Id == script.Id);
            if (direct.Script != null)
                source = Use(direct.Plugin, direct.Action.Id, direct.Script);
            else if (source.StartsWith(Header, StringComparison.Ordinal))
            {
                var lines = source.Replace("\r\n", "\n").Split('\n').ToList();
                int cursor = 1;
                foreach (var (number, id, action) in Steps(source))
                {
                    int start = lines.FindIndex(cursor, line => line.StartsWith($"-- Step {number}: ", StringComparison.Ordinal));
                    if (start < 0 || start + 1 >= lines.Count || lines[start + 1] != "do") continue;
                    int end = lines.IndexOf("end", start + 2);
                    if (end < 0) continue;
                    var match = actions.FirstOrDefault(a => Owns(a.Plugin, a.Action, id, action));
                    var body = match.Script == null ? "action.unavailable()"
                        : Use(match.Plugin, match.Action.Id, match.Script);
                    lines.RemoveRange(start + 2, end - start - 2);
                    var replacement = body.Replace("\r\n", "\n").TrimEnd().Split('\n');
                    lines.InsertRange(start + 2, replacement.Select(line => "    " + line));
                    cursor = start + 2 + replacement.Length;
                }
                source = string.Join('\n', lines);
            }
            result = result.WithLuaScript(script with { Source = source, Tuning = tuning, PoseSignals = signals });
        }
        return result;
    }
}
