using System.Runtime.InteropServices;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.RemotePlay;

internal static class XboxObservationConversion
{
    internal const string Gpu = "d3d12convert ! video/x-raw(memory:D3D12Memory),format=BGRA ! d3d12download";
    internal const string Texture = Gpu + " ! video/x-raw(memory:D3D11Memory),format=BGRA ! identity";
    internal const string Nv12Texture = "identity";
    internal const string CpuCaps = "video/x-raw,format=BGRA";
    internal const string TextureCaps = "video/x-raw(memory:D3D11Memory),format=BGRA;" + CpuCaps;
    internal const string Nv12TextureCaps = "video/x-raw(memory:D3D12Memory),format=NV12;" + CpuCaps;

    internal static bool DirectD3D12Nv12Enabled =>
        Environment.GetEnvironmentVariable("ACCESSRELAY_D3D12_NV12") != "0";

    private readonly record struct AdapterKey(uint VendorId, uint DeviceId, uint SubSysId, uint Revision,
        uint LuidLow, int LuidHigh, uint GstMajor, uint GstMinor, uint GstMicro, uint GstNano, bool PreferNv12);
    private sealed record ProbeCache(AdapterKey Key, bool D12, bool D11, bool Gpu, bool Textures, bool Nv12Textures);
    private static readonly object ProbeGate = new();
    private static ProbeCache? _cache;

    internal static void InvalidateCache()
    {
        lock (ProbeGate) _cache = null;
    }

    internal static string Select(bool forceCpu, Action<string>? trace, out bool gpu, out string caps)
    {
        gpu = false;
        caps = CpuCaps;
        if (!OperatingSystem.IsWindows()) return "videoconvert";
        bool d12 = Installed("d3d12download"), d11 = Installed("d3d11download");
        if (!Installed("switchbin"))
            return (d12 ? "d3d12download ! " : d11 ? "d3d11download ! " : "") + "videoconvert";

        bool preferNv12 = DirectD3D12Nv12Enabled;
        bool automatic = !forceCpu && d12 && Installed("d3d12convert");
        bool textures = false, nv12Textures = false;
        if (automatic)
        {
            var key = ReadAdapterKey(preferNv12);
            bool cachedHit = false;
            if (key is { } k)
            {
                lock (ProbeGate)
                {
                    if (_cache is { } hit && hit.Key == k && hit.D12 == d12 && hit.D11 == d11)
                    {
                        gpu = hit.Gpu;
                        textures = hit.Textures;
                        nv12Textures = hit.Nv12Textures;
                        cachedHit = true;
                    }
                }
            }
            if (cachedHit)
            {
                trace?.Invoke(nv12Textures
                    ? "Using cached D3D12 NV12 direct compute capability check."
                    : "Using cached D3D12 GPU frame capability check.");
            }
            else
            {
                nv12Textures = preferNv12 && CanConvertNv12();
                if (nv12Textures)
                {
                    gpu = true;
                }
                else
                {
                    textures = d11 && CanConvert(true);
                    gpu = textures || CanConvert(false);
                }
                if (key is { } k2)
                    lock (ProbeGate) _cache = new(k2, d12, d11, gpu, textures, nv12Textures);
            }
        }
        if (nv12Textures)
        {
            caps = Nv12TextureCaps;
            trace?.Invoke("Direct D3D12 NV12 compute classification verified (zero cross-API copy).");
            return RoutesNv12(d12, d11);
        }
        if (textures) caps = TextureCaps;
        if (textures) trace?.Invoke("Direct GPU frame access available for compatible predictors.");
        trace?.Invoke(gpu ? "D3D12 BGRA conversion verified for native NV12 surfaces." :
            forceCpu ? "CPU color conversion selected in Settings." : "Using CPU color conversion.");
        return Routes(gpu, d12, d11, textures);
    }

    internal static string RoutesNv12(bool d12, bool d11)
    {
        List<(string Caps, string Elements)> paths =
        [
            ("video/x-raw(memory:D3D12Memory),format=NV12", Nv12Texture)
        ];
        if (d12) paths.Add(("video/x-raw(memory:D3D12Memory)", "d3d12download ! videoconvert"));
        if (d11) paths.Add(("video/x-raw(memory:D3D11Memory)", "d3d11download ! videoconvert"));
        paths.Add(("video/x-raw", "videoconvert"));
        return $"switchbin name=colorRoutes num-paths={paths.Count} " + string.Join(" ", paths.Select((path, i) =>
            $"path{i}::caps=\"{path.Caps}\" path{i}::element=\"{path.Elements}\""));
    }

    private static AdapterKey? ReadAdapterKey(bool preferNv12)
    {
        if (!OperatingSystem.IsWindows()) return null;
        nint factory = 0, adapter = 0;
        try
        {
            Guid factoryId = new("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            if (CreateDXGIFactory1(in factoryId, out factory) < 0 || factory == 0) return null;
            var enumAdapters = Marshal.GetDelegateForFunctionPointer<EnumAdapters1>(
                Marshal.ReadIntPtr(Marshal.ReadIntPtr(factory), 12 * nint.Size));
            if (enumAdapters(factory, 0, out adapter) < 0 || adapter == 0) return null;
            var getDesc = Marshal.GetDelegateForFunctionPointer<GetAdapterDesc1>(
                Marshal.ReadIntPtr(Marshal.ReadIntPtr(adapter), 10 * nint.Size));
            if (getDesc(adapter, out var desc) < 0) return null;
            var (major, minor, micro, nano) = Version();
            return new(desc.VendorId, desc.DeviceId, desc.SubSysId, desc.Revision,
                desc.AdapterLuidLow, desc.AdapterLuidHigh, major, minor, micro, nano, preferNv12);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or COMException)
        {
            return null;
        }
        finally
        {
            if (adapter != 0) Marshal.Release(adapter);
            if (factory != 0) Marshal.Release(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1(nint factory, uint index, out nint adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterDesc1(nint adapter, out DxgiAdapterDesc1 desc);
    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out nint factory);

    internal static string Routes(bool gpu, bool d12, bool d11, bool textures = false)
    {
        // Select by the actual caps from decodebin on each negotiation. Do not upload
        // software or D3D11 frames to D3D12 just because a converter is installed.
        List<(string Caps, string Elements)> paths = [];
        if (gpu) paths.Add(("video/x-raw(memory:D3D12Memory),format=NV12", textures ? Texture : Gpu));
        if (d12) paths.Add(("video/x-raw(memory:D3D12Memory)", "d3d12download ! videoconvert"));
        if (d11) paths.Add(("video/x-raw(memory:D3D11Memory)", "d3d11download ! videoconvert"));
        paths.Add(("video/x-raw", "videoconvert"));
        return $"switchbin name=colorRoutes num-paths={paths.Count} " + string.Join(" ", paths.Select((path, i) =>
            $"path{i}::caps=\"{path.Caps}\" path{i}::element=\"{path.Elements}\""));
    }

    private static bool Installed(string name)
    {
        var factory = gst_element_factory_find(name);
        if (factory == 0) return false;
        gst_object_unref(factory);
        return true;
    }

    private static bool CanConvertNv12()
    {
        nint pipeline = gst_parse_launch("videotestsrc num-buffers=1 ! video/x-raw,format=NV12,width=2560,height=1440,colorimetry=bt709 ! " +
            "d3d12upload ! video/x-raw(memory:D3D12Memory),format=NV12 ! appsink name=test sync=false", out var error);
        nint sink = 0;
        try
        {
            if (error != 0 || pipeline == 0) return false;
            sink = gst_bin_get_by_name(pipeline, "test");
            if (sink == 0 || gst_element_set_state(pipeline, 4) == 0) return false;
            var sample = gst_app_sink_try_pull_sample(sink, 2_000_000_000);
            if (sample == 0) return false;
            try { return Vision.D3D12ClassifiedSurface.Supports(gst_sample_get_buffer(sample), 2560, 1440); }
            finally { gst_mini_object_unref(sample); }
        }
        finally
        {
            if (error != 0) g_error_free(error);
            if (pipeline != 0) gst_element_set_state(pipeline, 1);
            if (sink != 0) gst_object_unref(sink);
            if (pipeline != 0) gst_object_unref(pipeline);
        }
    }

    private static bool CanConvert(bool textures)
    {
        // Exercise device creation, NV12 conversion and a BGRA download before opening Xbox.
        nint pipeline = gst_parse_launch("videotestsrc num-buffers=1 ! video/x-raw,format=NV12,width=2560,height=1440 ! " +
            "d3d12upload ! video/x-raw(memory:D3D12Memory),format=NV12 ! " + Routes(true, true, true, textures) +
            $" ! {(textures ? TextureCaps : CpuCaps)} ! appsink name=test sync=false", out var error);
        nint sink = 0, routes = 0;
        try
        {
            if (error != 0 || pipeline == 0) return false;
            sink = gst_bin_get_by_name(pipeline, "test");
            if (sink == 0 || gst_element_set_state(pipeline, 4) == 0) return false;
            var sample = gst_app_sink_try_pull_sample(sink, 2_000_000_000);
            if (sample == 0) return false;
            try
            {
                if (textures && !Vision.D3D11ClassifiedSurface.Supports(gst_sample_get_buffer(sample), 2560, 1440)) return false;
            }
            finally { gst_mini_object_unref(sample); }
            routes = gst_bin_get_by_name(pipeline, "colorRoutes");
            if (routes == 0) return false;
            Get(routes, "current-path", out int path, 0);
            return path == 0;
        }
        finally
        {
            if (error != 0) g_error_free(error);
            if (pipeline != 0) gst_element_set_state(pipeline, 1);
            if (routes != 0) gst_object_unref(routes);
            if (sink != 0) gst_object_unref(sink);
            if (pipeline != 0) gst_object_unref(pipeline);
        }
    }
}
