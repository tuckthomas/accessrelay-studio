using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopHistoryStore
{
    internal static void OpenEvidence(string path, bool folder)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException();
        string target = folder && !Directory.Exists(path) ? Path.GetDirectoryName(path)! : path;
        if (folder ? !Directory.Exists(target) : !File.Exists(target)) throw new FileNotFoundException();
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception error) { throw new IOException("Unable to open saved evidence.", error); }
    }

    internal async Task<object> ClearAsync(string owner, long? expected = null)
    {
        await MaintainAsync(db =>
        {
            db.Clear(owner, expected);
            _recent = db.Recent();
            _import = db.ImportStatus(owner);
        }).ConfigureAwait(false);
        return new { state = "ready" };
    }
}

internal sealed partial class DesktopVisionService
{
    internal string? DisplayedHistoryOwner { get; set; }
    private readonly Dictionary<(string Owner, string Group), CancellationTokenSource> _queries = [];
    private readonly Channel<object> _fallback = Channel.CreateBounded<object>(256);
    private Task? _feedbackWriter;
    internal void RegisterHistory() => History?.StartRegistration(_plugins(), OcrHistoryPath);

    // Keep the original append path only when disabled, comparing, or unable to accept a row.
    private void QueueFeedback(object entry)
    {
        _feedbackWriter ??= Task.Run(async () =>
        {
            await foreach (var item in _fallback.Reader.ReadAllAsync())
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(OcrHistoryPath)!);
                    await File.AppendAllTextAsync(OcrHistoryPath, JsonSerializer.Serialize(item, DesktopJson.Options) + Environment.NewLine);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
                { Trace.TraceWarning("Feedback fallback could not write a row."); }
            }
        });
        if (!_fallback.Writer.TryWrite(entry)) Trace.TraceWarning("Feedback fallback queue full.");
    }

    internal async Task DrainFeedbackAsync()
    {
        _fallback.Writer.TryComplete();
        if (_feedbackWriter != null) await Task.WhenAny(_feedbackWriter, Task.Delay(1000));
    }

    private HistoryStatus VisibleHistory()
    {
        if (History is not { CompareOnly: false } store) return HistoryStatus.Off;
        var status = store.Status;
        string? owner = DisplayedHistoryOwner ?? _plugin?.Id;
        return status with { Recent = status.Recent.Where(row => row is Dictionary<string, object?> fields &&
            fields.GetValueOrDefault("pluginId") as string == owner).ToArray(), Import = DisplayedHistoryOwner == null ? status.Import : null };
    }

    private async Task<object> StorageCommandAsync(string action, JsonElement args, DesktopHistoryStore store)
    {
        var plugins = _plugins().Where(plugin => plugin is IHistoryPlugin).Select(plugin => (plugin.Id, plugin.Name)).ToArray();
        var status = store.Status;
        if (action == "historyClearOwner")
        {
            string target = args.Text("owner");
            int count = args.Number("count", 0);
            if (count <= 0 || !args.Flag("confirmed") || !plugins.Any(p => p.Id == target))
                return new { state = "badRequest", reason = "confirmed" };
            if (status.State != "ready" || status.Backlog > 0 || status.RecoveryPending || AssistantBusy ||
                HasActiveTrainingRecording || _session?.Status.Running == true)
                return new { state = "badRequest", reason = "busy" };
            return await store.ClearAsync(target, count);
        }
        if (action == "historyOpenFolder")
        {
            DesktopHistoryStore.OpenEvidence(Path.GetDirectoryName(store.FilePath)!, true);
            return new { state = "ready" };
        }
        return await Task.Run(() =>
        {
            var counts = new Dictionary<string, long>();
            using var reader = DesktopHistoryDatabase.Connect(store.FilePath, true);
            using var cmd = reader.CreateCommand();
            cmd.CommandText = "SELECT owner,count(*) FROM HistoryEvents WHERE owner<>'' GROUP BY owner";
            using var rows = cmd.ExecuteReader();
            while (rows.Read()) counts[rows.GetString(0)] = rows.GetInt64(1);
            var import = status.Import as HistoryImportReport;
            long bytes = 0;
            foreach (var suffix in new[] { "", "-wal", "-shm", ".pending" })
            {
                var file = new FileInfo(store.FilePath + suffix);
                if (file.Exists) bytes += file.Length;
            }
            return new
            {
                state = status.State, status.Reason, status.Backlog, status.DroppedSamples, status.LostEvents, status.FailedWrites,
                status.RecoveryPending, status.Gaps, bytes, malformed = import?.Dispositions.GetValueOrDefault("malformed") ?? 0,
                unclassified = import?.Unclassified ?? 0,
                owners = plugins.Select(p => new { p.Id, p.Name, count = counts.GetValueOrDefault(p.Id) }).ToArray()
            };
        });
    }

    private async Task<object> HistoryCommandAsync(string action, JsonElement args)
    {
        string owner = args.Text("pluginId");
        if (DisplayedHistoryOwner != null && (owner == "" || DisplayedHistoryOwner != owner) ||
            owner != "" && (DisplayedHistoryOwner == null && _plugin?.Id != owner ||
                !_plugins().Any(p => p.Id == owner && p is IHistoryPlugin)))
            return new { state = "badRequest", reason = "pluginId" };
        if (History == null || History.CompareOnly) return new { state = "off", reason = "disabled" };
        var status = History.Status;
        if (status.State == "unavailable") return new { state = status.State, reason = status.Reason };
        if (action.StartsWith("historyRecommendation", StringComparison.Ordinal))
            return await RecommendationCommandAsync(owner, action, args);
        var key = (owner, args.Text("group"));
        using var cancellation = new CancellationTokenSource();
        if (key.Item2 != "")
        {
            if (_queries.Remove(key, out var previous)) previous.Cancel();
            _queries[key] = cancellation;
        }
        try
        {
            if (owner == "" && action is "historyOverview" or "historyClearOwner" or "historyOpenFolder")
                return await StorageCommandAsync(action, args, History);
            if (action == "historyBackup" && owner == "")
            {
                var name = $"Backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db";
                await History.MaintainAsync(db => db.Backup(Path.Combine(Path.GetDirectoryName(History.FilePath)!, name)));
                return new { state = "ready", fileName = name };
            }
            var result = await Task.Run(() => History.Query(owner, action, args, cancellation.Token));
            if (cancellation.IsCancellationRequested) return new { state = "superseded", reason = "group" };
            if (History.Status.State == "importing" && result is not null)
            {
                var copy = JsonSerializer.SerializeToElement(result);
                if (copy.Text("state") == "ready")
                {
                    var fields = copy.Deserialize<Dictionary<string, object?>>()!;
                    fields["state"] = "importing";
                    return fields;
                }
            }
            return result!;
        }
        catch (OperationCanceledException) { return new { state = "superseded", reason = "group" }; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        { return new { state = "unavailable", reason = "storage" }; }
        finally
        {
            if (_queries.GetValueOrDefault(key) == cancellation) _queries.Remove(key);
        }
    }
}
