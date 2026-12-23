namespace AccessRelayStudio.Core;

/// <summary>Something the user wants done in a game. The kind is the plugin's own name for it.
/// Without an amount the goal never finishes.</summary>
public sealed record PlayGoal(string Kind, int? Amount = null, bool AcrossGames = false);

/// <summary>One thing the player could do right now, as the plugin sees it. Helps says how much it serves
/// each kind of goal, from 0 to 1. Breaks names the kinds that rule it out. Value ranks options
/// that serve no goal, such as playing defense.</summary>
public sealed record PlayOption(string Id, string Reason, double Value = 0)
{
    public IReadOnlyDictionary<string, double> Helps { get; init; } = new Dictionary<string, double>();
    public IReadOnlyCollection<string> Breaks { get; init; } = [];
}

/// <summary>The chosen option and the goal it serves, or no goal when it only helps the game along.</summary>
public sealed record PlayChoice(PlayOption Option, PlayGoal? Goal);

/// <summary>Picks what to do next from the user's goals, highest priority first. It knows nothing about
/// any game and sends nothing to a controller. One owner calls it; it is not thread safe.</summary>
public sealed class GoalEngine
{
    // A new option must be clearly better before it replaces the current one.
    private const double Margin = .1;
    private readonly PlayGoal[] _goals;
    private readonly int[] _done;
    private string? _last;

    /// <param name="goals">In order of priority.</param>
    public GoalEngine(IEnumerable<PlayGoal> goals)
    {
        _goals = goals.ToArray();
        _done = new int[_goals.Length];
        if (_goals.Any(g => string.IsNullOrWhiteSpace(g.Kind) || g.Amount is <= 0))
            throw new ArgumentException("A goal needs a kind, and an amount above zero when it has one.");
        if (_goals.Select(g => g.Kind).Distinct(StringComparer.Ordinal).Count() != _goals.Length)
            throw new ArgumentException("Each kind of goal can be added once.");
    }

    public IReadOnlyList<PlayGoal> Goals => _goals;
    public bool Finished => _goals.Length > 0 && Enumerable.Range(0, _goals.Length).All(Done);
    public int Progress(string kind) => Array.FindIndex(_goals, g => g.Kind == kind) is >= 0 and var i ? _done[i] : 0;

    public void Count(string kind, int amount = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        int i = Array.FindIndex(_goals, g => g.Kind == kind);
        if (i >= 0) _done[i] += amount;
    }

    /// <summary>Starts goals that count per game over. Goals that add up across games keep their count.</summary>
    public void NewGame()
    {
        for (int i = 0; i < _goals.Length; i++) if (!_goals[i].AcrossGames) _done[i] = 0;
        _last = null;
    }

    /// <summary>The best allowed option for the highest unfinished goal that any of them helps.</summary>
    public PlayChoice? Choose(IReadOnlyCollection<PlayOption> options)
    {
        var open = _goals.Where((_, i) => !Done(i)).ToArray();
        var allowed = options.Where(o => !open.Any(g => o.Breaks.Contains(g.Kind))).ToArray();
        foreach (var goal in open)
            if (Best(allowed.Where(o => Help(o, goal) > 0), o => Help(o, goal)) is { } option) return new(option, goal);
        if (Best(allowed, o => o.Value) is { } other) return new(other, null);
        _last = null;
        return null;
    }

    private PlayOption? Best(IEnumerable<PlayOption> options, Func<PlayOption, double> score)
    {
        var best = options.OrderByDescending(score).ThenByDescending(o => o.Value).FirstOrDefault();
        if (best is null) return null;
        if (options.FirstOrDefault(o => o.Id == _last) is { } current && score(best) - score(current) < Margin) best = current;
        _last = best.Id;
        return best;
    }

    private bool Done(int i) => _goals[i].Amount is { } amount && _done[i] >= amount;
    private static double Help(PlayOption option, PlayGoal goal) => option.Helps.GetValueOrDefault(goal.Kind);
}
