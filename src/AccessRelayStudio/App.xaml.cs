using Microsoft.UI.Xaml;

namespace AccessRelayStudio;

public partial class App : Microsoft.UI.Xaml.Application
{
    private DesktopWindow? _window;

    public App()
    {
        if (BuildInfo.Experimental)
        {
            AppContext.SetSwitch("AccessRelayStudio.Experimental", true);
        }
        InitializeComponent();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "MessageBoxW",
        ExactSpelling = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int ShowBusy(nint owner, string message, string title, uint type);

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (BuildInfo.Experimental && !Desktop.DesktopEnvironment.IsVerification)
        {
            // Both builds use the same physical devices. Never take them from a running session.
            var peers = System.Diagnostics.Process.GetProcessesByName("AccessRelayStudio");
            try
            {
                if (peers.Any(process => process.Id != Environment.ProcessId))
                {
                    ShowBusy(0, "Close the running Studio session before opening Experimental.",
                        BuildInfo.ProductName, 0x30);
                    Exit();
                    return;
                }
            }
            finally { foreach (var peer in peers) peer.Dispose(); }
        }
        _window = new DesktopWindow();
        Desktop.DesktopEnvironment.Present(_window);
    }
}
