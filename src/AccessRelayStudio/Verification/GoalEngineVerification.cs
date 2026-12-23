using AccessRelayStudio.Core;

internal static class GoalEngineVerification
{
    internal static void Run()
    {
        PlayGoal first = new("first", 2), second = new("second");
        PlayOption Option(string id, double value = 0, string[]? breaks = null, params (string Kind, double Help)[] helps) =>
            new(id, id, value) { Helps = helps.ToDictionary(h => h.Kind, h => h.Help), Breaks = breaks ?? [] };

        var engine = new GoalEngine([first, second]);
        var a = Option("a", helps: ("first", .3));
        var b = Option("b", helps: ("second", 1));
        var idle = Option("idle", .5);
        Check(engine.Choose([b, idle, a]) is { Option.Id: "a" } top && top.Goal == first, "A lower goal went before a higher one.");
        Check(engine.Choose([b, idle]) is { Option.Id: "b" } next && next.Goal == second, "A lower goal lost a turn the higher one could not use.");
        Check(engine.Choose([idle]) is { Option.Id: "idle", Goal: null }, "Nothing was done when no option served a goal.");
        Check(engine.Choose([]) is null, "A choice was made without options.");

        var forbidden = Option("forbidden", 1, ["first"], ("second", 1));
        Check(engine.Choose([forbidden, idle]) is { Option.Id: "idle" }, "An option that breaks a goal was chosen.");
        engine.Count("first"); engine.Count("unknown");
        Check(engine.Progress("first") == 1 && !engine.Finished, "Progress was miscounted.");
        engine.Count("first");
        Check(engine.Choose([forbidden, a]) is { Option.Id: "forbidden" }, "A finished goal still held a turn or ruled an option out.");
        Check(!engine.Finished, "A goal without an amount finished.");
        engine.NewGame();
        Check(engine.Progress("first") == 0 && engine.Choose([forbidden, a]) is { Option.Id: "a" }, "A goal counted per game did not start over.");

        var total = new GoalEngine([new("total", 3, AcrossGames: true)]);
        total.Count("total", 2); total.NewGame(); total.Count("total");
        Check(total.Finished, "A goal across games lost its count.");

        var steady = new GoalEngine([second]);
        PlayOption Left(double help) => Option("left", helps: ("second", help));
        PlayOption Right(double help) => Option("right", helps: ("second", help));
        steady.Choose([Left(.5), Right(.4)]);
        Check(steady.Choose([Left(.5), Right(.55)]) is { Option.Id: "left" }, "A tiny difference changed the choice.");
        Check(steady.Choose([Left(.5), Right(.7)]) is { Option.Id: "right" }, "A clearly better option was ignored.");
        Check(steady.Choose([Left(.5)]) is { Option.Id: "left" }, "An option that is gone was kept.");

        Rejects([new("a"), new("a")]); Rejects([new("a", 0)]); Rejects([new(" ")]);
    }

    private static void Rejects(PlayGoal[] goals)
    {
        try { _ = new GoalEngine(goals); }
        catch (ArgumentException) { return; }
        throw new Exception("An invalid list of goals was accepted.");
    }

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}
