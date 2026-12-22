using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.GStreamerNative;
using static AccessRelayStudio.Vision.D3D11ComputeNative;

namespace AccessRelayStudio.Vision;

internal sealed partial class D3D11ClassifiedSurface
{
    private ThumbnailPass? _thumbnail;

    partial void DisposeThumbnail()
    {
        _thumbnail?.Dispose();
        _thumbnail = null;
    }

    private static readonly Lazy<byte[]> ThumbnailShader = new(() => CompileBytecode("""
Texture2D<float4> Tex : register(t0);
StructuredBuffer<float> P : register(t1);
RWStructuredBuffer<uint> Image : register(u0);
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID) {
    if (id.x >= (uint)P[4] || id.y >= (uint)P[5]) return;
    uint2 coord = (uint2)(float2(P[0],P[1]) + (id.xy + .5) * float2(P[2],P[3]));
    coord = min(coord, uint2(P[6], P[7]) - 1);
    uint3 bgr = (uint3)round(Tex.Load(int3(coord,0)).bgr * 255);
    Image[id.y * (uint)P[4] + id.x] = bgr.x | (bgr.y << 8) | (bgr.z << 16) | 0xff000000u;
}
"""));

    // Compile outside the first press. Pose is optional and cannot disable the
    // existing full-frame mask and detail path on unsupported devices.
    internal static void WarmThumbnail() => _ = ThumbnailShader.Value;

    // One GPU pass serves the 416px body input and the larger hand patch.
    internal void CopyThumbnail(VisionCrop crop, int width, int height, byte[] target)
    {
        if (width is < 1 or > VisionPoseWorker.MaxPatchSide || height is < 1 or > VisionPoseWorker.MaxPatchSide ||
            target.Length < width * height * 4) throw new ArgumentException("Invalid thumbnail size.");
        long start = Stopwatch.GetTimestamp();
        _thumbnail ??= new(gst_d3d11_device_get_device_handle(_owner), _view);
        _thumbnail.Copy(this, crop, width, height, target);
        CpuReadbackBytes += width * height * 4;
        CpuReadbackMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private sealed class ThumbnailPass : IDisposable
    {
        private const uint Capacity = VisionPoseWorker.MaxPatchSide * VisionPoseWorker.MaxPatchSide;
        private readonly float[] _parameters = GC.AllocateArray<float>(8, pinned: true);
        private readonly nint[] _inputs = new nint[2], _outputs = new nint[1], _empty = new nint[2];
        private nint _shader, _data, _result, _readback;

        internal ThumbnailPass(nint device, nint view)
        {
            try
            {
                _shader = CreateShader(device, ThumbnailShader.Value);
                _data = Buffer(device, 32, 8, 4);
                _inputs[0] = view;
                _inputs[1] = BufferView(device, _data, 8, false);
                _result = Buffer(device, Capacity * 4, 128, 4);
                _outputs[0] = BufferView(device, _result, Capacity, true);
                _readback = Buffer(device, Capacity * 4, 0, staging: true);
            }
            catch { Dispose(); throw; }
        }

        internal void Copy(D3D11ClassifiedSurface frame, VisionCrop crop, int w, int h, byte[] target)
        {
            _parameters[0] = (float)(crop.Left * frame._width);
            _parameters[1] = (float)(crop.Top * frame._height);
            _parameters[2] = (float)(crop.Width * frame._width / w);
            _parameters[3] = (float)(crop.Height * frame._height / h);
            _parameters[4] = w; _parameters[5] = h;
            _parameters[6] = frame._width; _parameters[7] = frame._height;
            nint c = frame._context;
            gst_d3d11_device_lock(frame._owner);
            try
            {
                Method<Update>(c, 48)(c, _data, 0, 0, Marshal.UnsafeAddrOfPinnedArrayElement(_parameters, 0), 0, 0);
                Method<SetResources>(c, 67)(c, 0, 2, _inputs);
                Method<SetUavs>(c, 68)(c, 0, 1, _outputs, 0);
                Method<SetShader>(c, 69)(c, _shader, 0, 0);
                try { Method<Dispatch>(c, 41)(c, (uint)(w + 7) / 8, (uint)(h + 7) / 8, 1); }
                finally
                {
                    Method<SetResources>(c, 67)(c, 0, 2, _empty);
                    Method<SetUavs>(c, 68)(c, 0, 1, _empty, 0);
                    Method<SetShader>(c, 69)(c, 0, 0, 0);
                }
                Box area = new() { Right = (uint)(w * h * 4), Bottom = 1, Back = 1 };
                Method<CopyRegion>(c, 46)(c, _readback, 0, 0, 0, 0, _result, 0, ref area);
                Marshal.ThrowExceptionForHR(Method<D3D11ComputeNative.Map>(c, 14)(c, _readback, 0, 1, 0, out var map));
                try { Marshal.Copy(map.Data, target, 0, w * h * 4); }
                finally { Method<Unmap>(c, 15)(c, _readback, 0); }
            }
            finally { gst_d3d11_device_unlock(frame._owner); }
        }

        public void Dispose()
        {
            Release(ref _inputs[1]); Release(ref _outputs[0]); Release(ref _shader);
            Release(ref _data); Release(ref _result); Release(ref _readback);
        }
    }
}
