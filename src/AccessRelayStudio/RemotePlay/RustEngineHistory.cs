using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

[Flags]
internal enum HistoryDisposition : uint { Timing = 1, Tempo = 2, Session = 4, Rejected = 8, Review = 16 }

internal sealed record EngineHistory(EngineHistoryHeader Header, JsonElement Body, Guid Profile,
    string RunId, string Key)
{
    public bool Review => Header.Flags.HasFlag(HistoryDisposition.Review);
    public bool Update => (Header.Flags & (HistoryDisposition.Timing | HistoryDisposition.Tempo)) != 0;
    public bool Persist => Update && (Header.Flags & (HistoryDisposition.Session | HistoryDisposition.Rejected)) == 0;
}

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct EngineHistoryHeader
    {
        public ulong Generation, Epoch, Token;
        public long At, Captured;
        public ulong Lost;
        public double Timing, Tempo;
        public uint Kind;
        public HistoryDisposition Flags;
        public uint Bytes, Reserved;

        internal readonly bool Valid(ulong generation, int capacity)
        {
            if (Generation != generation || Reserved != 0 || Bytes > capacity || Lost > long.MaxValue) return false;
            if (Bytes == 0) return Kind == 0 && Flags == 0;
            return Kind switch
            {
                1 => ((uint)Flags & ~31u) == 0,
                2 => Flags == 0,
                4 => Flags == 0 && Token != 0 && Captured > 0 && Captured <= At && Bytes <= 1024,
                _ => false
            };
        }
    }

    [LibraryImport(Library)]
    internal static partial int ar_engine_pull_history_v1(ulong id, ulong generation, out EngineHistoryHeader result,
        nuint headerSize, ref byte buffer, nuint capacity);
}

internal sealed partial class RustEngineSession
{
    internal string RunId { get; private set; } = Guid.NewGuid().ToString("N");
    private CancellationTokenSource? _historyStop;
    private Task? _historyWorker;
    // The journal lives for the whole controller generation. A new vision
    // lease on that same controller sees the same cumulative native count.
    internal sealed class HistoryLoss
    {
        private long _native, _rejected;
        internal long Total => Interlocked.Read(ref _native) + Interlocked.Read(ref _rejected);
        internal void Observe(ulong cumulative) => Interlocked.Exchange(ref _native, checked((long)cumulative));
        internal void Reject() => Interlocked.Increment(ref _rejected);
    }
    private readonly HistoryLoss _historyLoss = new();
    internal long LostHistory => _historyLoss.Total;

    private void StartHistory(ulong id, Guid profile, Action<EngineHistory>? deliver, INativePolicySession? persistence)
    {
        var stop = new CancellationTokenSource();
        _historyStop = stop;
        _historyWorker = Task.Run(async () =>
        {
            byte[] bytes = new byte[262144];
            while (true)
            {
                try
                {
                    for (int i = 0; i < 32; ++i)
                    {
                        ThrowIfFailed(ar_engine_pull_history_v1(id, _generation, out var h,
                            (nuint)Marshal.SizeOf<EngineHistoryHeader>(), ref bytes[0], (nuint)bytes.Length),
                            nameof(ar_engine_pull_history_v1));
                        if (!h.Valid(_generation, bytes.Length))
                        {
                            _historyLoss.Reject();
                            if (h.Bytes == 0) return;
                            continue;
                        }
                        _historyLoss.Observe(h.Lost);
                        if (h.Bytes == 0)
                        {
                            if (stop.IsCancellationRequested) return;
                            break;
                        }
                        try
                        {
                            if (h.Kind == 4)
                            {
                                if (persistence is null) throw new InvalidDataException("Unexpected policy event.");
                                persistence.AcceptPolicyEvent(h.Token, h.Captured, bytes.AsSpan(0, (int)h.Bytes));
                                continue;
                            }
                            if (deliver is null) throw new InvalidDataException("Unexpected feedback.");
                            using var doc = JsonDocument.Parse(bytes.AsMemory(0, (int)h.Bytes));
                            var body = doc.RootElement;
                            string key = _settings.Action.ConfigurationKey ?? "";
                            if (h.Kind == 1)
                            {
                                var owner = body.GetProperty("profile");
                                if (owner.GetProperty("profileId").GetGuid() != profile || owner.GetProperty("runId").GetString() != RunId ||
                                    owner.GetProperty("actionKey").GetString() != key || body.GetProperty("token").GetUInt64() != h.Token ||
                                    body.GetProperty("generation").GetUInt64() != _generation || !VisionSettings.CanStoreCorrection(key, h.Timing) ||
                                    !double.IsFinite(h.Tempo) || h.Tempo is < -200 or > 200)
                                    throw new InvalidDataException("Feedback identity or timing changed.");
                            }
                            deliver(new(h, body.Clone(), profile, RunId, key));
                        }
                        catch (Exception error)
                        {
                            _historyLoss.Reject();
                            Trace.TraceWarning("History entry rejected. {0}", error.GetType().Name);
                        }
                    }
                    if (!stop.IsCancellationRequested) await Task.Delay(90, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception error)
                {
                    _historyLoss.Reject();
                    Trace.TraceWarning("Native history stopped. {0}", error.GetType().Name);
                    return;
                }
            }
        });
    }

    private async Task EndCaptureAsync(ulong id)
    {
        DetachFeedback();
        try
        {
            await Task.Run(() => ThrowIfFailed(ar_engine_stop_vision_v1(id), nameof(ar_engine_stop_vision_v1))).ConfigureAwait(false);
        }
        finally
        {
            // The native producer has joined. Drain its final receipts before releasing the generation.
            _historyStop?.Cancel();
            if (_historyWorker is { } worker) await worker.ConfigureAwait(false);
            _historyStop?.Dispose();
            _historyStop = null;
            _historyWorker = null;
        }
    }
}
