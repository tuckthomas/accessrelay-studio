using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.GStreamerNative;
using static AccessRelayStudio.Vision.D3D11ComputeNative;

namespace AccessRelayStudio.Vision;

internal sealed partial class D3D11ClassifiedSurface
{
    private BandPass? _bands;
    private bool _bandsUnavailable;
    private static readonly Lazy<byte[]> BandBytecode = new(() => CompileBytecode(BandShader));

    public bool TryMeasureBands(ReadOnlySpan<VisionBand> bands, ReadOnlySpan<float> positions,
        VisionBandFilter filter, VisionBandContrast? contrast, VisionBandFill? fill, Span<VisionBandResult> results)
    {
        if (_bandsUnavailable || _owner == 0 || bands.Length > BandPass.Capacity || results.Length < bands.Length ||
            positions.Length is < 1 or > 32 || filter.RequiredRows < 1 || filter.RequiredRows > positions.Length)
            return false;
        if (bands.IsEmpty) return true;
        try
        {
            _bands ??= new(gst_d3d11_device_get_device_handle(_owner), _view);
            return _bands.Measure(this, bands, positions, filter, contrast, fill, results);
        }
        catch (Exception e) when (Unavailable(e))
        {
            _bandsUnavailable = true;
            Trace.TraceWarning("GPU band scoring unavailable. Using pixel refinement: {0}", e.GetType().Name);
            _bands?.Dispose();
            _bands = null;
            return false;
        }
    }

    public bool TryMeasureBandEdges(ReadOnlySpan<VisionBand> bands, float wallRadius, float outsideRadius,
        float minLumaDiff, float minChromaDiff, VisionBandFill? fill, Span<VisionBandResult> results)
    {
        if (_bandsUnavailable || _owner == 0 || bands.Length > BandPass.Capacity || results.Length < bands.Length ||
            !float.IsFinite(wallRadius) || wallRadius < 0 || !float.IsFinite(outsideRadius) || outsideRadius < 0 ||
            !float.IsFinite(minLumaDiff) || minLumaDiff < 0 || !float.IsFinite(minChromaDiff) || minChromaDiff < 0)
            return false;
        if (bands.IsEmpty) return true;
        try
        {
            _bands ??= new(gst_d3d11_device_get_device_handle(_owner), _view);
            return _bands.MeasureEdges(this, bands, wallRadius, outsideRadius, minLumaDiff, minChromaDiff, fill, results);
        }
        catch (Exception e) when (Unavailable(e))
        {
            _bandsUnavailable = true;
            Trace.TraceWarning("GPU band edge scoring unavailable. Using pixel refinement: {0}", e.GetType().Name);
            _bands?.Dispose();
            _bands = null;
            return false;
        }
    }

    private sealed class BandPass : IDisposable
    {
        internal const int Capacity = 4096;
        private const int Header = 84;
        private readonly float[] _parameters = GC.AllocateArray<float>(Header + 6 * Capacity, pinned: true);
        private readonly int[] _scores = new int[4 * Capacity];
        private readonly nint[] _inputs = new nint[2], _outputs = new nint[1], _empty = new nint[2];
        private nint _shader, _data, _result, _readback;

        internal BandPass(nint device, nint imageView)
        {
            try
            {
                _shader = CreateShader(device, BandBytecode.Value);
                _data = Buffer(device, (uint)_parameters.Length * 4, 8, 4);
                _inputs[0] = imageView;
                _inputs[1] = BufferView(device, _data, (uint)_parameters.Length, false);
                _result = Buffer(device, Capacity * 16, 128, 16);
                _outputs[0] = BufferView(device, _result, Capacity, true);
                _readback = Buffer(device, Capacity * 16, 0, staging: true);
            }
            catch { Dispose(); throw; }
        }

        internal bool Measure(D3D11ClassifiedSurface frame, ReadOnlySpan<VisionBand> bands, ReadOnlySpan<float> positions,
            VisionBandFilter edge, VisionBandContrast? contrast, VisionBandFill? fill, Span<VisionBandResult> results)
        {
            var contrastRule = contrast.GetValueOrDefault();
            var bright = fill.GetValueOrDefault();
            ReadOnlySpan<float> args = [
                frame._width, frame._height, positions.Length, edge.RequiredRows,
                edge.Radius, edge.MinLuma, edge.MaxLuma, edge.MaxDifference,
                edge.MaxChroma, edge.IncludeCenter ? 1 : 0, contrast.HasValue ? 1 : 0, fill.HasValue ? 1 : 0,
                contrastRule.Rim, contrastRule.Outside, contrastRule.NeutralChroma, contrastRule.NeutralFloor,
                contrastRule.ChromaScale, contrastRule.CenterRange, contrastRule.RimRange, contrastRule.NeutralWeight,
                contrastRule.CenterWeight, contrastRule.RimWeight, bright.Start, bright.Stop,
                bright.Inner, bright.Outer, bright.MinLuma, bright.MaxChroma,
                bright.MinimumLit, bright.EndAfter, bright.EndBefore];
            args.CopyTo(_parameters);
            positions.CopyTo(_parameters.AsSpan(32));
            var border = edge.Border.GetValueOrDefault();
            ReadOnlySpan<float> edgeArgs = [
                edge.Border.HasValue ? 1 : 0, border.Near, border.Far, border.MinDifference, border.MinChroma,
                border.RimStart, border.RimStep, border.PeakSamples, border.TotalSamples, border.MaxPeakChroma,
                border.Rise, border.Fall];
            edgeArgs.CopyTo(_parameters.AsSpan(64));
            _parameters[76] = 0;
            return DispatchBands(frame, bands, results);
        }

        internal bool MeasureEdges(D3D11ClassifiedSurface frame, ReadOnlySpan<VisionBand> bands,
            float wallRadius, float outsideRadius, float minLumaDiff, float minChromaDiff,
            VisionBandFill? fill, Span<VisionBandResult> results)
        {
            var bright = fill.GetValueOrDefault();
            ReadOnlySpan<float> args = [
                frame._width, frame._height, 0, 0,
                0, 0, 0, 0,
                0, 0, 0, fill.HasValue ? 1 : 0,
                0, 0, 0, 0,
                0, 0, 0, 0,
                0, 0, bright.Start, bright.Stop,
                bright.Inner, bright.Outer, bright.MinLuma, bright.MaxChroma,
                bright.MinimumLit, bright.EndAfter, bright.EndBefore];
            args.CopyTo(_parameters);
            _parameters[76] = 1;
            _parameters[77] = wallRadius;
            _parameters[78] = outsideRadius;
            _parameters[79] = minLumaDiff;
            _parameters[80] = minChromaDiff;
            return DispatchBands(frame, bands, results);
        }

        private bool DispatchBands(D3D11ClassifiedSurface frame, ReadOnlySpan<VisionBand> bands, Span<VisionBandResult> results)
        {
            int at = Header;
            foreach (var band in bands)
            {
                if (!(band.Length >= 1 && band.Length <= 4096 && band.Width >= 0 && band.Width <= 4096 &&
                    Math.Abs(band.X) <= 8192 && Math.Abs(band.Y) <= 8192 &&
                    Math.Abs(band.Bow) <= 4096 && Math.Abs(band.End) <= 4096)) return false;
                _parameters[at++] = (float)band.X;
                _parameters[at++] = (float)band.Y;
                _parameters[at++] = (float)band.Length;
                _parameters[at++] = (float)band.Bow;
                _parameters[at++] = (float)band.End;
                _parameters[at++] = (float)band.Width;
            }

            nint c = frame._context;
            gst_d3d11_device_lock(frame._owner);
            try
            {
                Box upload = new() { Right = (uint)at * 4, Bottom = 1, Back = 1 };
                Method<UpdateRegion>(c, 48)(c, _data, 0, ref upload, Marshal.UnsafeAddrOfPinnedArrayElement(_parameters, 0), 0, 0);
                Method<SetResources>(c, 67)(c, 0, 2, _inputs);
                Method<SetUavs>(c, 68)(c, 0, 1, _outputs, 0);
                Method<SetShader>(c, 69)(c, _shader, 0, 0);
                try { Method<Dispatch>(c, 41)(c, (uint)bands.Length, 1, 1); }
                finally
                {
                    Method<SetResources>(c, 67)(c, 0, 2, _empty);
                    Method<SetUavs>(c, 68)(c, 0, 1, _empty, 0);
                    Method<SetShader>(c, 69)(c, 0, 0, 0);
                }
                Box region = new() { Right = (uint)bands.Length * 16, Bottom = 1, Back = 1 };
                Method<CopyRegion>(c, 46)(c, _readback, 0, 0, 0, 0, _result, 0, ref region);
                Marshal.ThrowExceptionForHR(Method<D3D11ComputeNative.Map>(c, 14)(c, _readback, 0, 1, 0, out var map));
                try { Marshal.Copy(map.Data, _scores, 0, bands.Length * 4); }
                finally { Method<Unmap>(c, 15)(c, _readback, 0); }
            }
            finally { gst_d3d11_device_unlock(frame._owner); }
            for (int i = 0; i < bands.Length; i++)
                results[i] = new(_scores[4*i], _scores[4*i+1], _scores[4*i+2], _scores[4*i+3]);
            return true;
        }

        public void Dispose()
        {
            Release(ref _inputs[1]); Release(ref _outputs[0]); Release(ref _shader);
            Release(ref _data); Release(ref _result); Release(ref _readback);
        }
    }

    // One workgroup per candidate. The predictor supplies sample positions,
    // thresholds and scoring weights. No add-on shader code runs in the host.
    private const string BandShader = """
Texture2D<float4> Tex : register(t0);
StructuredBuffer<float> Params : register(t1);
RWStructuredBuffer<uint4> Results : register(u0);
groupshared uint supported, contrastUnits, brightRows, lastBright;
struct Curve { float2 origin; float lengthPx, bow, endX, widthPx; };
void section(Curve curve, float t, out float2 pointAt, out float2 normal) {
    float slope = (4*curve.bow*(1-2*t)+curve.endX)/curve.lengthPx;
    float dx = curve.widthPx*rsqrt(1+slope*slope);
    pointAt = curve.origin + float2(4*curve.bow*t*(1-t)+curve.endX*t, curve.lengthPx*t);
    normal = float2(dx,-slope*dx);
}
float2 sampleAt(float2 p, inout bool uncertain) {
    // Float geometry within 0.008 px of a rounding boundary must survive
    // until the predictor can check the original pixel in double precision.
    uncertain = uncertain || any(abs(frac(p)-0.5f) < 0.008f);
    int2 xy = (int2)clamp(round(p), float2(0,0), float2(Params[0]-1,Params[1]-1));
    float3 rgb = round(Tex.Load(int3(xy,0)).rgb*255);
    float luma = dot(rgb,float3(77,150,29))/256;
    return float2(luma,max(rgb.r,max(rgb.g,rgb.b))-min(rgb.r,min(rgb.g,rgb.b)));
}
float separation(float2 inner, float2 outer) {
    return max(abs(inner.x-outer.x),(outer.y-inner.y)*Params[16]);
}
bool outside(float2 p, float shade) {
    bool uncertain = false;
    float2 v = sampleAt(p,uncertain);
    return uncertain || abs(v.x-shade)>Params[67] || v.y>Params[68];
}
bool rim(float2 pos, float2 normal, float shade) {
    float peak=shade;
    [loop] for(int k=0;k<min(16,(int)Params[72]);k++) {
        bool uncertain=false;
        float2 v=sampleAt(pos+(Params[69]+k*Params[70])*normal,uncertain);
        if (uncertain) return true;
        if (k<Params[71] && v.y<Params[73]) peak=max(peak,v.x);
        if (peak>shade+Params[74] && peak-v.x>=Params[75]) return true;
    }
    return false;
}
bool borderSupport(float2 pos, float2 normal, float shade) {
    if (outside(pos-Params[65]*normal,shade) && outside(pos+Params[65]*normal,shade)) return true;
    if (outside(pos-Params[66]*normal,shade) && outside(pos+Params[66]*normal,shade)) return true;
    return rim(pos,normal,shade) && rim(pos,-normal,shade);
}
[numthreads(32,1,1)]
void main(uint3 group : SV_GroupID, uint lane : SV_GroupIndex) {
    if (lane==0) { supported=0; contrastUnits=0; brightRows=0; lastBright=0; }
    GroupMemoryBarrierWithGroupSync();
    uint i = 84 + 6*group.x;
    Curve curve;
    curve.origin = float2(Params[i],Params[i+1]);
    curve.lengthPx=Params[i+2]; curve.bow=Params[i+3]; curve.endX=Params[i+4]; curve.widthPx=Params[i+5];
    float2 pos, normal;
    bool edgeMode = Params[76] > 0;
    if (edgeMode) {
        uint lastRow = (uint)round(curve.lengthPx);
        uint localSupport = 0;
        bool straight = curve.bow == 0 && curve.endX == 0;
        [loop] for (uint row = lane; row <= lastRow; row += 32) {
            if (straight) {
                pos = curve.origin + float2(0, row);
                normal = float2(curve.widthPx, 0);
            } else {
                section(curve, curve.lengthPx > 0 ? row / curve.lengthPx : 0, pos, normal);
            }
            bool uncertain = false;
            float2 lw = sampleAt(pos - Params[77] * normal, uncertain);
            float2 lo = sampleAt(pos - Params[78] * normal, uncertain);
            float2 rw = sampleAt(pos + Params[77] * normal, uncertain);
            float2 ro = sampleAt(pos + Params[78] * normal, uncertain);
            bool sepL = abs(lw.x - lo.x) > Params[79] || abs(lw.y - lo.y) > Params[80];
            bool sepR = abs(rw.x - ro.x) > Params[79] || abs(rw.y - ro.y) > Params[80];
            if (uncertain || (sepL && sepR)) localSupport++;
        }
        InterlockedAdd(supported, localSupport);
        if (lane == 0) contrastUnits = lastRow + 1;
    } else if (lane < (uint)Params[2]) {
        section(curve,Params[32+lane],pos,normal);
        bool uncertain = false;
        float2 a=sampleAt(pos-Params[4]*normal,uncertain);
        float2 b=sampleAt(pos+Params[4]*normal,uncertain);
        float2 m=float2(0,0);
        bool match=a.x>=Params[5] && a.x<=Params[6] && abs(a.x-b.x)<=Params[7] && max(a.y,b.y)<=Params[8];
        if (Params[9]>0 || Params[10]>0) m=sampleAt(pos,uncertain);
        if (Params[9]>0) {
            float lo=min(m.x,min(a.x,b.x)), hi=max(m.x,max(a.x,b.x));
            match=match && m.y<=Params[8] && lo>=Params[5] && hi<=Params[6] && hi-lo<=Params[7];
        }
        if (match && Params[64]>0) match=borderSupport(pos,normal,(a.x+b.x)*.5);
        if (match || uncertain) InterlockedAdd(supported,1);
        if (Params[10]>0) {
            float2 r1=sampleAt(pos-Params[12]*normal,uncertain);
            float2 r2=sampleAt(pos+Params[12]*normal,uncertain);
            float2 o1=sampleAt(pos-Params[13]*normal,uncertain);
            float2 o2=sampleAt(pos+Params[13]*normal,uncertain);
            float score=(m.y<Params[14] && m.x>Params[15]) ? Params[19] : 0;
            score+=Params[20]*saturate(min(separation(m,o1),separation(m,o2))/max(1,Params[17]));
            score+=Params[21]*saturate(min(separation(r1,o1),separation(r2,o2))/max(1,Params[18]));
            InterlockedAdd(contrastUnits,uncertain ? 4096 : (uint)ceil(saturate(score)*4096)+1);
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (Params[11]>0 && supported>=(uint)Params[3]) {
        uint first=(uint)floor(saturate(Params[22])*curve.lengthPx);
        uint last=(uint)ceil(clamp(Params[23],0,2)*curve.lengthPx);
        uint count=0, endRow=0;
        [loop] for(uint row=first+lane;row<=last;row+=32) {
            float t=row/curve.lengthPx;
            section(curve,t,pos,normal);
            uint bright=0;
            [unroll] for (int k=-2;k<=2;k++) {
                float offset=k==0 ? 0 : (abs(k)==1 ? Params[24] : Params[25])*sign((float)k);
                bool uncertain=false;
                float2 value=sampleAt(pos+offset*normal,uncertain);
                if (uncertain || (value.x>=Params[26] && value.y<=Params[27])) bright++;
            }
            if (bright >= (uint)Params[28]) {
                count++;
                if (t>=Params[29]-0.0001 && t<=Params[30]+0.0001) endRow=row;
            }
        }
        InterlockedAdd(brightRows,count);
        InterlockedMax(lastBright,endRow);
    }
    GroupMemoryBarrierWithGroupSync();
    if (lane==0) Results[group.x]=uint4(supported,contrastUnits,brightRows,lastBright);
}
""";
}
