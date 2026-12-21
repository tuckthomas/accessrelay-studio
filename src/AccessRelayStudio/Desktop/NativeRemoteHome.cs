using System.Runtime.InteropServices;
using AccessRelayStudio.RemotePlay;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AccessRelayStudio.Desktop;

/// <summary>Optional native surface. The desktop host remains the sole owner of playback and input.</summary>
internal sealed class NativeRemoteHome
{
    private readonly DesktopVisionService _vision;
    private readonly Func<Task> _stop;
    private readonly Action _prepareInput;
    private readonly DispatcherQueueTimer _timer;
    private readonly TextBlock _account = new() { TextWrapping = TextWrapping.Wrap, FontSize = 16 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 16 };
    private readonly ComboBox _consoles = new() { Header = "Home console", HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Choose a console" };
    private readonly CheckBox _cpu = new() { Content = "Use CPU color conversion on the next connection" };
    private readonly Button _open, _stopAll, _sign, _refresh, _connect, _controller, _cancel, _player;
    private IReadOnlyList<XboxConsole> _items = [];
    private bool _busy, _stopping, _refreshing, _updatingList;
    private string _error = "";
    internal ScrollViewer View { get; }
    internal bool Visible => View.Visibility == Visibility.Visible;

    internal NativeRemoteHome(DesktopVisionService vision, Func<Task> open, Action prepareInput, Func<Task> stop,
        Action<bool> saveCpu, Action<string> narrateFocus)
    {
        _vision = vision; _stop = stop; _prepareInput = prepareInput;
        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.Tick += (_, _) => Update();
        var body = new StackPanel { Spacing = 18, Padding = new Thickness(36), MaxWidth = 780,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        View = new ScrollViewer { Content = body, Visibility = Visibility.Collapsed, IsTabStop = false };
        body.Children.Add(new TextBlock { Text = "Xbox Remote Play", TextWrapping = TextWrapping.Wrap, FontSize = 32 });
        body.Children.Add(_account);
        var rows = new List<StackPanel>();
        StackPanel Row()
        {
            var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            rows.Add(group);
            body.Children.Add(group);
            return group;
        }
        Button Add(StackPanel group, string text, Func<Task> action, bool emergency = false)
        {
            var button = new Button { Content = text, FontSize = 16 };
            button.GotFocus += (_, _) => narrateFocus(button.Content as string ?? text);
            button.Click += async (_, _) => await RunAsync(action, emergency);
            group.Children.Add(button);
            return button;
        }
        var tools = Row();
        _open = Add(tools, "Open Studio", open);
        _stopAll = Add(tools, "Stop All", _stop, emergency: true);
        _stopAll.KeyboardAccelerators.Add(new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.F9 });
        _cancel = Add(tools, "Cancel", () => vision.PlayerCommandAsync("xboxCancel"), emergency: true);
        var account = Row();
        _sign = Add(account, "Sign in", () => vision.PlayerCommandAsync(vision.Player.SignedIn ? "xboxSignOut" : "xboxSignIn"));
        _refresh = Add(account, "Refresh consoles", RefreshAsync);
        AutomationProperties.SetName(_consoles, "Home console");
        _consoles.GotFocus += (_, _) => narrateFocus("Home console");
        _consoles.SelectionChanged += (_, _) =>
        {
            int index = _consoles.SelectedIndex;
            if (_updatingList || !_consoles.IsEnabled || index < 0 || index >= _items.Count) return;
            try { _vision.SelectXboxConsole(_items[index].Id); _error = ""; }
            catch (InvalidOperationException error) { _error = error.Message; }
            Update();
        };
        body.Children.Add(_consoles);
        var playback = Row();
        _connect = Add(playback, "Connect", ConnectAsync);
        _controller = Add(playback, "Connect controller", ControllerAsync);
        _player = Add(playback, "Show player", () => vision.PlayerCommandAsync("xboxShowPlayer"));
        _cpu.GotFocus += (_, _) => narrateFocus($"{_cpu.Content}, {(_cpu.IsChecked == true ? "on" : "off")}.");
        _cpu.Click += async (_, _) => await RunAsync(() =>
        {
            bool enabled = _cpu.IsChecked == true;
            saveCpu(enabled); vision.XboxCpuConversion = enabled;
            return Task.CompletedTask;
        });
        body.Children.Add(_cpu);
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        body.Children.Add(_status);
        View.SizeChanged += (_, args) =>
        {
            var orientation = args.NewSize.Width < 620 ? Orientation.Vertical : Orientation.Horizontal;
            foreach (var row in rows) row.Orientation = orientation;
        };
    }

    internal async Task ShowAsync()
    {
        View.Visibility = Visibility.Visible;
        _error = "";
        if (!DesktopEnvironment.XboxUnavailable && !_vision.Player.Direct)
            await RunAsync(() => _vision.PlayerCommandAsync("captureMode", "xbox"));
        else _vision.DiscoverXboxIfNeeded();
        Update();
        _open.Focus(FocusState.Keyboard);
    }

    // After switching back from the player Windows can leave keyboard focus on
    // the outer HWND. WinUI shortcuts and Tab need a focused XAML control.
    [DllImport("user32.dll")] private static extern nint GetFocus();
    internal void RestoreKeyboardFocus(nint owner)
    {
        if (Visible && owner != 0 && GetFocus() == owner)
            (_open.IsEnabled ? _open : _stopAll).Focus(FocusState.Keyboard);
    }

    internal void Hide()
    {
        _timer.Stop();
        View.Visibility = Visibility.Collapsed;
    }

    private async Task RunAsync(Func<Task> command, bool emergency = false)
    {
        if (_stopping || (_busy && !emergency)) return;
        if (emergency) _stopping = true; else _busy = true;
        _error = "";
        try { Update(); await command(); }
        catch (OperationCanceledException) { _error = "The operation was cancelled."; }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.Conflict)
        { _error = "Another Remote Play session is active. End that session, then choose Connect again."; }
        catch (HttpRequestException error) when (error.StatusCode == null)
        { _error = "Xbox could not be reached. Check your connection and try again."; }
        catch (DllNotFoundException)
        { _error = "Install the complete x64 GStreamer runtime, restart Studio and choose Connect."; }
        catch (Exception error) { _error = error.Message; }
        finally
        {
            if (emergency) _stopping = false; else _busy = false;
            if (Visible) Update();
        }
    }

    private async Task ControllerAsync()
    {
        if (!_vision.Player.Controller) _prepareInput();
        await _vision.PlayerCommandAsync(_vision.Player.Controller ? "xboxControllerDisconnect" : "connectOutput");
    }

    private async Task RefreshAsync()
    {
        _refreshing = true;
        try { Update(); await _vision.PlayerCommandAsync("xboxRefresh"); }
        finally { _refreshing = false; }
    }

    private Task ConnectAsync() => _vision.PlayerCommandAsync(_vision.Player.Connected ? "xboxDisconnect" : "xboxConnect");

    private void Update()
    {
        var state = _vision.Player;
        bool isolated = DesktopEnvironment.XboxUnavailable;
        bool enabled = !_busy && !_stopping;
        bool available = enabled && !isolated && state.Direct && !state.Closing;
        _account.Text = isolated ? "Isolated verification · Xbox account access is off"
            : !state.SignedIn ? "Sign in to find your home consoles."
            : state.LastDiscovery is { } checkedAt ? $"Signed in to Xbox. Consoles last checked {checkedAt:g}."
            : "Signed in to Xbox.";
        _open.IsEnabled = enabled;
        _sign.Content = state.SignedIn ? "Sign out" : "Sign in";
        _sign.IsEnabled = available && !state.Connected;
        _refresh.IsEnabled = available && state.SignedIn && !state.Connected && !state.Discovering;
        _cancel.Visibility = (_busy || state.Discovering) && !isolated ? Visibility.Visible : Visibility.Collapsed;
        _updatingList = true;
        try
        {
            if (!ReferenceEquals(state.Consoles, _items))
            {
                _items = state.Consoles;
                _consoles.Items.Clear();
                foreach (var console in _items) _consoles.Items.Add(console.Name + " · " + console.PowerState);
            }
            int current = _consoles.SelectedIndex;
            if ((current >= 0 && current < _items.Count ? _items[current].Id : null) != state.Selected)
                _consoles.SelectedIndex = _items.ToList().FindIndex(item => item.Id == state.Selected);
        }
        finally { _updatingList = false; }
        // Keep the last list selectable during discovery. Lock it while connecting
        // so changing the selected row cannot redirect a connection in progress.
        _consoles.IsEnabled = state.SignedIn && !state.Connected && !state.Closing && _items.Count > 0 && (enabled || _refreshing && !_stopping);
        _connect.Content = state.Connected ? "Disconnect" : "Connect";
        _connect.IsEnabled = available && (state.Connected || state.SignedIn && state.Selected != null && !state.Discovering);
        _controller.Content = state.Controller ? "Disconnect controller" : "Connect controller";
        _controller.IsEnabled = _player.IsEnabled = available && state.Connected;
        _cpu.IsChecked = _vision.XboxCpuConversion;
        _cpu.IsEnabled = enabled && !state.Connected;
        string message = _error.Length > 0 ? _error
            : state.Prompt is { } prompt ? "Enter " + prompt.Code + " on the Microsoft sign-in page."
            : _stopping ? "Stopping playback and input…"
            : _refreshing || state.Discovering ? _items.Count == 0 ? "Checking consoles…" : "Checking consoles. You can select a console while the list refreshes."
            : _busy ? "Working…"
            : isolated ? "Open Studio to use the editor with isolated settings."
            : state.Message;
        DesktopAnnouncement.Update(_status, View, message);
        if (_busy || state.Connected || state.Discovering || state.Closing) { if (!_timer.IsRunning) _timer.Start(); }
        else _timer.Stop();
    }
}
