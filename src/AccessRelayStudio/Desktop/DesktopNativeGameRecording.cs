using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
    private NativeGameRecording? _nativeGame;
    private CancellationTokenSource? _nativeGameOpening;
    private string? _nativeGameFolder;

    // The game owns an independent native recording ticket. Preview and
    // controller owner changes leave this lease and the selected video intact.
    private sealed class NativeGameRecording(EngineRecording recording)
    {
        private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private GameRecordingStatus _status = recording.Game();
        internal GameRecordingStatus Status
        {
            get
            {
                var current = Volatile.Read(ref _status);
                return current.IsRecording && _stop.Task.IsCompleted
                    ? current with { IsRecording = false, Message = "Saving recording." }
                    : current;
            }
        }

        internal void Stop() => _stop.TrySetResult();

        internal async Task<GameRecordingStatus> ObserveAsync()
        {
            bool sent = false;
            try
            {
                while (true)
                {
                    if (!sent && _stop.Task.IsCompleted)
                    {
                        recording.RequestGameStop();
                        sent = true;
                    }
                    var current = recording.Game();
                    Volatile.Write(ref _status, current);
                    if (current.IsFinished) return current;
                    // Native video, input logging and closing proceed even if
                    // the display is hidden or the dispatcher is stalled.
                    var refresh = Task.Delay(200);
                    if (sent) await refresh.ConfigureAwait(false);
                    else await Task.WhenAny(_stop.Task, refresh).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                try { await recording.FinishAsync().ConfigureAwait(false); }
                catch (Exception close) { Trace.TraceWarning("Game recording close failed. {0}", close.Message); }
                var ended = Status with { IsRecording = false, IsFinished = true, Failed = true, Message = error.Message };
                Volatile.Write(ref _status, ended);
                return ended;
            }
        }
    }

    private async Task StartNativeGameAsync(StudioRuntime runtime, RustMediaPeer? peer, CaptureSource? window,
        GameRecordingSource source, bool forDiagnostics, CancellationToken cancellation)
    {
        if ((peer == null) == (window == null)) throw new InvalidOperationException("Choose one connected game source.");
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _nativeGameOpening = opening;
        _gameRecordingForDiagnostics = forDiagnostics;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _gameRecordingClosed = closed.Task;
        bool handedOff = false;
        try
        {
            string root = await Task.Run(RecordingRoot, opening.Token);
            opening.Token.ThrowIfCancellationRequested();
            if (_disposed || runtime != _runtime()) throw new InvalidOperationException("The recording session changed.");
            if (peer != null)
            {
                if (NativeXboxPeer() != peer)
                    throw new InvalidOperationException("The selected Xbox stream changed.");
                runtime.SelectNativePeer(peer);
            }
            // A window observer uses its explicit HWND and PID. Keep an existing
            // controller destination even if it belongs to a different source.
            var engine = await runtime.RequireNativeEngineAsync(opening.Token);
            opening.Token.ThrowIfCancellationRequested();
            if (_disposed || runtime != _runtime() || engine != runtime.NativeEngine ||
                (peer != null && (runtime.NativePeer != peer || NativeXboxPeer() != peer)) ||
                (window != null && (_direct || SourceId(window) != _selectedSourceId)))
                throw new InvalidOperationException("The recording source changed while opening.");

            var record = await engine.RecordAsync(EngineRecordingMode.Game, root, source, window?.Hwnd ?? 0,
                window?.ProcessId ?? 0, opening.Token, openingGame: folder => Volatile.Write(ref _nativeGameFolder, folder));
            NativeGameRecording lease;
            try { lease = new(record); }
            catch { await record.FinishAsync(); throw; }
            _nativeGame = lease;
            if (_disposed || opening.IsCancellationRequested) lease.Stop();
            CatalogChanged();
            handedOff = true;
            _ = Task.Run(async () =>
            {
                try { ReportGameRecording(await lease.ObserveAsync().ConfigureAwait(false)); }
                catch (Exception error) { Trace.TraceWarning("Game recording notification failed. {0}", error.Message); }
                finally { closed.TrySetResult(); }
            });
            opening.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (opening.IsCancellationRequested && !forDiagnostics)
        {
            // An explicit stop while starting is satisfied by the lease above
            // or by cancellation before the native writer acquired a ticket.
        }
        finally
        {
            _nativeGameOpening = null;
            Volatile.Write(ref _nativeGameFolder, null);
            if (!handedOff)
            {
                _gameRecordingForDiagnostics = false;
                closed.TrySetResult();
            }
        }
    }

    private void ReportGameRecording(GameRecordingStatus ended)
    {
        CatalogChanged();
        Notifications?.Post(StudioNotifications.StudioSource, "Studio", new(ended.Message)
        { Key = "game-recording", Tone = ended.Failed ? NotificationTone.Danger : NotificationTone.Success });
    }
}
