using System.Security.Cryptography;
using System.Text;

namespace EliteScriptStudio.RemotePlay;

// One preference for the current Windows user's single Xbox sign-in. Never use
// this file as a source of consoles or an instruction to start playback.
internal sealed class XboxConsoleSelection(string? directory = null)
{
    private readonly string _file = Path.Combine(directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Preferences"),
        "last-xbox-console.sha256");
    private string? _preferred, _requested;
    private bool _loaded;
    internal IReadOnlyList<XboxConsole> Items { get; private set; } = [];
    internal XboxConsole? Selected { get; private set; }

    private static string Key(string id) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes("AccessRelayStudio.XboxHome.selection.v1\n" + id)));

    internal void Update(IReadOnlyList<XboxConsole> items)
    {
        Items = items;
        if (!_loaded)
        {
            _loaded = true;
            try
            {
                if (File.Exists(_file) && new FileInfo(_file).Length == 64)
                {
                    var value = File.ReadAllText(_file);
                    if (value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) _preferred = value;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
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
    }

    internal void RememberConnected()
    {
        if (Selected is not { } console) return;
        string key = Key(console.Id);
        if (_preferred == key) return;
        _preferred = key;
        string temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            try
            {
                File.WriteAllText(temporary, key);
                File.Move(temporary, _file, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A read-only settings folder must not tear down a working player.
            _preferred = null;
        }
    }

    internal void Clear()
    {
        Items = [];
        Selected = null;
        _loaded = true;
        _preferred = _requested = null;
        try { File.Delete(_file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
