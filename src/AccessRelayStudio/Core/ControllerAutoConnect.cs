namespace AccessRelayStudio.Core;

/// <summary>Decides when a controller that has just become available should start on its own.</summary>
/// <remarks>Each arrival is used once, so stopping the controller keeps it stopped until it connects again.</remarks>
internal sealed class ControllerAutoConnect
{
    // Attaching or removing the virtual controller can hide the physical one for a moment.
    internal const long MinimumAbsenceMs = 1000;
    private long? _absentSince;
    private bool _arrival = true;

    /// <param name="blocked">True while a recording owns the controller. The arrival is kept for later.</param>
    internal bool Observe(bool enabled, bool connected, bool running, bool blocked, long nowMs)
    {
        if (running) { _arrival = false; _absentSince = null; return false; }
        if (!connected)
        {
            _absentSince ??= nowMs;
            if (nowMs - _absentSince >= MinimumAbsenceMs) _arrival = true;
            return false;
        }
        _absentSince = null;
        // A controller that was already here when the option was turned on waits for the next connection.
        if (!enabled) { _arrival = false; return false; }
        if (!_arrival || blocked) return false;
        _arrival = false;
        return true;
    }
}
