// Runtime contract 34. SQLite belongs to the desktop host only.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Core;

// ---- For add-ons ------------------------------------------------------------------------------

/// <summary>Implemented next to the main add-on interface by an add-on that keeps history.
/// Studio stores and reads the rows without knowing what they mean.</summary>
public interface IHistoryPlugin
{
    HistorySchema History { get; }
    string? HistoryMode(VisionSettings settings) => null;
    string? HistoryGameBuild(VisionSettings settings) => null;
    string? HistoryModelHash(VisionSettings settings) => null;
}

/// <summary>Reached through <c>GamePluginContext.History</c>. Takes the add-on's own events, such as a possession or a score.
/// Attempts and reviews need no call, because Studio already sees them. Safe on any thread. Never waits and never throws.</summary>
public interface IPluginHistory
{
    HistoryOffer Offer(PluginHistoryEvent item);
}

/// <param name="Key">Unique inside one run. The same key with the same payload is recorded once.</param>
/// <param name="Payload">UTF-8 JSON that the caller no longer changes.</param>
public sealed record PluginHistoryEvent(string Table, string Key, DateTimeOffset TimestampUtc, byte[] Payload)
{
    public long? CaptureTicks { get; init; }
}

/// <summary>What happened to an offer. Queued means Studio holds the event in memory. It is saved once its transaction commits.</summary>
public enum HistoryOffer { Queued, SampleDropped, Overflow, Rejected, Unavailable }

internal sealed class NoPluginHistory : IPluginHistory
{
    internal static readonly NoPluginHistory Instance = new();
    public HistoryOffer Offer(PluginHistoryEvent item) => HistoryOffer.Unavailable;
}

/// <param name="Version">Goes up when a table, field or segment changes. Every row keeps the version that wrote it.</param>
public sealed record HistorySchema(int Version, IReadOnlyList<HistoryTable> Tables);

public enum HistoryRole { Event, Attempt, Review }

public sealed record HistoryTable(string Name, IReadOnlyList<HistoryField> Fields)
{
    /// <summary>Tells Studio which table takes finished attempts and which takes reviews of them.</summary>
    public HistoryRole Role { get; init; }
    /// <summary>On import, a saved entry belongs to this table when the value at this path is true.</summary>
    public string? Marker { get; init; }
    /// <summary>Payload keys Studio removes before it stores a row, such as raw screen text.</summary>
    public IReadOnlyList<string> Discard { get; init; } = [];
    /// <summary>Fields a page returns when the request names none.</summary>
    public IReadOnlyList<string> Summary { get; init; } = [];
    /// <summary>Named groups of rows that pages can filter and count.</summary>
    public IReadOnlyDictionary<string, HistoryRule> Segments { get; init; } = new Dictionary<string, HistoryRule>();
}

public enum HistoryFieldType { Text, Integer, Real, Boolean, Utc, Ticks, Json }

/// <param name="From">Paths into the payload. The first value that is not null wins.</param>
public sealed record HistoryField(string Name, HistoryFieldType Type, IReadOnlyList<string> From)
{
    public string? Unit { get; init; }
    /// <summary>What null means here. Null when the field always has a value.</summary>
    public string? Empty { get; init; }
    public bool Filter { get; init; }
    public IReadOnlyList<string>? Values { get; init; }
}

/// <summary>Set one of All, Any, Segment or Field. The JSON form is the one pages send.</summary>
public sealed record HistoryRule
{
    public IReadOnlyList<HistoryRule>? All { get; init; }
    public IReadOnlyList<HistoryRule>? Any { get; init; }
    public string? Segment { get; init; }
    public string? Field { get; init; }
    /// <summary>eq, ne, in, gte, lt, isNull or notNull.</summary>
    public string? Op { get; init; }
    public JsonElement Value { get; init; }
}

// ---- Inside Studio ----------------------------------------------------------------------------

/// <summary>Keep: attempts, reviews, changes and connection events. Sample: periodic counters, dropped first and counted.</summary>
internal enum HistoryLane { Keep, Sample }

/// <summary>Studio fills in the owner from the add-on it is running, never from anything the add-on says. Every read, link and open uses it.</summary>
internal sealed record HistoryEvent(string Id, string Table, string? PluginId, HistoryLane Lane, int PayloadVersion,
    DateTimeOffset TimestampUtc, long? Ticks, string? ClockId, string? SessionId, byte[] Payload)
{
    // Host metadata for the writer, never serialized into a plugin payload.
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyList<string> Discard { get; init; } = [];
    [System.Text.Json.Serialization.JsonInclude]
    internal HistoryContext? SessionStart { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal string? SessionEnd { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal object? Feedback { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool IsReview { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal object? DeferredPayload { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal string? SaveOutcome { get; init; }
    internal const int Revision = 3;
    internal const int MaximumPayloadBytes = 64 * 1024;
}

/// <summary>The only way into the store. Capture, release, playback and OCR threads call this and nothing else.</summary>
internal interface IHistoryWriter
{
    HistoryOffer Offer(HistoryEvent item);
    HistoryOffer Reject();
    /// <summary>Counters in memory. Reading them never touches the database.</summary>
    HistoryStatus Status { get; }
}

internal sealed record HistoryStatus(string State, string? Reason, long Sequence, int Backlog,
    long DroppedSamples, long LostEvents, long Rejected, long FailedWrites, long Conflicts)
{
    internal static readonly HistoryStatus Off = new("off", "disabled", 0, 0, 0, 0, 0, 0, 0);
    public bool RecoveryPending { get; init; }
    public long Gaps { get; init; }
    public string? LastFailure { get; init; }
    public long Retries { get; init; }
    public object? Import { get; init; }
    public object[] Recent { get; init; } = [];
}

/// <summary>IDs come from the content, so a retry or a second import finds the same row.</summary>
internal static class HistoryIds
{
    /// <summary>The largest whole number that JavaScript and C# both hold exactly.</summary>
    internal const long MaximumReceiptId = 9_007_199_254_740_991;
    /// <summary>A run with at least one visible character and a receipt from 1 up. The run is used exactly as written, never trimmed.
    /// This is the only test for a key, and the same one as <c>hasKey</c> in reference.ts. Ask it before building the ID of a new row.
    /// Without a key, the event is rejected and counted.</summary>
    internal static bool IsKey(string? runId, long receiptId) => IsRun(runId) && receiptId is >= 1 and <= MaximumReceiptId;
    internal static string Attempt(string runId, long receiptId) => $"attempt/{Key(runId, receiptId)}";
    internal static string Review(string runId, long receiptId, DateTimeOffset timestampUtc) => $"review/{Key(runId, receiptId)}/{Utc(timestampUtc)}";
    /// <summary>The run and receipt of a saved entry, or null when it has no usable key. Import, review links and sessions all ask here.</summary>
    internal static (string RunId, long ReceiptId)? KeyOf(JsonElement entry)
    {
        if (!entry.TryGetProperty("runId", out var run) || run.ValueKind != JsonValueKind.String
            || !entry.TryGetProperty("receiptId", out var receipt) || receipt.ValueKind != JsonValueKind.Number) return null;
        // 3 and 3.0 are the same number in JSON, and a page cannot tell them apart.
        double number = receipt.GetDouble();
        return number == Math.Floor(number) && number is >= 1 and <= MaximumReceiptId && IsKey(run.GetString(), (long)number)
            ? (run.GetString()!, (long)number) : null;
    }
    /// <summary>The ID of one line of the old file, or null when the line is malformed. The bytes are the line without its line ending.</summary>
    internal static string? Saved(HistoryRole role, JsonElement entry, ReadOnlySpan<byte> line)
    {
        if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("timestampUtc", out var time) || time.ValueKind != JsonValueKind.String
            || !SavedTime.IsMatch(time.GetString()!) || !time.TryGetDateTimeOffset(out var utc)) return null;
        if (KeyOf(entry) is not { } key) return Import(role, line);
        return role == HistoryRole.Review ? Review(key.RunId, key.ReceiptId, utc) : Attempt(key.RunId, key.ReceiptId);
    }
    /// <summary>A date, a time and an offset. With less, the answer depends on the PC that reads it.</summary>
    private static readonly Regex SavedTime = new(
        @"^(19|20)[0-9]{2}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?(Z|[+-]((0[0-9]|1[0-3]):[0-5][0-9]|14:00))\z", RegexOptions.CultureInvariant);
    /// <summary>For an old line without a usable run and receipt. The bytes are the line exactly as saved, without its line ending.</summary>
    internal static string Import(HistoryRole role, ReadOnlySpan<byte> line) =>
        $"{(role == HistoryRole.Review ? "review" : "attempt")}/import/{Convert.ToHexStringLower(SHA256.HashData(line))}";
    internal static string Change(string sourceId, string setting) => $"change/{sourceId}/{setting}";
    internal static string Session(string runId, int index) => $"session/{Run(runId)}/{index}";
    internal static string PluginEvent(string runId, string key) => $"event/{Run(runId)}/{key}";
    internal static string Clip(string recordingId, string clip) => $"clip/{recordingId}/{clip}";
    /// <summary>Whole milliseconds, cut off and never rounded, so C# and the pages write the same text.</summary>
    internal static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    /// <summary>A receipt created without a run has an empty run ID. That must never become a key.</summary>
    private static string Key(string runId, long receiptId)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(receiptId, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(receiptId, MaximumReceiptId);
        return $"{Run(runId)}/{receiptId}";
    }
    private static string Run(string runId) => IsRun(runId) ? runId : throw new ArgumentException("A run ID needs a visible character.", nameof(runId));
    /// <summary>JavaScript also counts U+FEFF as white space.</summary>
    private static bool IsRun(string? runId) => runId is not null && runId.Any(c => !char.IsWhiteSpace(c) && c != '\uFEFF');
}

/// <summary>One per Studio process. Ticks from two clocks are never subtracted.</summary>
internal sealed record HistoryClock(string ClockId, long Frequency)
{
    internal double? ElapsedMs(string? fromClock, long? from, string? toClock, long? to) =>
        fromClock == ClockId && toClock == ClockId ? (to - from) * 1000d / Frequency : null;
}

/// <summary>Ties ticks to UTC. A clock has one at start and one more each time Windows moves the time. Anchors are added and never changed.</summary>
internal sealed record HistoryClockAnchor(HistoryClock Clock, long Ticks, DateTimeOffset Utc)
{
    internal const double StepMs = 500;
    /// <summary>How far Windows moved the wall clock since this anchor.</summary>
    internal double WallShiftMs(long ticks, DateTimeOffset wall) => (wall - Utc).TotalMilliseconds - (ticks - Ticks) * 1000d / Clock.Frequency;
    /// <summary>More than 500 ms either way. Then write a clockStep event and a new anchor.</summary>
    internal bool IsOutdated(long ticks, DateTimeOffset wall) => Math.Abs(WallShiftMs(ticks, wall)) > StepMs;
}
