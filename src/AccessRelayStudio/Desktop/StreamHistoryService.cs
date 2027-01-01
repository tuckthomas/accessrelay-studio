using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Diagnostics;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopHistoryStore
{
    private volatile StreamRetention _policy = new();
    private volatile bool _diagnosticsEnabled;
    private readonly object _policyGate = new();
    private bool _policyLoaded;
    private int _telemetryGeneration;
    internal int TelemetryGeneration => Volatile.Read(ref _telemetryGeneration);
    internal bool TelemetryEnabled => _diagnosticsEnabled && _policy.Enabled && !_stopping && _reason == null;

    private void LoadTelemetry(DesktopHistoryDatabase db)
    {
        // The regular database and a verification database both sit beside their own Diagnostics folder.
        string root = Path.GetDirectoryName(Path.GetDirectoryName(FilePath)!)!;
        bool savedConsent = new DiagnosticStore(Path.Combine(root, "Diagnostics")).Read().Enabled;
        var policy = db.LoadStreamPolicy();
        bool revoke;
        lock (_policyGate)
        {
            // Before Ready, only an explicit revocation can advance this generation.
            // The reports file may already reflect a later switch back to enabled.
            if (_telemetryGeneration == 0) _diagnosticsEnabled |= savedConsent;
            revoke = !_diagnosticsEnabled || _telemetryGeneration != 0;
            if (revoke) policy = policy with { Enabled = false };
            _policy = policy;
            _policyLoaded = true;
        }
        if (db.HasStreamPolicy) db.ConfigureStreamPolicy(policy, revoke, false, DateTimeOffset.UtcNow);
    }

    internal Task DiagnosticConsentAsync(bool enabled)
    {
        StreamRetention off;
        lock (_policyGate)
        {
            _diagnosticsEnabled = enabled;
            if (enabled) return Task.CompletedTask;
            // Revocation takes effect before the writer wakes. Turning reports
            // back on during a blocked purge must not restore stream consent.
            off = _policy with { Enabled = false };
            _policy = off;
            Interlocked.Increment(ref _telemetryGeneration);
            if (!_policyLoaded) return Ready;
            if (_reason != null && Ready.IsCompleted) return Task.CompletedTask;
        }
        return MaintainAsync(db => db.ConfigureStreamPolicy(off, true, false, DateTimeOffset.UtcNow));
    }

    internal async Task<object> StreamCommandAsync(string action, JsonElement args)
    {
        int generation = TelemetryGeneration;
        await Ready.ConfigureAwait(false);
        if (_reason != null) return new { state = "unavailable", reason = _reason };
        string? Text(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("pluginId", out _))
            return new { state = "badRequest", reason = "pluginId" };
        if (action == "streamOpen")
        {
            if (Text("connectionId") is not { } id || !args.TryGetProperty("sequence", out var row) ||
                row.ValueKind != JsonValueKind.Number || !row.TryGetInt64(out long sequence))
                return new { state = "badRequest", reason = "sequence" };
            return await Task.Run<object>(() =>
            {
                string? owner, evidence;
                using (var db = DesktopHistoryDatabase.Connect(FilePath, true))
                using (var command = db.CreateCommand())
                {
                    command.CommandText = """
                        SELECT h.owner,e.evidenceId FROM HistoryEvents h JOIN Sessions s USING(sessionId)
                        JOIN HistoryEvidence e ON e.eventId=h.eventId AND e.owner=h.owner
                        WHERE s.connectionId=$connection AND h.sequence=$sequence AND h.eventId LIKE 'attempt/%'
                           AND e.availability IN ('local','archived')
                        ORDER BY e.kind='shotClip' DESC,e.evidenceId LIMIT 1;
                        """;
                    command.Parameters.AddWithValue("$connection", id);
                    command.Parameters.AddWithValue("$sequence", sequence);
                    using var reader = command.ExecuteReader();
                    if (!reader.Read()) return new { state = "badRequest", reason = "sequence" };
                    owner = reader.GetString(0);
                    evidence = reader.GetString(1);
                }
                return DesktopHistoryQuery.Run(FilePath, owner, "historyEvidenceOpen",
                    JsonSerializer.SerializeToElement(new { evidenceId = evidence, @as = "player" }), default, OpenEvidence);
            }).ConfigureAwait(false);
        }
        if (action == "streamHistory")
        {
            var left = Text("left");
            var right = Text("right");
            int from = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("from", out var field)
                && field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out int offset) ? Math.Max(0, offset) : 0;
            return await Task.Run(() => StreamComparison.Read(FilePath, _policy, _diagnosticsEnabled, left, right, from)).ConfigureAwait(false);
        }

        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("policy", out var json) ||
            json.Deserialize<StreamRetention>(JsonSerializerOptions.Web) is not { Valid: true } policy)
            return new { state = "badRequest", reason = "policy" };
        bool Expired() => policy.Enabled && (!_diagnosticsEnabled || generation != TelemetryGeneration);
        if (Expired()) return new { state = "badRequest", reason = "diagnostics" };
        bool clear = args.TryGetProperty("clear", out var value) && value.ValueKind == JsonValueKind.True;
        bool preview = action == "streamPreview";
        StreamExpiry? expiry = null;
        await MaintainAsync(db =>
        {
            if (Expired()) return;
            var result = db.ConfigureStreamPolicy(policy, clear, preview, DateTimeOffset.UtcNow);
            // Only configuration writers take this gate. No producer or SQLite
            // operation waits under it. A revoke during the transaction wins.
            lock (_policyGate)
            {
                if (Expired()) return;
                expiry = result;
                if (!preview)
                {
                    _policy = policy;
                    if (clear || !policy.Enabled) Interlocked.Increment(ref _telemetryGeneration);
                }
            }
        }).ConfigureAwait(false);
        if (expiry == null) return new { state = "badRequest", reason = "diagnostics" };
        return new { state = "ready", expiry };
    }
}

internal sealed partial class DesktopVisionService
{
    private string? _previousConnectionId;
    private string? ActiveHistoryConnection => _direct ? _xbox?.StreamHistory?.ConnectionId : null;
    private (string Id, int Generation, CancellationTokenSource Stop)? _window;
    private VisionIntervals? _visionIntervals;
    private sealed class VisionIntervals(string id)
    {
        internal string Id { get; } = id;
        internal int Next;
    }

    internal static XboxStreamHistory BeginStreamHistory(DesktopHistoryStore store, string? previous)
    {
        int generation = store.TelemetryGeneration;
        return new(store, () => store.TelemetryEnabled && generation == store.TelemetryGeneration, previous);
    }

    private async Task<object> StreamHistoryAsync(string action, JsonElement args)
    {
        if (History == null) return new { state = "off", reason = "disabled" };
        return await History.StreamCommandAsync(action, args);
    }

    private void ObserveVisionHistory()
    {
        if (History is not { TelemetryEnabled: true } store || _session is not { } session
            || store.Sessions.CurrentId is not { } id)
        {
            EndVisionHistory();
            return;
        }
        int generation = store.TelemetryGeneration;
        if (_window?.Id == id && _window?.Generation == generation) return;
        EndVisionHistory();
        if (_visionIntervals?.Id != id) _visionIntervals = new(id);
        var intervals = _visionIntervals;
        var stop = new CancellationTokenSource();
        _window = (id, generation, stop);
        var token = stop.Token;
        long start = Stopwatch.GetTimestamp();
        _ = Task.Run(() => CollectVisionAsync(store, session, intervals, generation, start, token));
    }

    private void EndVisionHistory()
    {
        if (_window is not { } window) return;
        _window = null;
        window.Stop.Cancel();
        window.Stop.Dispose();
    }

    private static async Task CollectVisionAsync(DesktopHistoryStore store, VisionSession session, VisionIntervals intervals,
        int generation, long from, CancellationToken token)
    {
        try
        {
            var baseline = session.HistoryWindow(from, from);
            long previousDrops = baseline.ReplacedCaptureFrames, previousMisses = baseline.MissedDeadlines, previousLoss = baseline.LostMetricSamples;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            do
            {
                try { await timer.WaitForNextTickAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                long end = Stopwatch.GetTimestamp();
                if (!store.TelemetryEnabled || generation != store.TelemetryGeneration || end <= from) break;
                var reading = session.HistoryWindow(from, end);
                from = end;
                if (reading.ElapsedSeconds <= 0) continue;
                int interval = Interlocked.Increment(ref intervals.Next) - 1;
                string id = intervals.Id;
                var row = VisionSummary.Create(id, interval, end, reading, previousDrops, previousMisses, previousLoss);
                previousLoss = reading.LostMetricSamples;
                previousDrops = reading.ReplacedCaptureFrames;
                previousMisses = reading.MissedDeadlines;
                store.Offer(new HistoryEvent($"vision/{id}/{interval}", "VisionMetrics", null, HistoryLane.Sample, 1,
                    reading.CapturedAtUtc, end, null, id, "{}"u8.ToArray()) { DeferredPayload = row });
            } while (!token.IsCancellationRequested);
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            if (!token.IsCancellationRequested) store.Reject();
        }
    }
}

internal static class VisionSummary
{
    internal static object Create(string id, int interval, long end, VisionPerformanceSnapshot reading, long previousDrops, long previousMisses, long previousLoss = 0)
    {
        var noModel = reading.ModelManifestHash == null;
        return new
        {
            sessionId = id, interval, endedUtc = reading.CapturedAtUtc, seconds = reading.ElapsedSeconds,
            reading.ExecutionProvider, modelHash = reading.ModelManifestHash,
            frames = reading.TotalFrames, decisions = reading.TotalDecisions,
            frameAgeP50Ms = reading.FrameAge.P50Ms, frameAgeP95Ms = reading.FrameAge.P95Ms, frameAgeP99Ms = reading.FrameAge.P99Ms,
            processingP50Ms = reading.Processing.P50Ms, processingP95Ms = reading.Processing.P95Ms, processingP99Ms = reading.Processing.P99Ms,
            inferenceP50Ms = noModel ? null : reading.InferenceWithTransfers.P50Ms,
            inferenceP95Ms = noModel ? null : reading.InferenceWithTransfers.P95Ms,
            inferenceP99Ms = noModel ? null : reading.InferenceWithTransfers.P99Ms,
            confidenceP50 = reading.ConfidenceMedian, reading.ConfidenceSamples,
            replacedFrames = reading.ReplacedCaptureFrames >= previousDrops ? reading.ReplacedCaptureFrames - previousDrops : (long?)null,
            missedDeadlines = reading.MissedDeadlines >= previousMisses ? reading.MissedDeadlines - previousMisses : (long?)null,
            overBudget = reading.TotalDecisions == 0 ? null : (int?)reading.DecisionBudgetExceededCount,
            IncompleteWindow = reading.IncompleteWindow || reading.LostMetricSamples != previousLoss,
            reading.CaptureWidth, reading.CaptureHeight, reading.SettingsFingerprint,
            reading.LatestHelperHandoffMs, reading.PreprocessingBackend, reading.Crop, endTicks = end
        };
    }
}
