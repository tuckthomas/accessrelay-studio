using System.Diagnostics;
using Windows.Gaming.Input;

namespace EliteScriptStudio.Input;

internal interface IGameInputReader : IDisposable
{
    bool IsBound { get; }
    void Bind(HardwareId? hardware);
    bool TryRead(out GamepadReading reading);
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

    public void Refresh(HardwareId identity, bool hidOpen, bool hasReport, long now)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (hasReport)
        {
            Reset();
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
