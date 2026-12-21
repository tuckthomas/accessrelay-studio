using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Diagnostics;

// This is the entire wire format. Never serialize an application snapshot or a log.
internal sealed record DiagnosticReport(
    int Schema, string Kind, string StudioVersion, int WindowsBuild, string? WebViewVersion,
    int LogicalProcessors, long? FirstFrameMs, int InterfaceFailures, string? LastFailure,
    ResourceSample? Resources,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlaybackSummary? Playback = null)
{
    internal const int CurrentSchema = 2;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        NewLine = "\n",
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = 4
    };

    internal static string? VersionNumber(string? value, bool studio = false) =>
        value is { Length: > 0 and <= 48 } && Regex.IsMatch(value,
            studio ? @"\A[0-9]+(\.[0-9]+){1,3}(-(alpha|beta|rc)\.[0-9]+)?\z" : @"\A[0-9]+(\.[0-9]+){1,3}\z")
            ? value : null;

    internal bool Valid() => (Schema == CurrentSchema || Schema == 1 && Playback == null)
        && Kind is "manual" or "performance" or "failure"
        && (StudioVersion == "local" || VersionNumber(StudioVersion, true) != null)
        && (WebViewVersion == null || VersionNumber(WebViewVersion) != null)
        && WindowsBuild is > 0 and <= 999999 && LogicalProcessors is > 0 and <= 4096
        && FirstFrameMs is null or >= 0 and <= 86400000
        && InterfaceFailures is >= 0 and <= 1000000
        && (LastFailure is null ? InterfaceFailures == 0 :
            InterfaceFailures > 0 && LastFailure is "startup" or "cache" or "runtime" or "navigation" or "browser" or "renderer" or "unresponsive" or "gpu" or "other")
        && (Playback == null || Playback.Valid())
        && (Kind != "failure" || InterfaceFailures > 0 || Playback != null)
        && (Resources == null || Resources.Valid());

    internal string Encode() => Valid() ? JsonSerializer.Serialize(this, Json)
        : throw new InvalidDataException("Studio could not prepare a diagnostic report.");
}

internal sealed record PlaybackSummary(int Interruptions, string LastInterruption)
{
    internal bool Valid() => Interruptions is > 0 and <= 1000000 &&
        LastInterruption is "mediaStalled" or "media" or "channelAssociation" or "channelSend"
            or "channelTransport" or "connectionLost" or "sessionCheck" or "playback";
}

internal sealed record ResourceSample(string Scope, int Processes, long IntervalMs,
    double? CpuPercent, long PrivateCommitMiB, long Handles, int Threads)
{
    internal bool Valid() => Scope is "studio" or "studioAndWebView"
        && Processes is > 0 and < 1024 && IntervalMs is >= 0 and <= 60000
        && CpuPercent is null or >= 0 and <= 100 && PrivateCommitMiB is >= 0 and < 100000000
        && Handles is >= 0 and < 100000000 && Threads is >= 0 and < 1000000;
}
