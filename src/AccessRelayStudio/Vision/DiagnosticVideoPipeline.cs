using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.Vision;

// Used only by the background diagnostic workers. Each encoded buffer is a self-contained
// IDR with headers, so every cut can start on its first captured frame, even during a pan.
internal sealed class DiagnosticVideoPipeline : IDisposable
{
    // Public GstBuffer prefix up to GST_BUFFER_DURATION, for the 64-bit GStreamer ABI.
    [StructLayout(LayoutKind.Sequential)]
    private struct BufferPrefix
    {
        private MiniObject miniObject;
        private nint pool;
        public ulong Pts, Dts, Duration;
    }
    private static readonly int Pts = (int)Marshal.OffsetOf<BufferPrefix>(nameof(BufferPrefix.Pts));
    private static readonly int Dts = (int)Marshal.OffsetOf<BufferPrefix>(nameof(BufferPrefix.Dts));
    private static readonly int Duration = (int)Marshal.OffsetOf<BufferPrefix>(nameof(BufferPrefix.Duration));
    private const long FrameNs = 1_000_000_000 / 60;
    private nint _pipeline, _source, _sink, _bus;
    private long _next;
    private int _warmup;
    private static readonly ReleaseBuffer Unpin = handle =>
    {
        var pin = GCHandle.FromIntPtr(handle);
        var pixels = (byte[])pin.Target!;
        pin.Free();
        ArrayPool<byte>.Shared.Return(pixels);
    };
    internal string Name { get; }
    internal bool IsOpen => _pipeline != 0;

    private DiagnosticVideoPipeline(string name, string pipeline, string? destination = null, string? caps = null, nint device = 0)
    {
        Name = name;
        try
        {
            _pipeline = gst_parse_launch("appsrc name=source format=time " + pipeline, out var error);
            if (error != 0 || _pipeline == 0) throw Error(error, $"Cannot create the {name} diagnostic video pipeline.");
            _source = gst_bin_get_by_name(_pipeline, "source");
            _sink = gst_bin_get_by_name(_pipeline, "sink");
            _bus = gst_element_get_bus(_pipeline);
            if (_source == 0 || _sink == 0 || _bus == 0) throw new IOException($"Incomplete {name} pipeline.");
            if (device != 0)
            {
                var context = gst_d3d11_context_new(device);
                if (context == 0) throw new IOException("Cannot bind the encoder device.");
                try { gst_element_set_context(_pipeline, context); }
                finally { gst_mini_object_unref(context); }
            }
            if (caps is not null) gst_util_set_object_arg(_source, "caps", caps);
            if (destination is not null) gst_util_set_object_arg(_sink, "location", destination);
            if (gst_element_set_state(_pipeline, 4) == 0) throw new IOException($"Cannot start {name}.");
        }
        catch { Dispose(); throw; }
    }

    internal static DiagnosticVideoPipeline Encoder(int width, int height, bool software = false)
    {
        Initialize();
        if (width < 2 || height < 2 || (width | height) % 2 != 0)
            throw new InvalidOperationException("Shot video needs a capture with even width and height.");
        // Bring up the driver and prove it can actually encode at this resolution before
        // accepting a press. A registered hardware plugin can still have no free sessions.
        DiagnosticVideoPipeline Warm(string name, string description)
        {
            var encoder = new DiagnosticVideoPipeline(name, description);
            try
            {
                var blank = new byte[checked(width * height * 4)];
                for (int i = 0; i < 4; i++) encoder.Push(blank, blank.Length, encoder._next++ * FrameNs, FrameNs);
                encoder.Read(true);
                encoder._warmup = 3;
                return encoder;
            }
            catch { encoder.Dispose(); throw; }
        }
        string raw = $"caps=video/x-raw,format=BGRA,width={width},height={height},framerate=60/1 ! ";
        string output = " ! video/x-h264,stream-format=byte-stream,alignment=au ! appsink name=sink sync=false enable-last-sample=false";
        if (!software)
        {
            var factory = gst_element_factory_find("nvh264enc");
            if (factory != 0)
            {
                gst_object_unref(factory);
                try
                {
                    return Warm("nvh264enc", raw + "nvh264enc preset=p1 tune=ultra-low-latency rc-mode=constqp " +
                        "qp-const-i=16 gop-size=1 bframes=0 zerolatency=true repeat-sequence-header=true" + output);
                }
                catch (Exception e) when (e is IOException or InvalidOperationException) { /* Try CPU encoding. */ }
            }
        }
        return Warm("x264enc", raw + "videoconvert n-threads=3 ! video/x-raw,format=I420 ! x264enc " +
            "speed-preset=ultrafast tune=zerolatency threads=4 key-int-max=1 bframes=0 pass=quant quantizer=16 byte-stream=true" + output);
    }

    internal static DiagnosticVideoPipeline GpuEncoder(GpuShotPool pool, int width, int height)
    {
        return new("nvd3d11h264enc", "max-buffers=8 ! d3d11convert ! " +
            "video/x-raw(memory:D3D11Memory),format=NV12,colorimetry=bt709 ! " +
            "nvd3d11h264enc preset=p1 tune=ultra-low-latency rc-mode=constqp qp-const-i=16 gop-size=1 bframes=0 zerolatency=true ! " +
            "h264parse config-interval=-1 ! video/x-h264,stream-format=byte-stream,alignment=au ! " +
            "appsink name=sink sync=false enable-last-sample=false",
            caps: $"video/x-raw(memory:D3D11Memory),format=BGRA,width={width},height={height},framerate=60/1,colorimetry=sRGB",
            device: pool.Device);
    }

    internal void EncodeTexture(GpuShotPool pool, ref nint texture) => Submit(pool.Wrap(ref texture), _next++ * FrameNs, FrameNs);

    // Transfer the pooled capture copy to GStreamer. The final native reference returns
    // it to the pool, even on teardown. Avoid a second full-size allocation/copy per frame.
    internal void Encode(ref byte[]? pixels, int length)
    {
        ObjectDisposedException.ThrowIf(!IsOpen, this);
        if (pixels is null || length <= 0 || length > pixels.Length) throw new InvalidDataException("Invalid BGRA buffer.");
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        nint buffer = 0;
        try
        {
            buffer = gst_buffer_new_wrapped_full(2, pin.AddrOfPinnedObject(), (nuint)length, 0,
                (nuint)length, GCHandle.ToIntPtr(pin), Unpin);
            if (buffer == 0) throw new IOException("Cannot wrap a diagnostic video frame.");
        }
        finally { if (buffer == 0) pin.Free(); }
        pixels = null;
        Submit(buffer, _next++ * FrameNs, FrameNs);
    }

    private void Push(byte[] data, int length, long pts, long duration)
    {
        if (length <= 0 || length > data.Length) throw new InvalidDataException("Invalid video sample length.");
        var buffer = gst_buffer_new_allocate(0, (nuint)length, 0);
        if (buffer == 0) throw new IOException("Cannot allocate a diagnostic video sample.");
        if (gst_buffer_fill(buffer, 0, in data[0], (nuint)length) != (nuint)length)
        {
            gst_mini_object_unref(buffer);
            throw new IOException("Cannot copy a diagnostic video sample.");
        }
        Submit(buffer, pts, duration);
    }

    private void Submit(nint buffer, long pts, long duration)
    {
        Marshal.WriteInt64(buffer, Pts, pts);
        Marshal.WriteInt64(buffer, Dts, pts);
        Marshal.WriteInt64(buffer, Duration, duration);
        // appsrc takes ownership even on a failed push.
        if (gst_app_src_push_buffer(_source, buffer) != 0) throw new IOException($"{Name} rejected a diagnostic frame.");
    }

    internal byte[]? Read(bool wait)
    {
        nint sample;
        while ((sample = gst_app_sink_try_pull_sample(_sink, wait ? 3_000_000_000UL : 0)) != 0 && _warmup > 0)
        {
            gst_mini_object_unref(sample);
            _warmup--;
        }
        if (sample == 0)
        {
            nint error = gst_bus_timed_pop_filtered(_bus, 0, 2);
            if (error != 0) gst_mini_object_unref(error);
            if (error != 0 || wait) throw new IOException($"{Name} did not return the next diagnostic frame.");
            return null;
        }
        try
        {
            nint buffer = gst_sample_get_buffer(sample);
            if (buffer == 0 || gst_buffer_map(buffer, out var map, 1) == 0)
                throw new IOException("Cannot read an encoded diagnostic frame.");
            try
            {
                var packet = GC.AllocateUninitializedArray<byte>(checked((int)map.Size));
                Marshal.Copy(map.Data, packet, 0, packet.Length);
                return packet;
            }
            finally { gst_buffer_unmap(buffer, ref map); }
        }
        finally { gst_mini_object_unref(sample); }
    }

    internal void Finish()
    {
        if (gst_app_src_end_of_stream(_source) != 0) throw new IOException($"Cannot finalize {Name}.");
    }

    // Use exact receipt times here. The encoder's nominal cadence must never shorten
    // a capture gap or move a press relative to the picture in the finished video.
    internal static void WriteMp4(string path, IReadOnlyList<(long Ticks, byte[] Packet, int Length)> samples, string? caps = null)
    {
        using var mux = new DiagnosticVideoPipeline("MP4",
            (caps == null ? "caps=video/x-h264,stream-format=byte-stream,alignment=au,framerate=0/1 ! " : "! ") +
            "h264parse ! video/x-h264,stream-format=avc,alignment=au ! mp4mux trak-timescale=90000 ! filesink name=sink sync=false", path, caps);
        long Time(int i) => (long)Math.Round((samples[i].Ticks - samples[0].Ticks) * (1e9 / Stopwatch.Frequency));
        for (int i = 0; i < samples.Count; ++i)
        {
            long pts = Time(i), duration = i + 1 < samples.Count ? Time(i + 1) - pts : FrameNs;
            var packet = samples[i].Packet;
            mux.Push(packet, samples[i].Length, pts, duration);
        }
        mux.Complete(TimeSpan.FromSeconds(15));
    }

    // A long recording. Each second is complete on disk, so an interrupted file still plays.
    // Finishing it turns the file into an ordinary MP4.
    internal static DiagnosticVideoPipeline Mp4Stream(string path, string caps)
    {
        Initialize();
        return new("MP4", "max-bytes=0 block=false ! h264parse ! video/x-h264,stream-format=avc,alignment=au ! " +
            "mp4mux trak-timescale=90000 fragment-duration=1000 fragment-mode=first-moov-then-finalise ! filesink name=sink sync=false", path, caps);
    }

    internal ulong BufferedBytes { get { GetSize(_source, "current-level-bytes", out ulong bytes, 0); return bytes; } }
    internal void Write(byte[] data, int length, long ptsNs) => Push(data, length, ptsNs, FrameNs);

    internal void ThrowIfFailed()
    {
        nint error = gst_bus_timed_pop_filtered(_bus, 0, 2);
        if (error == 0) return;
        gst_mini_object_unref(error);
        throw new IOException($"{Name} could not write the video.");
    }

    internal void Complete(TimeSpan timeout)
    {
        Finish();
        nint message = gst_bus_timed_pop_filtered(_bus, (ulong)timeout.TotalNanoseconds, 1 | 2);
        if (message == 0) throw new IOException("Timed out finalizing the MP4.");
        try { if (MessageType(message) != 1) throw new IOException("Cannot write the MP4. Check free disk space."); }
        finally { gst_mini_object_unref(message); }
    }

    public void Dispose()
    {
        if (_pipeline != 0) gst_element_set_state(_pipeline, 1);
        if (_source != 0) gst_object_unref(_source);
        if (_sink != 0) gst_object_unref(_sink);
        if (_bus != 0) gst_object_unref(_bus);
        if (_pipeline != 0) gst_object_unref(_pipeline);
        _pipeline = _source = _sink = _bus = 0;
    }
}
