using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

// The JSON journal owns transfer decisions. These immutable snapshots are only search results.
internal sealed record CatalogFile(string Name, long Bytes, string? Sha256, string Availability, long? StartTicks = null, double? OffsetMs = null);
internal sealed record CatalogLink(string Owner, string Event, string Id, string Kind, string Name, long? OffsetMs = null);
internal sealed record CatalogMove(string Id, string Kind, string Folder, string Target, string State, bool Committed,
    bool OnThisPc, DateTimeOffset StartedUtc, string Title, IReadOnlyList<CatalogMovedFile> Files);
internal sealed record CatalogMovedFile(string Name, long Bytes, string? Hash);
internal sealed record CatalogJournal(Dictionary<string, string> Folders, List<CatalogMove> Moves);
internal sealed record CatalogSource(string Id, string Kind, string Source, CatalogMove? Move = null);
internal sealed record CatalogItem(string Id, string Kind, string Folder, string Availability, string Title,
    DateTimeOffset Started, long? Start, long? Frequency, double? Duration, bool Finished,
    IReadOnlyList<CatalogFile> Files, IReadOnlyList<CatalogLink> Links, CatalogMove? Move, IReadOnlyList<CatalogSample> Samples);

internal static partial class RecordingCatalog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    [GeneratedRegex(@"\A(?:game-\d{8}-\d{6}-[0-9a-f]{6}|diagnostic-\d{8}-\d{6}-[0-9a-f]{8})\z")]
    private static partial Regex RecordingId();
    [GeneratedRegex(@"\Ashot-\d{5,8}\z")]
    private static partial Regex ShotId();
    internal static bool SafeName(string? name) => !string.IsNullOrWhiteSpace(name) && name is not ("." or "..")
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name == Path.GetFileName(name)
        && !name.EndsWith('.') && !name.EndsWith(' ');
    private static bool Plain(DirectoryInfo folder) => folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) == 0;
    private static bool Plain(FileInfo file) => file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0;
    internal static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or JsonException
        or InvalidDataException or ArgumentException or NotSupportedException or InvalidOperationException or OverflowException;

    internal static JsonElement ReadObject(string path, int maxBytes = 64 * 1024 * 1024)
    {
        var file = new FileInfo(path);
        if (!Plain(file) || file.Length > maxBytes) return default;
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(input);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : default;
        }
        catch (Exception ex) when (Expected(ex)) { return default; }
    }
    internal static JsonElement Prop(JsonElement source, string key) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(key, out var value) ? value : default;
    internal static string? Text(JsonElement source, string key) =>
        Prop(source, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    internal static long? Number(JsonElement source, string key) =>
        Prop(source, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out long n) ? n : null;
    internal static double? Real(JsonElement source, string key) =>
        Prop(source, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out double n) && double.IsFinite(n) ? n : null;
    internal static bool Yes(JsonElement source, string key) => Prop(source, key).ValueKind == JsonValueKind.True;

    internal static CatalogJournal Journal(string path)
    {
        if (!File.Exists(path)) return new([], []);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length > 64 * 1024 * 1024) throw new InvalidDataException("Move journal exceeds the catalog limit.");
        return JsonSerializer.Deserialize<CatalogJournal>(input, Json) is { Moves: not null, Folders: not null } result
            ? result : throw new InvalidDataException("Cannot read the move journal.");
    }

    internal static Dictionary<string, CatalogSource> Discover(string recordings, string diagnostics, CatalogJournal journal)
    {
        var sources = new Dictionary<string, CatalogSource>(StringComparer.Ordinal);
        foreach (var move in journal.Moves)
            if (move is { Id: not null, Folder: not null, Target: not null, Files: not null, State: not null }
                && RecordingId().IsMatch(move.Id) && move.Kind is "recordings" or "diagnostics"
                && Path.IsPathFullyQualified(move.Folder) && Path.GetFileName(move.Folder) == move.Id
                && (move.Target.Length == 0 || Path.IsPathFullyQualified(move.Target)))
                sources[move.Id] = new(move.Id, move.Kind, move.Folder, move);
        foreach (var (root, kind) in new[] { (recordings, "recordings"), (diagnostics, "diagnostics") })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories().Take(4096))
            {
                if (!RecordingId().IsMatch(folder.Name) || !Plain(folder)) continue;
                sources[folder.Name] = new(folder.Name, kind, folder.FullName, sources.GetValueOrDefault(folder.Name)?.Move);
            }
        }
        return sources;
    }

    // This stamp avoids reopening reports when a previously indexed folder and its manifest have not changed.
    internal static string Stamp(CatalogSource entry)
    {
        var local = new DirectoryInfo(entry.Source);
        var target = entry.Move is { Target.Length: > 0 } move ? new DirectoryInfo(move.Target) : null;
        string name = entry.Kind == "recordings" ? "recording.json" : "diagnostic.json";
        string StampOf(DirectoryInfo? folder) => folder is null ? "-" : !Plain(folder) ? (folder.Parent?.Exists == true ? "missing" : "offline")
            : $"{folder.LastWriteTimeUtc.Ticks}/{File.GetLastWriteTimeUtc(Path.Combine(folder.FullName, name)).Ticks}";
        string stamp = $"{entry.Source}|{entry.Move?.Target}|{entry.Move?.State}|{entry.Move?.Committed}|{StampOf(local)}|{StampOf(target)}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));
    }

    internal static CatalogItem Inspect(CatalogSource entry)
    {
        string id = entry.Id;
        var move = entry.Move;
        var local = new DirectoryInfo(entry.Source);
        var archive = move is { Target.Length: > 0 } ? new DirectoryInfo(move.Target) : null;
        var folder = archive is not null && Plain(archive) && move!.Committed ? archive : Plain(local) ? local : null;
        bool diagnostic = entry.Kind == "diagnostics";
        var availability = folder != null ? (folder == archive ? "archived" : "local")
            : archive != null && Plain(archive) ? "partial"
            : (archive ?? local).Parent?.Exists == true ? "missing" : "offline";
        string name = diagnostic ? "diagnostic.json" : "recording.json";
        var manifest = folder == null ? default : ReadObject(Path.Combine(folder.FullName, name));
        bool mismatch = !diagnostic && Text(manifest, "id") != id;
        if (mismatch) manifest = default;
        bool finished = Yes(manifest, diagnostic ? "finalized" : "finished") && !Yes(manifest, "failed");
        if (folder is not null && !finished) availability = "partial";
        DateTimeOffset utc = Prop(manifest, diagnostic ? "createdAtUtc" : "startedUtc") is { ValueKind: JsonValueKind.String } time
            && time.TryGetDateTimeOffset(out var read) ? read : move?.StartedUtc ?? folder?.CreationTimeUtc ?? DateTimeOffset.UnixEpoch;
        var context = Prop(manifest, "context");
        if (diagnostic) context = Prop(context, "selection");
        string? owner = Text(diagnostic ? context : manifest, "pluginId");
        string title = Text(context, "game") ?? move?.Title ?? "";
        long? frequency = Number(manifest, "stopwatchFrequency");
        long? start = Number(manifest, diagnostic ? "startedTicks" : "startTicks");
        var files = new Dictionary<string, CatalogFile>(StringComparer.OrdinalIgnoreCase);
        var links = new List<CatalogLink>();
        var samples = new List<CatalogSample>();
        foreach (var saved in move?.Files ?? [])
            if (SafeName(saved.Name)) files[saved.Name] = new(saved.Name, saved.Bytes, saved.Hash,
                folder == null ? availability : "missing");
        if (folder != null)
        {
            foreach (var file in folder.EnumerateFiles().Where(Plain).Take(32768))
            {
                if (file.Extension == ".tmp") { availability = "partial"; continue; }
                var old = files.GetValueOrDefault(file.Name);
                var status = old != null && old.Bytes != file.Length ? "partial" : availability;
                files[file.Name] = new(file.Name, file.Length, status == "partial" ? null : old?.Sha256, status);
            }
        }
        string row = "recording/" + id;
        if (diagnostic && files.ContainsKey(name)) links.Add(new("", row, "diag/" + id, "diagnosticReport", name));
        if (Prop(manifest, "segments") is { ValueKind: JsonValueKind.Array } segments)
        {
            int segmentIndex = 0;
            long frame = 0;
            foreach (var segment in segments.EnumerateArray())
            {
                segmentIndex++;
                if (Text(segment, "file") is not { } file || !SafeName(file) || !file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) continue;
                var data = files.GetValueOrDefault(file) ?? new(file, 0, null, "missing");
                var offset = Real(segment, "startMs");
                files[file] = data with { StartTicks = Number(segment, "startTicks"), OffsetMs = offset };
                links.Add(new("", row, $"{row}/segment-{segmentIndex:D5}", "gameRecording", file,
                    offset is null ? null : (long)Math.Round(offset.Value)));
                long? end = segmentIndex < segments.GetArrayLength() ? Number(segments[segmentIndex], "startTicks")
                    : start is long origin && frequency is long hz && Real(manifest, "durationMs") is double ms
                        ? origin + (long)Math.Round(ms * hz / 1000) : null;
                string? trace = files.TryGetValue("controller.csv", out var controller)
                    && controller.Availability is "local" or "archived" ? controller.Name : null;
                samples.Add(CatalogSample.FromSegment(id, owner, files[file], segment, frame, trace, finished, end));
                frame += Number(segment, "frames") ?? 0;
            }
        }
        if (folder != null && Prop(manifest, "clips") is { ValueKind: JsonValueKind.Array } clips)
        {
            foreach (var clip in clips.EnumerateArray())
            {
                if (Text(clip, "report") is not { } report || !report.EndsWith(".json", StringComparison.Ordinal)
                    || !ShotId().IsMatch(report[..^5])) continue;
                string shot = report[..^5];
                var detail = ReadObject(Path.Combine(folder.FullName, report));
                var receipt = Prop(detail, "attempt");
                var feedback = Prop(detail, "feedback");
                string? run = Text(receipt, "runId");
                long number = Number(receipt, "id") ?? 0;
                string? attempt = HistoryIds.IsKey(run, number) ? HistoryIds.Attempt(run!, number) : null;
                if (feedback.ValueKind == JsonValueKind.Object && HistoryIds.KeyOf(feedback) is { } key)
                {
                    var feedbackId = HistoryIds.Attempt(key.RunId, key.ReceiptId);
                    attempt = attempt == null || attempt == feedbackId ? feedbackId : null;
                }
                void Link(string evidence, string kind, string file)
                {
                    files.TryAdd(file, new(file, 0, null, "missing"));
                    links.Add(new("", row, evidence, kind, file));
                    if (attempt != null && !string.IsNullOrWhiteSpace(owner)) links.Add(new(owner, attempt, evidence, kind, file));
                }
                Link($"report/{id}/{shot}", "shotReport", report);
                string? video = Text(clip, "video") == shot + ".mp4" ? shot + ".mp4" : null;
                if (video != null) Link(HistoryIds.Clip(id, shot), "shotClip", video);
                string? game = Path.GetFileName(Text(context, "gameRecording"));
                if (game == null || !game.StartsWith("game-", StringComparison.Ordinal) || !RecordingId().IsMatch(game)) game = null;
                samples.Add(CatalogSample.FromClip(id, owner, attempt, shot, video, detail, files, game));
            }
        }
        if (folder != null && files.Values.Any(file => file.Availability != "local" && file.Availability != "archived"))
            availability = "partial";
        return new(id, entry.Kind, folder?.FullName ?? "", availability, title, utc, start, frequency,
            Real(manifest, "durationMs"), finished, [.. files.Values], links, move, samples);
    }
}
