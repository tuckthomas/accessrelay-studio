using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.GStreamerNative;
using static AccessRelayStudio.Vision.D3D11ComputeNative;

namespace AccessRelayStudio.Vision;

// One slot owns its texture until the vision worker releases it. No borrowed GstBuffer
// or mapped pointer survives the synchronous capture callback.
internal sealed partial class D3D11ClassifiedSurface : ICapturedFrameSurface, IVisionBandFrame, IDisposable
{
    // GstD3D11Memory begins with GstMemory (a GstMiniObject and six pointer-sized fields), then device.
    private static readonly int DeviceOffset = Marshal.SizeOf<MiniObject>() + 6 * nint.Size;
    private const int GpuRead = 1 | (1 << 17); // GST_MAP_READ | GST_MAP_D3D11
    private static readonly Lazy<byte[]> Bytecode = new(() => CompileBytecode(Shader));
    private const int Tile = 64;
    private const byte Pending = 1, Copying = 2, Available = 3;
    private readonly VisionColorRules _rules;
    private nint _owner, _context, _shader, _image, _view, _staging, _flags, _flagsReadback, _constants;
    private readonly nint[] _inputs = new nint[1], _outputs = new nint[1], _settings = new nint[1], _empty = new nint[1];
    private readonly int _width, _height, _words, _tileCols;
    private readonly int[] _result;
    private readonly byte[] _tiles;
    private readonly List<Box> _regions = [];
    private byte[]? _pixels;
    private int _misses;
    private bool _full;
    public long CpuReadbackBytes { get; private set; }
    public double CpuReadbackMs { get; private set; }
    public ReadOnlySpan<uint> Mask => MemoryMarshal.Cast<int, uint>(_result.AsSpan(0, _words));

    private static nint Device(nint buffer, int w, int h)
    {
        var memory = gst_buffer_peek_memory(buffer, 0);
        if (memory == 0 || gst_is_d3d11_memory(memory) == 0 ||
            gst_d3d11_memory_get_texture_desc(memory, out var d) == 0 || d.Width != w || d.Height != h ||
            d.Format != 87 || d.ArraySize != 1 || d.Mips != 1 || d.Samples != 1 ||
            gst_d3d11_memory_get_subresource_index(memory) != 0) return 0;
        return Marshal.ReadIntPtr(memory, DeviceOffset);
    }

    internal static bool Supports(nint buffer, int w, int h)
    {
        ICapturedFrameSurface? probe = null;
        try
        {
            // Verify shader creation, GPU mapping and partial readback on the converted
            // test card. Compile once here, outside the live media callback.
            Scan(ref probe, buffer, w, h, new(0, 30, 64, 20, 128, 32, 80, 10, 20, 0, 100));
            _ = ((D3D11ClassifiedSurface)probe!).ReadPixel(w * h - 1);
            // Warm optional curve processing before the first live observation.
            Span<VisionBandResult> result = stackalloc VisionBandResult[1];
            _ = ((D3D11ClassifiedSurface)probe).TryMeasureBands([new(32, 20, 100, 0, 0, 10)],
                [.1f, .9f], new(.4f, 0, 255, 255, 255, 1), null, null, result);
            return true;
        }
        catch (Exception e) when (Unavailable(e)) { return false; }
        finally { (probe as IDisposable)?.Dispose(); }
    }

    internal static bool Unavailable(Exception e) => e is IOException or InvalidDataException or InvalidOperationException or
        NotSupportedException or COMException or EntryPointNotFoundException or DllNotFoundException or ArgumentException;

    internal static ulong Scan(ref ICapturedFrameSurface? surface, nint buffer, int w, int h, VisionColorRules rules)
    {
        var slot = surface as D3D11ClassifiedSurface;
        var device = Device(buffer, w, h);
        if (device == 0) throw new NotSupportedException("The frame is not a single GPU BGRA texture.");
        if (slot == null || slot._owner != device || slot._width != w || slot._height != h || slot._rules != rules)
        {
            slot?.Dispose();
            slot = new(device, w, h, rules);
            surface = slot;
        }
        if (gst_buffer_map(buffer, out var map, GpuRead) == 0) throw new IOException("GPU texture mapping failed.");
        try { return slot.Classify(map.Data); }
        finally { gst_buffer_unmap(buffer, ref map); }
    }

    private D3D11ClassifiedSurface(nint owner, int w, int h, VisionColorRules rules)
    {
        _width = w; _height = h;
        _words = checked(((w + 7) / 8) * h);
        _rules = rules;
        _tileCols = (w + Tile - 1) / Tile;
        _tiles = new byte[_tileCols * ((h + Tile - 1) / Tile)];
        // A sparse RGB fingerprint preserves the existing freeze check even on frames with no matches.
        int dx = Math.Max(1, w / 64), dy = Math.Max(1, h / 36);
        _result = new int[_words + ((w + dx - 1) / dx) * ((h + dy - 1) / dy)];
        _owner = gst_object_ref(owner);
        try
        {
            nint device = gst_d3d11_device_get_device_handle(owner);
            _context = gst_d3d11_device_get_device_context_handle(owner);
            if (device == 0 || _context == 0) throw new NotSupportedException("D3D11 compute is unavailable.");
            _shader = CreateShader(device, Bytecode.Value);
            var desc = new TextureDescription { Width = (uint)w, Height = (uint)h, Format = 87, Mips = 1, ArraySize = 1, Samples = 1, BindFlags = 8 };
            Marshal.ThrowExceptionForHR(Method<CreateTexture>(device, 5)(device, ref desc, 0, out _image));
            Marshal.ThrowExceptionForHR(Method<CreateView>(device, 7)(device, _image, 0, out _view));
            desc.Usage = 3; desc.BindFlags = 0; desc.CpuAccess = 0x20000;
            Marshal.ThrowExceptionForHR(Method<CreateTexture>(device, 5)(device, ref desc, 0, out _staging));
            _flags = Buffer(device, (uint)_result.Length * 4, 128, 4);
            _flagsReadback = Buffer(device, (uint)_result.Length * 4, 0, staging: true);
            _outputs[0] = BufferView(device, _flags, (uint)_result.Length, true);
            _inputs[0] = _view;
            float[] args = [w, h, dx, dy, (float)rules.HueDegrees, (float)rules.ToleranceDegrees,
                rules.MinimumPeak, rules.MinimumChroma, rules.NeutralFloor, rules.NeutralChromaLimit,
                rules.RedFloor, rules.RedMinusBlue, rules.GreenMinusBlue, rules.RedMinusGreenMin, rules.RedMinusGreenMax, 0];
            _constants = Buffer(device, 64, 4, initial: MemoryMarshal.AsBytes(args.AsSpan()).ToArray());
            _settings[0] = _constants;
        }
        catch { Dispose(); throw; }
    }

    private ulong Classify(nint source)
    {
        if (source == 0) throw new InvalidDataException("Missing GPU texture.");
        _full = false; _misses = 0; Array.Clear(_tiles);
        CpuReadbackBytes = 0; CpuReadbackMs = 0;
        var c = _context;
        gst_d3d11_device_lock(_owner);
        try
        {
            Method<CopyResource>(c, 47)(c, _image, source);
            Method<SetResources>(c, 67)(c, 0, 1, _inputs);
            Method<SetUavs>(c, 68)(c, 0, 1, _outputs, 0);
            Method<SetResources>(c, 71)(c, 0, 1, _settings);
            Method<SetShader>(c, 69)(c, _shader, 0, 0);
            try { Method<Dispatch>(c, 41)(c, (uint)(_width + 63) / 64, (uint)(_height + 7) / 8, 1); }
            finally
            {
                Method<SetResources>(c, 67)(c, 0, 1, _empty);
                Method<SetUavs>(c, 68)(c, 0, 1, _empty, 0);
                Method<SetResources>(c, 71)(c, 0, 1, _empty);
                Method<SetShader>(c, 69)(c, 0, 0, 0);
            }
            Method<CopyResource>(c, 47)(c, _flagsReadback, _flags);
            Marshal.ThrowExceptionForHR(Method<D3D11ComputeNative.Map>(c, 14)(c, _flagsReadback, 0, 1, 0, out var mapped));
            try { Marshal.Copy(mapped.Data, _result, 0, _result.Length); }
            finally { Method<Unmap>(c, 15)(c, _flagsReadback, 0); }
        }
        finally { gst_d3d11_device_unlock(_owner); }
        ulong hash = 14695981039346656037;
        for (int i = _words; i < _result.Length; i++) hash = unchecked((hash ^ (uint)_result[i]) * 1099511628211);
        return hash;
    }

    public void QueueRegion(int left, int top, int right, int bottom)
    {
        if (_full) return;
        int x0 = Math.Max(0, left) / Tile, y0 = Math.Max(0, top) / Tile;
        int x1 = (Math.Min(_width, right) + Tile - 1) / Tile, y1 = (Math.Min(_height, bottom) + Tile - 1) / Tile;
        for (int y = y0; y < y1; y++)
        for (int i = y * _tileCols + x0; i < y * _tileCols + x1; i++)
            if (_tiles[i] == 0) _tiles[i] = Pending;
    }

    public uint ReadPixel(int index)
    {
        if ((uint)index >= (uint)(_width * _height)) throw new ArgumentOutOfRangeException(nameof(index));
        if (!_full)
        {
            int y = Math.DivRem(index, _width, out int x);
            int tile = y / Tile * _tileCols + x / Tile;
            if (_tiles[tile] != Available)
            {
                // A hint is never a crop. Fetch unexpected samples too, bounding driver
                // stalls in pathological scenes or with numerous exact hue boundaries.
                if (_tiles[tile] == 0 && ++_misses > 12) ReadPixels();
                else { _tiles[tile] = Pending; Flush(); }
            }
        }
        return BitConverter.ToUInt32(_pixels!, index * 4);
    }

    public byte[] ReadPixels()
    {
        if (!_full)
        {
            QueueRegion(0, 0, _width, _height);
            Flush();
            _full = true;
        }
        return _pixels!;
    }

    internal void CopyCrop(int left, int top, int width, int height, Span<byte> destination)
    {
        QueueRegion(left, top, left + width, top + height);
        Flush();
        for (int row = 0; row < height; row++)
            _pixels.AsSpan(((top + row) * _width + left) * 4, width * 4).CopyTo(destination.Slice(row * width * 4));
    }

    // Coalesce adjacent requested tiles and map once per batch. The staging texture
    // uses source coordinates. Never expose unrequested pixels from a prior lease.
    private void Flush()
    {
        ObjectDisposedException.ThrowIf(_owner == 0, this);
        long start = Stopwatch.GetTimestamp();
        _pixels ??= GC.AllocateUninitializedArray<byte>(checked(_width * _height * 4));
        _regions.Clear();
        for (int i = 0; i < _tiles.Length; i++)
        {
            if (_tiles[i] != Pending) continue;
            int row = Math.DivRem(i, _tileCols, out int col);
            int count = 1;
            while (col + count < _tileCols && _tiles[i + count] == Pending) count++;
            int j = i;
            do
            {
                _tiles.AsSpan(j, count).Fill(Copying);
                j += _tileCols;
            } while (j < _tiles.Length && !_tiles.AsSpan(j, count).ContainsAnyExcept(Pending));
            _regions.Add(new Box { Left = (uint)(col * Tile), Top = (uint)(row * Tile),
                Right = (uint)Math.Min((col + count) * Tile, _width),
                Bottom = (uint)Math.Min(j / _tileCols * Tile, _height), Back = 1 });
            i += count - 1;
        }
        if (_regions.Count == 0) return;
        var c = _context;
        gst_d3d11_device_lock(_owner);
        try
        {
            var copy = Method<CopyRegion>(c, 46);
            foreach (ref var box in CollectionsMarshal.AsSpan(_regions))
                copy(c, _staging, 0, box.Left, box.Top, 0, _image, 0, ref box);
            Marshal.ThrowExceptionForHR(Method<D3D11ComputeNative.Map>(c, 14)(c, _staging, 0, 1, 0, out var mapped));
            try
            {
                foreach (var box in _regions)
                {
                    int x = (int)box.Left, bytes = (int)(box.Right - box.Left) * 4;
                    for (int row = (int)box.Top; row < box.Bottom; row++)
                        Marshal.Copy(mapped.Data + row * (int)mapped.RowPitch + x * 4, _pixels, (row * _width + x) * 4, bytes);
                    CpuReadbackBytes += bytes * (box.Bottom - box.Top);
                }
                _tiles.AsSpan().Replace(Copying, Available);
            }
            finally { Method<Unmap>(c, 15)(c, _staging, 0); }
        }
        catch
        {
            _tiles.AsSpan().Replace(Copying, Pending);
            throw;
        }
        finally { gst_d3d11_device_unlock(_owner); }
        CpuReadbackMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    // The playback measurement project compiles the surface without pose support.
    partial void DisposeThumbnail();

    public void Dispose()
    {
        DisposeThumbnail();
        _bands?.Dispose();
        _bands = null;
        Release(ref _constants); Release(ref _outputs[0]); Release(ref _flagsReadback);
        Release(ref _flags); Release(ref _staging); Release(ref _view); Release(ref _image); Release(ref _shader);
        if (_owner != 0) { gst_object_unref(_owner); _owner = 0; }
    }

    private const string Shader = """
Texture2D<float4> Source : register(t0);
RWStructuredBuffer<uint> Output : register(u0);
cbuffer Filters : register(b0) {
    float Width, Height, Dx, Dy;
    float Hue, Tolerance, Peak, Chroma;
    float FloorValue, NeutralLimit, RedFloor, RedBlue;
    float GreenBlue, RedGreenMin, RedGreenMax, Pad;
};
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID) {
    uint x = id.x * 8, y = id.y, w = (uint)Width, h = (uint)Height;
    if (x >= w || y >= h) return;
    uint stride = (w + 7) / 8, bits = 0;
    [unroll] for (uint k = 0; k < 8; k++) {
        if (x + k >= w) break;
        float3 rgb = round(Source.Load(int3(x + k, y, 0)).rgb * 255.0f);
        float r = rgb.r, g = rgb.g, b = rgb.b;
        float hi = max(max(r,g),b), lo = min(min(r,g),b), d = hi - lo;
        uint match = (lo >= FloorValue && d < NeutralLimit) ? 2 : 0;
        if (r >= RedFloor && r-b >= RedBlue && g-b >= GreenBlue && r-g >= RedGreenMin && r-g <= RedGreenMax) match |= 4;
        if (hi >= Peak && d >= Chroma && d > 0) {
            float angle = hi == r ? 60*(g-b)/d : hi == g ? 120+60*(b-r)/d : 240+60*(r-g)/d;
            float dist = abs((angle < 0 ? angle + 360 : angle) - Hue);
            dist = min(dist, 360 - dist);
            // Leave exact equality to the plugin's double-precision comparison.
            match |= abs(dist - Tolerance) < 0.001 ? 8 : (dist < Tolerance ? 1 : 0);
        }
        bits |= match << (4*k);
        if (y % (uint)Dy == 0 && (x+k) % (uint)Dx == 0)
            Output[stride*h + (y/(uint)Dy)*((w+(uint)Dx-1)/(uint)Dx) + (x+k)/(uint)Dx] =
                ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }
    Output[id.x + y*stride] = bits;
}
""";
}
