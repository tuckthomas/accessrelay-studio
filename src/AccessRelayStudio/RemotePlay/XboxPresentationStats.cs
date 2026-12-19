using System.Runtime.InteropServices;

namespace EliteScriptStudio.RemotePlay;

// Read only on the session worker while the sink still owns the swap chain.
// Keep the raw DXGI counters separate from GStreamer's count of rendered buffers.
internal static class XboxPresentationStats
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FrameStatistics
    {
        public uint PresentCount, PresentRefreshCount, SyncRefreshCount;
        public long SyncQpcTime, SyncGpuTime;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFrameStatistics(nint chain, out FrameStatistics stats);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetLastPresentCount(nint chain, out uint count);

    internal static string Read(nint chain)
    {
        if (chain == 0) return "DXGI unavailable";
        // IDXGISwapChain slots from dxgi.h. Display changes can invalidate a sample.
        // Don't flush the compositor or block for a refresh to obtain statistics.
        nint table = Marshal.ReadIntPtr(chain);
        var frames = Marshal.GetDelegateForFunctionPointer<GetFrameStatistics>(Marshal.ReadIntPtr(table, 16 * nint.Size));
        var calls = Marshal.GetDelegateForFunctionPointer<GetLastPresentCount>(Marshal.ReadIntPtr(table, 17 * nint.Size));
        string submitted = calls(chain, out var count) == 0 ? count.ToString() : "unavailable";
        string display = frames(chain, out var stats) == 0 && stats.SyncQpcTime > 0
            ? $"present count {stats.PresentCount}, refresh {stats.PresentRefreshCount}"
            : "frame statistics unavailable";
        return $"DXGI submissions {submitted}, {display}";
    }
}
