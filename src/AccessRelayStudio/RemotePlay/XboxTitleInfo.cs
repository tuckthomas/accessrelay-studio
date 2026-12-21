using System.Globalization;
using System.Text.Json;

namespace AccessRelayStudio.RemotePlay;

internal sealed record XboxTitleInfo(uint Id, bool Focused)
{
    internal static bool IsTitleMessage(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty("target", out var target)
        && target.ValueKind == JsonValueKind.String
        && target.GetString()!.EndsWith("/titleinfo", StringComparison.OrdinalIgnoreCase);

    internal static XboxTitleInfo? Read(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return null;
        try
        {
            using var nested = content.ValueKind == JsonValueKind.String ? JsonDocument.Parse(content.GetString()!) : null;
            var data = nested?.RootElement ?? content;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("focused", out var focus)
                || focus.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            if (!data.TryGetProperty("titleid", out var value) && !data.TryGetProperty("titleId", out value))
                return focus.GetBoolean() ? null : new(0, false);
            uint id;
            if (value.ValueKind == JsonValueKind.String)
            {
                var hex = value.GetString()!.AsSpan();
                if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
                if (!uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out id)) return null;
            }
            else if (value.ValueKind != JsonValueKind.Number || !value.TryGetUInt32(out id)) return null;
            return new(id, focus.GetBoolean());
        }
        catch (JsonException) { return null; }
    }
}
