using System.Diagnostics;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

// A snapshot is taken at capture start. No preference reads, file probes or
// model downloads occur inside the frame loop.
internal sealed class RtmoPolicy
{
    private readonly Dictionary<string, RtmoPlan> _plans = new(StringComparer.Ordinal);
    internal RtmoPolicy(RtmoLibrary library, IEnumerable<PoseGame> games, VisionExecutionProvider provider)
    {
        var preferences = library.Preferences();
        var report = library.Results(provider);
        var installed = RtmoModel.All.Where(library.Present).ToArray();
        foreach (var game in games)
        {
            var choice = preferences.Choice(game);
            var candidates = Rank(choice, game.IntervalMs, report?.Samples ?? [], installed);
            _plans[game.PluginId] = new(library, game, choice == "auto", candidates);
        }
    }

    internal RtmoPlan? For(string? id) => id is null ? null : _plans.GetValueOrDefault(id);

    internal (RtmoPlan? Primary, RtmoPlan? Movement) Routes(string? primary, string? companion, bool detectionEnabled)
    {
        var main = For(primary);
        var other = For(companion);
        if (other is null) return (main, null);
        if (!detectionEnabled || main is null || main.Game.Key != other.Game.Key || ReferenceEquals(main, other))
            return (other, null);
        // Matching fixed models share one runner. Automatic choices with different
        // budgets need independent slowdown counters and fallback decisions.
        bool samePolicy = main.Automatic == other.Automatic && (!main.Automatic || main.Game.IntervalMs == other.Game.IntervalMs);
        if (main.Candidates[0] == other.Candidates[0] && (samePolicy || main.Candidates.Length == 1)) return (main, null);
        return (main, other);
    }

    internal static RtmoModel[] Rank(string choice, int interval, RtmoTiming[] timings, RtmoModel[] installed)
    {
        // Tiny is always available from the original, verified game dependency.
        var models = RtmoModel.All.Reverse().Where(model => model != RtmoModel.Tiny && installed.Contains(model) &&
            (choice == "auto" ? timings.Any(t => t.Id == model.Id && t.Hash == model.Hash && t.P95Ms > 0 &&
                t.P95Ms <= interval && t.Count >= 20) : choice == model.Id));
        return [.. models, RtmoModel.Tiny];
    }
}

internal sealed record RtmoPlan(RtmoLibrary Library, PoseGame Game, bool Automatic, RtmoModel[] Candidates)
{
    internal VisionAnalysisModels Open(VisionCaptureModelSet set, VisionExecutionProvider provider, string root,
        bool poseOnly = false, int index = 0)
    {
        var candidate = Candidates[index];
        return new(set, provider, root, poseOnly: poseOnly, rtmo: candidate == RtmoModel.Tiny
            ? null : new RtmoSelection(Library, candidate));
    }

    internal VisionAnalysisModels OpenCapture(VisionCaptureModelSet set, VisionExecutionProvider provider, string root)
    {
        for (int i = 0; ; i++)
        {
            try { return Open(set, provider, root, index: i); }
            catch (Exception e) when (i + 1 < Candidates.Length)
            { Trace.TraceWarning("Could not load {0} for capture. {1}", Candidates[i].Id, e.Message); }
        }
    }
}
