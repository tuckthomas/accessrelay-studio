using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

// The capture worker lends a frame only while copying the small model input.
// There is no backlog, frame lease, controller reference or wait on inference.
internal sealed class VisionPoseWorker : IDisposable
{
    internal volatile PoseSignalSource[] Observers = [];
    // Optional shared detections. A read returns immediately and never delays a pose result.
    internal IVisionObjectDetector? Objects { get; init; }
    internal string? AnalyzerId { get; init; }
    // Capture time of the last frame that this worker accepted.
    internal long SampledTicks { get; private set; }
    internal const int Size = VisionSharedModels.BodyPoseInputSize;
    internal const int MaxPatchSide = 1024;
    private readonly byte[] _image = new byte[640 * 640 * 4];
    private readonly byte[] _patch = new byte[MaxPatchSide * MaxPatchSide * 4];
    private readonly CancellationTokenSource _lifetime = new();
    // Two resident models can share one scheduler, scene tracker and frame buffer.
    // Never load weights at shot start or run competing inferences for one frame.
    private sealed class Runner(RtmoPlan? plan, int index)
    {
        internal readonly RtmoPlan? Plan = plan;
        internal int Index = index, Slow;
        internal volatile bool StepDown, Disabled;
        internal volatile string? FailureReason;
        internal Task<VisionAnalysisModels?> Loaded = null!;
        internal bool CanStepDown => Plan is not null && Index + 1 < Plan.Candidates.Length;
        internal bool Ready => Loaded.IsCompletedSuccessfully && Loaded.Result is not null && !Disabled;
        internal bool Failed => Disabled || (Loaded.IsCompletedSuccessfully && Loaded.Result is null);
        internal string? Id => Ready ? Plan?.Candidates[Index].Id ?? RtmoModel.Tiny.Id : null;
    }

    private Runner _primary;
    private Runner? _movement;
    private Task _retired = Task.CompletedTask;
    private readonly VisionCaptureModelSet _set;
    private readonly VisionExecutionProvider _provider;
    private readonly string _root;
    private bool _switchWaiting;
    internal string? ModelId => _switchWaiting ? null : _primary.Id;
    internal string? MovementModelId => _switchWaiting ? null : _movement?.Id;
    private readonly bool _isCuda;
    private Task<VisionPoseSample?>? _pending;
    private CancellationTokenSource? _stop;
    private long _session, _token, _source, _sampleTicks, _until, _lastOverlayTicks;
    private int _width, _height, _patchW, _patchH;
    private VisionCrop _patchCrop;
    private bool _overlayJob, _allowPostAnchor;
    private (double X, double Y, double Height)? _lastShooter;
    private volatile bool _handDisabled;
    // Display and diagnostics only. Take never returns or waits for a scene.
    private readonly object _sceneGate = new();
    private readonly IVisionSceneAnalyzer? _analyzer;
    private Task _sceneWork = Task.CompletedTask;
    private VisionSceneView? _scene;
    private bool _sceneDisabled, _wideJob;
    private long _sceneSource, _requestToken, _wideToken, _lastWideTicks, _lastWholeTicks, _focusTicks;
    private VisionCrop _focus;

    internal VisionPoseWorker(VisionCaptureModelSet set, VisionExecutionProvider provider, string root, IVisionSceneAnalyzer? analyzer = null, RtmoPlan? plan = null)
    {
        _analyzer = analyzer;
        _isCuda = provider == VisionExecutionProvider.Cuda;
        _set = set;
        _root = root;
        _provider = provider;
        _primary = Start(set.PoseSha256 == VisionSharedModels.BodyPoseSha256 ? plan : null);
    }

    private Runner Start(RtmoPlan? plan, Runner? previous = null, bool movementOnly = false)
    {
        int index = previous is { StepDown: true } && ReferenceEquals(previous.Plan, plan) ? previous.Index + 1 : 0;
        var runner = new Runner(plan, index);
        var models = movementOnly ? VisionSharedModels.BodyPose : _set;
        runner.Loaded = Task.Run(async () => Load(runner, models, previous is null ? null : await previous.Loaded));
        return runner;
    }

    // Plans are stable for a capture. Keep the shot runner warm when a movement
    // add-on starts, and retain separate failure and slowdown state for each.
    internal void Select(RtmoPlan? plan, RtmoPlan? movement = null)
    {
        if (_set.PoseSha256 != VisionSharedModels.BodyPoseSha256) return;
        bool primaryChanged = !ReferenceEquals(plan, _primary.Plan);
        bool movementChanged = !ReferenceEquals(movement, _movement?.Plan);
        _switchWaiting = primaryChanged || movementChanged || _primary.StepDown || _movement?.StepDown == true;
        if (!_switchWaiting) return;
        if (_pending is not null)
        {
            if (primaryChanged || movementChanged) Cancel();
            return;
        }
        // When detection is toggled, keep the companion that was already loaded.
        if (primaryChanged && _movement is not null && ReferenceEquals(plan, _movement.Plan))
            (_primary, _movement) = (_movement, _primary);
        else if (primaryChanged && movement is not null && ReferenceEquals(movement, _primary.Plan) && _movement is null)
        {
            _movement = _primary;
            _primary = Start(plan);
        }
        if (!ReferenceEquals(plan, _primary.Plan) || _primary.StepDown) _primary = Start(plan, _primary);
        if (movement is null && _movement is { } retired)
        {
            _movement = null;
            _retired = Task.WhenAll(_retired, Task.Run(async () => (await retired.Loaded)?.Dispose()));
        }
        else if (movement is not null && (_movement is null || !ReferenceEquals(movement, _movement.Plan) || _movement.StepDown))
            _movement = Start(movement, _movement, movementOnly: true);
        _switchWaiting = false;
    }

    private VisionAnalysisModels? Load(Runner runner, VisionCaptureModelSet models, VisionAnalysisModels? previous)
    {
        try
        {
            previous?.Dispose();
            if (previous is null)
            {
                try
                {
                    D3D12ClassifiedSurface.WarmThumbnail();
                    D3D11ClassifiedSurface.WarmThumbnail();
                }
                catch (Exception e) when (D3D11ClassifiedSurface.Unavailable(e))
                { Trace.TraceWarning("GPU thumbnail unavailable ({0}).", e.GetType().Name); }
            }
        }
        catch (Exception error)
        {
            runner.FailureReason = error.GetBaseException().Message;
            return null;
        }
        while (!_lifetime.IsCancellationRequested)
        {
            VisionAnalysisModels? model = null;
            try
            {
                model = runner.Plan?.Open(models, _provider, _root, poseOnly: true, index: runner.Index)
                    ?? new(models, _provider, _root, poseOnly: true);
                int size = model.PoseSize;
                model.DetectLive(new byte[size * size * 4], size, size, _lifetime.Token);
                return model;
            }
            catch (Exception e)
            {
                model?.Dispose();
                if (_lifetime.IsCancellationRequested) break;
                Trace.TraceWarning("Pose model failed to load ({0}: {1}).", e.GetType().Name, e.GetBaseException().Message);
                if (runner.CanStepDown) { runner.Index++; continue; }
                runner.FailureReason = e.GetBaseException().Message;
                break;
            }
        }
        return null;
    }

    internal VisionSceneView? Scene => Volatile.Read(ref _scene);
    internal string? FailureReason => (_movement ?? _primary).FailureReason;
    internal bool Failed => !_switchWaiting && (_movement ?? _primary).Failed;
    internal bool Ready => !_switchWaiting && _primary.Ready;

    internal VisionPoseSample? Take(CapturedVisionFrame frame, VisionSignalContext context)
    {
        if (_pending is null || _overlayJob) return null;
        bool current = context.Armed && context.ShotToken == _token && context.SessionGeneration == _session &&
            (_allowPostAnchor || context.StrokeAnchorTimestamp == 0) && _source == frame.SourceGeneration &&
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

    internal VisionPoseRequest DiagnosticRequest(long ticks)
    {
        VisionCrop region = _lastShooter is { } shooter
            ? new(Math.Clamp(shooter.X - 0.20, 0, 0.60), Math.Clamp(shooter.Y - 0.56, 0, 0.36), 0.40, 0.64)
            : new(0, 0, 1, 1);
        return new(region, ticks + Stopwatch.Frequency);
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
        _overlayJob = _wideJob = false;
        _stop.Dispose();
        _stop = null;
        return !cancelled ? result : null;
    }

    internal void Offer(CapturedVisionFrame frame, VisionSignalContext context, VisionPoseRequest? request, bool allowPostAnchor = false)
    {
        long ticks = frame.CaptureTicks;
        if (request is not { } r || !context.Armed || context.ShotToken <= 0 ||
            (!allowPostAnchor && context.StrokeAnchorTimestamp != 0) ||
            ticks < context.ShotStartedTimestamp || (!allowPostAnchor && ticks >= r.UntilTicks))
        {
            if (!_overlayJob) Cancel();
            return;
        }
        if (_pending is not null && _overlayJob)
        {
            if (!_pending.IsCompleted) { if (!_wideJob || context.ShotToken != _wideToken) Cancel(); return; }
            _ = TakeOverlay();
        }
        var runner = _primary;
        if (!Ready || _pending is not null ||
            _token == context.ShotToken && _session == context.SessionGeneration && _source == frame.SourceGeneration &&
            Stopwatch.GetElapsedTime(_sampleTicks, ticks).TotalMilliseconds < (allowPostAnchor ? (_isCuda ? 12 : 33) : PoseGame.ShotMs)) return;
        try
        {
            var crop = r.Region;
            crop.Validate();
            double leftMs = allowPostAnchor ? 105 : Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), r.UntilTicks).TotalMilliseconds;
            // A delayed capture must not start inference in the forecast window.
            if (leftMs < 25) return;
            var (w, h) = Prepare(frame, crop, _image, runner.Loaded.Result!.PoseSize);
            PrepareHandPatch(runner, frame, crop);
            if (!allowPostAnchor)
            {
                leftMs = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), r.UntilTicks).TotalMilliseconds;
                if (leftMs < 25) return;
            }
            _width = frame.Width;
            _height = frame.Height;
            _source = frame.SourceGeneration;
            _token = context.ShotToken;
            _session = context.SessionGeneration;
            _sampleTicks = ticks;
            _allowPostAnchor = allowPostAnchor;
            _until = allowPostAnchor ? Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4 : r.UntilTicks;
            _overlayJob = _wideJob = false;
            _stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Min(105, leftMs)));
            var stop = _stop.Token;
            long session = _session, token = _token;
            int width = frame.Width, height = frame.Height;
            long source = _source;
            SampledTicks = ticks;
            var pending = _pending = Task.Run(() => Infer(runner, crop, w, h, width, height, session, token, source, ticks, false, stop));
            // Follow players from the finished sample. The predictor's copy is already available.
            if (_analyzer is not null)
                _sceneWork = pending.ContinueWith(done =>
                {
                    if (done.Result is { } sample)
                        AnalyzeScene(new(sample, crop, width, height) { Subject = r.Subject, Objects = ObjectsFor(AnalyzerId, ticks, source) }, source);
                }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }
        catch (Exception e) when (D3D11ClassifiedSurface.Unavailable(e))
        {
            runner.FailureReason ??= e.GetBaseException().Message;
            runner.Disabled = true;
            Trace.TraceWarning("Pose thumbnail unavailable ({0}). Continuing acquisition.", e.GetType().Name);
        }
    }

    // While diagnostics record, look beyond the shooter once the plugin has finished its
    // own requests for this press. Its measurements are locked before this can start.
    internal bool OfferWide(CapturedVisionFrame frame, VisionSignalContext context, bool requested)
    {
        if (requested) _requestToken = context.ShotToken;
        if (_analyzer is null || requested || _requestToken != context.ShotToken || !Ready) return false;
        if (_pending is not null || _lastWideTicks > 0 && frame.CaptureTicks > _lastWideTicks &&
            Stopwatch.GetElapsedTime(_lastWideTicks, frame.CaptureTicks).TotalMilliseconds < 100) return false;
        _lastWideTicks = frame.CaptureTicks;
        _wideToken = context.ShotToken;
        OfferOverlay(frame, null, wide: true);
        return true;
    }

    internal bool WideScan => _wideJob;

    // Only the current job owns this buffer. Keep full resolution for small HUD markers.
    private byte[] _movementFrame = [];
    internal void OfferOverlay(CapturedVisionFrame frame, VisionPoseRequest? focus = null, bool wide = false,
        VisionMovement.Hold? movement = null, VisionAutopilot.Run? autopilot = null)
    {
        bool needsFullFrame = movement != null || autopilot != null;
        long ticks = frame.CaptureTicks;
        var runner = needsFullFrame ? _movement ?? _primary : _primary;
        if (_switchWaiting || !runner.Ready || _pending is not null) return;
        if (!wide && _lastOverlayTicks > 0 && ticks > _lastOverlayTicks &&
            Stopwatch.GetElapsedTime(_lastOverlayTicks, ticks).TotalMilliseconds <
                (movement?.Owner.Plugin.UsesRightStick == true ? PoseGame.RightStickMs : PoseGame.MovementMs)) return;
        try
        {
            var crop = new VisionCrop(0, 0, 1, 1);
            // A briefly hidden marker, or a shot, does not move the player far. Keep looking there.
            if (focus is { } marked) (_focus, _focusTicks) = (marked.Region, ticks);
            else if (_focusTicks > 0 && ticks > _focusTicks && Stopwatch.GetElapsedTime(_focusTicks, ticks).TotalMilliseconds < 1500)
                focus = new(_focus, 0);
            // Nearby players get more pixels from a closer look. Whole frames still find the floor.
            if (!needsFullFrame && _analyzer is not null && !_sceneDisabled && focus is { } near && _lastWholeTicks > 0 && ticks > _lastWholeTicks &&
                Stopwatch.GetElapsedTime(_lastWholeTicks, ticks).TotalMilliseconds < 450)
            {
                near.Region.Validate();
                crop = near.Region;
            }
            else if (movement?.Owner.Plugin.MovementRegion is { } region)
            {
                region.Validate();
                crop = region;
            }
            else _lastWholeTicks = ticks;
            var (w, h) = Prepare(frame, crop, _image, runner.Loaded.Result!.PoseSize);
            if (needsFullFrame)
            {
                var full = frame.Pixels.Span;
                if (_movementFrame.Length < full.Length) _movementFrame = new byte[full.Length];
                full.CopyTo(_movementFrame);
            }
            if (wide || needsFullFrame) _patchW = _patchH = 0;
            else PrepareHandPatch(runner, frame, crop);
            _lastOverlayTicks = ticks;
            _allowPostAnchor = false;
            _wideJob = wide;
            _until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;
            _overlayJob = true;
            _stop = new CancellationTokenSource(250);
            var stop = _stop.Token;
            int width = frame.Width, height = frame.Height;
            long source = frame.SourceGeneration;
            SampledTicks = ticks;
            _pending = Task.Run(() => Infer(runner, crop, w, h, width, height, 0, 0, source, ticks, true, stop, focus?.Subject, movement, autopilot));
        }
        catch (Exception e) when (D3D11ClassifiedSurface.Unavailable(e))
        {
            runner.FailureReason ??= e.GetBaseException().Message;
            runner.Disabled = true;
            Trace.TraceWarning("Pose thumbnail unavailable ({0}). Continuing acquisition.", e.GetType().Name);
        }
    }

    private VisionObjectRead ObjectsFor(string? addon, long ticks, long source) => Objects?.Read(addon, ticks, source) ?? default;

    private VisionPoseSample? Infer(Runner runner, VisionCrop crop, int w, int h, int frameWidth, int frameHeight,
        long session, long token, long source, long sampleTicks, bool overlay, CancellationToken stop, VisionPoint? subjectMark = null,
        VisionMovement.Hold? movement = null, VisionAutopilot.Run? autopilot = null)
    {
        try
        {
            long start = Stopwatch.GetTimestamp();
            if (stop.IsCancellationRequested || start >= _until) return null;
            var model = runner.Loaded.Result!;
            var people = Analyze(model, _image, w, h, crop, stop);
            if (runner.CanStepDown && runner.Plan is { Automatic: true } plan)
            {
                runner.Slow = Stopwatch.GetElapsedTime(start).TotalMilliseconds > plan.Game.IntervalMs ? runner.Slow + 1 : 0;
                if (runner.Slow >= 8) runner.StepDown = true;
            }
            if (stop.IsCancellationRequested || Stopwatch.GetTimestamp() >= _until) return null;
            if (movement != null || autopilot != null)
            {
                var sceneInput = new VisionSceneInput(new(session, token, sampleTicks, people, 0, model.ExecutionProvider),
                    crop, frameWidth, frameHeight)
                { Pixels = _image.AsSpan(0, w * h * 4), Width = w, Height = h, Stride = w * 4 };
                var fullSpan = _movementFrame.AsSpan(0, frameWidth * frameHeight * 4);
                movement?.Observe(sceneInput with { Objects = ObjectsFor(movement.Owner.Id, sampleTicks, source) }, fullSpan, frameWidth * 4);
                autopilot?.Observe(sceneInput with { Objects = ObjectsFor(autopilot.Owner.Id, sampleTicks, source) }, fullSpan, frameWidth * 4);
            }
            var handPeople = people;
            if (overlay && AnalyzeScene(new(new(session, token, sampleTicks, people, 0, model.ExecutionProvider), crop, frameWidth, frameHeight)
                { Subject = subjectMark, Pixels = _image.AsSpan(0, w * h * 4), Width = w, Height = h, Stride = w * 4,
                    Objects = ObjectsFor(AnalyzerId, sampleTicks, source) }, source) is { } scene)
            {
                // Never follow a spectator's hand. Prefer the known player over other people.
                var visible = scene.People.Where(p => p.Relevant && Array.IndexOf(people, p.Pose) >= 0).ToArray();
                var subject = visible.Where(p => p.Role == VisionSceneRole.Subject).ToArray();
                if (subject.Length == 1 && !stop.IsCancellationRequested)
                {
                    foreach (var observer in Observers)
                    {
                        try
                        {
                            observer.Signal.Observe(new VisionSceneInput(new(session, token, sampleTicks, people, 0, model.ExecutionProvider),
                                crop, frameWidth, frameHeight) { Pixels = _image.AsSpan(0, w * h * 4), Width = w, Height = h, Stride = w * 4,
                                    Objects = ObjectsFor(observer.PluginId, sampleTicks, source) },
                                subject[0], source);
                        }
                        catch (Exception e) { Trace.TraceWarning("Controller pose signal failed: {0}", e.GetType().Name); }
                    }
                }
                handPeople = (subject.Length > 0 ? subject : visible).Select(p => p.Pose).ToArray();
            }
            VisionHandPose[]? hands = null;
            if (model.HasHandModel && handPeople.Length > 0 && _patchW > 0 && _patchH > 0)
            {
                try
                {
                    if (SelectHandCrop(handPeople, crop, _patchCrop, frameWidth, frameHeight) is { } handTarget &&
                        model.DetectHandFromPatch(_patch, _patchW, _patchH, _patchW * 4, _patchCrop, handTarget.Crop, handTarget.Side, stop) is { } hand)
                        hands = [hand];
                }
                catch (Exception e) when (!stop.IsCancellationRequested &&
                    (D3D11ClassifiedSurface.Unavailable(e) || e is Microsoft.ML.OnnxRuntime.OnnxRuntimeException))
                {
                    DisableHand(e);
                }
            }
            if (stop.IsCancellationRequested || Stopwatch.GetTimestamp() >= _until) return null;
            return new(session, token, sampleTicks, people, Stopwatch.GetElapsedTime(start).TotalMilliseconds, model.ExecutionProvider, hands);
        }
        catch (Exception) when (stop.IsCancellationRequested) { return null; }
        catch (Exception e)
        {
            if (runner.CanStepDown)
            {
                Trace.TraceWarning("Pose inference failed. Switching to a smaller model. {0}", e.Message);
                runner.StepDown = true;
                return null;
            }
            runner.FailureReason ??= e.GetBaseException().Message;
            runner.Disabled = true;
            Trace.TraceWarning("Pose sample unavailable ({0}: {1}). Continuing acquisition.", e.GetType().Name, runner.FailureReason);
            return null;
        }
    }

    private VisionSceneView? AnalyzeScene(in VisionSceneInput input, long source)
    {
        if (_analyzer is null) return null;
        lock (_sceneGate)
        {
            if (_sceneDisabled) return null;
            try
            {
                if (source != _sceneSource) { _analyzer.Reset(); _sceneSource = source; }
                var view = _analyzer.Analyze(input);
                if (view is not null) Volatile.Write(ref _scene, view);
                return view;
            }
            catch (Exception e)
            {
                _sceneDisabled = true;
                Volatile.Write(ref _scene, null);
                Trace.TraceWarning("Player tracking unavailable ({0}). Continuing with untracked poses.", e.GetType().Name);
                return null;
            }
        }
    }

    private (VisionCrop Crop, string Side)? SelectHandCrop(VisionPersonPose[] people, VisionCrop searchCrop, VisionCrop patchCrop,
        int frameWidth, int frameHeight)
    {
        double centerX = searchCrop.Left + searchCrop.Width * 0.5;
        double centerY = searchCrop.Top + searchCrop.Height * 0.5;
        bool localized = searchCrop.Width < 0.99 || searchCrop.Height < 0.99;
        VisionPersonPose? primary = null;
        double bestMetric = double.MaxValue;
        foreach (var p in people)
        {
            if (p.Keypoints.Length != 17) continue;
            double dx = p.Bounds.Left + p.Bounds.Width * 0.5 - centerX;
            double dy = p.Bounds.Top + p.Bounds.Height * 0.5 - centerY;
            double metric = localized ? dx * dx + dy * dy : 1.0 - p.Confidence;
            if (metric < bestMetric) { bestMetric = metric; primary = p; }
        }
        if (primary is null) return null;
        _lastShooter = (primary.Bounds.Left + primary.Bounds.Width * 0.5, primary.Bounds.Top + primary.Bounds.Height, primary.Bounds.Height);
        var right = primary.Keypoints[10];
        var left = primary.Keypoints[9];
        bool hasRight = right.Confidence >= 0.25 && double.IsFinite(right.X + right.Y);
        bool hasLeft = left.Confidence >= 0.25 && double.IsFinite(left.X + left.Y);
        if (!hasRight && !hasLeft) return null;

        string side = hasRight && (!hasLeft || right.Y <= left.Y) ? "right" : "left";
        var wrist = side == "right" ? right : left;
        double sideLen = Math.Clamp(Math.Max(0.14, primary.Bounds.Height * 0.44), 0.10, 0.24);
        double aspect = frameHeight > 0 ? (double)frameWidth / frameHeight : 16.0 / 9.0;
        double cropW = Math.Min(patchCrop.Width, sideLen);
        double cropH = Math.Min(patchCrop.Height, cropW * aspect);
        double leftEdge = Math.Clamp(wrist.X - cropW * 0.5, patchCrop.Left, Math.Max(patchCrop.Left, patchCrop.Left + patchCrop.Width - cropW));
        double topEdge = Math.Clamp(wrist.Y - cropH * 0.58, patchCrop.Top, Math.Max(patchCrop.Top, patchCrop.Top + patchCrop.Height - cropH));
        return (new VisionCrop(leftEdge, topEdge, cropW, cropH), side);
    }

    private void PrepareHandPatch(Runner runner, CapturedVisionFrame frame, VisionCrop crop)
    {
        _patchW = _patchH = 0;
        if (_handDisabled || runner.Loaded.Result?.HasHandModel != true) return;
        try { CopyHandPatch(frame, crop); }
        catch (Exception e) when (D3D11ClassifiedSurface.Unavailable(e))
        {
            DisableHand(e);
        }
    }

    private void DisableHand(Exception error)
    {
        _handDisabled = true;
        Trace.TraceWarning("Hand tracking unavailable ({0}). Continuing body pose.", error.GetType().Name);
    }

    private void CopyHandPatch(CapturedVisionFrame frame, VisionCrop crop)
    {
        double width = frame.Width * crop.Width, height = frame.Height * crop.Height;
        double scale = Math.Min(1.0, MaxPatchSide / Math.Max(width, height));
        int w = Math.Clamp((int)Math.Round(width * scale), 1, MaxPatchSide);
        int h = Math.Clamp((int)Math.Round(height * scale), 1, MaxPatchSide);
        CopyThumbnail(frame, crop, w, h, _patch);
        _patchCrop = crop;
        _patchW = w;
        _patchH = h;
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

    internal static (int Width, int Height) Prepare(CapturedVisionFrame frame, VisionCrop crop, byte[] image, int size = Size)
    {
        double width = frame.Width * crop.Width, height = frame.Height * crop.Height;
        if (size is not (Size or 640) || image.Length < size * size * 4) throw new ArgumentException("Invalid pose thumbnail.");
        double scale = size / Math.Max(width, height);
        int w = Math.Clamp((int)Math.Round(width * scale), 1, size);
        int h = Math.Clamp((int)Math.Round(height * scale), 1, size);
        CopyThumbnail(frame, crop, w, h, image);
        return (w, h);
    }

    // Nearest-pixel sampling on every surface. Body, hand and object inputs all use this copy.
    internal static void CopyThumbnail(CapturedVisionFrame frame, VisionCrop crop, int w, int h, byte[] image)
    {
        if (w is < 1 or > MaxPatchSide || h is < 1 or > MaxPatchSide || image.Length < w * h * 4) throw new ArgumentException("Invalid thumbnail size.");
        if (frame.Surface is D3D12ClassifiedSurface d12) d12.CopyThumbnail(crop, w, h, image);
        else if (frame.Surface is D3D11ClassifiedSurface gpu) gpu.CopyThumbnail(crop, w, h, image);
        else
        {
            double width = frame.Width * crop.Width, height = frame.Height * crop.Height;
            var src = MemoryMarshal.Cast<byte, uint>(frame.Pixels.Span);
            var dst = MemoryMarshal.Cast<byte, uint>(image.AsSpan());
            Span<int> columns = stackalloc int[w];
            for (int x = 0; x < w; x++)
                columns[x] = Math.Clamp((int)(crop.Left * frame.Width + (x + .5) * width / w), 0, frame.Width - 1);
            for (int y = 0; y < h; y++)
            {
                int row = Math.Clamp((int)(crop.Top * frame.Height + (y + .5) * height / h), 0, frame.Height - 1) * frame.Width;
                for (int x = 0; x < w; x++) dst[y * w + x] = src[row + columns[x]];
            }
        }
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
        try { _sceneWork.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        _stop?.Dispose();
        _primary.Loaded.GetAwaiter().GetResult()?.Dispose();
        _movement?.Loaded.GetAwaiter().GetResult()?.Dispose();
        _retired.GetAwaiter().GetResult();
        _lifetime.Dispose();
    }
}
