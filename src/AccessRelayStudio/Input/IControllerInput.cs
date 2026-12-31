using AccessRelayStudio.Core;

namespace AccessRelayStudio.Input;

internal interface IControllerInput : IDisposable
{
    // Optional. Readers without topology notifications retain the normal polling cadence.
    WaitHandle? DeviceChanged => null;
    ControllerSample Poll();
    // Called once by the polling thread after its last read and before HWND cleanup.
    void EndPolling() { }
    // On process exit only, a reader may separate its final native Release from
    // device and callback cleanup. Both phases still run on the polling thread.
    void EndPollingForExit(List<Action> releases) => EndPolling();
    void SelectDevice(string? id);
    void SetVirtualOutputActive(bool active);
    GameSwitchInput? Switches => null;
    CoPilotSettings CoPilotSettings => new();
    void ConfigureCoPilot(CoPilotSettings settings) => throw new InvalidOperationException("Co-pilot input is unavailable in this host.");
    Action<double>? CreateVibrationSink(long connectionVersion) => null;
}
