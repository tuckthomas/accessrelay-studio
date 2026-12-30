using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AccessRelayStudio.Core;

public enum AiProviderKind
{
    LocalGguf,
    OpenAiCompatible,
    OpenAi,
    Anthropic,
    Gemini,
    Plugin
}

public sealed record AiProviderEntry(
    string Id,
    string Name,
    AiProviderKind Kind,
    string BaseUrl = "",
    string Model = "",
    string LocalModelId = "",
    int ContextLength = 8192,
    int GpuLayers = -1,
    int IdleUnloadMinutes = 10);

public sealed record AiProviderSettings(
    int Format,
    string ActiveProviderId,
    ImmutableArray<AiProviderEntry> Providers);

/// <summary>Non-secret AI provider configuration persisted under Preferences. API keys live exclusively in SecretStore (DPAPI).</summary>
internal sealed class AiProviderStore
{
    internal const string DefaultLocalId = "local-gguf";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private readonly object _gate = new();
    private readonly string _filePath;

    internal AiProviderStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _filePath = Path.Combine(Path.GetFullPath(directory), "ai-providers.json");
    }

    internal static AiProviderSettings CreateDefault() => new(
        1,
        DefaultLocalId,
        [new AiProviderEntry(DefaultLocalId, "Local GGUF model (llama.cpp)", AiProviderKind.LocalGguf, ContextLength: 8192, GpuLayers: -1, IdleUnloadMinutes: 10)]);

    internal static string DefaultBaseUrl(AiProviderKind kind) => kind switch
    {
        AiProviderKind.OpenAi => "https://api.openai.com/v1",
        AiProviderKind.Anthropic => "https://api.anthropic.com",
        AiProviderKind.Gemini => "https://generativelanguage.googleapis.com",
        _ => ""
    };

    internal static string ValidateBaseUrl(AiProviderKind kind, string? rawUrl)
    {
        if (kind == AiProviderKind.LocalGguf) return "";
        string value = (rawUrl ?? "").Trim().TrimEnd('/');
        if (value.Length == 0) value = DefaultBaseUrl(kind);
        if (value.Length == 0)
            throw new InvalidDataException("Enter the endpoint base URL (for example http://127.0.0.1:11434/v1).");
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            throw new InvalidDataException("Enter a valid endpoint URL.");
        if (uri.Scheme == Uri.UriSchemeHttps) return value;
        if (uri.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(uri.Host)) return value;
        throw new InvalidDataException("Provider endpoints must use HTTPS, or HTTP on localhost / 127.0.0.1.");
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.Equals("127.0.0.1", StringComparison.Ordinal)
        || host.Equals("::1", StringComparison.Ordinal);

    internal static AiProviderEntry NormalizeAndValidate(AiProviderEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!GamePackManifest.Identifier(entry.Id, 60))
            throw new InvalidDataException("Provider ID must use lowercase letters, numbers, dashes, underscores, or dots.");
        string name = (entry.Name ?? "").Trim();
        if (name.Length is 0 or > 80 || name.Any(char.IsControl))
            throw new InvalidDataException("Enter a provider name (up to 80 characters).");
        if (!Enum.IsDefined(entry.Kind) || entry.Kind == AiProviderKind.Plugin)
            throw new InvalidDataException("Choose a supported provider type.");
        string baseUrl = ValidateBaseUrl(entry.Kind, entry.BaseUrl);
        string model = (entry.Model ?? "").Trim();
        if (model.Length > 160 || model.Any(char.IsControl))
            throw new InvalidDataException("Model name is too long or contains invalid characters.");
        string localModelId = (entry.LocalModelId ?? "").Trim();
        if (localModelId.Length > 80 || (localModelId.Length > 0 && !GamePackManifest.Identifier(localModelId, 80)))
            throw new InvalidDataException("Invalid local model identifier.");
        int ctx = Math.Clamp(entry.ContextLength <= 0 ? 8192 : entry.ContextLength, 1024, 131072);
        int gpuLayers = entry.GpuLayers < -1 ? -1 : Math.Min(entry.GpuLayers, 256);
        int idle = Math.Clamp(entry.IdleUnloadMinutes, 0, 240);
        return new(entry.Id, name, entry.Kind, baseUrl, model, localModelId, ctx, gpuLayers, idle);
    }

    internal AiProviderSettings Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_filePath) || new FileInfo(_filePath).Length > 256 * 1024)
                    return CreateDefault();
                var loaded = JsonSerializer.Deserialize<AiProviderSettings>(File.ReadAllBytes(_filePath), Json);
                if (loaded is null || loaded.Format != 1 || loaded.Providers.IsDefaultOrEmpty)
                    return CreateDefault();
                var valid = loaded.Providers.Select(NormalizeAndValidate).DistinctBy(p => p.Id).ToImmutableArray();
                if (valid.IsEmpty) return CreateDefault();
                string active = !string.IsNullOrWhiteSpace(loaded.ActiveProviderId) && GamePackManifest.Identifier(loaded.ActiveProviderId, 60)
                    ? loaded.ActiveProviderId
                    : valid[0].Id;
                return new(1, active, valid);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                return CreateDefault();
            }
        }
    }

    internal void Save(AiProviderSettings settings)
    {
        var normalized = settings.Providers.Select(NormalizeAndValidate).ToImmutableArray();
        if (normalized.IsEmpty)
            throw new InvalidDataException("Keep at least one AI provider configured.");
        if (normalized.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != normalized.Length)
            throw new InvalidDataException("Provider IDs must be unique.");
        string active = !string.IsNullOrWhiteSpace(settings.ActiveProviderId) && GamePackManifest.Identifier(settings.ActiveProviderId, 60)
            ? settings.ActiveProviderId
            : normalized[0].Id;
        var clean = new AiProviderSettings(1, active, normalized);
        lock (_gate)
        {
            string folder = Path.GetDirectoryName(_filePath)!;
            Directory.CreateDirectory(folder);
            string temp = _filePath + ".new";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(clean, Json));
            File.Move(temp, _filePath, overwrite: true);
        }
    }

    internal AiProviderSettings Upsert(AiProviderEntry entry, bool makeActive = false)
    {
        var clean = NormalizeAndValidate(entry);
        var current = Load();
        var list = current.Providers.ToBuilder();
        int idx = -1;
        for (int i = 0; i < list.Count; i++) { if (list[i].Id == clean.Id) { idx = i; break; } }
        if (idx >= 0) list[idx] = clean;
        else list.Add(clean);
        var next = current with { Providers = list.ToImmutable(), ActiveProviderId = makeActive ? clean.Id : current.ActiveProviderId };
        Save(next);
        return next;
    }

    internal AiProviderSettings Remove(string id)
    {
        var current = Load();
        var remaining = current.Providers.Where(item => item.Id != id).ToImmutableArray();
        if (remaining.IsEmpty)
            throw new InvalidDataException("At least one AI provider must remain configured.");
        var next = current with
        {
            Providers = remaining,
            ActiveProviderId = current.ActiveProviderId == id ? remaining[0].Id : current.ActiveProviderId
        };
        Save(next);
        return next;
    }

    internal AiProviderSettings SetActive(string id, IReadOnlyCollection<string>? externalIds = null)
    {
        var current = Load();
        bool exists = current.Providers.Any(item => item.Id == id)
            || (externalIds is not null && externalIds.Contains(id, StringComparer.Ordinal));
        if (!exists)
            throw new InvalidDataException("Choose a configured AI provider.");
        var next = current with { ActiveProviderId = id };
        Save(next);
        return next;
    }
}
