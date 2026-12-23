using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace AccessRelayStudio.Desktop;

/// <param name="Start">A program path, or a launcher address built here from validated identifiers.</param>
internal sealed record PcGame(string Id, string Name, string? Store, string Start, string Folder, string? Program, string? ImageUrl);

/// <summary>Finds installed PC games in folders the user chose. It reads store records and file names only;
/// it never opens a program, and it never looks outside those folders except in Epic's own install records.</summary>
internal static partial class PcGameScanner
{
    private const int MaximumGames = 1000, MaximumRecordBytes = 1 << 20;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly EnumerationOptions TopOnly = new() { IgnoreInaccessible = true };
    private static readonly EnumerationOptions Nearby = new() { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 4 };

    internal static IReadOnlyList<PcGame> Scan(string root, string? epicRecords, CancellationToken ct)
    {
        root = Normalize(root);
        var found = new Dictionary<string, PcGame>(Paths);
        var claimed = new HashSet<string>(Paths);
        void Add(PcGame game) { if (found.Count < MaximumGames) found.TryAdd(game.Start, game); }

        if (SteamApps(root) is { } steam) { foreach (var game in Steam(steam.Folder, steam.Only)) Add(game); return Sorted(); }
        foreach (var (folder, game) in Epic(epicRecords))
            if (Inside(root, folder)) { claimed.Add(folder); if (game is not null) Add(game); }
        if (claimed.Contains(root)) return Sorted();

        var children = Directories(root);
        var fallback = Program(root, 0);
        if (children.Any(child => GameParts().IsMatch(Path.GetFileName(child))) || fallback is not null && Similar(root, fallback))
        {
            if (Single(root) is { } whole) Add(whole);
            return Sorted();
        }
        foreach (string child in children)
        {
            ct.ThrowIfCancellationRequested();
            if (claimed.Any(folder => Inside(child, folder))) continue;
            if (SteamApps(child) is { } nested) foreach (var game in Steam(nested.Folder, null)) Add(game);
            else if (Single(child) is { } game) Add(game);
        }
        if (found.Count == 0 && fallback is not null) Add(FromProgram(root, fallback));
        return Sorted();

        IReadOnlyList<PcGame> Sorted() => found.Values.OrderBy(game => game.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool Inside(string root, string path) => Paths.Equals(root, path)
        || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static PcGame? Single(string folder) => XboxApp(folder) ?? (Program(folder, 4) is { } program ? FromProgram(folder, program) : null);

    private static PcGame FromProgram(string folder, string program) =>
        new(Id(program), Path.GetFileName(folder), null, program, folder, program, null);

    // Steam: the chosen folder can be the library, its steamapps folder, the common folder or one game in it.
    private static (string Folder, string? Only)? SteamApps(string folder)
    {
        string inside = Path.Combine(folder, "steamapps");
        if (Directory.Exists(inside)) return (inside, null);
        if (Paths.Equals(Path.GetFileName(folder), "steamapps")) return (folder, null);
        string? parent = Path.GetDirectoryName(folder), above = Path.GetDirectoryName(parent);
        if (Paths.Equals(Path.GetFileName(folder), "common") && Paths.Equals(Path.GetFileName(parent), "steamapps")) return (parent!, null);
        if (Paths.Equals(Path.GetFileName(parent), "common") && Paths.Equals(Path.GetFileName(above), "steamapps")) return (above!, Path.GetFileName(folder));
        return null;
    }

    private static IEnumerable<PcGame> Steam(string steamApps, string? only)
    {
        foreach (string record in Files(steamApps, "appmanifest_*.acf", TopOnly))
        {
            if (Read(record) is not { } text) continue;
            string? Value(string key) => Regex.Match(text, $"\"{key}\"\\s+\"([^\"\\r\\n]*)\"", RegexOptions.IgnoreCase) is { Success: true } match ? match.Groups[1].Value : null;
            if (!uint.TryParse(Value("appid"), NumberStyles.None, CultureInfo.InvariantCulture, out uint id) || id is 0 or 228980 or 250820
                || Value("name") is not { Length: > 0 } name || SteamTools().IsMatch(name)
                || !int.TryParse(Value("StateFlags"), NumberStyles.None, CultureInfo.InvariantCulture, out int state) || (state & 4) == 0
                || Value("installdir") is not { Length: > 0 } folder || Path.GetFileName(folder) != folder || only is not null && !Paths.Equals(folder, only)) continue;
            string path = Path.Combine(steamApps, "common", folder);
            if (!Directory.Exists(path)) continue;
            string start = "steam://rungameid/" + id.ToString(CultureInfo.InvariantCulture);
            yield return new(Id(start), name, "Steam", start, path, null,
                $"https://cdn.cloudflare.steamstatic.com/steam/apps/{id.ToString(CultureInfo.InvariantCulture)}/library_600x900.jpg");
        }
    }

    // Folders of other Epic items, such as Unreal Engine, are returned without a game so they are not scanned as one.
    private static IEnumerable<(string Folder, PcGame? Game)> Epic(string? records)
    {
        if (records is null) yield break;
        foreach (string record in Files(records, "*.item", TopOnly))
        {
            if (Read(record) is not { } text) continue;
            (string, PcGame?)? result = null;
            try
            {
                using var json = JsonDocument.Parse(text);
                var item = json.RootElement;
                string Value(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
                if (Value("InstallLocation") is not { Length: > 0 } location) continue;
                string folder = Normalize(location);
                bool isGame = item.TryGetProperty("AppCategories", out var kinds) && kinds.ValueKind == JsonValueKind.Array
                    && kinds.EnumerateArray().Any(kind => kind.ValueKind == JsonValueKind.String && kind.GetString() == "games");
                string[] ids = [Value("CatalogNamespace"), Value("CatalogItemId"), Value("AppName")];
                PcGame? game = null;
                if (isGame && Value("DisplayName") is { Length: > 0 } name && Directory.Exists(folder) && ids.All(id => EpicId().IsMatch(id)))
                {
                    string start = $"com.epicgames.launcher://apps/{string.Join("%3A", ids)}?action=launch&silent=true";
                    string program = Path.GetFullPath(Path.Combine(folder, Value("LaunchExecutable")));
                    game = new(Id(start), name, "Epic Games", start, folder, Inside(folder, program) && File.Exists(program) ? program : null, null);
                }
                result = (folder, game);
            }
            catch (Exception error) when (error is JsonException or ArgumentException or IOException or NotSupportedException or InvalidOperationException) { }
            if (result is { } value) yield return value;
        }
    }

    // Games from the Xbox app on this PC must start through Windows, not through their program file.
    private static PcGame? XboxApp(string folder)
    {
        string? record = new[] { Path.Combine(folder, "Content", "MicrosoftGame.config"), Path.Combine(folder, "MicrosoftGame.config") }.FirstOrDefault(File.Exists);
        if (record is null || Read(record) is not { } text) return null;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XDocument.Load(reader).Root!;
            XElement? Child(XElement? parent, string name) => parent?.Elements().FirstOrDefault(item => item.Name.LocalName == name);
            var identity = Child(root, "Identity");
            string name = identity?.Attribute("Name")?.Value ?? "", publisher = identity?.Attribute("Publisher")?.Value ?? "";
            string app = Child(Child(root, "ExecutableList"), "Executable")?.Attribute("Id")?.Value ?? "Game";
            if (publisher.Length == 0 || !PackageName().IsMatch(name) || !PackageName().IsMatch(app)) return null;
            string? title = Child(root, "ShellVisuals")?.Attribute("DefaultDisplayName")?.Value;
            string start = $"shell:AppsFolder\\{name}_{PublisherId(publisher)}!{app}";
            return new(Id(start), string.IsNullOrWhiteSpace(title) || title.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(folder) : title,
                "Xbox app", start, folder, null, null);
        }
        catch (XmlException) { return null; }
    }

    /// <summary>The publisher part of a Windows package family name.</summary>
    internal static string PublisherId(string publisher)
    {
        const string alphabet = "0123456789abcdefghjkmnpqrstvwxyz";
        var hash = SHA256.HashData(Encoding.Unicode.GetBytes(publisher));
        var bits = string.Concat(hash.Take(8).Select(value => Convert.ToString(value, 2).PadLeft(8, '0'))) + "0";
        return string.Concat(Enumerable.Range(0, 13).Select(i => alphabet[Convert.ToInt32(bits.Substring(i * 5, 5), 2)]));
    }

    private static string? Program(string folder, int depth)
    {
        var options = depth == 0 ? TopOnly : Nearby;
        return Files(folder, "*.exe", options)
            .Where(path => !NotAGame().IsMatch(Path.GetFileNameWithoutExtension(path)) && !Path.GetRelativePath(folder, path).Split(Path.DirectorySeparatorChar)
                .SkipLast(1).Any(part => SupportFolder().IsMatch(part)))
            .Select(path => (Path: path, Similar: Similar(folder, path), Depth: path.Count(letter => letter == Path.DirectorySeparatorChar), Size: Size(path)))
            .OrderByDescending(item => item.Similar).ThenBy(item => item.Depth).ThenByDescending(item => item.Size).ThenBy(item => item.Path, Paths)
            .Select(item => item.Path).FirstOrDefault();
    }

    private static bool Similar(string folder, string program)
    {
        string a = Letters(Path.GetFileName(folder)), b = Letters(Path.GetFileNameWithoutExtension(program));
        return a.Length > 2 && b.Length > 2 && (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal));
    }

    private static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();
    private static string Id(string start) => "pc-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(start.ToLowerInvariant())))[..24];
    private static long Size(string path) { try { return new FileInfo(path).Length; } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; } }

    private static string? Read(string path)
    {
        try { return new FileInfo(path).Length <= MaximumRecordBytes ? File.ReadAllText(path) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }
    private static string[] Directories(string path)
    {
        try { return Directory.GetDirectories(path, "*", TopOnly); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }
    private static string[] Files(string path, string pattern, EnumerationOptions options)
    {
        try { return Directory.GetFiles(path, pattern, options); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    [GeneratedRegex(@"^(bin|binaries|engine|content|data|x64|win64|.+_data|_commonredist)$", RegexOptions.IgnoreCase)]
    private static partial Regex GameParts();
    [GeneratedRegex(@"unins|setup|install|redist|crash|report|helper|updat|patcher|prereq|touchup|activation|config|settings|diagnos|anticheat|battleye|beservice|cefprocess|webview|dotnet|directx|dxweb|^(easy|vc_|7z|ffmpeg|python)|server$", RegexOptions.IgnoreCase)]
    private static partial Regex NotAGame();
    [GeneratedRegex(@"redist|^(support|tools|directx|dotnet|__installer|easyanticheat|battleye|installers?)$", RegexOptions.IgnoreCase)]
    private static partial Regex SupportFolder();
    [GeneratedRegex(@"^(proton\b|steam linux runtime|steamworks )", RegexOptions.IgnoreCase)]
    private static partial Regex SteamTools();
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,128}$")] private static partial Regex EpicId();
    [GeneratedRegex(@"^[A-Za-z0-9.-]{1,64}$")] private static partial Regex PackageName();
}
