using Microsoft.UI.Xaml;

namespace AccessRelayStudio;

public partial class App : Microsoft.UI.Xaml.Application
{
    private DesktopWindow? _window;
    // The OS releases the channel lease on process exit, including a crash.
    private FileStream? _publishLease;

    public App()
    {
        if (BuildInfo.Experimental)
        {
            AppContext.SetSwitch("AccessRelayStudio.Experimental", true);
            AppContext.SetData(Core.StudioDataPaths.RootKey, Desktop.DesktopEnvironment.DataDirectory(""));
        }
        InitializeComponent();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "MessageBoxW",
        ExactSpelling = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int ShowBusy(nint owner, string message, string title, uint type);

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (BuildInfo.Experimental && !AcquirePublishedAppLease())
        {
            ShowBusy(0, "Experimental is being updated or its installation is unavailable. Wait for publishing to finish before reopening Studio.",
                BuildInfo.ProductName, 0x30);
            Exit();
            return;
        }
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
        if (BuildInfo.Experimental)
        {
            // DesktopWindow field initializers can restore narration before
            // the controller and media sessions have started.
            try { _ = RemotePlay.RustMediaEngineNative.CheckAbi(); }
            catch (Exception error)
            {
                ShowBusy(0, "Experimental could not load its native engine. Republish Experimental and try again.\n\n" + error.Message,
                    BuildInfo.ProductName, 0x10);
                Exit();
                return;
            }
        }
        _window = new DesktopWindow();
        Desktop.DesktopEnvironment.Present(_window);
    }

    private bool AcquirePublishedAppLease()
    {
        if (_publishLease is not null) return true;
        var app = new DirectoryInfo(AppContext.BaseDirectory);
        if (!app.Name.Equals("App", StringComparison.OrdinalIgnoreCase) ||
            app.Parent is not { } channel || !channel.Name.Equals("Experimental", StringComparison.OrdinalIgnoreCase))
            return true; // Developer and verification outputs have no publisher.
        try
        {
            _publishLease = File.Open(Path.Combine(channel.FullName, "publish.lock"),
                FileMode.Open, FileAccess.Read, FileShare.Read);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
