namespace AccessRelayStudio.Application;

public sealed record SettingChoice(string Value, string Label);
public sealed record TunableSetting(string Id, string Label, string Help, string Value, string Default, SettingChoice[] Choices);
/// <summary>Settings that are tuned together. Locked says why they cannot change right now, or is null.</summary>
public sealed record TunableGroup(string Id, string Label, string TakesEffect, string? Locked, TunableSetting[] Settings, object? Measurements = null);

/// <summary>The host owns values, choices and storage. Apply changes every value or none, and rechecks the lock and expected values itself.</summary>
public interface ITunableSettings
{
    Task<TunableGroup[]> ReadAsync(CancellationToken cancellation);
    Task ApplyAsync(string group, IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> values, CancellationToken cancellation);
}

public sealed record SettingChangeRequest(string Id, string Value);
public sealed record SettingDraftRequest(string Group, SettingChangeRequest[] Changes, string Reason);
public sealed record SettingChangeView(string Id, string Label, string From, string To, string Help);
public sealed record SettingDraftView(Guid Id, string GroupId, string Group, string TakesEffect, string Reason, DateTimeOffset ExpiresAtUtc,
    SettingChangeView[] Changes, string State);
public sealed record AppliedSettingsView(string GroupId, string Group, string TakesEffect, DateTimeOffset AppliedAtUtc, SettingChangeView[] Changes);
sealed record SettingDraft(SettingDraftView View, IReadOnlyDictionary<string, string> Before, IReadOnlyDictionary<string, string> After,
    AssistantGrant Grant, long CreatedAt);

public sealed partial class StudioAssistantService
{
    public const int MaximumReason = 600;
    private readonly Dictionary<Guid, SettingDraft> _settingDrafts = [];
    private (IReadOnlyDictionary<string, string> Before, IReadOnlyDictionary<string, string> After, AppliedSettingsView View)? _settingUndo;
    public ITunableSettings? Tunables { get; set; }

    private async Task<TunableGroup[]> ReadTunablesAsync(AssistantGrant grant, CancellationToken cancellation)
    {
        if (Tunables is null) throw new AssistantException("tuningUnavailable", "This Studio installation offers no adjustable settings.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, grant.Cancellation);
        var groups = await Tunables.ReadAsync(linked.Token).ConfigureAwait(false);
        Access.Check(grant);
        return groups;
    }

    public async Task<object> ReadTuningAsync(CancellationToken cancellation)
    {
        var groups = await ReadTunablesAsync(Access.Require(), cancellation);
        return new { schemaVersion = 1, groups, pendingDrafts = SettingDrafts(), lastApplied = LastAppliedSettings,
            guide = "accessrelay://docs/tuning-guide",
            howToChange = "Propose changes with draft_settings. The user reviews, applies and can undo them in Studio, under Settings > Assistant." };
    }

    public async Task<SettingDraftView> CreateSettingDraftAsync(SettingDraftRequest request, CancellationToken cancellation)
    {
        var grant = Access.Require(drafts: true);
        string reason = request.Reason?.Trim() ?? "";
        if (reason.Length is 0 or > MaximumReason)
            throw new AssistantException("invalidReason", $"Give the user a plain reason of 1 to {MaximumReason} characters.");
        if (request.Changes is not { Length: > 0 } || request.Changes.Any(change => change?.Id is null || change.Value is null)
            || request.Changes.Select(change => change.Id).Distinct(StringComparer.Ordinal).Count() != request.Changes.Length)
            throw new AssistantException("invalidChanges", "Propose at least one change, with each setting listed once.");
        var group = (await ReadTunablesAsync(grant, cancellation)).FirstOrDefault(item => item.Id == request.Group)
            ?? throw new AssistantException("unknownGroup", "Choose a group returned by read_tunable_settings.");
        var before = new Dictionary<string, string>(StringComparer.Ordinal);
        var after = new Dictionary<string, string>(StringComparer.Ordinal);
        var views = new List<SettingChangeView>();
        foreach (var change in request.Changes)
        {
            var setting = group.Settings.FirstOrDefault(item => item.Id == change.Id)
                ?? throw new AssistantException("unknownSetting", $"{group.Label} has no setting with that id. Use an id returned by read_tunable_settings.");
            var choice = setting.Choices.FirstOrDefault(item => item.Value == change.Value)
                ?? throw new AssistantException("invalidValue", $"{setting.Label} accepts only: {string.Join(", ", setting.Choices.Select(item => item.Value))}.");
            if (setting.Value == choice.Value) throw new AssistantException("unchanged", $"{setting.Label} is already {choice.Label}. Leave it out.");
            before.Add(setting.Id, setting.Value);
            after.Add(setting.Id, choice.Value);
            string current = setting.Choices.FirstOrDefault(item => item.Value == setting.Value)?.Label ?? setting.Value;
            views.Add(new(setting.Id, setting.Label, current, choice.Label, setting.Help));
        }
        var view = new SettingDraftView(Guid.NewGuid(), group.Id, group.Label, group.TakesEffect, reason,
            DateTimeOffset.UtcNow.AddMinutes(15), views.ToArray(), "pending");
        lock (_draftGate)
        {
            Prune();
            if (_settingDrafts.Count >= 16) throw new AssistantException("draftLimit", "Review or discard existing drafts before creating more.");
            _settingDrafts.Add(view.Id, new(view, before, after, grant, System.Diagnostics.Stopwatch.GetTimestamp()));
        }
        return view;
    }

    public SettingDraftView[] SettingDrafts()
    { lock (_draftGate) { Prune(); return _settingDrafts.Values.Select(draft => draft.View).ToArray(); } }
    public AppliedSettingsView? LastAppliedSettings { get { lock (_draftGate) return _settingUndo?.View; } }

    private async Task ApplySettingDraftAsync(SettingDraft draft, CancellationToken cancellation)
    {
        Access.Check(draft.Grant);
        var tunables = Tunables ?? throw new AssistantException("tuningUnavailable", "These settings are unavailable.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, draft.Grant.Cancellation);
        await tunables.ApplyAsync(draft.View.GroupId, draft.Before, draft.After, linked.Token);
        lock (_draftGate)
        {
            _settingDrafts.Remove(draft.View.Id);
            _undo = null; // Undo always reverses the latest assistant change.
            _settingUndo = (draft.Before, draft.After, new(draft.View.GroupId, draft.View.Group, draft.View.TakesEffect, DateTimeOffset.UtcNow, draft.View.Changes));
        }
    }

    /// <summary>Returns false when the latest assistant change was not a settings change.</summary>
    private async Task<bool> UndoSettingsAsync(CancellationToken cancellation)
    {
        (IReadOnlyDictionary<string, string> Before, IReadOnlyDictionary<string, string> After, AppliedSettingsView View) undo;
        lock (_draftGate) { if (_settingUndo is not { } last) return false; undo = last; }
        var tunables = Tunables ?? throw new AssistantException("tuningUnavailable", "These settings are unavailable.");
        try { await tunables.ApplyAsync(undo.View.GroupId, undo.After, undo.Before, cancellation); }
        catch (AssistantException error) when (error.Code == "staleContext")
        {
            // The user chose something newer. Keep their choice and stop offering an undo that would replace it.
            lock (_draftGate) _settingUndo = null;
            throw new AssistantException("staleContext", "You have changed these settings since. Your newer choice was kept.");
        }
        lock (_draftGate) _settingUndo = null;
        return true;
    }
}
