using System.Text.Json;
using System.Text.Json.Serialization;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

/// <summary>Vision preferences are separate from legacy macro profiles and never contain an armed flag.</summary>
internal sealed class VisionSettingsStore
{
    private sealed record Document(int Version, Guid ProfileId, VisionSettings Settings);
    private const int MaximumBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters =
        {
            new JsonStringEnumConverter<ControlId>(JsonNamingPolicy.CamelCase, false),
            new JsonStringEnumConverter<VisionExecutionProvider>(JsonNamingPolicy.CamelCase, false),
            new JsonStringEnumConverter<VisionTrainingPurpose>(JsonNamingPolicy.CamelCase, false),
            new JsonStringEnumConverter<VisionEvidenceMode>(JsonNamingPolicy.CamelCase, false)
        }
    };
    private readonly string _directory;

    internal VisionSettingsStore(string? directory = null) => _directory = Path.GetFullPath(directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Vision"));

    internal string HistoryRevision(Guid profileId)
    {
        var file = new FileInfo(Path.Combine(_directory, profileId.ToString("N") + ".json"));
        if (!file.Exists) return "missing";
        using var stream = file.OpenRead();
        return file.LastWriteTimeUtc.Ticks + "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    internal VisionSettings Load(Guid profileId)
    {
        var path = Path.Combine(_directory, profileId.ToString("N") + ".json");
        return File.Exists(path) ? Read(path, profileId) : VisionSettings.Default;
    }

    internal VisionSettings Import(string path) => Read(path, null);

    private static VisionSettings Read(string path, Guid? expectedProfile)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaximumBytes)
            throw new InvalidDataException("The vision settings file is empty or too large.");
        var document = JsonSerializer.Deserialize<Document>(stream, Format)
            ?? throw new InvalidDataException("The vision settings file is empty.");
        if (document.Version != 1 || document.ProfileId == Guid.Empty ||
            (expectedProfile.HasValue && document.ProfileId != expectedProfile))
            throw new InvalidDataException("This vision settings file has an unsupported version or profile identity.");
        var settings = document.Settings ?? throw new InvalidDataException("Vision settings are missing.");
        settings.Validate();
        return settings;
    }

    internal void Save(Guid profileId, VisionSettings settings)
    {
        Directory.CreateDirectory(_directory);
        Export(Path.Combine(_directory, profileId.ToString("N") + ".json"), profileId, settings);
    }

    internal VisionSettings SaveFeedbackTuning(IVisionCaptureProfile profile, VisionSettings current,
        bool enabled, long? generation, string? key, double? sessionCorrection)
    {
        if (!enabled && generation.HasValue && sessionCorrection is { } correction && !string.IsNullOrEmpty(key))
            current = current.WithFeedbackCorrection(key, correction);
        return SaveFeedback(profile, current, profile.ConfigureFeedbackTuning(current, enabled, generation));
    }

    internal VisionSettings SaveFeedbackPreferences(IVisionCaptureProfile profile, VisionSettings current,
        JsonElement preferences)
    {
        if (preferences.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Feedback preferences must be an object.");
        return SaveFeedback(profile, current, profile.ConfigureFeedbackPreferences(current, preferences));
    }

    internal VisionSettings SaveFeedback(IVisionCaptureProfile profile, VisionSettings current, JsonElement assistance)
    {
        var updated = current with { PluginAssistance = assistance };
        updated.Validate();
        profile.ValidateLiveAssistance(updated);
        Save(profile.Id, updated);
        return updated;
    }

    // The plugin owns its profile and selection, while Studio owns the controls.
    // Retain the original draft until the settings file is atomically replaced.
    internal IVisionCaptureProfile SaveWithSettings(IVisionGamePlugin plugin, JsonElement draft,
        string expectedFingerprint, Func<IVisionCaptureProfile, VisionSettings, VisionSettings> configure)
    {
        if (!draft.TryGetProperty("id", out var value) || value.ValueKind != JsonValueKind.String ||
            !value.TryGetGuid(out var id) || id == Guid.Empty)
            throw new InvalidDataException("The profile needs an ID before saving its controls.");
        var selected = plugin.SelectedProfile?.Id;
        var previous = plugin.Profiles.SingleOrDefault(item => item.Id == id);
        JsonElement? original = previous is null ? null :
            JsonSerializer.SerializeToElement(previous.ExportProfile(), JsonSerializerOptions.Web);
        var settings = Load(id);
        var saved = plugin.SaveProfile(draft, expectedFingerprint);
        try
        {
            if (saved.Id != id) throw new InvalidDataException("The add-on changed the profile ID during save.");
            var candidate = configure(saved, settings);
            saved.ValidateLiveAssistance(candidate);
            Save(id, candidate);
            return saved;
        }
        catch (Exception failure)
        {
            try
            {
                if (original is { } prior) plugin.SaveProfile(prior, saved.ConfigurationFingerprint);
                else plugin.DeleteProfile(saved.Id);
                if (selected.HasValue && plugin.SelectedProfile?.Id != selected) plugin.SelectProfile(selected.Value);
            }
            catch (Exception rollback)
            {
                throw new AggregateException("The controls could not be saved and the previous profile could not be restored.",
                    failure, rollback);
            }
            throw;
        }
    }

    internal void Export(string path, Guid profileId, VisionSettings settings)
    {
        settings.Validate();
        if (profileId == Guid.Empty) throw new InvalidDataException("Choose a macro profile first.");
        var absolute = Path.GetFullPath(path);
        var temporary = absolute + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new Document(1, profileId, settings), Format);
                if (stream.Length > MaximumBytes) throw new InvalidDataException("The vision settings file is too large.");
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, absolute, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
