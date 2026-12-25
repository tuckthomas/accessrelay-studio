using System.Runtime.InteropServices;

namespace AccessRelayStudio.RemotePlay;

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

    private sealed record SwapChainVtable(nint Table, GetFrameStatistics Frames, GetLastPresentCount Calls);
    private static SwapChainVtable? _cached;

    internal readonly record struct DxgiPresentSample(uint LastPresentCount, uint PresentCount, uint RefreshCount, long SyncQpcTime);

    internal static DxgiPresentSample? TryRead(nint chain)
    {
        if (chain == 0) return null;
        // IDXGISwapChain slots from dxgi.h. Display changes can invalidate a sample.
        // Don't flush the compositor or block for a refresh to obtain statistics.
        nint table = Marshal.ReadIntPtr(chain);
        var vtable = Volatile.Read(ref _cached);
        if (vtable is null || vtable.Table != table)
        {
            vtable = new(table,
                Marshal.GetDelegateForFunctionPointer<GetFrameStatistics>(Marshal.ReadIntPtr(table, 16 * nint.Size)),
                Marshal.GetDelegateForFunctionPointer<GetLastPresentCount>(Marshal.ReadIntPtr(table, 17 * nint.Size)));
            Volatile.Write(ref _cached, vtable);
        }
        uint submitted = vtable.Calls(chain, out var count) == 0 ? count : 0;
        return vtable.Frames(chain, out var stats) == 0 && stats.SyncQpcTime > 0
            ? new(submitted, stats.PresentCount, stats.PresentRefreshCount, stats.SyncQpcTime)
            : null;
    }

    internal static string Read(nint chain)
    {
        if (chain == 0) return "DXGI unavailable";
        nint table = Marshal.ReadIntPtr(chain);
        var vtable = Volatile.Read(ref _cached);
        if (vtable is null || vtable.Table != table)
        {
            vtable = new(table,
                Marshal.GetDelegateForFunctionPointer<GetFrameStatistics>(Marshal.ReadIntPtr(table, 16 * nint.Size)),
                Marshal.GetDelegateForFunctionPointer<GetLastPresentCount>(Marshal.ReadIntPtr(table, 17 * nint.Size)));
            Volatile.Write(ref _cached, vtable);
        }
        string submitted = vtable.Calls(chain, out var count) == 0 ? count.ToString() : "unavailable";
        string display = vtable.Frames(chain, out var stats) == 0 && stats.SyncQpcTime > 0
            ? $"present count {stats.PresentCount}, refresh {stats.PresentRefreshCount}"
            : "frame statistics unavailable";
        return $"DXGI submissions {submitted}, {display}";
    }

    // Correlates DXGI PresentCount + SyncQpcTime against decoded QPC timestamps without
    // substituting sink-delivery callbacks for real compositor presentation times.
    internal sealed class DxgiPresentTracker
    {
        private readonly object _gate = new();
        private readonly (uint ExpectedPresentCount, long DecodedQpc)[] _pending = new (uint, long)[16];
        private int _writeIndex;
        private uint _lastSyncedPresentCount;

        internal void OnDisplayBuffer(nint swapChain, long decodedQpc, StreamStages stages)
        {
            var sample = TryRead(swapChain);
            if (sample is null) return;
            lock (_gate)
            {
                ReconcileLocked(sample.Value, stages);
                if (decodedQpc > 0)
                    _pending[_writeIndex++ % _pending.Length] = (sample.Value.LastPresentCount + 1, decodedQpc);
            }
        }

        internal void Poll(nint swapChain, StreamStages stages)
        {
            var sample = TryRead(swapChain);
            if (sample is null) return;
            lock (_gate) ReconcileLocked(sample.Value, stages);
        }

        internal void RecordSubmission(uint expectedPresentCount, long decodedQpc)
        {
            if (decodedQpc <= 0) return;
            lock (_gate) _pending[_writeIndex++ % _pending.Length] = (expectedPresentCount, decodedQpc);
        }

        internal void Reconcile(DxgiPresentSample sample, StreamStages stages)
        {
            lock (_gate) ReconcileLocked(sample, stages);
        }

        private void ReconcileLocked(DxgiPresentSample sample, StreamStages stages)
        {
            if (sample.SyncQpcTime <= 0 || sample.PresentCount <= _lastSyncedPresentCount) return;
            for (int i = 0; i < _pending.Length; i++)
            {
                var (expected, decoded) = _pending[i];
                if (decoded <= 0 || expected != sample.PresentCount) continue;
                _pending[i] = default;
                if (sample.SyncQpcTime >= decoded &&
                    System.Diagnostics.Stopwatch.GetElapsedTime(decoded, sample.SyncQpcTime).TotalMilliseconds < 500)
                {
                    _lastSyncedPresentCount = sample.PresentCount;
                    stages.Presented(decoded, sample.SyncQpcTime);
                }
                return;
            }
        }
    }
}
