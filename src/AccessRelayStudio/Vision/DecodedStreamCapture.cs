using System.Diagnostics;

namespace AccessRelayStudio.Vision;

internal sealed class DecodedStreamCapture : IVisionFrameSource
{
    private readonly object _gate = new();
    private readonly LatestFrameBuffer _frames = new();
    private readonly AutoResetEvent _ready = new(false);
    private readonly IDisposable _subscription;
    private readonly IDecodedVideoTrack _track;
    internal AccessRelayStudio.Core.DirectStreamMetrics? LatestTelemetry => _track.LatestTelemetry;
    internal ICompressedVideoSource? Compressed => _track.Compressed;
    internal void RecordVisionTiming(long decoded, long decision, double readbackMs) =>
        _track.RecordVisionTiming(decoded, decision, readbackMs);
    internal StreamFrameTiming? TimingAt(long receipt) => _track.TimingAt(receipt);
    private bool _running = true;
    private bool _disposed;
    private long _generation, _callbacks, _published, _latestTicks, _changedTicks;
    private int _width, _height;
    private ulong _fingerprint;
    private string _message = "Waiting for the first decoded Xbox frame.";

    private LatestFrameBuffer.TextureScanner? _scan;
    internal DecodedStreamCapture(IDecodedVideoTrack track, Core.VisionColorRules? rules = null)
    {
        _track = track;
        if (rules is { } filters)
            _scan = track is IRustDecodedVideoTrack rustTrack
                ? (ref ICapturedFrameSurface? surface, nint buffer, int w, int h) =>
                {
                    if (!rustTrack.TryReadRustFrame(buffer, out nint res, out nint fence, out ulong fv, out _))
                        throw new NotSupportedException("Rust decoded frame handle is no longer valid.");
                    return D3D12ClassifiedSurface.ScanResource(ref surface, res, fence, fv, w, h, filters);
                }
                : (ref ICapturedFrameSurface? surface, nint buffer, int w, int h) =>
                    D3D12ClassifiedSurface.IsD3D12Buffer(buffer)
                        ? D3D12ClassifiedSurface.Scan(ref surface, buffer, w, h, filters)
                        : D3D11ClassifiedSurface.Scan(ref surface, buffer, w, h, filters);
        void Ended() => End("The Xbox video track ended.");
        try { _subscription = rules.HasValue ? track.SubscribeTextures(Publish, Ended, PublishTexture) : track.Subscribe(Publish, Ended); }
        catch
        {
            lock (_gate)
            {
                _running = false;
                _ready.Dispose();
                _frames.Dispose();
            }
            throw;
        }
    }

    public WaitHandle FrameReady => _ready;

    public CaptureStatus Status
    {
        get
        {
            lock (_gate)
                return new(_running, _message, _generation, _latestTicks, _published, _changedTicks,
                    _width, _height, _frames.DroppedFrames, new(Stopwatch.GetTimestamp(), _callbacks,
                        _callbacks, 0, _published, _callbacks - _published, _frames.PendingReplacements,
                        _frames.BufferUnavailable, null, null) { CaptureTimeBasis = CapturePipelineSnapshot.DecoderReceipt });
        }
    }

    private void Publish(DecodedBgraFrame frame) => Publish(frame, null);

    private bool PublishTexture(nint buffer, int width, int height, long? receipt)
    {
        if (_scan is not { } scan) return false;
        try
        {
            long? sourcePtsNs = null;
            if (_track is IRustDecodedVideoTrack rustTrack)
            {
                if (rustTrack.TryReadRustFrame(buffer, out _, out _, out _, out long rustPts) && rustPts >= 0)
                    sourcePtsNs = rustPts;
            }
            else
            {
                long rawPts = RemotePlay.XboxStatsCollector.PresentationTimestamp(buffer);
                sourcePtsNs = rawPts >= 0 ? rawPts : null;
            }
            Publish(new(buffer, 0, 0, width, height, receipt, sourcePtsNs), scan);
            return true;
        }
        catch (Exception ex) when (D3D11ClassifiedSurface.Unavailable(ex))
        {
            RemotePlay.XboxObservationConversion.InvalidateCache();
            Trace.TraceWarning("GPU classification unavailable, using full pixels: {0}", ex.GetType().Name);
            _scan = null;
            return false;
        }
    }

    private void Publish(DecodedBgraFrame frame, LatestFrameBuffer.TextureScanner? scan)
    {
        long copyStarted = Stopwatch.GetTimestamp();
        long receipt = frame.DecoderReceiptTicks is > 0 && frame.DecoderReceiptTicks <= copyStarted ? frame.DecoderReceiptTicks.Value : copyStarted;
        lock (_gate)
        {
            if (!_running) return;
            if (frame.Width is <= 0 or > 3840 || frame.Height is <= 0 or > 2160 || frame.Pixels == 0
                || (scan == null && (frame.RowPitch < frame.Width * 4
                || (long)(frame.Height - 1) * frame.RowPitch + frame.Width * 4 > frame.ByteLength)))
            {
                End("The Xbox decoder supplied an unsupported BGRA frame layout.");
                return;
            }
            if (receipt < _latestTicks) return;
            if (frame.Width != _width || frame.Height != _height)
            {
                _frames.Clear();
                _generation++;
                _width = frame.Width;
                _height = frame.Height;
                _latestTicks = _changedTicks = 0;
            }
            bool published = _frames.PublishMapped(frame.Pixels, (uint)frame.RowPitch, _width, _height, receipt,
                _published + 1, _generation, readbackStartedTicks: copyStarted, sourcePtsNs: frame.SourcePtsNs, scan: scan);
            _callbacks++;
            if (!published) return;

            _latestTicks = receipt;
            _published++;
            ulong fingerprint = _frames.LatestFingerprint;
            if (_changedTicks == 0 || _fingerprint != fingerprint) _changedTicks = receipt;
            _fingerprint = fingerprint;
            _message = scan != null ? "Receiving GPU-classified Xbox frames." : "Receiving decoded Xbox frames.";
            _ready.Set();
        }
    }

    private void End(string message)
    {
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            _message = message;
            _latestTicks = _changedTicks = 0;
            _frames.Clear();
            _ready.Set();
        }
    }

    public bool TryAcquireLatest(out CapturedVisionFrame? frame) => _frames.TryAcquireLatest(out frame);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            End("Xbox video observation stopped.");
        }
        // Unsubscription may wait for an in-flight decoder callback.
        try { _subscription.Dispose(); }
        finally { _frames.Dispose(); _ready.Dispose(); }
    }
}
