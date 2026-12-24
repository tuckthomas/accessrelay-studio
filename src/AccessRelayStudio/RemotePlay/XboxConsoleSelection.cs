using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AccessRelayStudio.RemotePlay;

// Preferences restore the picker. Playback always needs a fresh console list and
// an explicit Connect, except once after Studio closed with the player connected.
internal sealed class XboxConsoleSelection(string? directory = null)
{
    private readonly string _directory = directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Preferences");
    private string ConsoleFile => Path.Combine(_directory, "last-xbox-console.sha256");
    private string SourceFile => Path.Combine(_directory, "capture-source.txt");
    private string OverlayFile => Path.Combine(_directory, "window-overlays.txt");
    private string VideoFile => Path.Combine(_directory, "xbox-video.json");
    private string ResumeFile => Path.Combine(_directory, "resume-player.txt");
    private string? _preferred, _requested;
    private bool _loaded;
    internal IReadOnlyList<XboxConsole> Items { get; private set; } = [];
    internal XboxConsole? Selected { get; private set; }
    internal bool MissingChoice => Selected is null && (_preferred != null || _requested != null);
    internal bool HasSavedChoice
    {
        get { LoadChoice(); return _preferred != null || _requested != null; }
    }

    private static string Key(string id) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes("AccessRelayStudio.XboxHome.selection.v1\n" + id)));

    private static string? Read(string path, int limit = 64)
    {
        try { return File.Exists(path) && new FileInfo(path).Length <= limit ? File.ReadAllText(path) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal XboxVideoPreferences LoadVideo()
    {
        try
        {
            if (Read(VideoFile, 1024) is { } json &&
                JsonSerializer.Deserialize<XboxVideoPreferences>(json) is { Valid: true } saved) return saved;
        }
        catch (JsonException) { /* Fall back to automatic selection for damaged settings. */ }
        return new();
    }

    internal bool SaveVideo(XboxVideoPreferences value) =>
        value.Valid && Write(VideoFile, JsonSerializer.Serialize(value));

    private void LoadChoice()
    {
        if (_loaded) return;
        _loaded = true;
        if (Read(ConsoleFile) is { Length: 64 } value && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            _preferred = value;
    }

    internal bool RestoreDirect()
    {
        LoadChoice();
        return Read(SourceFile) switch
        {
            "xbox" => true,
            null => _preferred != null, // Upgrade an existing saved Xbox choice.
            _ => false
        };
    }

    internal void RememberSource(bool direct) => Write(SourceFile, direct ? "xbox" : "window");

    /// <summary>Shows Studio's overlays over a captured window, such as the Xbox app. On unless turned off.</summary>
    internal bool WindowOverlays => Read(OverlayFile) != "off";
    internal bool SaveWindowOverlays(bool enabled) => Write(OverlayFile, enabled ? "on" : "off");

    // The value names the player, so another console type can restore its own.
    internal void RememberPlayer() => Write(ResumeFile, "xbox");

    // One use only. A connection that fails must not repeat on every start.
    internal bool TakePlayer()
    {
        if (Read(ResumeFile) != "xbox") return false;
        try { File.Delete(ResumeFile); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal void Update(IReadOnlyList<XboxConsole> items)
    {
        Items = items;
        LoadChoice();
        // Preserve a choice made during discovery, including when the server
        // changes the order or name. Never redirect a missing choice to row 0.
        Selected = _requested is not null ? items.FirstOrDefault(x => x.Id == _requested)
            : _preferred is { } key ? items.FirstOrDefault(x => Key(x.Id) == key)
            : items.Count == 1 ? items[0] : null;
        _requested ??= Selected?.Id;
    }

    internal void Select(string id)
    {
        Selected = Items.FirstOrDefault(x => x.Id == id)
            ?? throw new InvalidOperationException("That console is no longer available. Choose another console.");
        _requested = id;
        RememberChoice();
    }

    internal void RememberChoice()
    {
        if (Selected is not { } console) return;
        string key = Key(console.Id);
        if (_preferred != key && Write(ConsoleFile, key)) _preferred = key;
    }

    private bool Write(string path, string value)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_directory);
            try
            {
                File.WriteAllText(temporary, value);
                File.Move(temporary, path, overwrite: true);
                return true;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A read-only settings folder must not tear down a working player.
            return false;
        }
    }

    internal void Clear()
    {
        Items = [];
        Selected = null;
        _loaded = true;
        _preferred = _requested = null;
        try { File.Delete(ConsoleFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
