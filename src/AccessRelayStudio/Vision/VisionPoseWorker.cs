using System.Diagnostics;
using System.Runtime.InteropServices;
using EliteScriptStudio.Core;

namespace EliteScriptStudio.Vision;

// The capture worker lends a frame only while copying the small model input.
// There is no backlog, frame lease, controller reference or wait on inference.
internal sealed class VisionPoseWorker : IDisposable
{
    internal const int Size = 416;
    private readonly byte[] _image = new byte[Size * Size * 4];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task<VisionAnalysisModels?> _loaded;
    private Task<VisionPoseSample?>? _pending;
    private CancellationTokenSource? _stop;
    private long _session, _token, _source, _sampleTicks, _until, _lastOverlayTicks;
    private int _width, _height;
    private bool _overlayJob;
    private volatile bool _disabled;

    internal VisionPoseWorker(VisionCaptureModelSet set, VisionExecutionProvider provider, string root)
    {
        _loaded = Task.Run(() =>
        {
            VisionAnalysisModels? model = null;
            try
            {
                try { D3D11ClassifiedSurface.WarmThumbnail(); }
                catch (Exception e) when (D3D11ClassifiedSurface.Unavailable(e))
                { Trace.TraceWarning("GPU thumbnail unavailable ({0}).", e.GetType().Name); }
                model = new(set, provider, root, poseOnly: true);
                // Warm the model before the first press. Never use a gameplay frame here.
                model.DetectLive(new byte[Size * Size * 4], Size, Size, _lifetime.Token);
                return model;
            }
            catch (Exception e)
            {
                model?.Dispose();
                if (!_lifetime.IsCancellationRequested)
                    Trace.TraceWarning("Optional pose inference unavailable ({0}). Continuing acquisition.", e.GetType().Name);
                return null;
            }
        });
    }

    internal bool Ready => _loaded.IsCompletedSuccessfully && _loaded.Result is not null && !_disabled;

    internal VisionPoseSample? Take(CapturedVisionFrame frame, VisionSignalContext context)
    {
        if (_pending is null || _overlayJob) return null;
        bool current = context.Armed && context.ShotToken == _token && context.SessionGeneration == _session &&
            context.StrokeAnchorTimestamp == 0 && _source == frame.SourceGeneration &&
            frame.Width == _width && frame.Height == _height && frame.CaptureTicks <= _until &&
            Stopwatch.GetTimestamp() <= _until && _sampleTicks >= context.ShotStartedTimestamp &&
            frame.CaptureTicks > _sampleTicks && Stopwatch.GetElapsedTime(_sampleTicks, frame.CaptureTicks).TotalMilliseconds <= 110;
        if (!current) Cancel();
        if (!_pending.IsCompleted) return null;
        var result = _pending.GetAwaiter().GetResult();
        bool cancelled = _stop!.IsCancellationRequested;
        _pending = null;
        _stop.Dispose();
        _stop = null;
        return current && !cancelled ? result : null;
    }

    internal VisionPoseSample? TakeOverlay()
    {
        if (_pending is null || !_overlayJob) return null;
        if (!_pending.IsCompleted)
        {
            if (Stopwatch.GetTimestamp() > _until) Cancel();
            return null;
        }
        var result = _pending.GetAwaiter().GetResult();
        bool cancelled = _stop!.IsCancellationRequested;
        _pending = null;
        _overlayJob = false;
        _stop.Dispose();
        _stop = null;
        return !cancelled ? result : null;
    }

    internal void Offer(CapturedVisionFrame frame, VisionSignalContext context, VisionPoseRequest? request)
    {
        long ticks = frame.CaptureTicks;
        if (request is not { } r || !context.Armed || context.ShotToken <= 0 || context.StrokeAnchorTimestamp != 0 ||
            ticks < context.ShotStartedTimestamp || ticks >= r.UntilTicks)
        {
            if (!_overlayJob) Cancel();
            return;
        }
        if (_pending is not null && _overlayJob)
        {
            if (!_pending.IsCompleted) { Cancel(); return; }
            _ = TakeOverlay();
        }
        if (!Ready || _pending is not null ||
            _token == context.ShotToken && _session == context.SessionGeneration && _source == frame.SourceGeneration &&
            Stopwatch.GetElapsedTime(_sampleTicks, ticks).TotalMilliseconds < 40) return;
        try
        {
            var crop = r.Region;
            crop.Validate();
            // A delayed capture must not start inference in the forecast window.
            if (Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), r.UntilTicks).TotalMilliseconds < 25) return;
            var (w, h) = Prepare(frame, crop, _image);
            double leftMs = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), r.UntilTicks).TotalMilliseconds;
            if (leftMs < 25) return;
            _width = frame.Width;
            _height = frame.Height;
            _source = frame.SourceGeneration;
            _token = context.ShotToken;
            _session = context.SessionGeneration;
            _sampleTicks = ticks;
            _until = r.UntilTicks;
            _overlayJob = false;
            _stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Min(105, leftMs)));
            var stop = _stop.Token;
            long session = _session, token = _token;
            _pending = Task.Run(() => Infer(crop, w, h, session, token, ticks, stop));
        }
        catch (Exception e) when (D3D11ClassifiedSurface.Unavailable(e))
        {
            _disabled = true;
            Trace.TraceWarning("Pose thumbnail unavailable ({0}). Continuing acquisition.", e.GetType().Name);
        }
    }

    internal void OfferOverlay(CapturedVisionFrame frame)
    {
        long ticks = frame.CaptureTicks;
        if (!Ready || _pending is not null) return;
        if (_lastOverlayTicks > 0 && ticks > _lastOverlayTicks &&
            Stopwatch.GetElapsedTime(_lastOverlayTicks, ticks).TotalMilliseconds < 80) return;
        try
        {
            var crop = new VisionCrop(0, 0, 1, 1);
            var (w, h) = Prepare(frame, crop, _image);
            _lastOverlayTicks = ticks;
            _until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;
            _overlayJob = true;
            _stop = new CancellationTokenSource(250);
            var stop = _stop.Token;
            _pending = Task.Run(() => Infer(crop, w, h, 0, 0, ticks, stop));
        }
        catch (Exception e) when (D3D11ClassifiedSurface.Unavailable(e))
        {
            _disabled = true;
            Trace.TraceWarning("Pose thumbnail unavailable ({0}). Continuing acquisition.", e.GetType().Name);
        }
    }

    private VisionPoseSample? Infer(VisionCrop crop, int w, int h, long session, long token, long sampleTicks, CancellationToken stop)
    {
        try
        {
            long start = Stopwatch.GetTimestamp();
            if (stop.IsCancellationRequested || start >= _until) return null;
            var model = _loaded.Result!;
            var people = Analyze(model, _image, w, h, crop, stop);
            if (stop.IsCancellationRequested || Stopwatch.GetTimestamp() >= _until) return null;
            return new(session, token, sampleTicks, people, Stopwatch.GetElapsedTime(start).TotalMilliseconds, model.ExecutionProvider);
        }
        catch (Exception) when (stop.IsCancellationRequested) { return null; }
        catch (Exception e)
        {
            _disabled = true;
            Trace.TraceWarning("Pose sample unavailable ({0}). Continuing acquisition.", e.GetType().Name);
            return null;
        }
    }

    internal static VisionPersonPose[] Analyze(VisionAnalysisModels model, byte[] input, int w, int h, VisionCrop crop,
        CancellationToken stop)
    {
        var people = model.DetectLive(input, w, h, stop);
        // Map the thumbnail back into the predictor's full-frame coordinates.
        for (int i = 0; i < people.Length; i++)
        {
            var b = people[i].Bounds;
            var points = people[i].Keypoints;
            for (int j = 0; j < points.Length; j++)
            {
                var p = points[j];
                points[j] = new(crop.Left + p.X * crop.Width, crop.Top + p.Y * crop.Height, p.Confidence);
            }
            people[i] = people[i] with { Bounds = new(crop.Left + b.Left * crop.Width, crop.Top + b.Top * crop.Height,
                b.Width * crop.Width, b.Height * crop.Height) };
        }
        return people;
    }

    internal static (int Width, int Height) Prepare(CapturedVisionFrame frame, VisionCrop crop, byte[] image)
    {
        double width = frame.Width * crop.Width, height = frame.Height * crop.Height;
        double scale = Size / Math.Max(width, height);
        int w = Math.Clamp((int)Math.Round(width * scale), 1, Size);
        int h = Math.Clamp((int)Math.Round(height * scale), 1, Size);
        if (frame.Surface is D3D11ClassifiedSurface gpu)
            gpu.CopyThumbnail(crop, w, h, image);
        else
        {
            var src = MemoryMarshal.Cast<byte, uint>(frame.Pixels.Span);
            var dst = MemoryMarshal.Cast<byte, uint>(image.AsSpan());
            Span<int> columns = stackalloc int[Size];
            for (int x = 0; x < w; x++)
                columns[x] = Math.Clamp((int)(crop.Left * frame.Width + (x + .5) * width / w), 0, frame.Width - 1);
            for (int y = 0; y < h; y++)
            {
                int row = Math.Clamp((int)(crop.Top * frame.Height + (y + .5) * height / h), 0, frame.Height - 1) * frame.Width;
                for (int x = 0; x < w; x++) dst[y * w + x] = src[row + columns[x]];
            }
        }
        return (w, h);
    }

    internal void Cancel()
    {
        if (_stop is { IsCancellationRequested: false }) _ = _stop.CancelAsync();
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        Cancel();
        _pending?.GetAwaiter().GetResult();
        _stop?.Dispose();
        _loaded.GetAwaiter().GetResult()?.Dispose();
        _lifetime.Dispose();
    }
}
