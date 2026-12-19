using EliteScriptStudio.Diagnostics;
using EliteScriptStudio.RemotePlay;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace EliteScriptStudio.Desktop;

internal sealed record PlayerFeedbackActions(Func<Task<DiagnosticPreview>> Review, Action<string> Draft,
    Func<DiagnosticPreview, Task<string>> Save);

public sealed partial class DesktopXboxPlayer
{
    internal DesktopNarration? Narration { private get; init; }
    private enum Panel { Grip, Rail, Options, Settings, Feedback }
    private Panel _panel;
    private XboxRemoteConnection? _connection;
    private PlayerFeedbackActions? _feedback;
    private DiagnosticPreview? _report;
    private StudioRuntime? _runtime;
    private XboxOverlayNavigation? _navigation;
    private Func<Task>? _changeController;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _refresh, _windowHide;
    private bool _focused, _muted;
    private int _volume = 100, _notice, _reviewId;

    internal void Bind(XboxRemoteConnection connection, StudioRuntime? runtime, PlayerFeedbackActions? feedback,
        Func<Task> changeController)
    {
        _connection = connection;
        _feedback = feedback;
        _runtime = runtime;
        _changeController = changeController;
        var dispatcher = DispatcherQueue;
        _navigation = new(command => dispatcher.TryEnqueue(() => OnController(command)));
        _runtime?.SetPlayerNavigation(_navigation);
    }

    private void Unbind()
    {
        _refresh?.Stop();
        _windowHide?.Stop();
        _overlayTimer?.Stop();
        _changeController = null;
        _navigation?.SetView(false, false);
        _runtime?.SetPlayerNavigation(null);
        _navigation = null; _runtime = null; _feedback = null; _connection = null; _report = null;
    }

    private void InitializeControls()
    {
        _refresh = DispatcherQueue.CreateTimer();
        _refresh.Interval = TimeSpan.FromSeconds(1);
        _refresh.Tick += (_, _) => { if (!_closing && _panel == Panel.Settings) RefreshStats(); };
        foreach (var button in new[] { Grip, Overlays, More, Guide, Dismiss, Sound, Expand, Settings, Feedback, Disconnect,
            Return, Quieter, Louder, Controller, Minimize, Stop, Draft, Save, WindowMinimize, WindowFullScreen, WindowClose })
        {
            button.Click += (_, _) => OnButton(button, _focused && button.FocusState != FocusState.Pointer);
            button.GotFocus += (_, _) =>
            {
                if (!_focused || Narration == null) return;
                var name = AutomationProperties.GetName(button);
                Narration.Focus(string.IsNullOrWhiteSpace(name) ? button.Content as string ?? "" : name);
            };
        }
        foreach (var element in new FrameworkElement[] { Rail, Options, Details, StatusPanel, WindowControls })
            element.SizeChanged += (_, _) => QueueClip();
        // Changing the native video's clip or moving onto a button can raise
        // PointerExited without the mouse actually leaving the corner.
        _windowHide = DispatcherQueue.CreateTimer();
        _windowHide.Interval = TimeSpan.FromMilliseconds(850);
        _windowHide.Tick += (_, _) =>
        {
            if (_closing) { _windowHide.Stop(); return; }
            if (WindowMinimize.IsPressed || WindowFullScreen.IsPressed || WindowClose.IsPressed) return;
            if (PointerInWindowControls()) return;
            ShowWindowControls(false);
        };
        WindowControlHotspot.PointerEntered += (_, _) => ShowWindowControls(true);
        WindowControlHotspot.PointerMoved += (_, _) => ShowWindowControls(true);
        WindowControlHotspot.PointerExited += (_, _) =>
        {
            if (WindowControls.Visibility != Visibility.Visible || _closing) return;
            _windowHide.Stop();
            _windowHide.Start();
        };
        PlayerRoot.PreviewKeyDown += (_, e) =>
        {
            // Gamepad edges come from the selected physical device. Do not
            // allow WinUI to activate a focused button a second time.
            if (_navigation != null && e.OriginalKey is >= VirtualKey.GamepadA and <= VirtualKey.GamepadRightThumbstickLeft)
                e.Handled = true;
        };
    }

    private void ShowWindowControls(bool show)
    {
        if (_closing || WindowControls.Visibility == VisibilityFor(show)) return;
        if (show) _windowHide?.Start();
        else _windowHide?.Stop();
        WindowControls.Visibility = VisibilityFor(show);
        QueueClip();
    }

    private void PlayerActivated(object sender, WindowActivatedEventArgs args)
        => SetPlayerFocus(args.WindowActivationState != WindowActivationState.Deactivated);

    private void SetPlayerFocus(bool focused)
    {
        _focused = focused;
        if (!focused)
        {
            Narration?.Interrupt();
            CancelDrag();
            if (!PointerInWindowControls()) ShowWindowControls(false);
        }
        _navigation?.SetView(_focused, _panel != Panel.Grip);
        if (_focused) LayoutPlayer();
    }

    private Button[] Buttons() => _panel switch
    {
        Panel.Rail => [More, Guide, Grip, Overlays],
        Panel.Options => [Dismiss, Sound, Expand, Settings, Feedback, Disconnect],
        Panel.Settings => [Return, Quieter, Louder, Controller, Minimize, Stop],
        Panel.Feedback => [Return, Draft, Save],
        _ => [Grip, Overlays]
    };

    private Button? Selected() => Buttons().FirstOrDefault(b => b.FocusState != FocusState.Unfocused && b.IsEnabled);

    private void MoveFocus(int step)
    {
        var buttons = Buttons().Where(b => b.IsEnabled && b.Visibility == Visibility.Visible).ToArray();
        if (buttons.Length == 0) return;
        int index = Array.IndexOf(buttons, Selected());
        buttons[index < 0 ? 0 : (index + step + buttons.Length) % buttons.Length].Focus(FocusState.Keyboard);
    }

    private void OnController(PlayerCommand command)
    {
        if (_closing || !_focused) return;
        if (command == PlayerCommand.Open) { ShowPanel(Panel.Rail, true); return; }
        if (_panel == Panel.Grip) return;
        switch (command)
        {
            case PlayerCommand.Previous: MoveFocus(-1); break;
            case PlayerCommand.Next: MoveFocus(1); break;
            case PlayerCommand.Back: Back(true); break;
            case PlayerCommand.Select:
                if (Selected() is { } button) OnButton(button, true);
                else MoveFocus(1);
                break;
        }
    }

    private void Back(bool keyboard)
    {
        var target = _panel switch
        {
            Panel.Feedback => Feedback,
            Panel.Settings => Settings,
            Panel.Options => More,
            _ => Grip
        };
        ShowPanel(_panel switch
        {
            Panel.Feedback or Panel.Settings => Panel.Options,
            Panel.Options => Panel.Rail,
            _ => Panel.Grip
        }, keyboard, target);
    }

    private void ShowPanel(Panel next, bool keyboard = false, Button? target = null)
    {
        if (_closing) return;
        _panel = next;
        _navigation?.SetView(_focused, next != Panel.Grip);
        _notice++;
        StatusPanel.Visibility = Visibility.Collapsed;
        Rail.Visibility = VisibilityFor(next is Panel.Grip or Panel.Rail);
        More.Visibility = Guide.Visibility = VisibilityFor(next == Panel.Rail);
        AutomationProperties.SetName(Grip, next == Panel.Grip ? "Show streaming controls" : "Hide streaming controls");
        Options.Visibility = VisibilityFor(next == Panel.Options);
        Details.Visibility = VisibilityFor(next is Panel.Settings or Panel.Feedback);
        ContentScroller.Visibility = VisibilityFor(next == Panel.Settings);
        FeedbackPanel.Visibility = VisibilityFor(next == Panel.Feedback);
        Heading.Text = next == Panel.Feedback ? "Streaming feedback" : "Streaming settings";
        if (next == Panel.Settings) { RefreshStats(); _refresh?.Start(); }
        else _refresh?.Stop();
        _reviewId++;
        _report = null;
        Report.Text = "";
        if (next == Panel.Feedback) LoadFeedback(_reviewId);
        LayoutPlayer();
        if (keyboard) (target ?? Buttons()[0]).Focus(FocusState.Keyboard);
    }

    private static Visibility VisibilityFor(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private async void OnButton(Button button, bool keyboard)
    {
        if (_closing || !button.IsEnabled) return;
        try
        {
            if (button == Grip) ShowPanel(_panel == Panel.Grip ? Panel.Rail : Panel.Grip, keyboard);
            else if (button == Overlays) ToggleDetectionBoxes();
            else if (button == More) ShowPanel(Panel.Options, keyboard);
            else if (button == Dismiss) ShowPanel(Panel.Grip, keyboard);
            else if (button == Guide)
            {
                if (_connection?.Peer is not { } peer) { ShowNotice("Wait for the console to connect."); return; }
                Guide.IsEnabled = false;
                try
                {
                    if (await peer.PressGuideAsync()) ShowPanel(Panel.Grip);
                    else ShowNotice("Xbox Guide is unavailable. Check the controller connection.");
                }
                finally { if (!_closing) Guide.IsEnabled = true; }
            }
            else if (button == Sound) SetVolume(_volume == 0 ? 10 : _volume, !_muted);
            else if (button == Expand || button == WindowFullScreen) ToggleFullScreen();
            else if (button == Settings) ShowPanel(Panel.Settings, keyboard);
            else if (button == Feedback) ShowPanel(Panel.Feedback, keyboard);
            else if (button == Disconnect || button == WindowClose) CloseRequested?.Invoke();
            else if (button == Return) Back(keyboard);
            else if (button == Quieter || button == Louder)
            {
                int volume = Math.Clamp(_volume + (button == Louder ? 10 : -10), 0, 100);
                SetVolume(volume, volume == 0);
            }
            else if (button == Controller && _changeController != null)
            {
                await _changeController();
                if (!_closing) RefreshStats();
            }
            else if (button == Minimize || button == WindowMinimize)
            {
                ShowWindowControls(false);
                if (FullScreen) ToggleFullScreen();
                ShowPanel(Panel.Grip);
                _windowed.Minimize();
            }
            else if (button == Stop) StopRequested?.Invoke();
            else if (_report is { } report && _feedback is { } feedback)
            {
                report.Check(report.Id);
                if (button == Draft) feedback.Draft(report.Draft(report.Id, consent: true));
                else if (button == Save) ShowNotice(await feedback.Save(report));
            }
        }
        catch (Exception)
        {
            ShowNotice(button == Save || button == Draft ? "Could not share this report. Review a fresh copy and try again."
                : "Could not complete the action. Check the stream and try again.");
        }
    }

    private void UpdateFullScreen()
    {
        ExpandIcon.Visibility = WindowExpandIcon.Visibility = VisibilityFor(!FullScreen);
        RestoreIcon.Visibility = WindowRestoreIcon.Visibility = VisibilityFor(FullScreen);
        string action = FullScreen ? "Restore player window" : "Enter full screen";
        AutomationProperties.SetName(WindowFullScreen, action);
        ToolTipService.SetToolTip(WindowFullScreen, action + " (F11)");
        ExpandText.Text = FullScreen ? "Exit full screen" : "Full screen";
        AutomationProperties.SetName(Expand, ExpandText.Text);
        ToolTipService.SetToolTip(Expand, ExpandText.Text + " (F11)");
    }

    private void SetVolume(int volume, bool muted)
    {
        if (_connection?.Peer?.SetPlaybackVolume(volume, muted) != true)
        { ShowNotice("Wait for game audio to connect."); return; }
        _volume = volume;
        _muted = muted;
        DesktopAnnouncement.Update(VolumeLabel, ContentScroller,
            $"Game volume   {volume}%" + (muted ? "  ·  Muted" : ""));
        if (_focused) Narration?.Announce(muted ? "Game audio muted." : $"Game volume {volume} percent.");
        SoundIcon.Visibility = VisibilityFor(!muted);
        MutedIcon.Visibility = VisibilityFor(muted);
        SoundText.Text = muted ? "Unmute game audio" : "Mute game audio";
        AutomationProperties.SetName(Sound, SoundText.Text);
        ToolTipService.SetToolTip(Sound, SoundText.Text);
        QueueClip();
    }

    private void RefreshStats()
    {
        bool attached = _connection?.ControllerAttached == true;
        var input = _runtime?.Latest?.Input;
        var action = attached ? "Disconnect controller" : "Connect controller";
        if (!Equals(Controller.Content, action)) Controller.Content = action;
        Controller.IsEnabled = attached || (input?.NavigationConnected == true && _connection?.Peer != null);
        var connection = input?.NavigationConnected == true ? input?.Device?.Transport ?? "Ready" : "No gamepad";
        if (_focused && connection != ControllerState.Text && ContentScroller.Visibility == Visibility.Visible)
            Narration?.Announce(input?.NavigationConnected == true ? "Controller connected." : "No gamepad.");
        DesktopAnnouncement.Update(ControllerState, ContentScroller, connection);
        var data = _connection?.Stats;
        var values = new List<string>();
        if (data is { Width: > 0, Height: > 0 }) values.Add($"{data.Width} × {data.Height}");
        if (data?.DecodedFps is double fps) values.Add($"{fps:0} fps");
        if (data?.RttMs is double rtt) values.Add($"{rtt:0} ms round trip");
        Stats.Text = values.Count > 0 ? string.Join("   ·   ", values) : "Waiting for stream statistics";
    }

    private async void LoadFeedback(int id)
    {
        Draft.Visibility = Visibility.Collapsed;
        Save.IsEnabled = false;
        DesktopAnnouncement.Update(Consent, FeedbackPanel, "Preparing a preview…");
        if (_feedback is null) { DesktopAnnouncement.Update(Consent, FeedbackPanel, "Feedback is unavailable."); return; }
        try
        {
            var report = await _feedback.Review();
            if (_closing || id != _reviewId) return;
            _report = report;
            DesktopAnnouncement.Update(Consent, FeedbackPanel, report.Recipient is { } recipient
                ? $"Review the report, then add your feedback in a draft to {recipient}. You choose whether to send it. Your email address will be visible to the recipient."
                : "You can save a copy for support. Nothing is sent automatically.");
            Report.Text = report.Json.Replace("\n", "\r\n");
            Draft.Visibility = VisibilityFor(report.Recipient != null);
            Save.IsEnabled = true;
        }
        catch (Exception) { if (!_closing && id == _reviewId) DesktopAnnouncement.Update(Consent, FeedbackPanel, "The report could not be prepared. Try again."); }
    }

    private async void ShowNotice(string text)
    {
        if (_closing) return;
        var id = ++_notice;
        bool wasHidden = StatusPanel.Visibility != Visibility.Visible;
        StatusPanel.Visibility = Visibility.Visible;
        DesktopAnnouncement.Update(StatusText, StatusPanel, text, repeat: wasHidden);
        QueueClip();
        await Task.Delay(3200);
        if (_closing || id != _notice) return;
        StatusPanel.Visibility = Visibility.Collapsed;
        QueueClip();
    }
}
