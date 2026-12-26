using System.Diagnostics;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

/// <summary>Low-priority ~2 Hz HUD OCR worker for active autopilot sessions.
/// Always yields to live shot-meter decisions and post-shot feedback OCR.</summary>
internal sealed class VisionHudOcrWorker : IDisposable
{
    private const int CadenceMs = 500;
    private readonly VisionSession _session;
    private readonly StudioRuntime _runtime;
    private readonly Func<bool> _yieldToPriorityWork;
    private readonly CancellationTokenSource _stop;
    private readonly Thread _thread;
    private readonly object _gate = new();
    private VisionAnalysisModels? _models;
    private string _loadedKey = "";
    private bool _disposed;

    internal VisionHudOcrWorker(
        VisionSession session,
        StudioRuntime runtime,
        Func<bool> yieldToPriorityWork,
        CancellationToken cancellation)
    {
        _session = session;
        _runtime = runtime;
        _yieldToPriorityWork = yieldToPriorityWork;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "AccessRelay HUD OCR",
        };
        _thread.Start();
    }

    private bool ShouldYield()
    {
        if (_yieldToPriorityWork()) return true;
        if (_session.Signal is { HasDecision: true }) return true;
        var status = _runtime.VisionStatus;
        return status.ShotToken != 0 || status.State is VisionRunState.TrackingShot or VisionRunState.ReleaseScheduled;
    }

    private void Run()
    {
        var ct = _stop.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var run = _runtime.Autopilot.Active;
                if (run is null || run.HudCrops.Count == 0)
                {
                    if (ct.WaitHandle.WaitOne(150)) break;
                    continue;
                }

                string modelKey = $"{run.Owner.ModelRoot}|{run.Owner.Models.Id}";
                VisionAnalysisModels? models;
                lock (_gate)
                {
                    if (_loadedKey != modelKey)
                    {
                        _models?.Dispose();
                        _models = null;
                        _loadedKey = "";
                    }
                    models = _models;
                }
                if (models is null)
                {
                    try
                    {
                        var loaded = new VisionAnalysisModels(run.Owner.Models, VisionExecutionProvider.Cpu, run.Owner.ModelRoot, loadPose: false);
                        lock (_gate)
                        {
                            if (ct.IsCancellationRequested) { loaded.Dispose(); break; }
                            _models = models = loaded;
                            _loadedKey = modelKey;
                        }
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested)
                    {
                        Trace.TraceWarning("Autopilot HUD OCR unavailable ({0}).", error.GetType().Name);
                        if (ct.WaitHandle.WaitOne(2000)) break;
                        continue;
                    }
                }

                if (ShouldYield())
                {
                    if (ct.WaitHandle.WaitOne(50)) break;
                    continue;
                }

                long tickStart = Stopwatch.GetTimestamp();
                Dictionary<string, CapturedCropFrame>? frames = null;
                try
                {
                    frames = _session.CaptureRegionsOnceAsync(run.HudCrops, ct).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }

                if (frames is null || frames.Count == 0)
                {
                    if (ct.WaitHandle.WaitOne(100)) break;
                    continue;
                }

                var results = new Dictionary<string, VisionTextRegion[]>(frames.Count, StringComparer.Ordinal);
                long captureTicks = 0;
                bool yielded = false;
                foreach (var (key, cropFrame) in frames)
                {
                    if (ct.IsCancellationRequested) break;
                    if (ShouldYield() || !ReferenceEquals(_runtime.Autopilot.Active, run))
                    {
                        yielded = true;
                        break;
                    }
                    if (captureTicks == 0) captureTicks = cropFrame.CaptureTicks;
                    try
                    {
                        results[key] = models.ReadText(cropFrame.Pixels, cropFrame.Width, cropFrame.Height, cropFrame.Stride);
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested)
                    {
                        Trace.TraceWarning("Autopilot HUD OCR crop '{0}' failed ({1}).", key, error.GetType().Name);
                        results[key] = [];
                    }
                }

                if (!ct.IsCancellationRequested && !yielded && captureTicks > 0 && ReferenceEquals(_runtime.Autopilot.Active, run))
                    run.ObserveHud(new VisionAutopilotHudSample(captureTicks, results));

                int elapsedMs = (int)Stopwatch.GetElapsedTime(tickStart).TotalMilliseconds;
                int waitMs = Math.Clamp(CadenceMs - elapsedMs, 40, CadenceMs);
                if (ct.WaitHandle.WaitOne(waitMs)) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            lock (_gate)
            {
                _models?.Dispose();
                _models = null;
                _loadedKey = "";
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        lock (_gate) _models?.RequestStop();
        if (_thread != Thread.CurrentThread) _thread.Join();
        _stop.Dispose();
    }
}
