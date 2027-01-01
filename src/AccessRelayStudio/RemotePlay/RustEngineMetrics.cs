using System.Runtime.InteropServices;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct FrameSample
    {
        public ulong Epoch;
        public long Sequence, Capture, Started, Completed, Compositor, Prepared, Inference;
        public ulong ReadbackUs;
        public long Token;
        public double Confidence;
        public uint Flags, Disposition;
        public long DecoderInput, DecoderOutput, Submitted, ShownDecode, Shown;
    }

    [LibraryImport(Library)]
    internal static partial int ar_engine_metrics_v1(ulong id, ulong generation, ref FrameSample first, nuint capacity,
        nuint size, out nuint count, out ulong lost);
}

internal sealed partial class RustEngineSession
{
    internal int ReadMetrics(FrameSample[] batch, out ulong lost)
    {
        if (batch.Length is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(batch));
        ThrowIfFailed(ar_engine_metrics_v1(Id, _generation, ref batch[0], (nuint)batch.Length,
            (nuint)Marshal.SizeOf<FrameSample>(), out var count, out lost), nameof(ar_engine_metrics_v1));
        if (count > (nuint)batch.Length) throw new InvalidDataException("Invalid metric batch.");
        return checked((int)count);
    }
}
