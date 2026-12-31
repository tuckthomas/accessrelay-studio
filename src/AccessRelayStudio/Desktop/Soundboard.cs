using System.Runtime.InteropServices;
using System.Text.Json;

namespace AccessRelayStudio.Desktop;

internal sealed class Soundboard(string directory)
{
    internal const int ScriptQueueLimit = 64;
    internal string DirectoryPath => Path.GetFullPath(directory);
    internal record Sound(Guid Id, string Name, int DurationMs, string Binding = "", Guid? ProfileId = null);
    internal record Profile(Guid Id, string Name);
    private record Selection(List<Profile> Profiles, Guid? Active);
    private string ProfileFile => Path.Combine(directory, "profiles.json");
    private Selection? _selection;
    private Selection Current => _selection ??= File.Exists(ProfileFile)
        ? JsonSerializer.Deserialize<Selection>(File.ReadAllBytes(ProfileFile)) ?? throw new InvalidDataException("Invalid soundboard profiles.")
        : new([], null);
    internal IReadOnlyList<Profile> Profiles => Current.Profiles;
    internal Guid? Active => Current.Active;
    internal IEnumerable<Sound> ActiveSounds => Sounds.Where(s => s.ProfileId == Active);

    private void SaveSelection(Selection next)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(ProfileFile + ".tmp", JsonSerializer.SerializeToUtf8Bytes(next));
        File.Move(ProfileFile + ".tmp", ProfileFile, true);
        _selection = next;
        Reset();
    }

    private void ValidateProfile(Guid? id)
    {
        if (id != null && !Profiles.Any(p => p.Id == id))
            throw new InvalidDataException("Choose an existing soundboard profile.");
    }

    internal void SelectProfile(Guid? id)
    {
        ValidateProfile(id);
        SaveSelection(Current with { Active = id });
    }

    internal void CreateProfile(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 80 || name.Any(char.IsControl))
            throw new InvalidDataException("Enter a profile name of 1–80 characters.");
        if (name.Equals("No profile", StringComparison.OrdinalIgnoreCase) ||
            Profiles.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Choose a different soundboard profile name.");
        var profile = new Profile(Guid.NewGuid(), name);
        SaveSelection(new([.. Profiles, profile], profile.Id));
    }

    internal void DeleteProfile(Guid id)
    {
        ValidateProfile(id);
        // Keep the audio and script IDs. Retire shortcuts so none become active unexpectedly.
        Save(Sounds.Select(s => s.ProfileId == id ? s with { ProfileId = null, Binding = "" } : s).ToList());
        SaveSelection(new(Profiles.Where(p => p.Id != id).ToList(), Active == id ? null : Active));
    }

    internal void Move(Guid id, Guid? profileId)
    {
        ValidateProfile(profileId);
        var sound = Find(id);
        CheckBinding(sound with { ProfileId = profileId }, sound.Binding);
        Save(Sounds.Select(s => s.Id == id ? s with { ProfileId = profileId } : s).ToList());
    }
    internal static readonly Guid Duck = new("fbe47365-cdbc-4499-b757-b600b9ba8423");
    private string Manifest => Path.Combine(directory, "sounds.json");
    private string Samples(Guid id) => Path.Combine(directory, $"{id:N}.pcm");
    private List<Sound>? _sounds;
    internal List<Sound> Sounds => _sounds ??= Load();

    private List<Sound> Load()
    {
        // An empty saved list means the user removed the starter sound.
        if (!File.Exists(Manifest)) return [new(Duck, "Duck Quack", 460)];
        return JsonSerializer.Deserialize<List<Sound>>(File.ReadAllBytes(Manifest))
            ?? throw new InvalidDataException("Invalid soundboard.");
    }

    // Only an assignment or explicit opt-in enables shortcuts on future launches.
    private string ShortcutPreference => Path.Combine(directory, "shortcuts.enabled");
    internal bool ResumeShortcuts => File.Exists(ShortcutPreference) && Sounds.Any(s => s.Binding != "");

    internal void SetShortcuts(bool enabled)
    {
        if (enabled && Sounds.Any(s => s.Binding != ""))
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(ShortcutPreference, "enabled");
        }
        else if (File.Exists(ShortcutPreference)) File.Delete(ShortcutPreference);
    }

    private void Save(List<Sound> sounds)
    {
        Directory.CreateDirectory(directory);
        string temp = Manifest + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(sounds));
        File.Move(temp, Manifest, true);
        _sounds = sounds;
        if (!sounds.Any(s => s.Binding != "")) SetShortcuts(false);
    }

    internal Sound Find(Guid id) => Sounds.FirstOrDefault(s => s.Id == id)
        ?? throw new InvalidDataException("Sound no longer available.");

    internal void Add(string name, float[] samples, Guid? profileId = null)
    {
        ValidateProfile(profileId);
        if (samples.Length is < 4800 or > 1440000) throw new InvalidDataException("Select 0.1 to 30 seconds.");
        // Speech can end partway through a millisecond. Pad the last frame for PCM length validation.
        if (samples.Length % 48 != 0) Array.Resize(ref samples, (samples.Length + 47) / 48 * 48);
        var sound = new Sound(Guid.NewGuid(), name, samples.Length / 48, ProfileId: profileId);
        var next = new List<Sound>(Sounds) { sound };
        Directory.CreateDirectory(directory);
        string path = Samples(sound.Id);
        try
        {
            File.WriteAllBytes(path, MemoryMarshal.AsBytes(samples.AsSpan()));
            Save(next);
        }
        catch { File.Delete(path); throw; }
    }

    internal void Remove(Guid id)
    {
        Find(id);
        Save(Sounds.Where(s => s.Id != id).ToList());
        if (id != Duck) File.Delete(Samples(id));
    }

    internal void Bind(Guid id, string binding)
    {
        var sound = Find(id);
        if (binding != "" && !Bindings.ContainsKey(binding)) throw new InvalidDataException("Choose a key or controller button.");
        CheckBinding(sound, binding);
        Save(Sounds.Select(s => s.Id == id ? sound with { Binding = binding } : s).ToList());
        if (binding != "") SetShortcuts(true);
    }

    private void CheckBinding(Sound sound, string binding)
    {
        if (binding != "" && Sounds.FirstOrDefault(s => s.Id != sound.Id && s.ProfileId == sound.ProfileId && s.Binding == binding) is { } other)
            throw new InvalidOperationException($"Already assigned to {other.Name}. Clear the shortcut before continuing.");
    }

    internal float[] Read(Sound sound)
    {
        if (sound.Id == Duck) return Quack();
        var path = Samples(sound.Id);
        if (new FileInfo(path).Length != sound.DurationMs * 48L * sizeof(float) || sound.DurationMs is < 100 or > 30000)
            throw new InvalidDataException("The saved clip is damaged.");
        return MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(path)).ToArray();
    }

    // A double-reed rasp with a quick pitch scoop and descending nasal resonances.
    private static float[] Quack()
    {
        var audio = new float[460 * 48];
        var random = new Random(73);
        double phase = 0, jitter = 0;
        for (int i = 0; i < audio.Length; i++)
        {
            double t = i / 48000d, noise = random.NextDouble() * 2 - 1;
            jitter = .93 * jitter + .07 * noise;
            double pitch = 205 + 115 * (1 - Math.Exp(-t * 48)) - 320 * t + 32 * jitter + 4 * Math.Sin(130 * t);
            phase += Math.Tau * pitch / 48000;
            double envelope = (1 - Math.Exp(-t * 180)) / (1 + Math.Exp((t - .315) * 44));
            double value = 0;
            for (int h = 1; h <= 19; h++)
            {
                double hz = pitch * h;
                double gain = Math.Exp(-Math.Pow((hz - 850 - 320 * Math.Exp(-12 * t)) / 330, 2))
                    + .7 * Math.Exp(-Math.Pow((hz - 1670) / 420, 2)) + .25 * Math.Exp(-Math.Pow((hz - 3100) / 650, 2));
                value += gain * Math.Sin(h * phase + .2 * h * h);
            }
            audio[i] = (float)(.72 * envelope * (.85 + .15 * Math.Sin(phase / 2)) * Math.Tanh(.52 * value + .09 * noise));
        }
        return audio;
    }

    // Positive codes are Windows virtual keys, negative codes are XInput button masks.
    internal static readonly Dictionary<string, int> Bindings = CreateBindings();
    private static Dictionary<string, int> CreateBindings()
    {
        var result = new Dictionary<string, int>();
        foreach (char key in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789") result[$"Key {key}"] = key;
        for (int i = 1; i <= 12; i++) if (i != 9) result[$"F{i}"] = 111 + i;
        for (int i = 0; i <= 9; i++) result[$"Numpad {i}"] = 96 + i;
        string[] buttons = ["D-pad up", "D-pad down", "D-pad left", "D-pad right", "Menu", "View", "LS", "RS", "LB", "RB", "LT", "RT", "A", "B", "X", "Y"];
        for (int i = 0; i < buttons.Length; i++) result["Controller " + buttons[i]] = -(1 << i);
        return result;
    }

    private readonly HashSet<int> _down = [];
    internal void Reset() => _down.Clear();
    internal Sound? Pressed(Func<int, bool> keyDown, int buttons)
    {
        Sound? selected = null;
        foreach (var sound in ActiveSounds)
        {
            if (!Bindings.TryGetValue(sound.Binding, out int code)) continue;
            bool down = code > 0 ? keyDown(code) : (buttons & -code) != 0;
            if (!down) _down.Remove(code);
            else if (_down.Add(code)) selected = sound;
        }
        return selected;
    }
}
