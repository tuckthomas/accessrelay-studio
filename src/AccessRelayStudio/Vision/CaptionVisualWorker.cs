using System.Diagnostics;
using AccessRelayStudio.Core;
using Windows.Media.Ocr;

namespace AccessRelayStudio.Vision;

internal sealed class CaptionVisualWorker : IDisposable
{
    private readonly Func<VisionSession?> _session;
    private readonly Func<StudioRuntime?> _runtime;
    private readonly Func<nint> _window;
    private readonly Func<IVisualSpeakerProvider?> _provider;
    private readonly Func<VisionCrop, VisionCrop> _windowCrop;
    private readonly string _source;
    private readonly VisionCrop _preset;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly CaptionSpeakerTimeline _timeline = new();
    private volatile string _status = "Waiting for video";
    private VisionCrop _region;
    private int _revision;
    private bool _disposed;
    internal string Status => _status;
    internal VisionCrop Region { get { lock (_gate) return _region; } }

    internal static VisionCrop RegionFor(string source, VisionCrop custom) => source switch
    {
        "party" => new(0, .55, .35, .42),
        "custom" => custom,
        _ => new(0, .62, .34, .34)
    };

    internal CaptionVisualWorker(string source, VisionCrop custom, Func<VisionSession?> session,
        Func<StudioRuntime?> runtime, Func<nint> window, Func<IVisualSpeakerProvider?> provider,
        Func<VisionCrop, VisionCrop> windowCrop)
    {
        _source = source;
        _preset = _region = RegionFor(source, custom);
        _preset.Validate();
        _session = session;
        _runtime = runtime;
        _window = window;
        _provider = provider;
        _windowCrop = windowCrop;
        if (_source == "off") { _status = "Audio only"; return; }
        new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "AccessRelay caption OCR" }.Start();
    }

    internal string[] Speakers(long startCaptureTicks, long endCaptureTicks, int leadMs = 250, int lagMs = 250, int holdMs = 650) =>
        _timeline.Speakers(startCaptureTicks, endCaptureTicks, leadMs, lagMs, holdMs);

    internal void Clear()
    {
        lock (_gate)
        {
            _revision++;
            _timeline.Clear();
        }
    }

    private bool ShouldYield()
    {
        if (_stop.IsCancellationRequested) return true;
        if (_session() is { Status.Running: true } s && (s.Signal is { HasDecision: true } || s.IsPriorityOcrBusy?.Invoke() == true)) return true;
        return _runtime()?.VisionStatus is { } v && (v.ShotToken != 0 ||
            v.State is VisionRunState.TrackingShot or VisionRunState.ReleaseScheduled);
    }

    internal Func<long>? SpeechActivity { private get; set; }

    private void Run()
    {
        var stop = _stop.Token;
        RemotePlayCapture? fallback = null;
        nint current = 0;
        VisionSession? active = null;
        IVisualSpeakerProvider? lastProvider = null;
        OcrEngine? engine = null;
        try
        {
            int delay = 0;
            while (!stop.WaitHandle.WaitOne(delay))
            {
                delay = 250;
                long started = Stopwatch.GetTimestamp();
                try
                {
                    var session = _session() is { Status.Running: true } running ? running : null;
                    nint window = _window();
                    var provider = _source == "game" ? _provider() : null;
                    if (session != active || current != window || provider != lastProvider)
                    {
                        fallback?.Dispose();
                        fallback = null;
                        current = window;
                        active = session;
                        lastProvider = provider;
                        Clear();
                    }
                    if (ShouldYield()) { delay = 75; continue; }
                    var region = _preset;
                    IReadOnlyList<string> roster = [];
                    if (provider != null)
                    {
                        try
                        {
                            var suggested = provider.SpeakerRegion;
                            suggested.Validate();
                            region = suggested;
                            roster = provider.SpeakerRoster.Take(64).ToArray();
                        }
                        catch (Exception) { /* Optional hints must not disable core captions. */ }
                    }
                    int revision;
                    lock (_gate) { _region = region; revision = _revision; }
                    CapturedCropFrame? crop = null;
                    if (session != null)
                        crop = session.CaptureCaptionCrop(region, ShouldYield, stop);
                    else if (window != 0)
                    {
                        // With no observation, sample only the chosen game window. Do
                        // not claim the decoder subscription or start gameplay analysis.
                        if (fallback == null || !fallback.Status.IsRunning)
                        {
                            fallback?.Dispose();
                            fallback = new();
                            fallback.Start(window, sampleIntervalMs: 250);
                        }
                        if (fallback.TryAcquireLatest(out var frame) && frame != null)
                            using (frame) crop = VisionSession.SliceCrop(frame, _windowCrop(region));
                    }
                    if (crop == null) { _status = "Waiting for video"; continue; }
                    if (ShouldYield()) continue;
                    engine ??= CaptionWindowsOcr.CreateEngine();
                    if (engine is null)
                    {
                        _status = "Install Windows OCR language support to read speaker names";
                        delay = 5000;
                        continue;
                    }
                    var names = CaptionWindowsOcr.Read(engine, crop, ShouldYield, stop);
                    if (ShouldYield()) continue;
                    lock (_gate)
                    {
                        if (revision != _revision || _disposed) continue;
                        _timeline.Observe(crop.CaptureTicks, names, _source, roster);
                    }
                    _status = "Reading speaker indicators";
                    long speech = SpeechActivity?.Invoke() ?? started;
                    int cadence = Stopwatch.GetElapsedTime(speech).TotalSeconds > 3 ? 400 : 250;
                    delay = Math.Clamp(cadence - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, 25, cadence);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (OperationCanceledException) { _status = "Speaker reading paused"; }
                catch (Exception)
                {
                    // No raw OCR, image data or window names leave this worker.
                    engine = null;
                    _status = "Speaker indicators unavailable. Continuing with audio.";
                    delay = 1500;
                }
            }
        }
        finally
        {
            fallback?.Dispose();
            lock (_gate) _stop.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            if (_source == "off") _stop.Dispose();
            _timeline.Clear();
        }
    }
}
