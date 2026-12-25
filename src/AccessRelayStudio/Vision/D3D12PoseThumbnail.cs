using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using static AccessRelayStudio.Vision.D3D12ComputeNative;

namespace AccessRelayStudio.Vision;

internal sealed partial class D3D12ClassifiedSurface
{
    private nint _thumbPso;
    private readonly float[] _thumbConstants = new float[8];

    private static readonly Lazy<byte[]> ThumbnailBytecode = new(() => D3D11ComputeNative.CompileBytecode(ThumbnailShader));

    partial void DisposeThumbnail() => Release(ref _thumbPso);

    internal static void WarmThumbnail() => _ = ThumbnailBytecode.Value;

    internal void CopyThumbnail(VisionCrop crop, int width, int height, byte[] target)
    {
        if (width is < 1 or > VisionPoseWorker.MaxPatchSide || height is < 1 or > VisionPoseWorker.MaxPatchSide ||
            target.Length < width * height * 4) throw new ArgumentException("Invalid thumbnail size.");
        ObjectDisposedException.ThrowIf(_device == 0, this);
        long start = Stopwatch.GetTimestamp();
        if (_thumbPso == 0)
            _thumbPso = CreateComputePso(_device, _rootSig, ThumbnailBytecode.Value);

        _thumbConstants[0] = (float)(crop.Left * _width);
        _thumbConstants[1] = (float)(crop.Top * _height);
        _thumbConstants[2] = (float)(crop.Width * _width / width);
        _thumbConstants[3] = (float)(crop.Height * _height / height);
        _thumbConstants[4] = width;
        _thumbConstants[5] = height;
        _thumbConstants[6] = _width;
        _thumbConstants[7] = _height;

        WaitForFence(_fenceValue);
        Marshal.ThrowExceptionForHR(_alloc0.Reset(_allocators[0]));
        Marshal.ThrowExceptionForHR(_cl.Reset(_cmdList, _allocators[0], _thumbPso));
        _cl.SetComputeRootSignature(_cmdList, _rootSig);
        _cl.SetDescriptorHeaps(_cmdList, 1, [_heap]);
        _cl.SetComputeRootDescriptorTable(_cmdList, 0, _gpuHeapStart);
        var cPin = GCHandle.Alloc(_thumbConstants, GCHandleType.Pinned);
        try { _cl.SetComputeRoot32BitConstants(_cmdList, 1, 8, cPin.AddrOfPinnedObject(), 0); }
        finally { cPin.Free(); }
        _cl.Dispatch(_cmdList, (uint)(width + 7) / 8, (uint)(height + 7) / 8, 1);

        ulong bytes = checked((ulong)width * (ulong)height * 4UL);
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
        WaitForFence(signalVal);

        Marshal.ThrowExceptionForHR(_tileRb.Map(_tileReadback, 0, 0, out nint mapped));
        try { Marshal.Copy(mapped, target, 0, checked(width * height * 4)); }
        finally { _tileRb.Unmap(_tileReadback, 0, 0); }

        CpuReadbackBytes += (long)bytes;
        CpuReadbackMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private const string ThumbnailShader = """
Texture2D<float> YPlane : register(t0);
Texture2D<float2> UvPlane : register(t1);
RWStructuredBuffer<uint> TileOut : register(u1);
cbuffer ThumbArgs : register(b0) {
    float Left, Top, StepX, StepY, OutW, OutH, SrcW, SrcH;
};
""" + Bt709Helper + """
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID) {
    if (id.x >= (uint)OutW || id.y >= (uint)OutH) return;
    uint2 coord = (uint2)(float2(Left, Top) + (id.xy + 0.5f) * float2(StepX, StepY));
    coord = min(coord, uint2((uint)SrcW, (uint)SrcH) - 1);
    float3 rgb = Nv12ToRgb(YPlane, UvPlane, coord.x, coord.y);
    uint r = (uint)rgb.r, g = (uint)rgb.g, b = (uint)rgb.b;
    TileOut[id.y * (uint)OutW + id.x] = b | (g << 8) | (r << 16) | 0xff000000u;
}
""";
}
