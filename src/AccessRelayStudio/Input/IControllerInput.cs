using EliteScriptStudio.Core;

namespace EliteScriptStudio.Input;

internal interface IControllerInput : IDisposable
{
    // Optional. Readers without topology notifications retain the normal polling cadence.
    WaitHandle? DeviceChanged => null;
    ControllerSample Poll();
    // Called once by the polling thread after its last read and before HWND cleanup.
    void EndPolling() { }
    void SelectDevice(string? id);
    void SetVirtualOutputActive(bool active);
    CoPilotSettings CoPilotSettings => new();
    void ConfigureCoPilot(CoPilotSettings settings) => throw new InvalidOperationException("Co-pilot input is unavailable in this host.");
    Action<double>? CreateVibrationSink(long connectionVersion) => null;
}
