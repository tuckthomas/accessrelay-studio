using System.Diagnostics;
using System.Text;

namespace AccessRelayStudio.Audio;

/// <summary>Serialized requests to one resident CPU worker. Native inference and synchronous pipe I/O
/// are cancellable by terminating only this worker. A failed exchange invalidates the entire pipe.</summary>
internal sealed class CaptionModelPipe : IDisposable
{
    private readonly Func<ProcessStartInfo> _command;
    private readonly TimeSpan _idle, _timeout;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Timer _timer;
    private Process? _process;
    private long _lastUse;

    internal CaptionModelPipe(Func<ProcessStartInfo> command, TimeSpan? idle = null, TimeSpan? timeout = null)
    {
        _command = command;
        _idle = idle ?? TimeSpan.FromMinutes(5);
        _timeout = timeout ?? TimeSpan.FromSeconds(10);
        _timer = new Timer(Unload);
    }

    internal Task WarmAsync(CancellationToken cancellation) => RequestAsync((_, _) => true, cancellation);

    internal async Task<T> RequestAsync<T>(Func<BinaryWriter, BinaryReader, T> exchange, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stop.Token);
        await _gate.WaitAsync(stop.Token).ConfigureAwait(false);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            return await Task.Run(() => Execute(exchange, stop.Token), stop.Token).ConfigureAwait(false);
        }
        finally
        {
            _lastUse = Stopwatch.GetTimestamp();
            if (!_stop.IsCancellationRequested && _process != null) _timer.Change(_idle, Timeout.InfiniteTimeSpan);
            Release();
        }
    }

    private T Execute<T>(Func<BinaryWriter, BinaryReader, T> exchange, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            if (_process is { HasExited: true }) Close();
            bool opening = _process == null;
            if (opening)
            {
                var start = _command();
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
                cancellation.ThrowIfCancellationRequested();
                _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the caption model.");
                _process.BeginErrorReadLine();
                try { _process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (System.ComponentModel.Win32Exception) { }
            }
            var process = _process!;
            using var interrupt = deadline.Token.Register(() => Terminate(process));
            using var input = new BinaryWriter(process.StandardInput.BaseStream, Encoding.UTF8, leaveOpen: true);
            using var output = new BinaryReader(process.StandardOutput.BaseStream, Encoding.UTF8, leaveOpen: true);
            if (opening)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                Span<byte> ready = stackalloc byte[6];
                output.BaseStream.ReadExactly(ready);
                if (!ready.SequenceEqual("READY\n"u8)) throw new InvalidDataException("Unexpected caption model handshake.");
            }
            deadline.CancelAfter(_timeout);
            var result = exchange(input, output);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error)
        {
            // The next partial or final starts a clean process, never replaying stale speech.
            Close();
            cancellation.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw new TimeoutException("The caption model stopped responding.", error);
            if (error is IOException or System.ComponentModel.Win32Exception)
                throw new InvalidOperationException("The caption model stopped. Check the installed model.", error);
            throw;
        }
    }

    private void Unload(object? state)
    {
        if (!_gate.Wait(0)) return;
        try
        {
            TimeSpan remaining = _idle - Stopwatch.GetElapsedTime(_lastUse);
            if (_stop.IsCancellationRequested || remaining <= TimeSpan.Zero) Close();
            else _timer.Change(remaining, Timeout.InfiniteTimeSpan);
        }
        finally { Release(); }
    }

    private void Release()
    {
        _gate.Release();
        if (_stop.IsCancellationRequested) CloseIdle();
    }

    private static void Terminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private void Close()
    {
        if (_process is not { } process) return;
        _process = null;
        try
        {
            try { process.StandardInput.Close(); }
            catch (IOException) { }
            if (!process.WaitForExit(150)) { Terminate(process); process.WaitForExit(1000); }
        }
        finally { process.Dispose(); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _timer.Dispose();
        CloseIdle();
    }

    private void CloseIdle()
    {
        if (!_gate.Wait(0)) return;
        try { Close(); }
        finally { _gate.Release(); }
    }
}
