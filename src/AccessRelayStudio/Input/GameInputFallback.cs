using System.Diagnostics;
using AccessRelayStudio.Core;
using Windows.Gaming.Input;

namespace AccessRelayStudio.Input;

internal interface IGameInputReader : IDisposable
{
    bool IsBound { get; }
    void Bind(HardwareId? hardware);
    bool TryRead(out GamepadReading reading);
    /// <summary>The runtime can report paddles, whether or not the bound device has any.</summary>
    bool CanReportPaddles => false;
    bool SupportsPaddles => false;
    /// <summary>Paddles held in the last successful read.</summary>
    PaddleButtons Paddles => PaddleButtons.None;
    void DisposeForExit(List<Action> releases) => Dispose();
}

/// <summary>Owned by a single polling thread. No native registration until a verified
/// device needs background reads. Device changes retire the binding, not the runtime.</summary>
internal sealed class GameInputFallback(Func<IGameInputReader?>? create = null) : IDisposable
{
    private IGameInputReader? _reader;
    private long? _waitingSince;
    private bool _attempted, _disposed;
    public bool IsBound => _reader?.IsBound == true;
    public bool WaitingForReport => _waitingSince.HasValue;
    public bool SupportsPaddles => _reader?.SupportsPaddles == true;
    public PaddleButtons Paddles => _reader?.Paddles ?? PaddleButtons.None;

    public void Refresh(HardwareId identity, bool hidOpen, bool hasReport, long now, bool wantsPaddles = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (hasReport)
        {
            // HID supplies the sticks and buttons but has no paddles. Keep a single
            // GameInput binding for those, and don't rebind it on every scan.
            _waitingSince = null;
            if (wantsPaddles) EnsureCreated();
            if (!wantsPaddles || _reader?.CanReportPaddles != true) Reset();
            else if (!_reader.IsBound) _reader.Bind(identity);
            return;
        }

        // Opening the HID handle doesn't guarantee that reports can actually be decoded.
        // While waiting one scan interval for the first packet, foreground reads use WGI.
        if (hidOpen && !_attempted)
        {
            _waitingSince ??= now;
            if (now - _waitingSince.Value < Stopwatch.Frequency / 4) return;
        }
        _waitingSince = null;
        EnsureCreated();
        _reader?.Bind(identity);
    }

    internal void EnsureCreated()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_attempted) return;
        _attempted = true;
        _reader = create is null ? GameInputBackground.TryCreate() : create();
    }

    public void Reset()
    {
        _waitingSince = null;
        _reader?.Bind(null);
    }

    public bool TryRead(out GamepadReading reading)
    {
        reading = default;
        return _reader?.TryRead(out reading) == true;
    }

    public void Dispose() => EndPolling(null);

    internal void EndPolling(List<Action>? releases)
    {
        if (_disposed) return;
        _disposed = true;
        _waitingSince = null;
        var reader = Interlocked.Exchange(ref _reader, null);
        if (releases is null) reader?.Dispose();
        else reader?.DisposeForExit(releases);
    }
}
