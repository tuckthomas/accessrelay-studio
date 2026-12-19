namespace EliteScriptStudio.RemotePlay;

// Only this fixed category crosses the player boundary into a report.
// Exception messages and native transport details stay out of the report.
internal sealed class XboxPlaybackFault(string category, string message) : IOException(message)
{
    internal string Category { get; } = category;

    internal static string ChannelCategory(string debug) =>
        debug.Contains("SCTP association went into error state", StringComparison.Ordinal) ? "channelAssociation" :
        debug.Contains("Failed to send data", StringComparison.Ordinal) ? "channelSend" : "channelTransport";

    internal static string? Interruption(Exception error, bool connected, bool stopping, string? original = null) =>
        connected && !stopping ? original ?? (error as XboxPlaybackFault)?.Category ?? "playback" : null;
}
