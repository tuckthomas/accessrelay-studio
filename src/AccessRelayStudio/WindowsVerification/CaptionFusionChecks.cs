using AccessRelayStudio.Core;

internal static class CaptionFusionChecks
{
    internal static void Run()
    {
        var f = new CaptionFusion();
        var settings = new CaptionSettings().Checked();
        float[] a = [1, 0, 0], b = [0, 1, 0], c = [0, 0, 1];
        long count = 0;
        LiveCaption? Say(string[] lit, float[] vector, bool self = false, int quality = 20, bool final = true, long? id = null) =>
            f.Accept(new(id ?? ++count, 100, 1100, "", "switch", final, null, 12, DateTimeOffset.Now, 1100),
                settings, lit, vector, 900, quality, self);
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException($"Caption fusion failed: {reason}");
        }
        Check(Say([], a)?.Formatted == "[Speaker 1]: switch", "anonymous voice");
        Check(Say([], a)?.Speaker == "Speaker 1", "stable unlabelled voice");
        Check(Say(["North"], a)?.Speaker == "North" && f.Lines().All(l => l.Speaker == "North"), "retroactive attribution");
        Check(Say(["South"], b)?.Speaker == "South", "visual enrollment");
        Check(Say(["North", "South"], b)?.Speaker == "South", "match lit voices");
        Check(Say(["East"], c)?.Speaker == "East", "third voice");
        Check(Say(["North", "South"], c)?.Speaker == "North / South", "exclude unseen voice");
        Check(Say(["North", "South"], [.7071f, .7071f, 0])?.Speaker == "North / South", "ambiguous match");
        for (int i = 0; i < 10; i++) Say(["North"], b);
        Check(Say([], a)?.Speaker == "North" && Say([], b)?.Speaker == "South", "reject outliers");
        Say(["West"], a, quality: 1);
        Check(!f.Speakers.Single(v => v.Name == "West").CanPin, "quality gate");
        Check(Say(["North"], a, true) == null, "suppress self");
        settings = settings with { Self = "you" };
        Check(Say(["North"], a, true)?.Speaker == "You", "label self");
        settings = settings with { Recognition = false };
        Check(Say([], a)?.Speaker == "Speaker" && Say(["South"], a)?.Speaker == "South", "visual only");
        settings = settings with { RequireIndicator = true };
        Check(Say([], a) == null, "indicator gate");
        Say(["East"], [], final: false, id: 1000);
        Say(["East"], [], final: false, id: 1000);
        Say(["East"], [], id: 1000);
        Check(f.Lines().Count(l => l.Id == 1000) == 1 && f.Lines().Last().Final, "replace partial");
        int east = f.Speakers.Single(v => v.Name == "East").Id;
        f.Manage("rename", east, "Friend");
        Check(f.Lines().Last().Speaker == "Friend", "rename");
        f.Manage("pin", east);
        f.Manage("hide", east);
        Check(f.Lines().All(l => l.Speaker != "Friend"), "hide");
        f.Manage("merge", f.Speakers.Single(v => v.Name == "West").Id, target: east);
        Check(Say(["West"], []) == null, "merged alias");
        f.Reset(f.Friends);
        Check(!f.Lines().Any() && f.Speakers is [{ Name: "Friend", Pinned: true }], "only opted-in profile survives");
        f.Manage("pin", f.Speakers.Single().Id);
        Check(f.Friends.Length == 0, "delete profile");
        for (int i = 0; i < 600; i++) Say(["East"], []);
        Check(f.Lines().Count() == 500, "bounded transcript");
        Console.WriteLine("PASS caption attribution, quality gates, self speech, session privacy, aliases and partials.");
    }
}
