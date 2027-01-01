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
    private long _lostHistory;
    internal long LostHistory => Interlocked.Read(ref _lostHistory);

    private void StartHistory(ulong id, Guid profile, Action<EngineHistory>? deliver, INativePolicySession? persistence)
    {
        var stop = new CancellationTokenSource();
        _historyStop = stop;
        _historyWorker = Task.Run(async () =>
        {
            byte[] bytes = new byte[262144];
            ulong seen = 0;
            while (true)
            {
                try
                {
                    for (int i = 0; i < 32; ++i)
                    {
                        ThrowIfFailed(ar_engine_pull_history_v1(id, _generation, out var h,
                            (nuint)Marshal.SizeOf<EngineHistoryHeader>(), ref bytes[0], (nuint)bytes.Length),
                            nameof(ar_engine_pull_history_v1));
                        if (h.Lost > seen) Interlocked.Add(ref _lostHistory, checked((long)(h.Lost - seen)));
                        seen = h.Lost;
                        if (h.Bytes == 0)
                        {
                            if (stop.IsCancellationRequested) return;
                            break;
                        }
                        try
                        {
                            if (h.Bytes > bytes.Length || h.Generation != _generation || h.Reserved != 0 ||
                                h.Kind is < 1 or > 4 || ((uint)h.Flags & ~31u) != 0)
                                throw new InvalidDataException("Invalid history header.");
                            if (h.Kind == 4)
                            {
                                if (persistence is null || h.Flags != 0 || h.Token == 0 ||
                                    h.Captured <= 0 || h.Captured > h.At || h.Bytes > 1024)
                                    throw new InvalidDataException("Invalid policy event.");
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
                            Interlocked.Increment(ref _lostHistory);
                            Trace.TraceWarning("History entry rejected. {0}", error.GetType().Name);
                        }
                    }
                    if (!stop.IsCancellationRequested) await Task.Delay(90, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception error)
                {
                    Interlocked.Increment(ref _lostHistory);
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
