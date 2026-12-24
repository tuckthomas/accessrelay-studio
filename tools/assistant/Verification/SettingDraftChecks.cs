using AccessRelayStudio.Application;
using AccessRelayStudio.Core;

static class SettingDraftChecks
{
    internal static async Task Run()
    {
        using var access = new AssistantSession(); access.Configure(new(true));
        var host = new FakeContext(); var service = new StudioAssistantService(host, access);
        await Rejects(() => service.ReadTuningAsync(default), "tuningUnavailable");
        var tunables = new FakeTunables(); service.Tunables = tunables;
        SettingDraftRequest Request(string value = "40ms", string id = "buffer", string group = "stream", string reason = "42 packets arrived late.") =>
            new(group, [new(id, value)], reason);
        await service.ReadTuningAsync(default);
        await Rejects(() => service.CreateSettingDraftAsync(Request(), default), "draftsDisabled");
        access.Configure(new(true, true));
        await Rejects(() => service.CreateSettingDraftAsync(Request(group: "other"), default), "unknownGroup");
        await Rejects(() => service.CreateSettingDraftAsync(Request(id: "other"), default), "unknownSetting");
        await Rejects(() => service.CreateSettingDraftAsync(Request("400ms"), default), "invalidValue");
        await Rejects(() => service.CreateSettingDraftAsync(Request("25ms"), default), "unchanged");
        await Rejects(() => service.CreateSettingDraftAsync(Request(reason: " "), default), "invalidReason");
        await Rejects(() => service.CreateSettingDraftAsync(Request(reason: new('x', StudioAssistantService.MaximumReason + 1)), default), "invalidReason");
        await Rejects(() => service.CreateSettingDraftAsync(new("stream", [], "None"), default), "invalidChanges");
        await Rejects(() => service.CreateSettingDraftAsync(new("stream", [new("buffer", "40ms"), new("buffer", "25ms")], "Twice"), default), "invalidChanges");

        var draft = await service.CreateSettingDraftAsync(Request(), default);
        Check(tunables.Values["buffer"] == "25ms" && draft.Changes is [{ From: "25 ms", To: "40 ms" }], "A proposal changed a setting or hid its values.");
        tunables.Locked = "Close the player.";
        await Rejects(() => service.ApplyDraftFromStudioAsync(draft.Id, default), "settingsLocked");
        Check(service.SettingDrafts().Length == 1 && !service.CanUndo, "A refused change lost its proposal or offered an undo.");
        tunables.Locked = null;
        await service.ApplyDraftFromStudioAsync(draft.Id, default);
        Check(tunables.Values["buffer"] == "40ms" && tunables.Values["sound"] == "standard" && service.SettingDrafts().Length == 0
            && service.LastAppliedSettings?.Changes.Length == 1, "The reviewed change was not applied exactly.");
        tunables.Locked = "Close the player.";
        await Rejects(() => service.UndoFromStudioAsync(default), "settingsLocked");
        Check(service.CanUndo, "A refused undo was forgotten.");
        tunables.Locked = null;
        access.Configure(new()); // The user can still undo after access ends.
        await service.UndoFromStudioAsync(default);
        Check(tunables.Values["buffer"] == "25ms" && !service.CanUndo, "Undo did not restore the setting.");

        access.Configure(new(true, true));
        var stale = await service.CreateSettingDraftAsync(Request(), default);
        tunables.Values["buffer"] = "40ms";
        await Rejects(() => service.ApplyDraftFromStudioAsync(stale.Id, default), "staleContext");
        service.DiscardDraft(stale.Id); Check(service.SettingDrafts().Length == 0, "Discard kept a proposal.");
        var newer = await service.CreateSettingDraftAsync(Request("25ms"), default);
        await service.ApplyDraftFromStudioAsync(newer.Id, default);
        tunables.Values["buffer"] = "40ms"; // The user picks a value by hand.
        await Rejects(() => service.UndoFromStudioAsync(default), "staleContext");
        Check(tunables.Values["buffer"] == "40ms" && !service.CanUndo, "Undo replaced the user's newer choice.");

        // One Undo button always reverses whichever assistant change came last.
        var settings = await service.CreateSettingDraftAsync(Request("25ms"), default);
        var controls = await service.CreateDraftAsync(new([ControlId.A]), default);
        await service.ApplyDraftFromStudioAsync(settings.Id, default);
        await service.ApplyDraftFromStudioAsync(controls.Id, default);
        await service.UndoFromStudioAsync(default);
        Check(host.Profile.StickyControls.Count == 0 && tunables.Values["buffer"] == "25ms" && !service.CanUndo, "Undo reversed an older change.");
        await service.CreateSettingDraftAsync(Request(), default);
        access.Configure(new(true, true)); Check(service.SettingDrafts().Length == 0, "Renewed access kept an old proposal.");

        string guide = StudioAssistantService.TuningGuide();
        Check(guide.StartsWith("# Tune", StringComparison.Ordinal) && guide.Contains("draft_settings") && StudioAssistantService.Prompts["tune_settings"].Contains(guide), "The tuning guide is missing or kept its client metadata.");
        Console.WriteLine("PASS setting proposals: allowed values, permission, review, locks, staleness, undo order and guidance.");
    }
    static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    static async Task Rejects(Func<Task> call, string code)
    { try { await call(); } catch (AssistantException error) when (error.Code == code) { return; } throw new Exception("Expected " + code); }
}

sealed class FakeTunables : ITunableSettings
{
    public Dictionary<string, string> Values = new() { ["buffer"] = "25ms", ["sound"] = "standard" };
    public string? Locked;
    public Task<TunableGroup[]> ReadAsync(CancellationToken cancellation) => Task.FromResult<TunableGroup[]>([new("stream", "Stream", "Next connection.", Locked,
        [new("buffer", "Stream buffer", "Longer is later.", Values["buffer"], "25ms", [new("25ms", "25 ms"), new("40ms", "40 ms")]),
         new("sound", "Audio buffer", "Smoother is later.", Values["sound"], "standard", [new("standard", "Low delay"), new("smoother", "Smoother")])],
        new { latePackets = 42 })]);
    public Task ApplyAsync(string group, IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> values, CancellationToken cancellation)
    {
        if (Locked is not null) throw new AssistantException("settingsLocked", Locked);
        if (expected.Any(item => Values[item.Key] != item.Value)) throw new AssistantException("staleContext", "Changed.");
        foreach (var (id, value) in values) Values[id] = value;
        return Task.CompletedTask;
    }
}
