using System.Runtime.InteropServices;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct ObjectTiming
    {
        public uint Count, Reserved;
        public double P50Ms, P95Ms, P99Ms;

        internal readonly VisionObjectTiming? ToTiming()
        {
            if (Reserved != 0 || Count > 512 || !(0 <= P50Ms && P50Ms <= P95Ms && P95Ms <= P99Ms)
                || !double.IsFinite(P99Ms))
                throw new InvalidDataException("Invalid detector timing window.");
            return Count == 0 ? null : new((int)Count, P50Ms, P95Ms, P99Ms);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ObjectMetrics
    {
        public ulong Admitted, Completed, ThumbnailDrops, InferenceDrops, StaleDrops, OutOfOrder,
            HistoryGaps, Reads, LateReads;
        public ObjectTiming Inference, CaptureToUse, Copy;
        public ulong MetricsId;

        internal readonly VisionObjectTelemetry Apply(VisionObjectTelemetry info)
        {
            if (MetricsId == 0 || info.MetricsId != MetricsId) return info;
            if (LateReads > Reads || Completed > Admitted) return info; // Concurrent publication.
            checked
            {
                return info with
                {
                    MetricsAvailable = true, Admitted = (long)Admitted, Completed = (long)Completed,
                    ThumbnailDrops = (long)ThumbnailDrops, InferenceDrops = (long)InferenceDrops,
                    QueueDrops = (long)(ThumbnailDrops + InferenceDrops), StaleDrops = (long)StaleDrops,
                    OutOfOrder = (long)OutOfOrder, HistoryGaps = (long)HistoryGaps,
                    Reads = (long)Reads, LateReads = (long)LateReads,
                    Inference = Inference.ToTiming(), CaptureToUse = CaptureToUse.ToTiming(), Copy = Copy.ToTiming()
                };
            }
        }
    }

    [LibraryImport(Library)]
    internal static partial int ar_engine_object_metrics_v1(ulong id, out ObjectMetrics snapshot, nuint bytes);
}

internal sealed partial class RustEngineSession
{
    internal VisionObjectTelemetry ReadObjectMetrics(VisionObjectTelemetry info)
    {
        var id = Volatile.Read(ref _id);
        var selected = CurrentModels?.Telemetry;
        if (id == 0 || selected == null || selected.MetricsId != info.MetricsId || selected.ModelId != info.ModelId)
            return info;
        int rc = ar_engine_object_metrics_v1(id, out var metrics, (nuint)Marshal.SizeOf<ObjectMetrics>());
        if (rc is ErrNotReady or ErrState || CurrentModels?.Telemetry.MetricsId != info.MetricsId)
            return info;
        ThrowIfFailed(rc, nameof(ar_engine_object_metrics_v1));
        return metrics.Apply(info);
    }
}
