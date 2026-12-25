using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static AccessRelayStudio.RemotePlay.GStreamerNative;
using static AccessRelayStudio.Vision.D3D11ComputeNative;

namespace AccessRelayStudio.Vision;

// The slot is reused as soon as Vision returns. Snapshot the GPU texture while
// the lease is valid, then let the encoder worker own that independent picture.
internal sealed partial class D3D11ClassifiedSurface
{
    internal nint SnapshotForClip(GpuShotPool pool) =>
        pool.Copy(_owner, _context, _image, _width, _height);
}

internal sealed class GpuShotPool : IDisposable
{
    private readonly ConcurrentStack<nint> _free = new();
    private readonly object _gate = new();
    private nint _device;
    private int _count, _width, _height;
    private volatile bool _closed;
    private CopyResource? _copy;
    internal nint Device => _device;
    private static readonly ReleaseBuffer Returned = handle =>
    {
        var pin = GCHandle.FromIntPtr(handle);
        var (pool, texture) = ((GpuShotPool, nint))pin.Target!;
        pin.Free();
        pool.Return(texture);
    };

    internal nint Copy(nint owner, nint context, nint source, int width, int height)
    {
        lock (_gate)
        {
            if (_closed) return 0;
            if (_device == 0)
            {
                _device = gst_object_ref(owner);
                _width = width; _height = height;
                _copy = Method<CopyResource>(context, 47);
            }
            if (_device != owner || width != _width || height != _height)
                throw new IOException("The GPU recording source changed.");
            if (!_free.TryPop(out var texture))
            {
                if (_count == 10) return 0;
                nint device = gst_d3d11_device_get_device_handle(owner);
                TextureDescription desc = new() { Width = (uint)width, Height = (uint)height, Mips = 1,
                    ArraySize = 1, Samples = 1, Format = 87, BindFlags = 0x28 };
                Marshal.ThrowExceptionForHR(Method<CreateTexture>(device, 5)(device, ref desc, 0, out texture));
                _count++;
            }
            gst_d3d11_device_lock(owner);
            try { _copy!(context, texture, source); }
            finally { gst_d3d11_device_unlock(owner); }
            return texture;
        }
    }

    // Called only on the encoder worker. The native memory callback can run
    // on another thread or after the pipeline has shut down.
    internal nint Wrap(ref nint texture)
    {
        var pin = GCHandle.Alloc((this, texture));
        var memory = gst_d3d11_allocator_alloc_wrapped(0, _device, texture,
            checked((nuint)(_width * _height * 4)), GCHandle.ToIntPtr(pin), Returned);
        if (memory == 0) { pin.Free(); throw new IOException("Cannot wrap the GPU clip texture."); }
        texture = 0;
        var buffer = gst_buffer_new();
        if (buffer == 0) { gst_mini_object_unref(memory); throw new IOException("Cannot create a GPU clip buffer."); }
        gst_buffer_append_memory(buffer, memory);
        return buffer;
    }

    internal void Return(nint texture)
    {
        // The native callback can run with the device lock held. Never take
        // _gate here because the copy path acquires those locks in reverse.
        _free.Push(texture);
        if (_closed) Drain();
    }
    private void Drain()
    {
        while (_free.TryPop(out var texture)) Marshal.Release(texture);
    }
    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            Drain();
            if (_device != 0) { gst_object_unref(_device); _device = 0; }
        }
    }
}
