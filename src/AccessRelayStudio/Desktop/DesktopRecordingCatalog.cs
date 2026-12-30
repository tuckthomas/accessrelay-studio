using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using Microsoft.Data.Sqlite;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
    private int _catalogBusy, _catalogDirty = 1;
    private volatile bool _catalogPaused;
    private long _catalogChecked;
    private readonly Dictionary<string, string> _catalogStamps = new(StringComparer.Ordinal);
    private readonly Queue<CatalogSource> _catalogPending = [];
    private readonly Queue<string> _trainingPending = [];
    private readonly Dictionary<string, long> _trainingStamps = new(StringComparer.Ordinal);
    private long _catalogJournalStamp;
    private bool _indexedPose;

    internal static (long, long) LocalRecordingStamp() =>
        (Directory.GetLastWriteTimeUtc(RecordingRoot()).Ticks, Directory.GetLastWriteTimeUtc(DiagnosticRoot()).Ticks);

    private void CatalogChanged() => Interlocked.Exchange(ref _catalogDirty, 1);
    private static bool CatalogFailure(Exception error) => RecordingCatalog.Expected(error)
        || error is SqliteException or OperationCanceledException or System.Threading.Channels.ChannelClosedException;
    private static void TraceCatalog(Exception error) =>
        Trace.TraceWarning("Recording index refresh deferred ({0}).", error.GetType().Name);

    // Timer only schedules work. File probes run on a separate worker, never inside a database transaction.
    internal void CatalogTick(bool playing, bool changed)
    {
        if (History == null) return;
        _catalogPaused = playing;
        if (changed) CatalogChanged();
        if (playing || Volatile.Read(ref _catalogBusy) != 0) return;
        if (_catalogPending.Count == 0 && _trainingPending.Count == 0 && Volatile.Read(ref _catalogDirty) == 0
            && Stopwatch.GetElapsedTime(_catalogChecked) < TimeSpan.FromMinutes(2)) return;
        _ = RefreshCatalogAsync(false);
    }

    private async Task<int> RefreshCatalogAsync(bool force)
    {
        if (History is not { } store || _catalogPaused || _disposed) return 0;
        if (Interlocked.CompareExchange(ref _catalogBusy, 1, 0) != 0)
        {
            if (force) CatalogChanged();
            return -1;
        }
        var trainingRoot = _trainingJob.Configuration.DatasetRoot;
        try
        {
            return await Task.Run(async () =>
            {
                await store.Ready.ConfigureAwait(false);
                if (store.Status.State is not ("ready" or "importing")) return -1;
                string journal = PreferenceFile("recording-folders.json");
                long stamp = File.GetLastWriteTimeUtc(journal).Ticks;
                bool changed = Interlocked.Exchange(ref _catalogDirty, 0) != 0;
                if (force || _catalogPending.Count == 0 && (changed || Stopwatch.GetElapsedTime(_catalogChecked) > TimeSpan.FromMinutes(2))
                    || _catalogJournalStamp != stamp)
                {
                    _catalogChecked = Stopwatch.GetTimestamp();
                    _catalogJournalStamp = stamp;
                    var sources = RecordingCatalog.Discover(RecordingRoot(), DiagnosticRoot(), RecordingCatalog.Journal(journal));
                    _catalogPending.Clear();
                    foreach (var source in sources.Values.OrderByDescending(s => s.Move?.StartedUtc ?? DateTimeOffset.MaxValue))
                        _catalogPending.Enqueue(source);
                    if (_catalogStamps.Count == 0)
                        foreach (var (id, fingerprint) in DesktopHistoryDatabase.CatalogStamps(store.FilePath))
                            _catalogStamps[id] = fingerprint;
                    foreach (var id in _catalogStamps.Keys.Where(id => !sources.ContainsKey(id)).ToArray())
                    {
                        await store.MaintainAsync(db => db.ForgetRecording(id));
                        _catalogStamps.Remove(id);
                    }
                    if (!_indexedPose)
                    {
                        foreach (var provider in new[] { VisionExecutionProvider.Cpu, VisionExecutionProvider.Cuda })
                            if (_poseLibrary.Results(provider) is { } report) await IndexPoseReportAsync(report);
                        _indexedPose = true;
                    }
                    _trainingPending.Clear();
                    if (Directory.Exists(trainingRoot))
                        foreach (string folder in Directory.EnumerateDirectories(trainingRoot, "take-*").Take(4096))
                            _trainingPending.Enqueue(folder);
                }
                int indexed = 0;
                for (int i = 0; i < (force ? 4096 : 8) && !_catalogPaused && !_disposed && _catalogPending.TryDequeue(out var entry); i++)
                {
                    try
                    {
                        var fingerprint = RecordingCatalog.Stamp(entry);
                        if (!force && _catalogStamps.GetValueOrDefault(entry.Id) == fingerprint) continue;
                        var snapshot = RecordingCatalog.Inspect(entry);
                        if (_catalogPaused || _disposed) { _catalogPending.Enqueue(entry); break; }
                        await store.MaintainAsync(db => db.IndexRecording(snapshot, fingerprint));
                        _catalogStamps[entry.Id] = fingerprint;
                        indexed++;
                    }
                    catch (Exception error) when (CatalogFailure(error)) { TraceCatalog(error); }
                }
                for (int i = 0; i < (force ? 4096 : 4) && !_catalogPaused && !_disposed && _trainingPending.TryDequeue(out var folder); i++)
                {
                    try
                    {
                        var latest = new[] { "session.json", "labels.json", "controller-trace.json", "frames.bgra" }
                            .Select(name => File.GetLastWriteTimeUtc(Path.Combine(folder, name)).Ticks)
                            .Aggregate(Directory.GetLastWriteTimeUtc(folder).Ticks, (a, b) => unchecked(31 * a + b));
                        if (!force && _trainingStamps.GetValueOrDefault(folder) == latest) continue;
                        var samples = CatalogSample.FromTake(folder).ToArray();
                        if (_catalogPaused || _disposed) { _trainingPending.Enqueue(folder); break; }
                        if (samples.Length > 0) await store.MaintainAsync(db => db.IndexTake(samples));
                        _trainingStamps[folder] = latest;
                    }
                    catch (Exception error) when (CatalogFailure(error)) { TraceCatalog(error); }
                }
                return indexed;
            });
        }
        catch (Exception error) when (CatalogFailure(error)) { TraceCatalog(error); return -1; }
        finally { Volatile.Write(ref _catalogBusy, 0); }
    }

    private async Task MarkCatalogDeletedAsync(string id)
    {
        CatalogChanged();
        if (History == null) return;
        try { await History.MaintainAsync(db => db.ForgetRecording(id)); }
        catch (Exception error) when (CatalogFailure(error)) { TraceCatalog(error); }
    }

    private async Task IndexPoseReportAsync(RtmoReport report)
    {
        if (History is not { } store) return;
        try
        {
            // Do not copy a machine name from the selection cache to the SDK.
            string device = string.Join("/", report.Device.Split('/').Skip(1));
            foreach (var timing in report.Samples)
            {
                var sample = new CatalogBenchmark(timing.Id, timing.Hash, report.Provider.ToString(), device,
                    HistoryIds.Utc(report.MeasuredAt), timing.Runtime ?? "unknown", timing.Width ?? 0, timing.Height ?? 0,
                    RtmoModel.Require(timing.Id).Size, "BGRA full frame, aspect-preserving resize and pad", 10,
                    timing.Count, timing.MedianMs, timing.P95Ms, timing.P99Ms, timing.CpuMs, timing.PeakWorkingSet,
                    null, null, "isolatedInference", report.Source);
                await store.MaintainAsync(db => db.IndexBenchmark(sample)).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (CatalogFailure(error)) { TraceCatalog(error); }
    }

    internal async Task<object> CatalogCommandAsync(string action, JsonElement args)
    {
        string? plugin = RecordingCatalog.Text(args, "pluginId");
        if (DisplayedHistoryOwner != null && DisplayedHistoryOwner != plugin ||
            plugin != null && (plugin.Length == 0 || !_plugins().Any(p => p.Id == plugin)
            || DisplayedHistoryOwner == null && _plugin?.Id != plugin || action is not ("historyDataset" or "historyBenchmarks")))
            return new { state = "badRequest", reason = "pluginId" };
        if (History == null || History.CompareOnly) return new { state = "off", reason = "disabled" };
        if (History.Status.Reason is { } reason) return new { state = "unavailable", reason };
        string path = History.FilePath;
        if (action == "historyCatalogRefresh")
        {
            if (_catalogPaused) return new { state = "unavailable", reason = "locked" };
            int indexed = await RefreshCatalogAsync(true);
            return indexed >= 0 ? new { state = "ready", indexed } : new { state = "unavailable", reason = "busy" };
        }
        int limit = (int)Math.Clamp(RecordingCatalog.Number(args, "limit") ?? 100L, 1L, 500L);
        string? Field(string name) => RecordingCatalog.Text(args, name);
        return await Task.Run<object>(() => action switch
        {
            "historyDataset" => DesktopHistoryDatabase.Dataset(path, plugin, Field("recordingId"),
                Field("selection"), (int)Math.Clamp(RecordingCatalog.Number(args, "offset") ?? 0, 0, int.MaxValue - limit), limit, Field("manifest")),
            "historyBenchmarks" => DesktopHistoryDatabase.Benchmarks(path, Field("provider"), Field("model")),
            "historyRecordings" => DesktopHistoryDatabase.Recordings(path, Field("kind"), Field("availability"), Field("search"), limit),
            _ => new { state = "badRequest", reason = "action" }
        });
    }
}
