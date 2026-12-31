using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.GStreamerNative;
using static AccessRelayStudio.Vision.D3D12ComputeNative;

namespace AccessRelayStudio.Vision;

/// <summary>
/// Direct D3D12 NV12 compute classifier with on-demand 64×64 tile BGRA conversion
/// and fence-tracked double-buffered readback. Uses zero GStreamer struct offsets.
/// </summary>
internal sealed partial class D3D12ClassifiedSurface : ICapturedFrameSurface, IVisionBandFrame, IDisposable
{
    private const int Tile = 64;
    private const byte Pending = 1, Copying = 2, Available = 3;

    private static readonly Lazy<byte[]> ClassifyBytecode = new(() => D3D11ComputeNative.CompileBytecode(ClassifyNv12Shader));
    private static readonly Lazy<byte[]> TileBytecode = new(() => D3D11ComputeNative.CompileBytecode(TileNv12ToBgraShader));

    private readonly VisionColorRules _rules;
    private readonly int _width, _height, _words, _dx, _dy, _tileCols, _resultLength;
    private readonly int[] _result;
    private readonly byte[] _tiles;
    private readonly List<TileBox> _regions = [];
    private readonly float[] _classifyConstants = new float[16];
    private readonly uint[] _tileConstants = new uint[4];
    private byte[]? _pixels;
    private int _misses;
    private bool _full;

    // Owned D3D12 objects
    private nint _device, _queue, _cmdList, _heap, _rootSig, _classifyPso, _tilePso, _bandPso;
    private nint _nv12, _flags, _tileBgra, _tileReadback, _bandParams, _bandResult, _bandReadback, _fence;
    private readonly nint[] _allocators = new nint[2];
    private readonly nint[] _flagsReadback = new nint[2];
    private readonly ulong[] _pendingFence = new ulong[2];
    private readonly ManualResetEvent _fenceEvent = new(false);
    private ulong _gpuHeapStart, _fenceValue;
    private uint _nv12State = StateCommon;
    private int _ring;

    // Cached vtable delegates
    private readonly CmdListVtable _cl;
    private readonly QueueVtable _q;
    private readonly FenceVtable _f;
    private readonly ResourceVtable _rb0, _rb1, _tileRb, _bandParamVt, _bandRbVt;
    private readonly AllocatorVtable _alloc0, _alloc1;

    partial void DisposeThumbnail();

    public long CpuReadbackBytes { get; private set; }
    public double CpuReadbackMs { get; private set; }
    public double FenceWaitMs { get; private set; }
    public ReadOnlySpan<uint> Mask => MemoryMarshal.Cast<int, uint>(_result.AsSpan(0, _words));

    private readonly record struct TileBox(int Left, int Top, int Right, int Bottom);

    internal static bool IsD3D12Buffer(nint buffer)
    {
        if (buffer == 0) return false;
        nint mem = gst_buffer_peek_memory(buffer, 0);
        return mem != 0 && gst_is_d3d12_memory(mem) != 0;
    }

    internal static bool Supports(nint buffer, int w, int h)
    {
        ICapturedFrameSurface? probe = null;
        try
        {
            ulong hash = Scan(ref probe, buffer, w, h, new(0, 30, 64, 20, 128, 32, 80, 10, 20, 0, 100));
            if (hash == 0) return false;
            var d12 = (D3D12ClassifiedSurface)probe!;
            uint probePx = d12.ReadPixel((h / 4) * w + (w / 4));
            if ((probePx & 0x00FFFFFFu) == 0) return false;
            _ = d12.ReadPixel(w * h - 1);
            Span<VisionBandResult> score = stackalloc VisionBandResult[1];
            _ = d12.TryMeasureBands([new(32, 20, 100, 0, 0, 10)], [.5f],
                new(.4f, 0, 255, 255, 255, 1, true), null, null, score);
            return true;
        }
        catch (Exception e) when (D3D11ClassifiedSurface.Unavailable(e)) { return false; }
        finally { (probe as IDisposable)?.Dispose(); }
    }

    internal static ulong Scan(ref ICapturedFrameSurface? surface, nint buffer, int w, int h, VisionColorRules rules)
    {
        nint mem = gst_buffer_peek_memory(buffer, 0);
        if (mem == 0 || gst_is_d3d12_memory(mem) == 0)
            throw new NotSupportedException("The frame is not a D3D12 memory buffer.");

        nint srcResource = gst_d3d12_memory_get_resource_handle(mem); // borrowed
        if (srcResource == 0) throw new NotSupportedException("Missing ID3D12Resource handle.");

        var resVt = ForResource(srcResource);
        resVt.GetDesc(srcResource, out var desc);
        if (desc.Format != FormatNv12 || desc.Width != (ulong)w || desc.Height != (uint)h ||
            desc.MipLevels != 1 || desc.DepthOrArraySize != 1 || desc.SampleDesc.Count != 1)
            throw new NotSupportedException($"Unsupported D3D12 NV12 resource format={desc.Format} {desc.Width}x{desc.Height}.");

        nint device = 0, srcFence = 0;
        try
        {
            Marshal.ThrowExceptionForHR(resVt.GetDevice(srcResource, in IidDevice, out device));
            var slot = surface as D3D12ClassifiedSurface;
            if (slot is null || slot._device != device || slot._width != w || slot._height != h || slot._rules != rules)
            {
                slot?.Dispose();
                slot = new D3D12ClassifiedSurface(device, w, h, rules);
                surface = slot;
            }
            ulong fenceVal = 0;
            bool hasFence = gst_d3d12_memory_get_fence(mem, out srcFence, out fenceVal) != 0;
            // Lazy-uploaded GstD3D12Memory buffers (e.g. d3d12upload) have no GPU fence; flush staging upload before CopyResource.
            if (!hasFence) _ = gst_d3d12_memory_sync(mem);
            return slot.ClassifyResource(srcResource, hasFence ? srcFence : 0, hasFence ? fenceVal : 0);
        }
        finally
        {
            Release(ref srcFence);
            Release(ref device);
        }
    }

    internal static ulong ScanResource(ref ICapturedFrameSurface? surface, nint srcResource, nint srcFence, ulong fenceVal,
        int w, int h, VisionColorRules rules)
    {
        if (srcResource == 0) throw new NotSupportedException("Missing ID3D12Resource handle.");
        var resVt = ForResource(srcResource);
        resVt.GetDesc(srcResource, out var desc);
        if (desc.Format != FormatNv12 || desc.Width < (ulong)w || desc.Height < (uint)h ||
            desc.MipLevels != 1 || desc.DepthOrArraySize != 1 || desc.SampleDesc.Count != 1)
            throw new NotSupportedException($"Unsupported D3D12 NV12 resource format={desc.Format} {desc.Width}x{desc.Height}.");

        nint device = 0;
        try
        {
            Marshal.ThrowExceptionForHR(resVt.GetDevice(srcResource, in IidDevice, out device));
            var slot = surface as D3D12ClassifiedSurface;
            if (slot is null || slot._device != device || slot._width != w || slot._height != h || slot._rules != rules)
            {
                slot?.Dispose();
                slot = new D3D12ClassifiedSurface(device, w, h, rules);
                surface = slot;
            }
            return slot.ClassifyResource(srcResource, srcFence, fenceVal, desc.Width, desc.Height);
        }
        finally { Release(ref device); }
    }

    internal D3D12ClassifiedSurface(nint device, int w, int h, VisionColorRules rules)
    {
        if (device == 0) throw new ArgumentException("Missing ID3D12Device.", nameof(device));
        if (w <= 0 || h <= 0 || (w & 1) != 0 || (h & 1) != 0)
            throw new NotSupportedException("NV12 requires positive even dimensions.");

        _width = w;
        _height = h;
        _words = checked(((w + 7) / 8) * h);
        _rules = rules;
        _tileCols = (w + Tile - 1) / Tile;
        _tiles = new byte[_tileCols * ((h + Tile - 1) / Tile)];
        _dx = Math.Max(1, w / 64);
        _dy = Math.Max(1, h / 36);
        int fpCount = ((w + _dx - 1) / _dx) * ((h + _dy - 1) / _dy);
        _resultLength = _words + fpCount;
        _result = new int[_resultLength];

        _classifyConstants[0] = w;
        _classifyConstants[1] = h;
        _classifyConstants[2] = _dx;
        _classifyConstants[3] = _dy;
        _classifyConstants[4] = (float)rules.HueDegrees;
        _classifyConstants[5] = (float)rules.ToleranceDegrees;
        _classifyConstants[6] = rules.MinimumPeak;
        _classifyConstants[7] = rules.MinimumChroma;
        _classifyConstants[8] = rules.NeutralFloor;
        _classifyConstants[9] = rules.NeutralChromaLimit;
        _classifyConstants[10] = rules.RedFloor;
        _classifyConstants[11] = rules.RedMinusBlue;
        _classifyConstants[12] = rules.GreenMinusBlue;
        _classifyConstants[13] = rules.RedMinusGreenMin;
        _classifyConstants[14] = rules.RedMinusGreenMax;
        _classifyConstants[15] = 0;

        Marshal.AddRef(device);
        _device = device;
        try
        {
            var devVt = Marshal.ReadIntPtr(device);
            var qDesc = new CommandQueueDesc { Type = CmdDirect };
            Marshal.ThrowExceptionForHR(Slot<CreateCommandQueueFn>(devVt, 8)(device, in qDesc, in IidCommandQueue, out _queue));
            for (int i = 0; i < 2; i++)
                Marshal.ThrowExceptionForHR(Slot<CreateCommandAllocatorFn>(devVt, 9)(device, CmdDirect, in IidCommandAllocator, out _allocators[i]));
            Marshal.ThrowExceptionForHR(Slot<CreateCommandListFn>(devVt, 12)(device, 0, CmdDirect, _allocators[0], 0, in IidGraphicsCommandList, out _cmdList));
            _cl = ForCmdList(_cmdList);
            Marshal.ThrowExceptionForHR(_cl.Close(_cmdList));

            var heapDesc = new DescriptorHeapDesc { Type = DescCbvSrvUav, NumDescriptors = 6, Flags = DescHeapShaderVisible };
            Marshal.ThrowExceptionForHR(Slot<CreateDescriptorHeapFn>(devVt, 14)(device, in heapDesc, in IidDescriptorHeap, out _heap));
            uint inc = Slot<GetDescriptorIncrementFn>(devVt, 15)(device, DescCbvSrvUav);
            var heapVt = Marshal.ReadIntPtr(_heap);
            Slot<GetDescriptorHandleStartFn>(heapVt, 9)(_heap, out ulong cpuStart);
            Slot<GetDescriptorHandleStartFn>(heapVt, 10)(_heap, out _gpuHeapStart);

            // Root signature: param 0 = table (t0..t2 SRV, u0..u2 UAV), param 1 = 16 32-bit constants (b0)
            DescriptorRange[] ranges =
            [
                new() { RangeType = RangeSrv, NumDescriptors = 3, BaseShaderRegister = 0, OffsetInDescriptorsFromTableStart = 0 },
                new() { RangeType = RangeUav, NumDescriptors = 3, BaseShaderRegister = 0, OffsetInDescriptorsFromTableStart = 3 },
            ];
            var rangePin = GCHandle.Alloc(ranges, GCHandleType.Pinned);
            try
            {
                RootParameter[] rootParams =
                [
                    new() { ParameterType = RootParamDescriptorTable, DescriptorTable = new() { NumDescriptorRanges = 2, DescriptorRanges = rangePin.AddrOfPinnedObject() } },
                    new() { ParameterType = RootParam32BitConstants, Constants = new() { ShaderRegister = 0, Num32BitValues = 16 } },
                ];
                var paramPin = GCHandle.Alloc(rootParams, GCHandleType.Pinned);
                try
                {
                    var rsDesc = new RootSignatureDesc { NumParameters = 2, Parameters = paramPin.AddrOfPinnedObject() };
                    _rootSig = CreateRootSignature(device, in rsDesc);
                }
                finally { paramPin.Free(); }
            }
            finally { rangePin.Free(); }

            _classifyPso = CreateComputePso(device, _rootSig, ClassifyBytecode.Value);
            _tilePso = CreateComputePso(device, _rootSig, TileBytecode.Value);

            _nv12 = CreateTexture2DResource(device, (uint)w, (uint)h, FormatNv12, StateCommon);
            ulong flagBytes = (ulong)_resultLength * 4;
            _flags = CreateBufferResource(device, flagBytes, HeapDefault, StateCommon, FlagAllowUnorderedAccess);
            _flagsReadback[0] = CreateBufferResource(device, flagBytes, HeapReadback, StateCopyDest);
            _flagsReadback[1] = CreateBufferResource(device, flagBytes, HeapReadback, StateCopyDest);
            ulong maxTileBytes = Math.Max(checked((ulong)w * (ulong)h * 4), 1024UL * 1024UL * 4UL);
            _tileBgra = CreateBufferResource(device, maxTileBytes, HeapDefault, StateCommon, FlagAllowUnorderedAccess);
            _tileReadback = CreateBufferResource(device, maxTileBytes, HeapReadback, StateCopyDest);
            const uint bandCapacity = 4096;
            const uint bandParamCount = 84 + 6 * bandCapacity;
            _bandParams = CreateBufferResource(device, (ulong)bandParamCount * 4UL, HeapUpload, StateGenericRead);
            _bandResult = CreateBufferResource(device, (ulong)bandCapacity * 16UL, HeapDefault, StateCommon, FlagAllowUnorderedAccess);
            _bandReadback = CreateBufferResource(device, (ulong)bandCapacity * 16UL, HeapReadback, StateCopyDest);

            var createSrv = Slot<CreateSrvFn>(devVt, 18);
            var createUav = Slot<CreateUavFn>(devVt, 19);

            // t0: Y plane (R8_UNORM, plane 0)
            var ySrv = new SrvDesc { Format = FormatR8Unorm, ViewDimension = SrvDimTexture2D, Shader4ComponentMapping = DefaultShader4ComponentMapping, Texture2D = new() { MipLevels = 1, PlaneSlice = 0 } };
            createSrv(device, _nv12, in ySrv, cpuStart);

            // t1: UV plane (R8G8_UNORM, plane 1)
            var uvSrv = new SrvDesc { Format = FormatR8G8Unorm, ViewDimension = SrvDimTexture2D, Shader4ComponentMapping = DefaultShader4ComponentMapping, Texture2D = new() { MipLevels = 1, PlaneSlice = 1 } };
            createSrv(device, _nv12, in uvSrv, cpuStart + inc);

            // t2: band parameters structured buffer SRV
            var bandParamSrv = new SrvDesc { Format = FormatUnknown, ViewDimension = SrvDimBuffer, Shader4ComponentMapping = DefaultShader4ComponentMapping, Buffer = new() { NumElements = bandParamCount, StructureByteStride = 4 } };
            createSrv(device, _bandParams, in bandParamSrv, cpuStart + 2UL * inc);

            // u0: classification mask + fingerprint UAV
            var flagsUav = new UavDesc { Format = FormatUnknown, ViewDimension = UavDimBuffer, Buffer = new() { NumElements = (uint)_resultLength, StructureByteStride = 4 } };
            createUav(device, _flags, 0, in flagsUav, cpuStart + 3UL * inc);

            // u1: on-demand tile / pose thumbnail BGRA UAV
            var tileUav = new UavDesc { Format = FormatUnknown, ViewDimension = UavDimBuffer, Buffer = new() { NumElements = (uint)(maxTileBytes / 4), StructureByteStride = 4 } };
            createUav(device, _tileBgra, 0, in tileUav, cpuStart + 4UL * inc);

            // u2: band results UAV
            var bandOutUav = new UavDesc { Format = FormatUnknown, ViewDimension = UavDimBuffer, Buffer = new() { NumElements = bandCapacity, StructureByteStride = 16 } };
            createUav(device, _bandResult, 0, in bandOutUav, cpuStart + 5UL * inc);

            Marshal.ThrowExceptionForHR(Slot<CreateFenceFn>(devVt, 36)(device, 0, 0, in IidFence, out _fence));
            _q = ForQueue(_queue);
            _f = ForFence(_fence);
            _rb0 = ForResource(_flagsReadback[0]);
            _rb1 = ForResource(_flagsReadback[1]);
            _tileRb = ForResource(_tileReadback);
            _bandParamVt = ForResource(_bandParams);
            _bandRbVt = ForResource(_bandReadback);
            _alloc0 = ForAllocator(_allocators[0]);
            _alloc1 = ForAllocator(_allocators[1]);
        }
        catch { Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D12Box { public uint Left, Top, Front, Right, Bottom, Back; }

    internal ulong ClassifyResource(nint srcResource, nint srcFence, ulong srcFenceVal) =>
        ClassifyResource(srcResource, srcFence, srcFenceVal, (ulong)_width, (uint)_height);

    internal unsafe ulong ClassifyResource(nint srcResource, nint srcFence, ulong srcFenceVal, ulong srcWidth, uint srcHeight)
    {
        ObjectDisposedException.ThrowIf(_device == 0, this);
        if (srcResource == 0) throw new InvalidDataException("Missing D3D12 NV12 resource.");
        _full = false;
        _misses = 0;
        Array.Clear(_tiles);
        CpuReadbackBytes = 0;
        CpuReadbackMs = 0;
        FenceWaitMs = 0;

        int slot = _ring;
        _ring = (slot + 1) & 1;

        // Ensure the allocator/readback slot we are about to reuse is complete.
        WaitForFence(_pendingFence[slot], "classification slot");

        var alloc = _allocators[slot];
        var allocVt = slot == 0 ? _alloc0 : _alloc1;
        var rb = _flagsReadback[slot];
        var rbVt = slot == 0 ? _rb0 : _rb1;

        Marshal.ThrowExceptionForHR(allocVt.Reset(alloc));
        Marshal.ThrowExceptionForHR(_cl.Reset(_cmdList, alloc, _classifyPso));

        if (_nv12State != StateCopyDest)
        {
            var b = Transition(_nv12, _nv12State, StateCopyDest);
            _cl.ResourceBarrier(_cmdList, 1, in b);
            _nv12State = StateCopyDest;
        }
        if (srcWidth == (ulong)_width && srcHeight == (uint)_height)
        {
            _cl.CopyResource(_cmdList, _nv12, srcResource);
        }
        else
        {
            // Coded D3D12VideoDecoder DPB textures can be padded (e.g. 320x192 for 320x180).
            var dstY = new TextureCopyLocation { Resource = _nv12, Type = 0, SubresourceIndex = 0 };
            var srcY = new TextureCopyLocation { Resource = srcResource, Type = 0, SubresourceIndex = 0 };
            var boxY = new D3D12Box { Left = 0, Top = 0, Front = 0, Right = (uint)_width, Bottom = (uint)_height, Back = 1 };
            _cl.CopyTextureRegion(_cmdList, in dstY, 0, 0, 0, in srcY, (nint)(&boxY));

            var dstUv = new TextureCopyLocation { Resource = _nv12, Type = 0, SubresourceIndex = 1 };
            var srcUv = new TextureCopyLocation { Resource = srcResource, Type = 0, SubresourceIndex = 1 };
            var boxUv = new D3D12Box { Left = 0, Top = 0, Front = 0, Right = (uint)(_width / 2), Bottom = (uint)(_height / 2), Back = 1 };
            _cl.CopyTextureRegion(_cmdList, in dstUv, 0, 0, 0, in srcUv, (nint)(&boxUv));
        }

        var toSrv = Transition(_nv12, StateCopyDest, StateNonPixelShaderResource);
        _cl.ResourceBarrier(_cmdList, 1, in toSrv);
        _nv12State = StateNonPixelShaderResource;

        _cl.SetComputeRootSignature(_cmdList, _rootSig);
        _cl.SetDescriptorHeaps(_cmdList, 1, [_heap]);
        _cl.SetComputeRootDescriptorTable(_cmdList, 0, _gpuHeapStart);
        var cPin = GCHandle.Alloc(_classifyConstants, GCHandleType.Pinned);
        try { _cl.SetComputeRoot32BitConstants(_cmdList, 1, 16, cPin.AddrOfPinnedObject(), 0); }
        finally { cPin.Free(); }
        _cl.Dispatch(_cmdList, (uint)(_width + 63) / 64, (uint)(_height + 7) / 8, 1);

        ulong flagBytes = (ulong)_resultLength * 4;
        var toCopy = Transition(_flags, StateUnorderedAccess, StateCopySource);
        _cl.ResourceBarrier(_cmdList, 1, in toCopy);
        _cl.CopyBufferRegion(_cmdList, rb, 0, _flags, 0, flagBytes);
        var toUav = Transition(_flags, StateCopySource, StateUnorderedAccess);
        _cl.ResourceBarrier(_cmdList, 1, in toUav);

        Marshal.ThrowExceptionForHR(_cl.Close(_cmdList));

        if (srcFence != 0 && srcFenceVal > 0)
            Marshal.ThrowExceptionForHR(_q.Wait(_queue, srcFence, srcFenceVal));
        _q.ExecuteCommandLists(_queue, 1, [_cmdList]);
        ulong signalVal = ++_fenceValue;
        Marshal.ThrowExceptionForHR(_q.Signal(_queue, _fence, signalVal));
        _pendingFence[slot] = signalVal;

        long waitStart = Stopwatch.GetTimestamp();
        WaitForFence(signalVal, "classification");
        FenceWaitMs = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;

        long mapStart = Stopwatch.GetTimestamp();
        Marshal.ThrowExceptionForHR(rbVt.Map(rb, 0, 0, out nint mapped));
        try { Marshal.Copy(mapped, _result, 0, _resultLength); }
        finally { rbVt.Unmap(rb, 0, 0); }
        CpuReadbackMs = Stopwatch.GetElapsedTime(mapStart).TotalMilliseconds;

        ulong hash = 14695981039346656037;
        for (int i = _words; i < _resultLength; i++)
            hash = unchecked((hash ^ (uint)_result[i]) * 1099511628211);
        return hash;
    }

    private void WaitForFence(ulong value, [System.Runtime.CompilerServices.CallerMemberName] string operation = "")
    {
        if (value == 0 || _f.GetCompletedValue(_fence) >= value) return;
        int ticket = VisionFenceHistory.Process.Begin(operation, Stopwatch.GetTimestamp(), OutputThreadSample.GetCurrentThreadId());
        try
        {
            _fenceEvent.Reset();
            Marshal.ThrowExceptionForHR(_f.SetEventOnCompletion(_fence, value, _fenceEvent.SafeWaitHandle.DangerousGetHandle()));
            _fenceEvent.WaitOne();
        }
        finally { VisionFenceHistory.Process.End(ticket, Stopwatch.GetTimestamp()); }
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

    private void Flush()
    {
        ObjectDisposedException.ThrowIf(_device == 0, this);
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
            _regions.Add(new(col * Tile, row * Tile, Math.Min((col + count) * Tile, _width), Math.Min(j / _tileCols * Tile, _height)));
            i += count - 1;
        }
        if (_regions.Count == 0) return;

        // Ensure the GPU finishes previous work on allocator 0 and _nv12 is in SRV state.
        WaitForFence(_fenceValue, "readback slot");
        try
        {
            foreach (var box in _regions)
            {
                int bw = box.Right - box.Left, bh = box.Bottom - box.Top;
                ulong bytes = checked((ulong)bw * (ulong)bh * 4);
                _tileConstants[0] = (uint)box.Left;
                _tileConstants[1] = (uint)box.Top;
                _tileConstants[2] = (uint)bw;
                _tileConstants[3] = (uint)bh;

                Marshal.ThrowExceptionForHR(_alloc0.Reset(_allocators[0]));
                Marshal.ThrowExceptionForHR(_cl.Reset(_cmdList, _allocators[0], _tilePso));
                _cl.SetComputeRootSignature(_cmdList, _rootSig);
                _cl.SetDescriptorHeaps(_cmdList, 1, [_heap]);
                _cl.SetComputeRootDescriptorTable(_cmdList, 0, _gpuHeapStart);
                var cPin = GCHandle.Alloc(_tileConstants, GCHandleType.Pinned);
                try { _cl.SetComputeRoot32BitConstants(_cmdList, 1, 4, cPin.AddrOfPinnedObject(), 0); }
                finally { cPin.Free(); }
                _cl.Dispatch(_cmdList, (uint)(bw + 7) / 8, (uint)(bh + 7) / 8, 1);

                var toCopy = Transition(_tileBgra, StateUnorderedAccess, StateCopySource);
                _cl.ResourceBarrier(_cmdList, 1, in toCopy);
                _cl.CopyBufferRegion(_cmdList, _tileReadback, 0, _tileBgra, 0, bytes);
                var toUav = Transition(_tileBgra, StateCopySource, StateUnorderedAccess);
                _cl.ResourceBarrier(_cmdList, 1, in toUav);
                Marshal.ThrowExceptionForHR(_cl.Close(_cmdList));

                _q.ExecuteCommandLists(_queue, 1, [_cmdList]);
                ulong signalVal = ++_fenceValue;
                Marshal.ThrowExceptionForHR(_q.Signal(_queue, _fence, signalVal));
                _pendingFence[0] = signalVal;
                WaitForFence(signalVal, "readback");

                Marshal.ThrowExceptionForHR(_tileRb.Map(_tileReadback, 0, 0, out nint mapped));
                try
                {
                    int rowBytes = bw * 4;
                    for (int r = 0; r < bh; r++)
                        Marshal.Copy(mapped + r * rowBytes, _pixels, ((box.Top + r) * _width + box.Left) * 4, rowBytes);
                    CpuReadbackBytes += (long)bytes;
                }
                finally { _tileRb.Unmap(_tileReadback, 0, 0); }
            }
            _tiles.AsSpan().Replace(Copying, Available);
        }
        catch
        {
            _tiles.AsSpan().Replace(Copying, Pending);
            throw;
        }
        CpuReadbackMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    public void Dispose()
    {
        if (_fence != 0 && _fenceValue > 0)
        {
            try { WaitForFence(_fenceValue); }
            catch (Exception) { }
        }
        _fenceEvent.Dispose();
        DisposeThumbnail();
        Release(ref _bandReadback);
        Release(ref _bandResult);
        Release(ref _bandParams);
        Release(ref _bandPso);
        Release(ref _tileReadback);
        Release(ref _tileBgra);
        Release(ref _flagsReadback[1]);
        Release(ref _flagsReadback[0]);
        Release(ref _flags);
        Release(ref _nv12);
        Release(ref _tilePso);
        Release(ref _classifyPso);
        Release(ref _rootSig);
        Release(ref _heap);
        Release(ref _cmdList);
        Release(ref _allocators[1]);
        Release(ref _allocators[0]);
        Release(ref _fence);
        Release(ref _queue);
        Release(ref _device);
    }

    // Standard ITU-R BT.709 limited-range NV12 -> 8-bit RGB matching Xbox & d3d12convert.
    private const string Bt709Helper = """
float3 Nv12ToRgb(Texture2D<float> yPlane, Texture2D<float2> uvPlane, uint x, uint y) {
    float yVal = yPlane.Load(int3(x, y, 0)) * 255.0f - 16.0f;
    float2 uv = uvPlane.Load(int3(x >> 1, y >> 1, 0)) * 255.0f - 128.0f;
    float luma = 1.16438356f * yVal;
    float r = clamp(round(luma + 1.79274107f * uv.y), 0.0f, 255.0f);
    float g = clamp(round(luma - 0.21324861f * uv.x - 0.53290933f * uv.y), 0.0f, 255.0f);
    float b = clamp(round(luma + 2.11240179f * uv.x), 0.0f, 255.0f);
    return float3(r, g, b);
}
""";

    private const string ClassifyNv12Shader = """
Texture2D<float> YPlane : register(t0);
Texture2D<float2> UvPlane : register(t1);
RWStructuredBuffer<uint> Output : register(u0);
cbuffer Filters : register(b0) {
    float Width, Height, Dx, Dy;
    float Hue, Tolerance, Peak, Chroma;
    float FloorValue, NeutralLimit, RedFloor, RedBlue;
    float GreenBlue, RedGreenMin, RedGreenMax, Pad;
};
""" + Bt709Helper + """
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID) {
    uint x = id.x * 8, y = id.y, w = (uint)Width, h = (uint)Height;
    if (x >= w || y >= h) return;
    uint stride = (w + 7) / 8, bits = 0;
    [unroll] for (uint k = 0; k < 8; k++) {
        if (x + k >= w) break;
        float3 rgb = Nv12ToRgb(YPlane, UvPlane, x + k, y);
        float r = rgb.r, g = rgb.g, b = rgb.b;
        float hi = max(max(r,g),b), lo = min(min(r,g),b), d = hi - lo;
        uint match = (lo >= FloorValue && d < NeutralLimit) ? 2 : 0;
        if (r >= RedFloor && r-b >= RedBlue && g-b >= GreenBlue && r-g >= RedGreenMin && r-g <= RedGreenMax) match |= 4;
        if (hi >= Peak && d >= Chroma && d > 0) {
            float angle = hi == r ? 60*(g-b)/d : hi == g ? 120+60*(b-r)/d : 240+60*(r-g)/d;
            float dist = abs((angle < 0 ? angle + 360 : angle) - Hue);
            dist = min(dist, 360 - dist);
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

    private const string TileNv12ToBgraShader = """
Texture2D<float> YPlane : register(t0);
Texture2D<float2> UvPlane : register(t1);
RWStructuredBuffer<uint> TileOut : register(u1);
cbuffer TileArgs : register(b0) {
    uint BoxLeft, BoxTop, BoxWidth, BoxHeight;
};
""" + Bt709Helper + """
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID) {
    if (id.x >= BoxWidth || id.y >= BoxHeight) return;
    float3 rgb = Nv12ToRgb(YPlane, UvPlane, BoxLeft + id.x, BoxTop + id.y);
    uint r = (uint)rgb.r, g = (uint)rgb.g, b = (uint)rgb.b;
    TileOut[id.y * BoxWidth + id.x] = b | (g << 8) | (r << 16) | 0xff000000u;
}
""";
}
