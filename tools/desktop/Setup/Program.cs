using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AccessRelayStudioSetup;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupWindow());
    }
}

internal sealed class SetupWindow : Form
{
    private sealed class Status : Label
    {
        internal void Announce(string message)
        {
            Text = message;
            AccessibilityNotifyClients(AccessibleEvents.NameChange, -1);
        }
    }

    private readonly Status _status = new() { AutoSize = true, AccessibleRole = AccessibleRole.StatusBar, UseMnemonic = false };
    private readonly CheckBox _media = new() { Text = "Include &Xbox Remote Play (GStreamer)", Checked = true, AutoSize = true };
    private readonly Button _install = new() { Text = "&Install", AutoSize = true, MinimumSize = new Size(112, 40) };
    private readonly Button _cancel = new() { Text = "&Cancel", AutoSize = true, MinimumSize = new Size(112, 40) };
    private CancellationTokenSource _operation;
    private string _installed;

    internal SetupWindow()
    {
        Text = "Install AccessRelay Studio";
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 11);
        AutoScaleMode = AutoScaleMode.Font;
        AutoScroll = true;
        ClientSize = new Size(540, 322);
        MinimumSize = new Size(380, 240);
        var stack = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(18), TabIndex = 0
        };
        var message = new Label
        {
            Text = "Setup adds Studio to your Start menu. It installs Microsoft WebView2 and Visual C++ if needed. Windows may ask for administrator approval.",
            AutoSize = true, Margin = new Padding(3, 3, 3, 14)
        };
        _status.Margin = new Padding(3, 16, 3, 16);
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        actions.Controls.AddRange(new Control[] { _install, _cancel });
        stack.Controls.AddRange(new Control[] { message, _media, _status, actions });
        Controls.Add(stack);
        void ResizeText()
        {
            var width = Math.Max(200, ClientSize.Width - stack.Padding.Horizontal - 36);
            message.MaximumSize = _status.MaximumSize = _media.MaximumSize = actions.MaximumSize = new Size(width, 0);
        }
        ResizeText();
        ClientSizeChanged += (_, _) => ResizeText();
        CancelButton = _cancel;
        AcceptButton = _install;
        _install.Click += async (_, _) => await StartAsync();
        _cancel.Click += (_, _) => Close();
        FormClosing += (_, e) =>
        {
            if (_operation == null || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            _operation.Cancel();
            _cancel.Enabled = false;
            _status.Announce("Cancelling after the current component finishes…");
        };
    }

    private async Task StartAsync()
    {
        if (_operation != null) return;
        if (_installed != null)
        {
            try
            {
                Process.Start(new ProcessStartInfo(_installed) { WorkingDirectory = Path.GetDirectoryName(_installed), UseShellExecute = true })?.Dispose();
                Close();
            }
            catch (Exception error) { _status.Announce(error.Message); }
            return;
        }
        bool media = _media.Checked;
        _install.Enabled = _media.Enabled = false;
        _operation = new CancellationTokenSource();
        var token = _operation.Token;
        bool reboot = false;
        var progress = new Progress<string>(text => { if (!token.IsCancellationRequested && _operation != null) _status.Announce(text); });
        try
        {
            _installed = await Task.Run(() => Installation.Install(media, progress, token, out reboot));
            bool linked;
            try { linked = Installation.AddStartMenuShortcut(_installed); }
            catch (Exception) { linked = false; }
            _media.Visible = false;
            _cancel.Text = "&Close";
            _install.Text = "&Open Studio";
            _status.Announce((linked ? "Studio is installed." : "Studio is installed at " + _installed + ".") +
                (reboot ? " Windows needs a restart to finish installing a component." : ""));
            if (reboot) AcceptButton = _cancel;
        }
        catch (OperationCanceledException) { _status.Announce("Setup cancelled. Components already installed will stay in place."); }
        catch (Exception error) { _status.Announce("Setup could not finish. " + error.Message); }
        finally
        {
            _operation.Dispose();
            _operation = null;
            _install.Enabled = _cancel.Enabled = true;
            _media.Enabled = _installed == null;
            if (reboot && _installed != null) _cancel.Focus();
            else _install.Focus();
        }
    }
}
