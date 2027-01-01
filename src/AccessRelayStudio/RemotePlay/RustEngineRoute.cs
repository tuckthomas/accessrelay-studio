using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using AccessRelayStudio.Output;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_engine_route_v1(ulong id, ulong generation, uint mode);

    [LibraryImport(Library)]
    internal static partial int ar_engine_detect_switch_v1(ulong id, ulong generation, uint mode, nint editor,
        out uint key, ref byte first, nuint bytes);
}

internal sealed partial class RustEngineSession
{
    private readonly SemaphoreSlim _routeTransition = new(1, 1);
    private int _detecting;
    private volatile EngineRoute _destination;
    internal EngineRoute Destination => _destination;
    internal EngineSettings Settings => _settings;
    internal RustMediaPeer? Peer => _peer;
    internal bool HasCapture => Volatile.Read(ref _visionActive);
    internal bool TryCommand(ulong epoch, EngineCommand command, ulong value = 0)
    {
        ulong id = Volatile.Read(ref _id);
        return id != 0 && ar_engine_command_v1(id, _generation, epoch, (uint)command, value) == Ok;
    }
    internal void MuteNow() => TryCommand(0, EngineCommand.Mute);
    internal void DisableScriptsNow() => TryCommand(0, EngineCommand.Scripts);
    internal void ResumeRoute() => Send(0, EngineCommand.ResumeRoute);
    internal void RevokeNow() => TryCommand(0, EngineCommand.Arm);
    internal void Interrupt()
    {
        ulong id = Volatile.Read(ref _id);
        if (id != 0) _ = ar_engine_stop_v1(id);
    }

    internal void Command(EngineCommand op, ulong value = 0)
    {
        var snapshot = Read(0, [], out _);
        if (snapshot.Failed) throw new InvalidOperationException("The native controller has stopped.");
        Send(snapshot.Epoch, op, value);
    }

    internal async Task ChangeRouteAsync(EngineRoute next, CancellationToken cancellation)
    {
        await _routeTransition.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ulong id = Id;
            if (_destination == next) return;
            if (_destination != EngineRoute.Observe)
            {
                await SwapAsync(id, EngineRoute.Observe).ConfigureAwait(false);
                _destination = EngineRoute.Observe;
                _peer?.EngineClosed(id);
                Interlocked.Exchange(ref _usb, null)?.Dispose();
            }
            if (next == EngineRoute.Observe) return;
            cancellation.ThrowIfCancellationRequested();
            if (next == EngineRoute.Local && _peer is not null || next == EngineRoute.Remote && _peer is null)
                throw new InvalidOperationException("The selected controller and streaming session no longer match.");
            if (next == EngineRoute.Local)
                _usb = await VirtualOutput.ReserveNativeAsync(cancellation).ConfigureAwait(false);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                _peer?.ReserveEngine(id);
                await SwapAsync(id, next).ConfigureAwait(false);
                _destination = next;
                if (cancellation.IsCancellationRequested)
                {
                    await SwapAsync(id, EngineRoute.Observe).ConfigureAwait(false);
                    _destination = EngineRoute.Observe;
                    cancellation.ThrowIfCancellationRequested();
                }
            }
            catch
            {
                // Swap may already have installed the new writer. The caller
                // disposes this session on failure. Retain both leases until
                // ar_engine_close_v1 has joined that writer.
                Interrupt();
                throw;
            }
        }
        finally { _routeTransition.Release(); }
    }

    private Task SwapAsync(ulong id, EngineRoute next) => Task.Run(() =>
        ThrowIfFailed(ar_engine_route_v1(id, _generation, (uint)next), nameof(ar_engine_route_v1)));

    internal async Task<GameSwitchPress?> DetectSwitchAsync(CancellationToken cancellation)
    {
        ulong id = Id;
        if (Interlocked.Exchange(ref _detecting, 1) != 0) throw new InvalidOperationException("Switch detection is already running.");
        byte[] digest = new byte[32];
        try
        {
            long began = Stopwatch.GetTimestamp();
            ThrowIfFailed(ar_engine_detect_switch_v1(id, _generation, 0, _settings.Editor, out _, ref digest[0], 32),
                nameof(ar_engine_detect_switch_v1));
            while (Stopwatch.GetElapsedTime(began).TotalSeconds < 10)
            {
                await Task.Delay(40, cancellation).ConfigureAwait(false);
                ThrowIfFailed(ar_engine_detect_switch_v1(Id, _generation, 1, _settings.Editor, out uint key, ref digest[0], 32),
                    nameof(ar_engine_detect_switch_v1));
                if (key == 0) continue;
                if (key > GameSwitchInput.Keys.Length) return null;
                return new(Convert.ToHexString(digest), GameSwitchInput.Keys[(int)key - 1]);
            }
            return null;
        }
        finally
        {
            _ = ar_engine_detect_switch_v1(id, _generation, 2, _settings.Editor, out _, ref digest[0], 32);
            Volatile.Write(ref _detecting, 0);
        }
    }
}
