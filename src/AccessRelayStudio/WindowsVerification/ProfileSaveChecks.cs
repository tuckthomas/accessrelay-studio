using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;

internal static class ProfileSaveChecks
{
    internal static void Run()
    {
        var directory = Directory.CreateTempSubdirectory("AccessRelay.ProfileSave.");
        try
        {
            var store = new VisionSettingsStore(directory.FullName);
            var plugin = new FixturePlugin();
            var original = plugin.SaveProfile(Draft(Guid.NewGuid(), "Original"), "");
            var selected = plugin.SaveProfile(Draft(Guid.NewGuid(), "Selected"), "");
            store.Save(original.Id, VisionSettings.Default with { CorrectionMs = 7 });
            store.Save(selected.Id, VisionSettings.Default with { CorrectionMs = -11 });
            var before = File.ReadAllBytes(SettingsPath(original.Id));

            var rejection = new InvalidDataException("Synthetic control rejection.");
            try
            {
                store.SaveWithSettings(plugin, Draft(original.Id, "Edited"), original.ConfigurationFingerprint,
                    (saved, settings) =>
                    {
                        Check(saved.Name == "Edited" && plugin.SelectedProfile?.Id == original.Id &&
                            settings.CorrectionMs == 7, "Editing did not configure the saved profile with its own settings.");
                        throw rejection;
                    });
                throw new InvalidOperationException("A failed control change reported success.");
            }
            catch (InvalidDataException error) when (ReferenceEquals(error, rejection)) { }
            Check(plugin.Profiles.Single(p => p.Id == original.Id).Name == original.Name &&
                plugin.SelectedProfile?.Id == selected.Id && before.SequenceEqual(File.ReadAllBytes(SettingsPath(original.Id))),
                "A rejected edit changed the original profile, settings or selection.");

            // Block just the final rename. The settings file is absent when the transaction starts.
            Guid added = Guid.NewGuid();
            var draft = Draft(added, "New");
            Directory.CreateDirectory(SettingsPath(added));
            bool configured = false;
            try
            {
                store.SaveWithSettings(plugin, draft, "", (saved, settings) =>
                {
                    configured = saved.Id == added && plugin.SelectedProfile?.Id == added;
                    return settings with { ShootButton = ControlId.Y };
                });
                throw new InvalidOperationException("A blocked settings write reported success.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            Check(configured && plugin.Profiles.Count == 2 && plugin.Profiles.All(p => p.Id != added) &&
                plugin.SelectedProfile?.Id == selected.Id && !directory.EnumerateFiles("*.tmp").Any(),
                "A failed settings write left a profile, a temporary file or a changed selection.");
            Directory.Delete(SettingsPath(added));

            var created = store.SaveWithSettings(plugin, draft, "", (saved, settings) =>
            {
                Check(saved.Id == added && settings.CorrectionMs == VisionSettings.Default.CorrectionMs,
                    "New profile inherited the selected profile's timing.");
                return settings with { ShootButton = ControlId.Y, CorrectionMs = 3 };
            });
            var reopened = new VisionSettingsStore(directory.FullName);
            Check(created.Id == added && plugin.SelectedProfile?.Id == added && plugin.Profiles.Count == 3 &&
                reopened.Load(added) is { ShootButton: ControlId.Y, CorrectionMs: 3 } &&
                reopened.Load(selected.Id).CorrectionMs == -11 && reopened.Load(original.Id).CorrectionMs == 7,
                "The saved controls did not follow the new profile or altered another profile.");
            Console.WriteLine("PASS profile edits and creation roll back on failure and keep settings separate.");
            CheckFeedbackTuning(directory);

            string SettingsPath(Guid id) => Path.Combine(directory.FullName, $"{id:N}.json");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void CheckFeedbackTuning(DirectoryInfo directory)
    {
        var profile = new TestCaptureProfile();
        var other = new TestCaptureProfile();
        var store = new VisionSettingsStore(directory.FullName);
        var initial = (VisionSettings.Default with { CorrectionMs = 3, TempoCorrectionMs = 6, ShootButton = ControlId.Y })
            .WithFeedbackCorrection("active", -1.5).WithFeedbackCorrection("other", -2.25);
        store.Save(profile.Id, initial);
        store.Save(other.Id, initial);

        var frozen = store.SaveFeedbackTuning(profile, initial, enabled: false, generation: 7,
            key: "active", sessionCorrection: 12.625);
        var reopened = new VisionSettingsStore(directory.FullName);
        var saved = reopened.Load(profile.Id);
        Check(frozen.FeedbackCorrection("active", true) == 12.625 &&
            saved.FeedbackCorrection("active", true) == 12.625 &&
            saved.PluginAssistance is { } disabled && !disabled.GetProperty("enabled").GetBoolean() &&
            disabled.GetProperty("generation").GetInt64() == 7,
            "Disabling tuning did not persist the precise live correction and session preference.");
        Check(saved is { CorrectionMs: 3, TempoCorrectionMs: 6, ShootButton: ControlId.Y } &&
            saved.FeedbackCorrection("other", true) == -2.25 && initial.FeedbackCorrection("active", true) == -1.5 &&
            reopened.Load(other.Id).FeedbackCorrection("active", true) == -1.5,
            "Disabling tuning changed another setup, profile, control or the original settings.");

        reopened.SaveFeedbackPreferences(profile, saved, JsonSerializer.SerializeToElement(new { count = 1 }));
        saved = reopened.Load(profile.Id);
        Check(saved.PluginAssistance is { } prefs && prefs.GetProperty("count").GetInt32() == 1 &&
            !prefs.GetProperty("enabled").GetBoolean() && prefs.GetProperty("generation").GetInt64() == 7 &&
            saved.FeedbackCorrection("active", true) == 12.625 && saved.FeedbackCorrection("other", true) == -2.25,
            "A preference edit lost the tuning toggle, session or corrections.");
        try
        {
            reopened.SaveFeedbackPreferences(profile, saved, JsonSerializer.SerializeToElement(new { count = 0 }));
            throw new InvalidOperationException("An invalid feedback preference was accepted.");
        }
        catch (InvalidDataException) { }
        Check(reopened.Load(profile.Id).PluginAssistance is { } prior && prior.GetProperty("count").GetInt32() == 1,
            "An invalid preference replaced the saved preference.");

        reopened.SaveFeedbackTuning(profile, saved, enabled: true, generation: 7,
            key: "active", sessionCorrection: -4.25);
        var resumed = reopened.Load(profile.Id);
        Check(resumed.PluginAssistance is { } enabled && enabled.GetProperty("enabled").GetBoolean() &&
            resumed.FeedbackCorrection("active", true) == 12.625,
            "Re-enabling tuning replaced the saved correction.");

        var path = Path.Combine(directory.FullName, $"{profile.Id:N}.json");
        var before = File.ReadAllBytes(path);
        // Deny replacement of the existing settings file while the temporary write can still succeed.
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                reopened.SaveFeedbackTuning(profile, resumed, enabled: false, generation: 7,
                    key: "active", sessionCorrection: 13.875);
                throw new InvalidOperationException("A blocked tuning write reported success.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        Check(before.SequenceEqual(File.ReadAllBytes(path)) && resumed.FeedbackCorrection("active", true) == 12.625 &&
            !directory.EnumerateFiles("*.tmp").Any(), "Failed tuning save changed settings or left a temporary file.");

        reopened.SaveFeedbackTuning(profile, resumed, enabled: false, generation: null,
            key: "active", sessionCorrection: -19.75);
        var idle = reopened.Load(profile.Id);
        Check(idle.PluginAssistance is { } stopped && !stopped.GetProperty("enabled").GetBoolean() &&
            stopped.GetProperty("generation").ValueKind == JsonValueKind.Null &&
            idle.FeedbackCorrection("active", true) == 12.625,
            "Changing tuning while idle reused a correction from a previous session.");
        Console.WriteLine("PASS feedback tuning preserves precise corrections per setup across toggles and failed writes.");
    }

    private static JsonElement Draft(Guid id, string name) => JsonSerializer.SerializeToElement(new { id, name });

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FixturePlugin : IVisionGamePlugin
    {
        private readonly List<IVisionCaptureProfile> _profiles = [];
        public string Id => "profile-fixture";
        public string Name => "Profile fixture";
        public string OutputContract => "temporal-release-v1";
        public IReadOnlyList<string> CameraViews => [];
        public IReadOnlyList<IVisionCaptureProfile> Profiles => _profiles;
        public IVisionCaptureProfile? SelectedProfile { get; private set; }
        public void SelectProfile(Guid id) => SelectedProfile = _profiles.Single(p => p.Id == id);
        public IVisionCaptureProfile SaveProfile(JsonElement profile, string expectedFingerprint)
        {
            var saved = profile.Deserialize<TestCaptureProfile>(JsonSerializerOptions.Web)!;
            if (expectedFingerprint.Length != 0)
                Check(_profiles.Single(p => p.Id == saved.Id).ConfigurationFingerprint == expectedFingerprint,
                    "Unexpected profile fingerprint.");
            _profiles.RemoveAll(p => p.Id == saved.Id);
            _profiles.Add(saved);
            SelectedProfile = saved;
            return saved;
        }
        public void DeleteProfile(Guid id)
        {
            _profiles.RemoveAll(p => p.Id == id);
            if (SelectedProfile?.Id == id) SelectedProfile = null;
        }
        public IVisionCaptureProfile DuplicateProfile(Guid id, string name) => throw new NotSupportedException();
    }
}
