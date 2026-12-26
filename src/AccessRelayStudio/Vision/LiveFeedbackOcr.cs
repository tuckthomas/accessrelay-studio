using System.Diagnostics;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

internal sealed class LiveFeedbackOcr(IVisionFeedbackSession? policy,
    Action<IVisionFeedbackSession, VisionActionReceipt, object?, long, double, string?> onFeedback,
    Action<IVisionFeedbackSession?, string?>? onReview = null,
    IVisionEnvironmentMonitor? environmentMonitor = null,
    Action<VisionEnvironmentUpdate>? onEnvironmentChange = null,
    Action<StrokeCaptureStatus>? onStrokeCaptureChanged = null) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private VisionAnalysisModels? _models;
    private Task? _worker;
    private FeedbackHeadingProbe? _probe;
    private long _clearedAt;
    private volatile bool _gradingShot;
    internal bool IsGradingShot => _gradingShot;
    private string _status = "Loading the feedback reader.";
    private string? _environmentProblem;
    internal string Status => Volatile.Read(ref _environmentProblem) is { } problem ? Volatile.Read(ref _status) + " " + problem : Volatile.Read(ref _status);
    private int _reviewRequested;
    /// <summary>Correct timing from the last shot. A result still being read is graded first.</summary>
    internal void RequestReview() => Volatile.Write(ref _reviewRequested, 1);
    internal void FeedbackTuningChanged(VisionSettings settings) => policy?.FeedbackTuningChanged(settings);
    private VisionCrop? _searchRegion;
    internal VisionCrop? SearchRegion { get { lock (_gate) return _searchRegion; } }

    internal void Start(VisionSession session, StudioRuntime runtime,
        Func<VisionAnalysisModels> loadModels)
    {
        long cursor = runtime.LastVisionAttempt?.Id ?? 0, reviews = runtime.ShotReviewRequests;
        _worker = Task.Run(() => RunAsync(session, runtime, loadModels, cursor, reviews, _stop.Token));
    }

    private async Task RunAsync(VisionSession session, StudioRuntime runtime,
        Func<VisionAnalysisModels> loadModels, long cursor, long reviews, CancellationToken ct)
    {
        string? unavailable = null;
        string? envUnavailable = null;
        VisionActionReceipt? pending = null;
        long after = 0;
        bool firstRead = false;
        long nextEnvCheckAt = 0;
        long lastEnvCheckAt = 0;
        string? lastTelemetrySignature = null;
        string? pendingEnvKey = null;
        int pendingEnvCount = 0;
        bool wasArmed = false;
        long lastCapturedId = 0;
        Task? probeWorker = null;
        using var probeStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        void Finish(string reason)
        {
            if (pending is not { } attempt || policy is null) return;
            pending = null;
            onFeedback(policy, attempt, null, 0, 0, reason);
        }
        void Review()
        {
            // The script and the player's button ask for the same correction.
            if (runtime.ShotReviewRequests is var asked && asked != reviews) { reviews = asked; RequestReview(); }
            if (pending is null && Interlocked.Exchange(ref _reviewRequested, 0) != 0) onReview?.Invoke(policy, unavailable);
        }
        void Collect(long through)
        {
            foreach (var receipt in runtime.VisionAttemptsAfter(cursor))
            {
                if (receipt.CompletedTimestamp > through) break;
                Finish("The next attempt finished before a fresh recognition result was confirmed.");
                cursor = receipt.Id; pending = receipt; after = receipt.CompletedTimestamp; firstRead = true;
                if (unavailable is not null) Finish(unavailable);
                else if (!runtime.VisionAction.HasAssignedTrigger) Finish("This attempt had no assigned trigger.");
            }
        }
        try
        {
            bool feedbackEnabled = policy?.Enabled == true;
            bool needModels = feedbackEnabled || (environmentMonitor is { UsesTextRecognition: true });
            if (!feedbackEnabled)
                unavailable = "Automatic feedback is turned off.";
            if (needModels)
            {
                try { var models = loadModels(); lock (_gate) _models = models; }
                catch (Exception ex)
                {
                    string reason = "Feedback reader unavailable. " + ex.GetBaseException().Message;
                    if (feedbackEnabled) unavailable = reason;
                    envUnavailable = reason;
                }
            }
            Volatile.Write(ref _status, unavailable ?? "Feedback reader ready.");
            if (unavailable is null) probeWorker = WatchHeadingAsync(session, probeStop.Token);
            while (!ct.IsCancellationRequested)
            {
                Collect(Stopwatch.GetTimestamp());
                Review();
                await TryCheckEnvironmentAsync(session, runtime, ct).ConfigureAwait(false);
                if (unavailable is not null || policy is null)
                { await Task.Delay(80, ct).ConfigureAwait(false); continue; }
                if (pending is { Outcome: VisionActionOutcome.Cancelled } && runtime.VisionStatus.HoldingCancelledTriggerShot)
                    after = Stopwatch.GetTimestamp();
                if (pending is not null && Stopwatch.GetElapsedTime(after) > policy.ReadWindow)
                    Finish("No fresh recognition result was confirmed before the feedback window closed.");
                var pendingCapture = pending is null ? runtime.PendingCapturedStroke : null;
                _gradingShot = pending is not null || pendingCapture is not null;
                if (pendingCapture is { } cap && Stopwatch.GetElapsedTime(cap.CompletedAt) > policy.ReadWindow)
                {
                    if (runtime.ResolveCapturedStroke(cap.Id, false, "No feedback banner read") is { } expired)
                        onStrokeCaptureChanged?.Invoke(expired);
                    pendingCapture = null;
                }
                TimeSpan? regionElapsed = pending is not null
                    ? (firstRead ? TimeSpan.Zero : Stopwatch.GetElapsedTime(after))
                    : pendingCapture is { } c
                        ? (c.Id != lastCapturedId ? TimeSpan.Zero : Stopwatch.GetElapsedTime(c.CompletedAt))
                        : null;
                if (pendingCapture is { } tracked) lastCapturedId = tracked.Id;
                var crop = policy.SearchRegion(regionElapsed);
                crop.Validate();
                lock (_gate) _searchRegion = crop;
                firstRead = false;
                var frame = await session.CaptureRegionOnceAsync(crop, ct).ConfigureAwait(false);
                if (frame is null) { await Task.Delay(40, ct).ConfigureAwait(false); continue; }
                long began = Stopwatch.GetTimestamp();
                var regions = _models!.ReadText(frame.Pixels, frame.Width, frame.Height, frame.Stride);
                var observed = policy.Observe(crop, regions, frame.CaptureTicks, Volatile.Read(ref _clearedAt));
                if (observed.Heading is { } heading && (_probe is null || observed.Result is not null))
                    Volatile.Write(ref _probe, FeedbackHeadingProbe.Create(frame, crop, heading));
                Collect(frame.CaptureTicks);
                if (pending is { } receipt && observed.Result is { } result
                    && observed.StartedAt > after && observed.StartedAt <= frame.CaptureTicks)
                {
                    pending = null;
                    onFeedback(policy, receipt, result, frame.CaptureTicks, Stopwatch.GetElapsedTime(began).TotalMilliseconds, null);
                }
                else if (pending is null && pendingCapture is { } c2 && observed.Result is { } capResult
                    && observed.StartedAt > c2.CompletedAt && observed.StartedAt <= frame.CaptureTicks)
                {
                    var verdict = policy.EvaluateCapturedStroke(capResult);
                    if (runtime.ResolveCapturedStroke(c2.Id, verdict?.Accepted == true, verdict?.Label ?? "Not accepted") is { } updated)
                        onStrokeCaptureChanged?.Invoke(updated);
                }
                await Task.Delay(pending is not null || pendingCapture is not null ? 10 : 90, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            unavailable = "Feedback reader failed. " + ex.GetBaseException().Message;
            lock (_gate) _searchRegion = null;
            Volatile.Write(ref _status, unavailable);
            Finish(unavailable);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    Collect(Stopwatch.GetTimestamp());
                    Review();
                    await TryCheckEnvironmentAsync(session, runtime, ct).ConfigureAwait(false);
                    await Task.Delay(80, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        finally
        {
            _gradingShot = false;
            lock (_gate) _searchRegion = null;
            probeStop.Cancel();
            if (probeWorker is not null)
                try { await probeWorker.ConfigureAwait(false); } catch (OperationCanceledException) { }
            Collect(Stopwatch.GetTimestamp());
            Finish("Gameplay capture ended before a fresh recognition result was confirmed.");
            lock (_gate) { _models?.Dispose(); _models = null; }
        }

        // This check is optional. An error in it must never end the loop that grades shots.
        async Task TryCheckEnvironmentAsync(VisionSession activeSession, StudioRuntime activeRuntime, CancellationToken token)
        {
            long before = lastEnvCheckAt;
            try
            {
                await CheckEnvironmentAsync(activeSession, activeRuntime, token).ConfigureAwait(false);
                if (lastEnvCheckAt != before) Volatile.Write(ref _environmentProblem, null);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                pendingEnvKey = null;
                pendingEnvCount = 0;
                lastEnvCheckAt = Stopwatch.GetTimestamp();
                nextEnvCheckAt = lastEnvCheckAt + Stopwatch.Frequency * 10L;
                Volatile.Write(ref _environmentProblem, "The add-on's check between shots failed and will be tried again. " + ex.GetBaseException().Message);
            }
        }

        async Task CheckEnvironmentAsync(VisionSession activeSession, StudioRuntime activeRuntime, CancellationToken token)
        {
            if (environmentMonitor is null || (environmentMonitor.UsesTextRecognition && envUnavailable is not null)) return;
            var status = activeRuntime.VisionStatus;
            long now = Stopwatch.GetTimestamp();
            if (!status.Armed)
            {
                wasArmed = false;
                pendingEnvKey = null;
                pendingEnvCount = 0;
                return;
            }
            var telemetry = activeRuntime.VisionStreamTelemetry;
            string telemetrySignature = telemetry is null ? "" : $"{telemetry.State}:{Math.Round(telemetry.AdditionalUncertaintyMs, 0)}:{telemetry.CanAdapt}";
            if (!wasArmed)
            {
                wasArmed = true;
                lastTelemetrySignature = telemetrySignature;
                nextEnvCheckAt = now + (long)(Stopwatch.Frequency * 1.5);
                return;
            }
            if (telemetrySignature != lastTelemetrySignature)
            {
                lastTelemetrySignature = telemetrySignature;
                long minCooldown = lastEnvCheckAt == 0 ? 0 : lastEnvCheckAt + Stopwatch.Frequency * 4L;
                long telemetryAt = Math.Max(now + Stopwatch.Frequency * 2L, minCooldown);
                if (nextEnvCheckAt == 0 || telemetryAt < nextEnvCheckAt)
                    nextEnvCheckAt = telemetryAt;
            }
            if (now < nextEnvCheckAt || pending is not null || status.ShotToken != 0 || status.HoldingCancelledTriggerShot)
                return;

            var envCrop = environmentMonitor.SearchRegion;
            envCrop.Validate();
            var frame = await activeSession.CaptureRegionOnceAsync(envCrop, token).ConfigureAwait(false);
            if (frame is null)
            {
                nextEnvCheckAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2L;
                return;
            }
            VisionTextRegion[]? text = null;
            if (environmentMonitor.UsesTextRecognition && _models is { } models)
                text = models.ReadText(frame.Pixels, frame.Width, frame.Height, frame.Stride);

            var observedStatus = activeRuntime.VisionStatus;
            if (!observedStatus.Armed || observedStatus.ShotToken != 0 || observedStatus.HoldingCancelledTriggerShot)
            {
                nextEnvCheckAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2L;
                return;
            }

            long doneAt = Stopwatch.GetTimestamp();
            lastEnvCheckAt = doneAt;
            var update = environmentMonitor.Observe(envCrop, frame.Pixels, frame.Width, frame.Height, frame.Stride,
                text, activeRuntime.VisionStreamTelemetry);
            long intervalTicks = Math.Max(Stopwatch.Frequency, (long)Math.Round(environmentMonitor.CheckInterval.TotalSeconds * Stopwatch.Frequency));
            if (update is null)
            {
                pendingEnvKey = null;
                pendingEnvCount = 0;
                nextEnvCheckAt = doneAt + intervalTicks;
                return;
            }

            string candidateKey = $"{update.ControlId}\n{update.OptionId}";
            if (candidateKey == pendingEnvKey) pendingEnvCount++;
            else { pendingEnvKey = candidateKey; pendingEnvCount = 1; }
            int required = Math.Max(1, update.RequiredConfirmations);
            if (pendingEnvCount >= required)
            {
                pendingEnvKey = null;
                pendingEnvCount = 0;
                nextEnvCheckAt = doneAt + intervalTicks;
                onEnvironmentChange?.Invoke(update);
                return;
            }
            nextEnvCheckAt = doneAt + (long)Math.Round(Stopwatch.Frequency * 0.65);
        }
    }

    private async Task WatchHeadingAsync(VisionSession session, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var probe = Volatile.Read(ref _probe);
            if (probe is not null && await session.CaptureRegionOnceAsync(probe.Region, ct).ConfigureAwait(false) is { } frame
                && probe == Volatile.Read(ref _probe) && probe.Cleared(frame))
                Volatile.Write(ref _clearedAt, frame.CaptureTicks);
            await Task.Delay(probe is null ? 60 : 20, ct).ConfigureAwait(false);
        }
    }

    internal void Stop()
    {
        _stop.Cancel();
        lock (_gate) _models?.RequestStop();
        try { _worker?.GetAwaiter().GetResult(); }
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }
    public void Dispose() { Stop(); _stop.Dispose(); }
}
