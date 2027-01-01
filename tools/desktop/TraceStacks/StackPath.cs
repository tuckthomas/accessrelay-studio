using System.Security.Cryptography;
using System.Text;

internal enum StackState { Resolved, Partial, Unresolved, Missing }

// Module and method are null when the trace does not name them.
internal readonly record struct Frame(string? Module, string? Method);

/// <summary>A bounded call path, innermost frame first, holding display names only.</summary>
internal sealed class StackPath : IEquatable<StackPath>
{
    internal const int MaxFrames = 32;
    internal static readonly StackPath Missing = new([], StackState.Missing, false);

    internal string[] Frames { get; }
    internal StackState State { get; }
    internal bool Truncated { get; }
    internal string Key { get; }

    private StackPath(string[] frames, StackState state, bool truncated)
    {
        (Frames, State, Truncated) = (frames, state, truncated);
        Key = $"{string.Join('\n', frames)}\n{state} {truncated}";
    }

    /// <summary>The state covers every frame, including the ones cut from the display.</summary>
    internal static StackPath From(IEnumerable<Frame> frames)
    {
        var shown = new List<string>(MaxFrames);
        int count = 0, resolved = 0;
        foreach (var frame in frames)
        {
            count++;
            if (frame.Method is not null) resolved++;
            if (shown.Count < MaxFrames) shown.Add(Names.Frame(frame));
        }
        if (count == 0) return Missing;
        var state = resolved == count ? StackState.Resolved : resolved == 0 ? StackState.Unresolved : StackState.Partial;
        return new([.. shown], state, count > MaxFrames);
    }

    public bool Equals(StackPath? other) => other is not null && Key == other.Key;
    public override bool Equals(object? other) => Equals(other as StackPath);
    public override int GetHashCode() => Key.GetHashCode();
}

/// <summary>Turns trace strings into short names that are safe to keep in a report.</summary>
internal static class Names
{
    internal const string UnknownType = "<unknown type>", Unresolved = "<unresolved>", UnknownModule = "<unknown module>",
        Redacted = "<redacted>";
    internal const int MaxLength = 160;

    internal static string Type(string? name) => Clean(name) ?? UnknownType;

    // A module alone does not show whether the frame was managed, so it stays unresolved.
    internal static string Frame(Frame frame)
    {
        string? module = Clean(frame.Module?[(frame.Module.LastIndexOfAny(['\\', '/']) + 1)..]);
        // Drop the signature. It repeats type names and can be very long.
        string? method = frame.Method is { } text ? Clean(text.Split('(')[0]) ?? Unresolved : null;
        if (method is not null) return $"{module ?? UnknownModule}!{method}";
        return module is null ? Unresolved : $"{module}!{Unresolved}";
    }

    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // No .NET name needs a path separator. Anything holding one could reveal a folder or an address.
        if (text.AsSpan().IndexOfAny('\\', '/') >= 0) return Redacted;
        var name = new StringBuilder(Math.Min(text.Length, MaxLength));
        foreach (char c in text)
        {
            if (name.Length == MaxLength) break;
            name.Append(char.IsControl(c) || char.IsSurrogate(c) ? '?' : c);
        }
        if (text.Length > MaxLength)
        {
            // Keep long names with the same beginning apart.
            string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.Unicode.GetBytes(text)))[..8];
            name.Length = MaxLength - hash.Length - 1;
            name.Append('~').Append(hash);
        }
        return name.ToString();
    }
}
