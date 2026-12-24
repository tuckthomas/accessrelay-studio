using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace AccessRelayStudio.Core;

/// <summary>An installed theme. It holds colors only, so it cannot run code or change the layout.</summary>
internal sealed record StudioTheme(int SchemaVersion, string Base, ImmutableDictionary<string, string> Colors)
{
    internal const string AssetPath = "theme/theme.json";

    internal static StudioTheme Read(ReadOnlySpan<byte> json)
    {
        var theme = JsonSerializer.Deserialize<StudioTheme>(json, GamePackDefinition.Json) ?? throw new InvalidDataException("The theme is empty.");
        theme.Validate();
        return theme;
    }

    internal void Validate()
    {
        if (SchemaVersion != 1 || Base is not ("light" or "dark")) throw new InvalidDataException("A theme needs schema version 1 and a light or dark base.");
        if (Colors is null || Colors.Count == 0) throw new InvalidDataException("A theme needs at least one color.");
        foreach (var (name, value) in Colors)
        {
            if (!StudioThemeColors.Light.ContainsKey(name)) throw new InvalidDataException("Themes cannot change this color: " + name);
            if (value is not { Length: 7 or 9 } || value[0] != '#' || !value.AsSpan(1).ContainsOnlyHex())
                throw new InvalidDataException($"Theme color {name} must look like #1a2b3c or #1a2b3cff.");
        }
        RequireContrast(StudioThemeColors.TextContrast, 4.5);
        RequireContrast(StudioThemeColors.BorderContrast, 3);
    }

    private void RequireContrast((string, string)[] pairs, double minimum)
    {
        foreach (var (first, second) in pairs)
        {
            double ratio = Contrast(Resolve(Base, this, first), Resolve(Base, this, second));
            if (ratio < minimum)
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                    $"Theme color {first} is too hard to see on {second} ({ratio:0.0}:1). It needs at least {minimum:0.0}:1."));
        }
    }

    /// <summary>The color that Studio shows, following references between the built-in colors.</summary>
    internal static string Resolve(string mode, StudioTheme? theme, string name)
    {
        var builtIn = mode == "dark" ? StudioThemeColors.Dark : StudioThemeColors.Light;
        for (int depth = 0; depth < 6; depth++)
        {
            string value = theme?.Colors.GetValueOrDefault(name) ?? builtIn[name];
            if (value[0] == '#') return value;
            name = value["var(--".Length..^1];
        }
        throw new InvalidDataException("A built-in color refers to itself: " + name);
    }

    internal static (byte A, byte R, byte G, byte B) Parse(string color)
    {
        byte Part(int index) => byte.Parse(color.AsSpan(index, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return (color.Length == 9 ? Part(7) : (byte)255, Part(1), Part(3), Part(5));
    }

    private static double Contrast(string first, string second)
    {
        double a = Luminance(first), b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Luminance(string color)
    {
        var (alpha, red, green, blue) = Parse(color);
        if (alpha != 255) throw new InvalidDataException("Theme text, outlines and their backgrounds must be opaque colors.");
        static double Channel(byte value)
        {
            double part = value / 255.0;
            return part <= 0.03928 ? part / 12.92 : Math.Pow((part + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(red) + 0.7152 * Channel(green) + 0.0722 * Channel(blue);
    }
}

file static class HexText
{
    internal static bool ContainsOnlyHex(this ReadOnlySpan<char> text)
    {
        foreach (char c in text) if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }
}
