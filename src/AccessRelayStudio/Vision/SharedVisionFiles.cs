using System.Text.Json;
using System.Text.Json.Serialization;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

/// <summary>Small host-owned settings and reports beside the shared weights. A damaged file reads as missing.</summary>
internal sealed class SharedVisionFiles(string directory)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { WriteIndented = true, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    internal string Root { get; } = Path.GetFullPath(directory);
    private string Folder => Path.Combine(Root, ".shared", "vision");

    internal T? Load<T>(string name) where T : class
    {
        string path = Path.Combine(Folder, name);
        try
        {
            if (!File.Exists(path)) return null;
            GamePackDefinition.RejectLinks(Root, path);
            using var file = File.OpenRead(path);
            return file.Length <= 65536 ? JsonSerializer.Deserialize<T>(file, Json) : null;
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        { return null; }
    }

    internal void Save<T>(string name, T value)
    {
        Directory.CreateDirectory(Root);
        GamePackDefinition.RejectLinks(Root, Root);
        foreach (string folder in new[] { Path.Combine(Root, ".shared"), Folder })
            GamePackDefinition.RejectLinks(Root, Directory.CreateDirectory(folder).FullName);
        string path = Path.Combine(Folder, name), temp = Path.Combine(Folder, Path.GetRandomFileName());
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, value, Json);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal string[] Names(string pattern) => Directory.Exists(Folder)
        ? [.. Directory.EnumerateFiles(Folder, pattern).Select(path => Path.GetFileName(path)).Take(64)] : [];

    internal void Delete(string name)
    {
        string path = Path.Combine(Folder, name);
        if (!File.Exists(path)) return;
        GamePackDefinition.RejectLinks(Root, path);
        File.Delete(path);
    }
}
