using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct ControllerStep
    {
        [JsonInclude] public ulong Sequence, Epoch;
        [JsonInclude] public long Sample, Started, Before, Completed;
        [JsonInclude] public uint Flags;
        public uint Reserved;
    }

    [LibraryImport(Library)]
    internal static partial int ar_engine_steps_v1(ulong id, ulong generation, ref ControllerStep first,
        nuint capacity, nuint bytes, out nuint count, out ulong lost);
}

internal static class ControllerStepTrace
{
    internal const int BatchSize = 256;
    internal const int Capacity = 4096;
    internal const int IntervalMs = 200;

    // A startup benchmark alone must not turn on high-frequency instrumentation.
    internal static bool Enabled =>
        Environment.GetEnvironmentVariable("ACCESSRELAY_CONTROLLER_TRACE") == "1" &&
        BenchmarkTrace.Enabled && BenchmarkProcess.StartFileTimeUtc.HasValue;

    // Both readers reuse the array after Record finishes serializing this batch.
    internal static void Write(string engine, ulong session, ulong generation, ulong lost,
        ControllerStep[] batch, int count) =>
        BenchmarkTrace.Record("controller.steps", new
        {
            engine, pid = Environment.ProcessId, frequency = Stopwatch.Frequency,
            process_start_filetime = BenchmarkProcess.StartFileTimeUtc,
            session, generation, lost,
            steps = new ReadOnlyMemory<ControllerStep>(batch, 0, count)
        });
}

internal sealed partial class RustEngineSession
{
    private static bool TraceControllerSteps => ControllerStepTrace.Enabled;

    // One optional consumer per session. No UI timer, task per poll, button
    // state, synchronous write on the controller or wait on device shutdown.
    private void StartStepTrace(ulong id)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var batch = new ControllerStep[ControllerStepTrace.BatchSize];
                nuint size = (nuint)Marshal.SizeOf<ControllerStep>();
                ulong lastLoss = 0;
                while (Volatile.Read(ref _id) == id)
                {
                    for (int i = 0; i < ControllerStepTrace.Capacity / batch.Length; i++)
                    {
                        int result = ar_engine_steps_v1(id, _generation, ref batch[0],
                            (nuint)batch.Length, size, out var count, out var lost);
                        if (result != Ok && Volatile.Read(ref _id) != id) return;
                        ThrowIfFailed(result, nameof(ar_engine_steps_v1));
                        if (count > (nuint)batch.Length) throw new InvalidDataException("Invalid controller timing batch.");
                        if (count > 0 || lastLoss != lost)
                        {
                            ControllerStepTrace.Write("rust", id, _generation, lost, batch, (int)count);
                            lastLoss = lost;
                        }
                        if (count < (nuint)batch.Length || Volatile.Read(ref _id) != id) break;
                    }
                    await Task.Delay(ControllerStepTrace.IntervalMs).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                Trace.TraceWarning("Controller trace unavailable ({0}).", error.GetType().Name);
            }
        });
    }
}
