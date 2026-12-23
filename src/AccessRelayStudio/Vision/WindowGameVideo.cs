using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.RemotePlay;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.Vision;

/// <summary>Records one window at up to 60 pictures a second through the graphics card's video encoder.
/// It has its own capture, so it never takes a frame from, or waits for, shot timing.</summary>
internal sealed class WindowGameVideo : IDisposable
{
    private const int MaximumTextures = 8;
    private static readonly long Interval = Stopwatch.Frequency / 60, Early = Stopwatch.Frequency / 250;
    private readonly nint _hwnd;
    private readonly object _gate = new();
    private readonly CaptureD3D11 _graphics = new();
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _frames;
    private readonly GraphicsCaptureSession _session;
    private readonly Thread _reader;
    private readonly ReleaseBuffer _returned;
    private readonly nint _device, _pipeline, _input, _sink, _bus;
    private TexturePool? _textures;
    private SizeInt32 _size;
    private long _started, _due;
    private volatile bool _stopping, _closed;
    private GameRecorder? _recorder;
    internal string Encoding { get; }
    /// <summary>Pictures Windows delivered. A game drawing slower than 60 a second delivers fewer.</summary>
    internal long Presented { get; private set; }

    // Textures go back to the pool they came from, or are released with it after a resize.
    private sealed class TexturePool(int width, int height)
    {
        internal readonly int Width = width, Height = height;
        internal readonly ConcurrentBag<nint> Free = [];
        internal int Created;
        internal volatile bool Retired;
        internal void Return(nint texture)
        {
            Free.Add(texture);
            if (Retired) Clear();
        }
        internal void Clear() { while (Free.TryTake(out nint texture)) Marshal.Release(texture); }
    }

    // The first encoder that returns a real picture from this window wins. A listed
    // hardware encoder can still be out of sessions or unable to take this size.
    internal static WindowGameVideo Open(nint window)
    {
        Initialize();
        if (!GraphicsCaptureSession.IsSupported()) throw new InvalidOperationException("Windows cannot capture windows on this computer.");
        if (!IsWindow(window) || IsIconic(window)) throw new InvalidOperationException("Restore the game window before recording it.");
        string[] hardware = ["nvd3d11h264enc preset=p2 tune=low-latency rc-mode=vbr const-quality=21 max-bitrate=60000 bitrate=30000 gop-size=120 bframes=0 zerolatency=true",
            "mfh264enc low-latency=true bitrate=30000 gop-size=120"];
        foreach (string encoder in hardware)
        {
            string name = encoder[..encoder.IndexOf(' ')];
            var factory = gst_element_factory_find(name);
            if (factory == 0) continue;
            gst_object_unref(factory);
            try { return new(window, name, encoder); }
            catch (Exception error) when (error is IOException or InvalidOperationException or COMException) { }
        }
        throw new InvalidOperationException("This window could not be recorded. Keep it open, and check that the graphics card has a video encoder.");
    }

    private WindowGameVideo(nint window, string name, string encoder)
    {
        _hwnd = window; Encoding = name;
        _returned = handle =>
        {
            var pin = GCHandle.FromIntPtr(handle);
            var (pool, texture) = ((TexturePool, nint))pin.Target!;
            pin.Free();
            pool.Return(texture);
        };
        try
        {
            _device = gst_d3d11_device_new_wrapped(_graphics.NativeDevice);
            if (_device == 0) throw new IOException("Cannot share the capture device.");
            _pipeline = gst_parse_launch("appsrc name=source is-live=true format=time max-buffers=4 max-bytes=0 leaky-type=downstream ! " +
                $"d3d11convert ! video/x-raw(memory:D3D11Memory),format=NV12,colorimetry=bt709 ! {encoder} ! " +
                "h264parse config-interval=-1 ! video/x-h264,stream-format=byte-stream,alignment=au ! " +
                "appsink name=sink sync=false async=false enable-last-sample=false max-buffers=60 drop=false", out var error);
            if (error != 0 || _pipeline == 0) throw Error(error, $"Cannot create the {name} recording.");
            // One device for capture, color conversion and encoding keeps every picture on the graphics card.
            var context = gst_d3d11_context_new(_device);
            gst_element_set_context(_pipeline, context);
            gst_mini_object_unref(context);
            _input = gst_bin_get_by_name(_pipeline, "source"); _sink = gst_bin_get_by_name(_pipeline, "sink"); _bus = gst_element_get_bus(_pipeline);
            if (gst_element_set_state(_pipeline, 4) == 0) throw new IOException($"Cannot start {name}.");

            _item = CaptureD3D11.CreateItem(window);
            _size = _item.Size;
            _frames = Direct3D11CaptureFramePool.CreateFreeThreaded(_graphics.Device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, _size);
            _session = _frames.CreateCaptureSession(_item);
            _session.IsCursorCaptureEnabled = false;
            // The default interval drops a third of a 60 Hz game on a 165 Hz display. See RemotePlayCapture.
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) &&
                ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "MinUpdateInterval"))
                _session.MinUpdateInterval = TimeSpan.FromMilliseconds(1);
            _item.Closed += (_, _) => _closed = true;
            _frames.FrameArrived += (pool, _) => Capture(pool);
            _session.StartCapture();
            nint first = gst_app_sink_try_pull_sample(_sink, 4_000_000_000);
            if (first == 0) throw new IOException($"{name} returned no picture.");
            gst_mini_object_unref(first);
        }
        catch { Release(); throw; }
        _reader = new Thread(Run) { IsBackground = true, Name = "Window recording" };
    }

    private void Capture(Direct3D11CaptureFramePool pool)
    {
        lock (_gate)
        {
            if (_stopping || _closed) return;
            try
            {
                using var frame = pool.TryGetNextFrame();
                if (frame is null) return;
                Presented++;
                var size = frame.ContentSize;
                if (size.Width != _size.Width || size.Height != _size.Height)
                {
                    if (size.Width < 2 || size.Height < 2) return;
                    _size = size;
                    pool.Recreate(_graphics.Device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, size);
                    return;
                }
                // When Windows showed it, on the PC clock that also stamps controller input.
                long shown = (long)(frame.SystemRelativeTime.Ticks * ((double)Stopwatch.Frequency / TimeSpan.TicksPerSecond));
                if (_started == 0) _started = _due = shown;
                if (shown < _due - Early) return;
                // Keep the pictures that catch up after a pause. Only a steady rate above 60 is thinned.
                _due = Math.Max(_due + Interval, shown - 2 * Interval);
                Submit(frame, shown);
            }
            catch (Exception error) when (error is COMException or IOException or ObjectDisposedException) { _closed = true; }
        }
    }

    private void Submit(Direct3D11CaptureFrame frame, long shown)
    {
        // Video needs even sides. Leave out one edge pixel sooner than add a dark line.
        int width = frame.ContentSize.Width & ~1, height = frame.ContentSize.Height & ~1;
        if (_textures is not { } pool || pool.Width != width || pool.Height != height)
        {
            if (_textures is { } old) { old.Retired = true; old.Clear(); }
            _textures = pool = new(width, height);
            gst_util_set_object_arg(_input, "caps", $"video/x-raw(memory:D3D11Memory),format=BGRA,width={width},height={height},framerate=0/1,max-framerate=60/1,colorimetry=sRGB");
        }
        if (!pool.Free.TryTake(out nint texture))
        {
            if (pool.Created >= MaximumTextures) return;
            texture = _graphics.CreateShared(width, height);
            pool.Created++;
        }
        nint buffer = 0;
        bool owned = true;
        try
        {
            gst_d3d11_device_lock(_device);
            bool copied;
            try { copied = _graphics.CopyTo(frame, texture, width, height); }
            finally { gst_d3d11_device_unlock(_device); }
            if (!copied) return;
            var pin = GCHandle.Alloc((pool, texture));
            nint memory = gst_d3d11_allocator_alloc_wrapped(0, _device, texture, (nuint)(width * height * 4), GCHandle.ToIntPtr(pin), _returned);
            if (memory == 0) { pin.Free(); throw new IOException("Cannot share a window picture."); }
            owned = false;
            buffer = gst_buffer_new();
            gst_buffer_append_memory(buffer, memory);
            XboxStatsCollector.StampBuffer(buffer, (long)((shown - _started) * (1e9 / Stopwatch.Frequency)));
            gst_app_src_push_buffer(_input, buffer);
        }
        finally { if (owned) pool.Return(texture); }
    }

    internal void Record(GameRecorder recorder) { _recorder = recorder; _reader.Start(); }

    private void Run()
    {
        string reason = "The game window closed.";
        try
        {
            while (!_stopping)
            {
                nint sample = gst_app_sink_try_pull_sample(_sink, 100_000_000);
                if (sample == 0)
                {
                    nint message = gst_bus_timed_pop_filtered(_bus, 0, 1 | 2);
                    if (message != 0) { gst_mini_object_unref(message); reason = "The video encoder stopped."; break; }
                    if (_closed || !IsWindow(_hwnd)) break;
                    continue;
                }
                try
                {
                    nint buffer = gst_sample_get_buffer(sample);
                    // An encoder can move its own timeline. The segment always leads back to ours.
                    ulong at = gst_segment_to_running_time(gst_sample_get_segment(sample), 3, (ulong)XboxStatsCollector.PresentationTimestamp(buffer));
                    long ticks = at == ulong.MaxValue ? Stopwatch.GetTimestamp() : _started + (long)(at * (Stopwatch.Frequency / 1e9));
                    _recorder!.OfferSample(buffer, ticks, gst_sample_get_caps(sample));
                }
                finally { gst_mini_object_unref(sample); }
            }
        }
        catch (Exception error) { reason = "Window recording failed. " + error.Message; }
        _recorder!.SourceEnded(reason);
    }

    private void Release()
    {
        lock (_gate) _stopping = true;
        _session?.Dispose(); _frames?.Dispose();
        if (_pipeline != 0) gst_element_set_state(_pipeline, 1);
        foreach (nint item in new[] { _input, _sink, _bus, _pipeline }) if (item != 0) gst_object_unref(item);
        if (_textures is { } pool) { pool.Retired = true; pool.Clear(); }
        if (_device != 0) gst_object_unref(_device);
        _graphics.Dispose();
    }

    /// <summary>Stop the recorder first, so its closing message is the person's and not this one's.</summary>
    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        if (_recorder is not null) _reader.Join();
        Release();
        GC.KeepAlive(_returned);
    }

    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint window);
}
