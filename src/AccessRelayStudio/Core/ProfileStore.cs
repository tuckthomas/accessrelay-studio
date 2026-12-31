using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AccessRelayStudio.Core;

public sealed class ProfileStore
{
    private const int OriginalVersion = 1;
    private const int RecordingVersion = 2;
    private const int LuaVersion = 3;
    private const int AccessibilityVersion = 4;
    private const int GamePackVersion = 5;
    private const int LuaOnlyVersion = 6;
    private const int ControllerTrainingVersion = 7;
    private const int PackMovesVersion = 8;
    private const int PluginActionVersion = 9;
    private const int MaxFileBytes = 12 * 1024 * 1024;
    private const string SelectionFile = "active-macro-profile.txt";
    private const string StickDeadzoneFile = "stick-deadzones.json";
    private const string FeedbackFile = "accessibility-feedback.json";
    private const string CoPilotFile = "co-pilot-input.json";
    private const string AutoConnectFile = "controller-auto-connect.json";
    private const string HideControllerFile = "controller-hide-original.json";
    private const string ImportedFile = "earlier-profiles-imported.txt";
    private sealed record ProfileDocument(int Version, StudioProfile Profile);

    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter<ControlId>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<ScriptKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<ShotVariant>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<RecordingChannels>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<CoPilotAxisOwner>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<CoPilotButtonOwner>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
        }
    };

    public ProfileStore(string? directory = null)
    {
        DirectoryPath = Path.GetFullPath(directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Profiles"));
    }

    public string DirectoryPath { get; }

    // Builds through 1.9.0-beta.60 could still save here, before Studio was renamed.
    internal static string EarlierDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EliteScriptStudio", "Profiles");

    /// <summary>Copies what this folder lacks, once. The earlier folder and existing files are never changed.</summary>
    internal void ImportEarlierProfiles(string earlierDirectory)
    {
        string marker = Path.Combine(DirectoryPath, ImportedFile);
        if (!Directory.Exists(earlierDirectory) || File.Exists(marker)) return;
        Directory.CreateDirectory(DirectoryPath);
        var earlier = new ProfileStore(earlierDirectory);
        foreach (string file in Directory.EnumerateFiles(earlierDirectory, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
            // One damaged file must not hide the other profiles.
            try { _ = earlier.Load(id); }
            catch (InvalidDataException) { continue; }
            CopyIfMissing(file);
        }
        foreach (string name in new[] { SelectionFile, StickDeadzoneFile, FeedbackFile, CoPilotFile })
            CopyIfMissing(Path.Combine(earlierDirectory, name));
        WriteAtomically(marker, _ => { });

        void CopyIfMissing(string source)
        {
            string destination = Path.Combine(DirectoryPath, Path.GetFileName(source));
            if (File.Exists(source) && !File.Exists(destination))
                WriteAtomically(destination, output =>
                {
                    using var input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    input.CopyTo(output);
                });
        }
    }

    internal FeedbackSettings LoadFeedbackSettings()
    {
        try
        {
            using var stream = File.Open(Path.Combine(DirectoryPath, FeedbackFile), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 4096) return new();
            var settings = JsonSerializer.Deserialize<FeedbackSettings>(stream, Format);
            if (settings is null) return new();
            settings.Validate(); return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return new(); }
    }

    internal void SaveFeedbackSettings(FeedbackSettings settings)
    {
        settings.Validate();
        WriteAtomically(Path.Combine(DirectoryPath, FeedbackFile), stream => JsonSerializer.Serialize(stream, settings, Format));
    }

    internal CoPilotSettings LoadCoPilotSettings()
    {
        try
        {
            using var stream = File.Open(Path.Combine(DirectoryPath, CoPilotFile), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 16 * 1024) return new();
            var settings = JsonSerializer.Deserialize<CoPilotSettings>(stream, Format);
            if (settings is null) return new();
            settings.Validate(); return settings with { Enabled = false };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return new(); }
    }
    internal void SaveCoPilotSettings(CoPilotSettings settings)
    {
        settings.Validate();
        WriteAtomically(Path.Combine(DirectoryPath, CoPilotFile), stream => JsonSerializer.Serialize(stream, settings, Format));
    }

    private const string GameSwitchFile = "game-switches.json";

    internal GameSwitchSettings LoadGameSwitches()
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(DirectoryPath, GameSwitchFile));
            if (stream.Length > 16384) return new();
            var settings = JsonSerializer.Deserialize<GameSwitchSettings>(stream, Format) ?? new();
            settings.Validate();
            return settings with { Enabled = false };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return new(); }
    }

    internal void SaveGameSwitches(GameSwitchSettings settings)
    {
        settings.Validate();
        WriteAtomically(Path.Combine(DirectoryPath, GameSwitchFile), stream =>
            JsonSerializer.Serialize(stream, settings with { Enabled = false }, Format));
    }

    internal bool LoadAutoConnect() => LoadFlag(AutoConnectFile);
    internal void SaveAutoConnect(bool enabled) => SaveFlag(AutoConnectFile, enabled);
    internal bool LoadHideController() => LoadFlag(HideControllerFile);
    internal void SaveHideController(bool enabled) => SaveFlag(HideControllerFile, enabled);

    private bool LoadFlag(string name)
    {
        try
        {
            using var stream = File.Open(Path.Combine(DirectoryPath, name), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return stream.Length <= 16 && JsonSerializer.Deserialize<bool>(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }
    private void SaveFlag(string name, bool enabled) =>
        WriteAtomically(Path.Combine(DirectoryPath, name), stream => JsonSerializer.Serialize(stream, enabled));

    public Guid? LoadSelectedId()
    {
        try
        {
            using var stream = File.Open(Path.Combine(DirectoryPath, SelectionFile), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            if (stream.Length != 32)
                return null;
            Span<byte> id = stackalloc byte[32];
            stream.ReadExactly(id);
            return Guid.TryParseExact(Encoding.ASCII.GetString(id), "N", out var selected) ? selected : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public void SaveSelectedId(Guid id) => WriteAtomically(Path.Combine(DirectoryPath, SelectionFile),
        stream => stream.Write(Encoding.ASCII.GetBytes(id.ToString("N"))));

    internal StickDeadzone LoadStickDeadzone()
    {
        try
        {
            using var stream = File.Open(Path.Combine(DirectoryPath, StickDeadzoneFile), FileMode.Open,
                FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length <= 256 && JsonSerializer.Deserialize<double[]>(stream) is [double left, double right])
            {
                var settings = new StickDeadzone(left, right);
                if (settings.IsValid)
                    return settings;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return StickDeadzone.Default;
    }

    internal void SaveStickDeadzone(StickDeadzone settings)
    {
        if (!settings.IsValid)
            throw new InvalidDataException($"Deadzone must be between 0 and {StickDeadzone.MaximumPercent}%.");
        WriteAtomically(Path.Combine(DirectoryPath, StickDeadzoneFile),
            stream => JsonSerializer.Serialize(stream, new[] { settings.LeftPercent, settings.RightPercent }));
    }

    public IReadOnlyList<StudioProfile> LoadAll() => LoadAll(CancellationToken.None);

    internal IReadOnlyList<StudioProfile> LoadAll(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Directory.Exists(DirectoryPath))
            return [];

        var profiles = new List<StudioProfile>();
        foreach (string file in Directory.EnumerateFiles(DirectoryPath, "*.json"))
        {
            cancellation.ThrowIfCancellationRequested();
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out Guid id))
            {
                try { profiles.Add(Load(id)); }
                catch (FileNotFoundException) { } // A concurrent delete removed this entry.
            }
        }
        return profiles.OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase).ThenBy(profile => profile.Id).ToArray();
    }

    public StudioProfile Load(Guid id)
    {
        var profile = Read(FileFor(id));
        if (profile.Id != id)
            throw new InvalidDataException("The stored profile ID does not match its filename.");
        return profile;
    }

    public void Save(StudioProfile profile) => Write(profile, FileFor(profile.Id));

    public IReadOnlyList<StudioProfile> MigrateLuaProfiles(string? backupDirectory = null) =>
        MigrateLoadedProfiles(LoadAll(), backupDirectory);

    // The desktop can validate saved profiles while its window opens. Conversion,
    // backup and the optimistic concurrency check still run at the original commit point.
    internal IReadOnlyList<StudioProfile> MigrateLoadedProfiles(IReadOnlyList<StudioProfile> originals, string? backupDirectory = null)
    {
        // Convert and compile every profile before replacing any active files.
        var changes = originals.Select(profile => (Original: profile, Updated: LuaProfileMigration.Convert(profile)))
            .Where(pair => !ReferenceEquals(pair.Original, pair.Updated)).ToArray();
        if (changes.Length == 0) return originals;
        // A different window can save while a prefetched profile waits for the UI.
        // Check before taking the backup and again at the actual write.
        foreach (var pair in changes) RequireUnchanged(pair.Original);
        string backup = Path.Combine(backupDirectory ?? Path.Combine(DirectoryPath, "Backups"), "Lua-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        foreach (var pair in changes) File.Copy(FileFor(pair.Original.Id), Path.Combine(backup, pair.Original.Id.ToString("N") + ".json"));
        var applied = new List<(StudioProfile Original, StudioProfile Updated)>();
        try { foreach (var pair in changes) { SaveRecordingEdit(pair.Original, pair.Updated); applied.Add(pair); } }
        catch
        {
            foreach (var pair in applied)
                if (JsonSerializer.Serialize(Load(pair.Original.Id), Format) == JsonSerializer.Serialize(pair.Updated, Format))
                    File.Copy(Path.Combine(backup, pair.Original.Id.ToString("N") + ".json"), FileFor(pair.Original.Id), true);
            throw;
        }
        return LoadAll();
    }

    private void RequireUnchanged(StudioProfile original)
    {
        if (!string.Equals(JsonSerializer.Serialize(Load(original.Id), Format),
            JsonSerializer.Serialize(original, Format), StringComparison.Ordinal))
            throw new InvalidOperationException("This profile changed in another window. Reopen AccessRelay before saving the edit.");
    }

    internal void SaveRecordingEdit(StudioProfile original, StudioProfile updated)
    {
        if (original.Id != updated.Id) throw new InvalidOperationException("The updated profile ID must match the original.");
        RequireUnchanged(original);
        Save(updated);
    }

    public void Delete(Guid id)
    {
        try { File.Delete(FileFor(id)); }
        catch (DirectoryNotFoundException) { }
    }

    public StudioProfile Import(string path)
    {
        var profile = Read(path) with { Id = Guid.NewGuid() };
        Save(profile);
        return profile;
    }

    public void Export(StudioProfile profile, string path) => Write(profile, path);

    internal static string FormatRecording(MacroRecording recording) => JsonSerializer.Serialize(recording, Format);

    internal void ExportRecording(MacroRecording recording, string path)
    {
        recording.Validate();
        if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),
            Path.TrimEndingDirectorySeparator(DirectoryPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a location outside the macro profiles folder.");

        WriteAtomically(path, stream => JsonSerializer.Serialize(stream, recording, Format));
    }

    private string FileFor(Guid id) => Path.Combine(DirectoryPath, id.ToString("N") + ".json");

    private static StudioProfile Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaxFileBytes)
            throw new InvalidDataException("The profile file is too large.");
        ProfileDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<ProfileDocument>(stream, Format);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The profile file is invalid.", error);
        }
        if (document is null || document.Version is not (OriginalVersion or RecordingVersion or LuaVersion or AccessibilityVersion or GamePackVersion or LuaOnlyVersion or ControllerTrainingVersion or PackMovesVersion or PluginActionVersion) || document.Profile is null)
            throw new InvalidDataException("The profile file format is unsupported.");
        document.Profile.Validate();
        return document.Profile;
    }

    private static void Write(StudioProfile profile, string path)
    {
        profile.Validate();
        WriteAtomically(path, stream =>
        {
            int version = profile.Bindings.Values.Any(binding => binding.Script == ScriptKind.PluginAction) ? PluginActionVersion
                : profile.LuaScripts.Values.Any(script => script.Origin is not null) ? PackMovesVersion
                : profile.LuaScripts.Values.Any(script => script.Training is not null) ? ControllerTrainingVersion
                : profile.Timings.Count == 0 && profile.Recordings.Count == 0 ? LuaOnlyVersion
                : profile.GamePack is not null || profile.LuaScripts.Values.Any(script => script.Tuning.Count != 0) ? GamePackVersion
                : profile.StickyControls.Count != 0 || profile.Smoothing != StickSmoothing.Off ? AccessibilityVersion
                : profile.LuaScripts.Count != 0 ? LuaVersion : profile.Recordings.Count == 0 ? OriginalVersion : RecordingVersion;
            JsonSerializer.Serialize(stream, new ProfileDocument(version, profile), Format);
            if (stream.Length > MaxFileBytes)
                throw new InvalidDataException("The profile file is too large.");
        });
    }

    private static void WriteAtomically(string path, Action<FileStream> write)
    {
        string destination = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, "." + Path.GetRandomFileName() + ".tmp");
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream)
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, destination, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
