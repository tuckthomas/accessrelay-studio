using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

internal sealed record HistoryScope(string Owner, string ProfileId, string ModeKey, string ConfigurationKey,
    string ProfileRevision, string HostBuild, string? PluginVersion, string? GameBuild, string? ModelHash)
{
    internal string Key => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
    internal bool Identified => !string.IsNullOrWhiteSpace(GameBuild) && !string.IsNullOrWhiteSpace(ModelHash)
        && !string.IsNullOrWhiteSpace(PluginVersion) && !string.IsNullOrWhiteSpace(ProfileRevision);
}

internal sealed record HistoryPolicy
{
    public string Revision { get; init; } = "";
    public bool AllowApply { get; init; }
    public bool AllowRollback { get; init; }
    public string? UndoId { get; init; }
    public double? PreviousMs { get; init; }
    public double? AppliedMs { get; init; }
    public bool HadOverride { get; init; }
    public DateTimeOffset? LastAppliedUtc { get; init; }
    public string? SavedRevision { get; init; }

    internal string Token(HistoryScope scope, double current, string settingsRevision) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { scope.Key, current, settingsRevision, Revision })));

    internal object Status(HistoryScope scope, double current, string settingsRevision) => new
    {
        state = "ready", currentMs = current, revisionToken = Token(scope, current, settingsRevision),
        allowApply = AllowApply, allowRollback = AllowRollback,
        undoId = current == AppliedMs && SavedRevision == settingsRevision ? UndoId : null,
        lastAppliedUtc = LastAppliedUtc, previousMs = PreviousMs,
        scope.ProfileRevision, scope.HostBuild, scope.PluginVersion, scope.GameBuild, scope.ModelHash
    };

    internal VisionSettings Validate(HistoryScope scope, VisionSettings settings, double current, string revision,
        bool undo, JsonElement args, DateTimeOffset now)
    {
        if (!scope.Identified || Token(scope, current, revision) != args.Text("revisionToken"))
            throw new InvalidDataException("revisionToken");
        bool automatic = args.Flag("automatic");
        if (automatic && !(undo ? AllowRollback : AllowApply)) throw new InvalidDataException("policy");
        if ((!undo || automatic) && LastAppliedUtc is { } last && now - last < TimeSpan.FromHours(24))
            throw new InvalidDataException("cooldown");
        if (undo)
        {
            if (UndoId == null || UndoId != args.Text("undoId") || AppliedMs != current || SavedRevision != revision || PreviousMs == null)
                throw new InvalidDataException("undoId");
            if (HadOverride) return settings.WithFeedbackCorrection(scope.ConfigurationKey, PreviousMs.Value);
            var values = new Dictionary<string, double>(settings.FeedbackTimingCorrections ?? []);
            values.Remove(scope.ConfigurationKey);
            return settings with { FeedbackTimingCorrections = values.Count == 0 ? null : values };
        }
        if (!args.TryGetProperty("currentMs", out var old) || !old.TryGetDouble(out var before) || before != current ||
            !args.TryGetProperty("proposedMs", out var next) || !next.TryGetDouble(out var target) ||
            !VisionSettings.ValidFeedbackCorrection(target) || target == current || Math.Abs(target-current) > 2)
            throw new InvalidDataException("proposedMs");
        return settings.WithFeedbackCorrection(scope.ConfigurationKey, target);
    }
}

internal sealed partial class DesktopHistoryDatabase
{
    internal HistoryPolicy Policy(HistoryScope scope)
    {
        string? value = Scalar(_writer, "SELECT policy FROM RecommendationPolicy WHERE owner=$owner AND scope=$key",
            null, ("$owner", scope.Owner), ("$key", scope.Key)) as string;
        return value == null ? new() : JsonSerializer.Deserialize<HistoryPolicy>(value)!;
    }

    internal void SavePolicy(HistoryScope scope, HistoryPolicy policy, HistoryEvent? audit = null) =>
        Commit(audit == null ? [] : [audit], 0, 0, tx => Execute(_writer,
            "INSERT OR REPLACE INTO RecommendationPolicy VALUES($owner,$key,$policy)", tx,
            ("$owner", scope.Owner), ("$key", scope.Key), ("$policy", JsonSerializer.Serialize(policy))));

    internal bool Supports(HistoryScope scope, string[] sessions, int samples, bool rollback = false)
    {
        if (sessions.Length is < 4 or > 30 || samples < (rollback ? 60 : 120) || samples > 500 || !scope.Identified) return false;
        long count = 0;
        foreach (string id in sessions.Distinct())
        {
            var n = (long)Scalar(_writer, """
                SELECT count(*) FROM Sessions s JOIN HistoryEvents h ON s.sessionId=h.sessionId
                WHERE s.sessionId=$id AND s.pluginId=$owner AND h.owner=$owner AND h.eventId GLOB 'attempt/*'
                  AND s.profileId=$profile AND s.modeKey=$mode AND s.configurationKey=$config AND s.endedUtc IS NOT NULL
                  AND s.hostBuild=$build AND s.pluginVersion=$version AND s.profileRevision=$revision
                  AND s.modelHash=$model AND s.gameBuild=$game
                """, null, ("$id",id), ("$owner",scope.Owner), ("$profile",scope.ProfileId), ("$mode",scope.ModeKey),
                ("$config",scope.ConfigurationKey), ("$build",scope.HostBuild), ("$version",scope.PluginVersion),
                ("$revision",scope.ProfileRevision), ("$model",scope.ModelHash), ("$game",scope.GameBuild))!;
            if (n == 0) return false;
            count += n;
        }
        return sessions.Distinct().Count() == sessions.Length && count >= samples;
    }
}

internal sealed partial class DesktopVisionService
{
    private async Task<object> RecommendationCommandAsync(string owner, string action, JsonElement args)
    {
        static object Refuse(string reason) => new { state = "badRequest", reason };
        if (_plugin is not IHistoryPlugin plugin || _plugin.Id != owner || _profile is not { } profile ||
            _settingsProfile != profile.Id || profile.Id.ToString() != args.Text("profileId") ||
            History is not { Status.State: "ready" } store) return Refuse("profileId");
        bool status = action == "historyRecommendationStatus";
        if (!status && (AssistantBusy || HasActiveTrainingRecording || _session?.Status.Running == true ||
            HasPendingEdits?.Invoke() == true || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)) return Refuse("busy");
        try
        {
            string key = args.Text("configurationKey");
            var described = JsonSerializer.SerializeToElement(profile.DescribeLiveAssistance(_settings), DesktopJson.Options);
            if (string.IsNullOrWhiteSpace(key) || described.ValueKind != JsonValueKind.Object || described.Text("key") != key)
                return Refuse("configurationKey");
            string mode = args.Text("modeKey");
            if (mode == "" || plugin.HistoryMode(_settings) != mode) return Refuse("modeKey");
            var scope = new HistoryScope(owner, profile.Id.ToString(), mode, key, profile.ConfigurationFingerprint,
                BuildInfo.Version, _installedPlugins?.VersionOf(_plugin), plugin.HistoryGameBuild(_settings), plugin.HistoryModelHash(_settings));
            var settings = _settings;
            var current = settings.FeedbackTimingCorrections?.ContainsKey(key) == true
                ? settings.FeedbackCorrection(key, true) : _plugin.InitialFeedbackCorrection(settings, key) ?? 0;
            HistoryPolicy policy = new();
            string revision = "";
            bool supported = false;
            string[] sessions = args.TryGetProperty("sessionIds", out var ids) && ids.ValueKind == JsonValueKind.Array
                ? ids.EnumerateArray().Select(i => i.GetString() ?? "").ToArray() : [];
            int samples = args.Number("sampleCount", 0);
            await store.MaintainAsync(db =>
            {
                policy = db.Policy(scope);
                revision = _settingsStore.HistoryRevision(profile.Id);
                if (action == "historyRecommendationApply" || action == "historyRecommendationUndo" && args.Flag("automatic")) supported = db.Supports(scope, sessions, samples, action == "historyRecommendationUndo");
            });
            if (_disposed || _profile?.Id != profile.Id || _plugin.Id != owner || !ReferenceEquals(settings, _settings)
                || profile.ConfigurationFingerprint != scope.ProfileRevision || plugin.HistoryMode(settings) != mode)
                return Refuse("profileId");
            if (status) return policy.Status(scope, current, revision);
            if (policy.Token(scope, current, revision) != args.Text("revisionToken")) return Refuse("revisionToken");
            var updated = policy with { Revision = Guid.NewGuid().ToString("N") };
            if (action == "historyRecommendationPolicy")
            {
                updated = updated with { AllowApply = args.Flag("allowApply"), AllowRollback = args.Flag("allowRollback") };
                await store.MaintainAsync(db => db.SavePolicy(scope, updated));
                return updated.Status(scope, current, revision);
            }
            bool undo = action == "historyRecommendationUndo";
            if (undo ? args.Flag("automatic") && !supported : action != "historyRecommendationApply" || !supported) return Refuse("sessionIds");
            var now = DateTimeOffset.UtcNow;
            var target = policy.Validate(scope, settings, current, revision, undo, args, now);
            target.Validate();
            string id = HistoryIds.Change(updated.Revision, "timing");
            var value = undo ? policy.PreviousMs!.Value : target.FeedbackCorrection(key, true);
            string outcome = "persisted";
            if (_session?.Status.Running == true || HasActiveTrainingRecording || HasPendingEdits?.Invoke() == true ||
                _settingsStore.HistoryRevision(profile.Id) != revision) return Refuse("revisionToken");
            try
            {
                _settingsStore.Save(profile.Id, target);
                _settings = target;
                _version++;
                revision = _settingsStore.HistoryRevision(profile.Id);
                updated = updated with
                {
                    UndoId = undo ? null : id, PreviousMs = current, AppliedMs = value, LastAppliedUtc = now,
                    HadOverride = settings.FeedbackTimingCorrections?.ContainsKey(key) == true, SavedRevision = revision
                };
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            { outcome = "saveFailed"; updated = policy; }
            var audit = new HistoryEvent(id, "CalibrationHistory", owner, HistoryLane.Keep, 1, now, null, null, null,
                JsonSerializer.SerializeToUtf8Bytes(new
                {
                    changeId = id, profileId = scope.ProfileId, modeKey = mode, configurationKey = key, setting = "timing",
                    oldValueMs = current, newValueMs = value, appliedValueMs = outcome == "persisted" ? value : current,
                    saveOutcome = outcome, actor = undo ? "rollback" : args.Flag("automatic") ? "autoTune" : "user",
                    reason = args.Text("reason"), reversesId = undo ? policy.UndoId : null, sessions, samples
                }));
            try { await store.MaintainAsync(db => db.SavePolicy(scope, updated, audit)); }
            catch
            {
                if (outcome == "persisted" && ReferenceEquals(_settings, target) && _settingsStore.HistoryRevision(profile.Id) == revision)
                {
                    _settingsStore.Save(profile.Id, settings);
                    _settings = settings;
                    _version++;
                }
                throw;
            }
            return outcome == "persisted" ? updated.Status(scope, value, revision) : Refuse("saveFailed");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or
            UnauthorizedAccessException or JsonException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        { return Refuse("revisionToken"); }
        finally { if (!status) Interlocked.Exchange(ref _busy, 0); }
    }
}
