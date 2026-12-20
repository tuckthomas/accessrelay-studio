using System.Text.Json;
using EliteScriptStudio.Core;
using EliteScriptStudio.Vision;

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

            string SettingsPath(Guid id) => Path.Combine(directory.FullName, $"{id:N}.json");
        }
        finally { directory.Delete(recursive: true); }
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
