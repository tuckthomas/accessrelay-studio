using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using AccessRelayStudio.Desktop;

internal static class PolicyChecks
{
    internal static void Run(string root)
    {
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine($"PASS {++passed} {label}");
        }
        void Refuse(Action operation, string label)
        {
            try { operation(); }
            catch (InvalidDataException) { Check(true, label); return; }
            throw new InvalidOperationException(label);
        }
        var profile = Guid.NewGuid();
        string key = "primary";
        string path = Path.Combine(root, "AccessRelay.db");
        using var db = DesktopHistoryDatabase.Open(path, "policy");
        var files = new VisionSettingsStore(Path.Combine(root, "profiles"));
        var settings = VisionSettings.Default.WithFeedbackCorrection("unrelated", -3.5).WithFeedbackCorrection(key, 2);
        files.Save(profile, settings);
        var revision = files.HistoryRevision(profile);
        var scope = new HistoryScope("fixture", profile.ToString(), "mode", key, "profile-r1", "host", "pack", "game", "model");
        var policy = db.Policy(scope);
        var now = DateTimeOffset.UtcNow;
        JsonElement Args(bool automatic, double proposed = 3.5) => JsonSerializer.SerializeToElement(new
            { revisionToken = policy.Token(scope, 2, revision), currentMs = 2, proposedMs = proposed, automatic });
        var proposal = Args(false);
        Check(!policy.AllowApply && !policy.AllowRollback && policy.UndoId == null, "observation defaults");
        Refuse(() => policy.Validate(scope, settings, 2, revision, false, Args(true), now), "automatic application disabled");
        Refuse(() => policy.Validate(scope with { ProfileRevision = "r2" }, settings, 2, revision, false, proposal, now), "stale profile");
        Refuse(() => policy.Validate(scope with { ModelHash = "new" }, settings, 2, revision, false, proposal, now), "changed model");
        Refuse(() => policy.Validate(scope with { GameBuild = null }, settings, 2, revision, false, proposal, now), "unidentified game");
        Refuse(() => policy.Validate(scope, settings, 2, revision, false, Args(false, 4.01), now), "oversized adjustment");
        Check(!db.Supports(scope, ["a","b","c","d"], 120) && files.HistoryRevision(profile) == revision,
            "no evidence and no settings written");
        var target = policy.Validate(scope, settings, 2, revision, false, proposal, now);
        target.Validate();
        files.Save(profile, target);
        var saved = files.HistoryRevision(profile);
        Check(files.Load(profile).FeedbackCorrection(key, true) == 3.5 && saved != revision, "persisted adjustment");
        HistoryEvent Audit(string id, double old, double value, string? reverses) => new(id, "CalibrationHistory", scope.Owner,
            HistoryLane.Keep, 1, now, null, null, null, JsonSerializer.SerializeToUtf8Bytes(new
            {
                profileId = scope.ProfileId, modeKey = scope.ModeKey, configurationKey = key, changeId = id, setting = "timing",
                oldValueMs = old, newValueMs = value, appliedValueMs = value, saveOutcome = "persisted", reversesId = reverses,
                actor = reverses == null ? "user" : "rollback"
            }));
        string id = HistoryIds.Change("fixture-1", "timing");
        var applied = policy with { Revision = "updated", AllowApply = true, UndoId = id, PreviousMs = 2, AppliedMs = 3.5,
            HadOverride = true, LastAppliedUtc = now, SavedRevision = saved };
        db.SavePolicy(scope, applied, Audit(id, 2, 3.5, null));
        applied = db.Policy(scope);
        JsonElement Undo(bool automatic) => JsonSerializer.SerializeToElement(new
            { revisionToken = applied.Token(scope, 3.5, saved), undoId = id, automatic });
        Refuse(() => applied.Validate(scope, target, 3.5, saved, true, Undo(true), now.AddDays(2)), "separate automatic rollback opt-in");
        var optIn = applied with { AllowRollback = true };
        Refuse(() => optIn.Validate(scope, target, 3.5, saved, true, Undo(true), now.AddHours(23)), "automatic rollback cooldown");
        var reverted = optIn.Validate(scope, target, 3.5, saved, true, Undo(true), now.AddDays(1));
        files.Save(profile, reverted);
        db.SavePolicy(scope, applied with { UndoId = null, Revision = "reversed" }, Audit(HistoryIds.Change("fixture-2","timing"),3.5,2,id));
        var actual = files.Load(profile);
        Check(actual.FeedbackCorrection(key, true) == 2 && actual.FeedbackCorrection("unrelated", true) == -3.5 &&
            db.Policy(scope).UndoId == null, "exact target restored without changing other settings");
        using var read = DesktopHistoryDatabase.Connect(path, true);
        Check(DesktopHistoryDatabase.Scalar(read, """
            SELECT count(*) FROM HistoryEvents a JOIN HistoryEvents b ON a.eventId=json_extract(b.fields,'$.reversesId')
            WHERE json_extract(a.fields,'$.oldValueMs')=2 AND json_extract(a.fields,'$.appliedValueMs')=3.5
              AND json_extract(b.fields,'$.oldValueMs')=3.5 AND json_extract(b.fields,'$.appliedValueMs')=2
              AND json_extract(b.fields,'$.actor')='rollback' AND a.owner=b.owner AND b.sequence>a.sequence
            """) is 1L, "SQL audit links both sides of reversal");
        var removed = (applied with { HadOverride = false }).Validate(scope, target, 3.5, saved, true, Undo(false), now);
        Check(removed.FeedbackTimingCorrections?.ContainsKey(key) == false, "undo removes override if originally absent");
        files.Save(profile, target.WithFeedbackCorrection(key, -1));
        Refuse(() => applied.Validate(scope, files.Load(profile), -1, files.HistoryRevision(profile), true, Undo(false), now), "newer manual edit");
        Check(files.Load(profile).FeedbackCorrection(key,true) == -1, "manual value preserved");
        db.Finish();
        Console.WriteLine($"SUCCESS {passed} host policy checks");
    }
}
