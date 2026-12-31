using AccessRelayStudio.Core;
using System.Diagnostics;
using AccessRelayStudio.Diagnostics;
using AccessRelayStudio.RemotePlay;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace AccessRelayStudio.Desktop;

internal sealed record PlayerFeedbackActions(Func<Task<DiagnosticPreview>> Review, Action<string> Draft,
    Func<DiagnosticPreview, Task<string>> Save);

public sealed partial class DesktopXboxPlayer
{
    internal DesktopNarration? Narration { private get; init; }
    internal Func<Task>? ReconnectRequested { private get; init; }
    private enum Panel { Grip, Rail, Options, Settings, Advanced, VideoChoices, Feedback, PosePrompt, PluginMenu }
    private Panel _panel, _returnPanelFromModal = Panel.PluginMenu;
    private XboxRemoteConnection? _connection;
    private PlayerFeedbackActions? _feedback;
    private DiagnosticPreview? _report;
    private StudioRuntime? _runtime;
    private XboxOverlayNavigation? _navigation;
    private Func<bool, Task>? _changeController;
    private bool _changingController, _settingsConnect, _disconnected, _reconnecting;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _refresh, _splashTimer;
    private long _splashStartedAt;
    private double _splashFillProgress = 0.08;
    private bool _focused, _muted;
    private int _volume = 100, _notice, _pluginNotice, _reviewId;

    internal void Bind(XboxRemoteConnection connection, StudioRuntime? runtime, PlayerFeedbackActions? feedback,
        Func<XboxVideoPreferences, bool> saveVideo, Func<bool, Task> changeController)
    {
        _disconnected = false;
        _reconnecting = false;
        DisconnectedModal.Visibility = Visibility.Collapsed;
        _connection = connection;
        _savedVideo = connection.Video;
        _saveVideo = saveVideo;
        _feedback = feedback;
        _runtime = runtime;
        _changeController = changeController;
        var dispatcher = DispatcherQueue;
        _navigation = new(command => dispatcher.TryEnqueue(() => OnController(command)));
        _runtime?.SetPlayerNavigation(_navigation);
        connection.TitleChanged += OnTitleChanged;
        ShowPanel(Panel.Grip);
        StartSplash();
        RefreshPluginMenuState();
        RefreshPlayerState();
        if (connection.Peer?.Title is not null) _ = ObserveTitle?.Invoke();
        _refresh?.Start();
    }

    private void OnTitleChanged(XboxTitleInfo title)
    {
        if (!_closing) DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing) return;
            _ = ObserveTitle?.Invoke();
            // Update both docked and floating launchers even if activation was
            // skipped because capture or an edit is in progress.
            RefreshPlayerState();
            LayoutPlayer();
        });
    }

    internal void ShowDisconnected(string? message)
    {
        if (_closing) return;
        _reconnecting = false;
        _disconnected = true;
        HidePluginNotice();
        Unbind();
        DetachVideo();
        _videoWidth = _videoHeight = 0;
        _showRegions = _showPose = _showGuides = false;
        SubjectBox.Visibility = FeedbackBox.Visibility = SignalBox.Visibility = PoseCanvas.Visibility = Visibility.Collapsed;
        OverlayOn.Visibility = PoseOverlayOn.Visibility = Visibility.Collapsed;
        OverlayText.Text = "Show boundary boxes";
        PoseOverlayText.Text = "Show pose overlay";
        SplashOverlay.Visibility = Visibility.Collapsed;
        Rail.Visibility = Options.Visibility = Details.Visibility = PluginMenu.Visibility =
            PoseModal.Visibility = ControllerPrompt.Visibility = PluginNotice.Visibility = StatusPanel.Visibility =
            StrokeCaptureHud.Visibility = Visibility.Collapsed;
        DisconnectedMessage.Text = string.IsNullOrWhiteSpace(message)
            ? "Xbox Remote Play ended unexpectedly. Choose Reconnect to start a new session."
            : message;
        ReconnectPlayer.IsEnabled = CloseDisconnected.IsEnabled = true;
        DisconnectedModal.Visibility = Visibility.Visible;
        LayoutPlayer();
        if (_focused) ReconnectPlayer.Focus(FocusState.Keyboard);
    }

    internal Func<Task>? ObserveTitle { private get; init; }
    private bool _automaticMenu;

    internal bool ShowAutomaticMenu()
    {
        if (_closing || _disconnected || _panel != Panel.Grip || ReadPluginMenu?.Invoke() is null) return false;
        if (_pluginUndocked) { RefreshPluginMenuState(); return true; }
        // An automatically displayed menu must not consume the game's controller input.
        ShowPanel(Panel.PluginMenu, automatic: true);
        return _automaticMenu;
    }

    internal void HideAutomaticMenu()
    {
        if (_automaticMenu) ShowPanel(Panel.Grip);
    }

    private void Unbind()
    {
        HideStreamOverlay();
        RestoreGuideCursor();
        _refresh?.Stop();
        _splashTimer?.Stop();
        _overlayTimer?.Stop();
        PoseOverlayToggled?.Invoke(false);
        DisposePluginMenu();
        _changeController = null;
        _saveVideo = null;
        _navigation?.SetView(false, false);
        _runtime?.SetPlayerNavigation(null);
        _navigation = null; _runtime = null; _feedback = null;
        if (_connection is { } previousConnection) previousConnection.TitleChanged -= OnTitleChanged;
        _connection = null; _report = null;
    }

    private void InitializeControls()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AccessRelayStudio.png");
        if (File.Exists(iconPath)) SplashIcon.Source = new BitmapImage(new Uri(iconPath));
        _refresh = DispatcherQueue.CreateTimer();
        _refresh.Interval = TimeSpan.FromSeconds(1);
        _refresh.Tick += (_, _) => { if (!_closing) RefreshPlayerState(); };
        InitializePluginMenu();
        Guide.LostFocus += (_, _) => RestoreGuideCursor();
        foreach (var button in new[] { Grip, PluginButton, PluginQuickButton, PluginQuickDropdown, CompanionButton, MovementButton, PluginMenuClose, More, Guide, Dismiss, Sound, Expand, Overlays, PoseOverlays, Settings, Feedback,
            Disconnect, Return, Quieter, Louder, ResolutionPicker, RatePicker, DecoderPicker,
            Advanced, CaptionsToggle, StreamStatsToggle, StreamBufferPicker, AudioBufferPicker,
            Choice0, Choice1, Choice2, Choice3, Controller, ConnectController, Minimize, Stop, Draft, Save,
            PoseModalCancel, PoseModalEnable, CloseDisconnected, ReconnectPlayer })
        {
            button.Click += (_, _) => OnButton(button, _focused && button.FocusState != FocusState.Pointer);
            button.GotFocus += (_, _) =>
            {
                if (!_focused || Narration == null) return;
                var name = AutomationProperties.GetName(button);
                Narration.Focus(string.IsNullOrWhiteSpace(name) ? button.Content as string ?? "" : name);
            };
        }
        foreach (var element in new FrameworkElement[] { Rail, Options, Details, PluginMenu, StatusPanel, ControllerPrompt, PluginNotice, StrokeCaptureHud, PoseModalCard, DisconnectedModalCard, SplashOverlay })
            element.SizeChanged += (_, _) => QueueClip();
        PlayerRoot.PreviewKeyDown += (_, e) =>
        {
            // Gamepad edges come from the selected physical device. Do not
            // allow WinUI to activate a focused button a second time.
            if (_navigation != null && e.OriginalKey is >= VirtualKey.GamepadA and <= VirtualKey.GamepadRightThumbstickLeft)
                e.Handled = true;
        };
    }

    private void PlayerActivated(object sender, WindowActivatedEventArgs args)
        => SetPlayerFocus(args.WindowActivationState != WindowActivationState.Deactivated);

    private bool HasActiveFlyout => (_quickFlyoutButtons ?? _pluginMenuRenderer?.ActiveFlyoutButtons) is { Count: > 0 };

    private void SetPlayerFocus(bool focused)
    {
        _focused = focused;
        if (!focused && !HasActiveFlyout)
        {
            RestoreGuideCursor();
            Narration?.Interrupt();
            CancelDrag();
        }
        _navigation?.SetView(_focused || HasActiveFlyout, _panel != Panel.Grip && !_automaticMenu);
        if (_focused) LayoutPlayer();
    }

    private Button[] Buttons() => _disconnected ? [CloseDisconnected, ReconnectPlayer] : _panel switch
    {
        Panel.Rail => [More, Guide, Grip, PluginButton, PluginQuickButton, PluginQuickDropdown, CompanionButton, MovementButton, ConnectController],
        Panel.Options => [Dismiss, Sound, Expand, Settings, Feedback, Disconnect],
        Panel.PluginMenu => [PluginButton, PluginQuickButton, PluginQuickDropdown, CompanionButton, MovementButton, Grip, PluginMenuClose, Overlays, PoseOverlays, .. PluginMenuFocusTargets()],
        Panel.Settings => [Return, Quieter, Louder, ResolutionPicker, RatePicker, DecoderPicker, Advanced, CaptionsToggle, StreamStatsToggle, Controller, Minimize, Stop],
        Panel.Advanced => [Return, StreamBufferPicker, AudioBufferPicker],
        Panel.VideoChoices => [Return, .. ChoiceButtons],
        Panel.Feedback => [Return, Draft, Save],
        Panel.PosePrompt => [PoseModalCancel, PoseModalEnable],
        _ => [Grip, PluginButton, PluginQuickButton, PluginQuickDropdown, CompanionButton, MovementButton]
    };

    private Button? Selected() => Buttons().FirstOrDefault(b => b.FocusState != FocusState.Unfocused && b.IsEnabled);

    private void MoveFocus(int step)
    {
        var buttons = Buttons().Where(b => b.IsEnabled && b.Visibility == Visibility.Visible).ToArray();
        RestoreGuideCursor();
        if (buttons.Length == 0) return;
        int index = Array.IndexOf(buttons, Selected());
        buttons[index < 0 ? 0 : (index + step + buttons.Length) % buttons.Length].Focus(FocusState.Keyboard);
    }

    private void OnController(PlayerCommand command)
    {
        if (_closing || (!_focused && !HasActiveFlyout)) return;
        if (command == PlayerCommand.ToggleGuide)
        {
            if (_panel == Panel.Grip || _automaticMenu)
            {
                ShowPanel(Panel.Rail, true, Guide);
                HoverElementCenter(Guide);
            }
            else
            {
                _pluginMenuRenderer?.CollapseDropdowns();
                CloseQuickChoiceDropdown();
                ShowPanel(Panel.Grip, true);
            }
            return;
        }
        if (command == PlayerCommand.Open) { ShowPanel(Panel.Rail, true); return; }
        if (_panel == Panel.Grip) return;

        IReadOnlyList<Button>? flyoutButtons = _quickFlyoutButtons ?? _pluginMenuRenderer?.ActiveFlyoutButtons;
        if (flyoutButtons is { Count: > 0 })
        {
            var enabledItems = flyoutButtons.Where(b => b.IsEnabled && b.Visibility == Visibility.Visible).ToArray();
            var focusedItem = enabledItems.FirstOrDefault(b => b.FocusState != FocusState.Unfocused);
            switch (command)
            {
                case PlayerCommand.Previous:
                case PlayerCommand.Next:
                    if (enabledItems.Length > 0)
                    {
                        int step = command == PlayerCommand.Next ? 1 : -1;
                        int idx = focusedItem is null ? -1 : Array.IndexOf(enabledItems, focusedItem);
                        enabledItems[idx < 0 ? 0 : (idx + step + enabledItems.Length) % enabledItems.Length].Focus(FocusState.Keyboard);
                    }
                    return;
                case PlayerCommand.Select:
                    if ((focusedItem ?? enabledItems.FirstOrDefault()) is { } pick) InvokeButton(pick);
                    return;
                case PlayerCommand.Back:
                    Button? returnTrigger = _quickFlyoutButtons is not null ? PluginQuickDropdown : _pluginMenuRenderer?.ActiveFlyoutTrigger;
                    CloseQuickChoiceDropdown();
                    _pluginMenuRenderer?.CollapseDropdowns();
                    returnTrigger?.Focus(FocusState.Keyboard);
                    return;
            }
        }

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

    private static void InvokeButton(Button button)
    {
        if (FrameworkElementAutomationPeer.CreatePeerForElement(button) is IInvokeProvider invoker)
            invoker.Invoke();
    }

    private void Back(bool keyboard)
    {
        if (_panel == Panel.VideoChoices)
        {
            ShowPanel(VideoMenuParent, keyboard, _videoMenu?.Picker);
            return;
        }
        if (_panel == Panel.Advanced)
        {
            ShowPanel(Panel.Settings, keyboard, Advanced);
            return;
        }
        if (_panel == Panel.PosePrompt)
        {
            bool docked = !_pluginUndocked && _returnPanelFromModal == Panel.PluginMenu;
            ShowPanel(docked ? Panel.PluginMenu : Panel.Grip, keyboard, docked ? PoseOverlays : Grip);
            return;
        }
        if (_panel == Panel.PluginMenu)
        {
            ShowPanel(Panel.Grip, keyboard, MenuTrigger);
            return;
        }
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

    private void ShowPanel(Panel next, bool keyboard = false, Button? target = null, bool automatic = false)
    {
        if (_closing || _disconnected) return;
        RestoreGuideCursor();
        if (next == Panel.Grip || automatic) _menuSlot = PlayerMenuSlot.Primary;
        _panel = next;
        _automaticMenu = automatic;
        _navigation?.SetView(_focused, next != Panel.Grip && !automatic);
        _notice++;
        StatusPanel.Visibility = Visibility.Collapsed;
        if (!ShowsNotifications) HidePluginNotice();
        Rail.Visibility = VisibilityFor(next is Panel.Grip or Panel.Rail or Panel.PluginMenu);
        More.Visibility = Guide.Visibility = VisibilityFor(next == Panel.Rail);
        AutomationProperties.SetName(Grip, next == Panel.Grip ? "Show streaming controls" : "Hide streaming controls");
        Options.Visibility = VisibilityFor(next == Panel.Options);
        PluginMenu.Visibility = VisibilityFor(next == Panel.PluginMenu);
        PoseModal.Visibility = VisibilityFor(next == Panel.PosePrompt);
        Details.Visibility = VisibilityFor(next is Panel.Settings or Panel.Advanced or Panel.VideoChoices or Panel.Feedback);
        if (next == Panel.PluginMenu)
        {
            _pluginMenuRenderer?.CollapseDropdowns();
            _pluginMenuRenderer?.ShowStatus(null);
            RefreshPluginMenuState(forceRender: true);
        }
        ContentScroller.Visibility = VisibilityFor(next == Panel.Settings);
        AdvancedScroller.Visibility = VisibilityFor(next == Panel.Advanced);
        ChoiceScroller.Visibility = VisibilityFor(next == Panel.VideoChoices);
        FeedbackPanel.Visibility = VisibilityFor(next == Panel.Feedback);
        AutomationProperties.SetName(Return, next switch
        {
            Panel.VideoChoices when VideoMenuParent == Panel.Advanced => "Back to advanced settings",
            Panel.VideoChoices or Panel.Advanced => "Back to streaming settings",
            _ => "Back to streaming options"
        });
        Heading.Text = next switch
        {
            Panel.VideoChoices => _videoMenu!.Title,
            Panel.Advanced => "Advanced settings",
            Panel.Feedback => "Streaming feedback",
            _ => "Streaming settings"
        };
        if (next is Panel.Settings or Panel.Advanced) RefreshVideoSettings();
        RefreshPlayerState();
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
            else if (button == PluginButton || button == CompanionButton || button == MovementButton)
            {
                if (_suppressPluginClick) { _suppressPluginClick = false; return; }
                var launcher = button == CompanionButton ? _currentPluginMenu?.Companion :
                    button == MovementButton ? _currentPluginMenu?.Movement : _currentPluginMenu;
                if (launcher?.AutopilotCommand is { } command)
                {
                    try { await ApplyPluginControlFromMenuAsync(command, System.Text.Json.JsonSerializer.SerializeToElement(true)); }
                    catch (Exception error) { if (!_closing) ShowNotice(error.Message); }
                    return;
                }
                var slot = button == CompanionButton ? PlayerMenuSlot.Companion :
                    button == MovementButton ? PlayerMenuSlot.Movement : PlayerMenuSlot.Primary;
                bool close = _panel == Panel.PluginMenu && _menuSlot == slot;
                _menuSlot = slot;
                ShowPanel(close ? Panel.Grip : Panel.PluginMenu, keyboard, button);
            }
            else if (button == PluginQuickButton)
            {
                if (_suppressQuickClick) { _suppressQuickClick = false; return; }
                if (PlayerQuickChoice.Next(_currentPluginMenu) is { } next)
                    await ApplyPluginControlFromMenuAsync(next.ControlId, System.Text.Json.JsonSerializer.SerializeToElement(next.OptionId));
            }
            else if (button == PluginQuickDropdown)
            {
                OpenQuickChoiceDropdown();
            }
            else if (button == PluginMenuClose) ShowPanel(Panel.Grip, keyboard, MenuTrigger);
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
            else if (button == Expand) ToggleFullScreen();
            else if (button == Overlays) ToggleDetectionBoxes();
            else if (button == PoseOverlays) TogglePoseOverlay(keyboard);
            else if (button == PoseModalCancel) Back(keyboard);
            else if (button == PoseModalEnable) await ConfirmEnablePoseAsync(keyboard);
            else if (button == CloseDisconnected) CloseRequested?.Invoke();
            else if (button == ReconnectPlayer)
            {
                if (_reconnecting || ReconnectRequested is not { } reconnect) return;
                _reconnecting = true;
                _disconnected = false;
                DisconnectedModal.Visibility = Visibility.Collapsed;
                ReconnectPlayer.IsEnabled = CloseDisconnected.IsEnabled = false;
                StartSplash("Reconnecting to AccessRelay Remote Play…");
                try { await reconnect(); }
                catch (OperationCanceledException)
                {
                    if (!_closing && _connection is null) CloseRequested?.Invoke();
                }
                catch (Exception error)
                {
                    if (!_closing && _connection is null) ShowDisconnected(error.Message);
                }
                finally { _reconnecting = false; }
            }
            else if (button == Settings) ShowPanel(Panel.Settings, keyboard);
            else if (button == CaptionsToggle && ToggleCaptions != null) { await ToggleCaptions(); RefreshCaptionButton(); }
            else if (button == StreamStatsToggle) ToggleStreamOverlay?.Invoke();
            else if (button == Advanced) ShowPanel(Panel.Advanced, keyboard);
            else if (button == Feedback) ShowPanel(Panel.Feedback, keyboard);
            else if (button == Disconnect) CloseRequested?.Invoke();
            else if (button == Return) Back(keyboard);
            else if (_panel == Panel.VideoChoices) SelectVideoOption(button, keyboard);
            else if (button == ResolutionPicker || button == RatePicker || button == DecoderPicker ||
                button == StreamBufferPicker || button == AudioBufferPicker)
                ShowVideoChoices(button, keyboard);
            else if (button == Quieter || button == Louder)
            {
                int volume = Math.Clamp(_volume + (button == Louder ? 10 : -10), 0, 100);
                SetVolume(volume, volume == 0);
            }
            else if (button == Controller || button == ConnectController)
            {
                if (_changingController || _changeController is not { } change) return;
                bool connect = button == ConnectController || _settingsConnect;
                _changingController = true;
                RefreshPlayerState();
                try { await change(connect); }
                finally
                {
                    _changingController = false;
                    if (!_closing) RefreshPlayerState();
                }
                if (!_closing && button == ConnectController && _connection?.ControllerAttached == true && _panel == Panel.Rail)
                    ShowPanel(Panel.Grip, keyboard);
            }
            else if (button == Minimize)
            {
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
            else InvokeButton(button);
        }
        catch (Exception)
        {
            ShowNotice(button == Save || button == Draft ? "Could not share this report. Review a fresh copy and try again."
                : "Could not complete the action. Check the stream and try again.");
        }
    }

    private async Task ConfirmEnablePoseAsync(bool keyboard)
    {
        bool returnToDockedMenu = !_pluginUndocked && _returnPanelFromModal == Panel.PluginMenu;
        Panel nextPanel = returnToDockedMenu ? Panel.PluginMenu : Panel.Grip;
        Button focusTarget = returnToDockedMenu ? PoseOverlays : Grip;
        if (EnablePluginPose is not { } enable)
        {
            ShowPanel(nextPanel, keyboard, focusTarget);
            ShowNotice("Pose detection cannot be changed from this player.");
            return;
        }
        PoseModalEnable.IsEnabled = PoseModalCancel.IsEnabled = false;
        bool enabled;
        try { enabled = await enable(); }
        catch { enabled = false; }
        finally
        {
            if (!_closing) PoseModalEnable.IsEnabled = PoseModalCancel.IsEnabled = true;
        }
        if (_closing) return;
        ShowPanel(nextPanel, keyboard, focusTarget);
        if (enabled) ActivatePoseOverlay();
        else ShowNotice("Could not enable pose detection in the game add-on.");
        SyncOverlayControlsState();
    }

    private void LockSettingsControllerWidth()
    {
        if (!double.IsNaN(Controller.Width)) return;
        var current = Controller.Content;
        double widest = 0;
        foreach (var label in new[] { "Connect controller", "Disconnect controller" })
        {
            Controller.Content = label;
            Controller.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, Controller.DesiredSize.Width);
        }
        Controller.Content = current;
        if (widest > 0) Controller.Width = Math.Ceiling(widest);
    }

    private void StartSplash(string? initialStatus = null)
    {
        if (_closing || _connection?.VideoStarted == true)
        {
            SplashOverlay.Visibility = Visibility.Collapsed;
            return;
        }
        _splashStartedAt = Stopwatch.GetTimestamp();
        _splashFillProgress = Math.Max(0.08, _connection?.Progress ?? 0.08);
        SplashOverlay.Opacity = 1;
        SplashOverlay.Visibility = Visibility.Visible;
        SetSplashProgress();
        SplashStatusText.Text = _connection?.Status ?? initialStatus ?? "Opening AccessRelay Remote Play…";
        if (_splashTimer is null)
        {
            _splashTimer = DispatcherQueue.CreateTimer();
            _splashTimer.Interval = TimeSpan.FromMilliseconds(16);
            _splashTimer.Tick += (_, _) => AdvanceSplash();
        }
        _splashTimer.Start();
        QueueClip();
    }

    private void SetSplashProgress() =>
        SplashProgressFill.Width = Math.Clamp(SplashProgressTrack.Width * _splashFillProgress, 20, SplashProgressTrack.Width);

    private void AdvanceSplash()
    {
        if (_closing || SplashOverlay.Visibility != Visibility.Visible)
        {
            _splashTimer?.Stop();
            return;
        }
        double elapsed = Stopwatch.GetElapsedTime(_splashStartedAt).TotalSeconds;
        double pulse = 0.5 + 0.5 * Math.Sin(elapsed * 2.8);
        SplashGlowScale.ScaleX = SplashGlowScale.ScaleY = 0.92 + 0.16 * pulse;
        SplashGlow.Opacity = 0.35 + 0.40 * pulse;
        SplashIconTransform.TranslateY = -6 * Math.Sin(elapsed * 2.2);

        bool ready = _connection?.VideoStarted == true;
        if (ready)
        {
            _splashFillProgress += (1.0 - _splashFillProgress) * 0.28;
            if (_splashFillProgress >= 0.992)
            {
                _splashFillProgress = 1.0;
                SplashOverlay.Opacity = Math.Max(0, SplashOverlay.Opacity - 0.11);
                if (SplashOverlay.Opacity <= 0.01)
                {
                    SplashOverlay.Visibility = Visibility.Collapsed;
                    _splashTimer?.Stop();
                    RefreshStreamOverlay();
                    RefreshCaptionButton();
                    QueueClip();
                    return;
                }
            }
        }
        else
        {
            double stage = _connection?.Progress ?? 0.10;
            double driftCeiling = Math.Min(0.95, stage + 0.12);
            double target = Math.Max(stage, _splashFillProgress + (driftCeiling - _splashFillProgress) * 0.014);
            _splashFillProgress += (target - _splashFillProgress) * 0.22;
        }

        SetSplashProgress();
        SplashStatusText.Text = _connection?.Status ?? (_reconnecting ? "Reconnecting to AccessRelay Remote Play…" : "Connecting to Xbox…");
    }

    private void UpdateFullScreen()
    {
        ExpandIcon.Visibility = VisibilityFor(!FullScreen);
        RestoreIcon.Visibility = VisibilityFor(FullScreen);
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
        LayoutPlayer();
    }

    private void RefreshPlayerState()
    {
        SyncGuides();
        RefreshPluginMenuState();
        RefreshStreamOverlay();
        RefreshCaptionButton();
        var input = _runtime?.Latest?.Input;
        var state = new XboxPlayerControllerState(_connection is { Stopping: false, Peer: not null },
            input?.IsConnected == true, _connection?.ControllerAttached == true);
        // A passive prompt must never switch navigation into menu mode or capture game input.
        bool show = state.ShowPrompt && (_panel is Panel.Grip or Panel.Rail);
        bool changed = ControllerPrompt.IsShown != show;
        bool buttonChanged = ConnectController.Visibility != VisibilityFor(show && state.CanConnect);
        ConnectController.Visibility = VisibilityFor(show && state.CanConnect);
        ConnectController.IsEnabled = show && state.CanConnect && !_changingController;
        if (show)
        {
            var message = state.Detected ? "Controller not connected to Xbox" : "No controller detected. Connect one to this PC.";
            if (_focused && (changed || ControllerPrompt.Text != message)) Narration?.Announce(message);
            ControllerPrompt.Show(message);
        }
        else ControllerPrompt.Hide();
        if (changed || buttonChanged) LayoutPlayer();

        if (_panel != Panel.Settings) return;
        _settingsConnect = !state.Attached;
        LockSettingsControllerWidth();
        var action = _settingsConnect ? "Connect controller" : "Disconnect controller";
        if (!Equals(Controller.Content, action)) Controller.Content = action;
        Controller.IsEnabled = !_changingController && state.Streaming && (state.Attached || state.Detected);
        var connection = state.Detected ? input?.Device?.Transport ?? "Ready" : "No gamepad";
        if (_focused && connection != ControllerState.Text && ContentScroller.Visibility == Visibility.Visible)
            Narration?.Announce(state.Detected ? "Controller detected." : "No gamepad.");
        DesktopAnnouncement.Update(ControllerState, ContentScroller, connection);
        RefreshVideoStats(_connection?.Stats);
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

    // Menus with their own content keep the space at the bottom.
    private bool ShowsNotifications => _panel is Panel.Grip or Panel.Rail or Panel.PluginMenu;

    internal NotificationOverlay NotificationAppearance { get; set; } = NotificationOverlay.Default;
    private DesktopGameNoticeWindow? _surfaceNotice;

    internal void SetNoticeAppearance(NotificationOverlay appearance)
    {
        if (_closing) return;
        NotificationAppearance = appearance;
        if (PluginNotice.IsShown)
        {
            if (_videoWindow != 0 && appearance.Transparency > 0)
            {
                ShowPluginNotice(PluginNotice.Text);
                return;
            }
            PluginNotice.Apply(appearance);
            LayoutNotice();
            QueueClip();
        }
        _surfaceNotice?.SetAppearance(appearance);
        FollowSurfaceNotice();
    }

    private void LayoutNotice()
    {
        if (!PluginNotice.IsShown) return;
        var style = NotificationAppearance;
        PluginNotice.HorizontalAlignment = style.Column switch
        {
            0 => HorizontalAlignment.Left, 2 => HorizontalAlignment.Right, _ => HorizontalAlignment.Center
        };
        PluginNotice.VerticalAlignment = style.Row switch
        {
            0 => VerticalAlignment.Top, 2 => VerticalAlignment.Bottom, _ => VerticalAlignment.Center
        };
        var (top, bottom) = NoticeInsets();
        PluginNotice.Margin = new Thickness(14, 16 + top, 14, 16 + bottom);
    }

    // Leave room for player controls and the controller connection prompt.
    private (double Top, double Bottom) NoticeInsets() =>
        (NotificationAppearance.Row == 0 && Rail.Visibility == Visibility.Visible ? Math.Max(48, Rail.ActualHeight) + 8 : 0,
         NotificationAppearance.Row == 2 && ControllerPrompt.IsShown ? Math.Max(40, ControllerPrompt.ActualHeight) + 8 : 0);

    private Windows.Graphics.RectInt32 SurfaceNoticeBounds()
    {
        var origin = new Windows.Graphics.PointInt32();
        if (!ClientToScreen(_frame, ref origin)) return default;
        var (top, bottom) = NoticeInsets();
        double scale = PlayerRoot.XamlRoot?.RasterizationScale ?? 1;
        var size = AppWindow.ClientSize;
        return new(origin.X, origin.Y + (int)Math.Round(top * scale), size.Width,
            Math.Max(1, size.Height - (int)Math.Round((top + bottom) * scale)));
    }

    private void FollowSurfaceNotice()
    {
        if (_surfaceNotice?.IsShown == true) _surfaceNotice.Follow(SurfaceNoticeBounds());
    }

    private void HidePluginNotice()
    {
        PluginNotice.Hide();
        if (_surfaceNotice?.IsShown == true) _surfaceNotice.Hide();
    }

    // A passive message from the add-on. It never opens a menu or captures game input.
    // Returns false when nobody could see it here.
    internal bool ShowPluginNotice(string text)
    {
        if (_closing || _disconnected || !ShowsNotifications || !AppWindow.IsVisible ||
            AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized })
            return false;
        var id = ++_pluginNotice;
        // The fallback renderer owns an opaque HWND above XAML. Cutting a
        // hole for translucent XAML would show black instead of the video.
        if (_videoWindow != 0 && NotificationAppearance.Transparency > 0)
        {
            PluginNotice.Hide();
            QueueClip();
            _surfaceNotice ??= new DesktopGameNoticeWindow(_frame);
            _surfaceNotice.SetAppearance(NotificationAppearance);
            _surfaceNotice.Show(text, SurfaceNoticeBounds());
            return true;
        }
        if (_surfaceNotice?.IsShown == true) _surfaceNotice.Hide();
        PluginNotice.Apply(NotificationAppearance);
        PluginNotice.Show(text);
        LayoutNotice();
        QueueClip();
        _ = HideLaterAsync();
        return true;

        async Task HideLaterAsync()
        {
            await Task.Delay(4000);
            if (_closing || id != _pluginNotice) return;
            PluginNotice.Hide();
            QueueClip();
        }
    }

    private int _strokeHudToken;

    internal void UpdateStrokeCaptureHud(Core.StrokeCaptureStatus? status)
    {
        if (_closing) return;
        if (status is null || _disconnected || (!status.Active && !status.Completed))
        {
            _strokeHudToken++;
            if (StrokeCaptureHud.Visibility != Visibility.Collapsed)
            {
                StrokeCaptureHud.Visibility = Visibility.Collapsed;
                QueueClip();
            }
            return;
        }
        bool changed = StrokeCaptureHud.Visibility != Visibility.Visible;
        if (status.Phase == "Countdown" && status.CountdownSeconds > 0)
        {
            string countText = status.CountdownSeconds.ToString();
            changed |= StrokeCaptureCountdown.Visibility != Visibility.Visible || StrokeCaptureCountdown.Text != countText;
            StrokeCaptureCountdown.Text = countText;
            StrokeCaptureCountdown.Visibility = Visibility.Visible;
            StrokeCaptureTitle.Text = "Recording physical flicks";
            StrokeCaptureDetail.Text = "Get ready — shoot with the right stick";
        }
        else if (status.Completed)
        {
            string title = $"Capture complete · {status.TotalKept} / {status.TargetCount} flicks";
            string detail = "Return to Studio and save your profile to keep them.";
            changed |= StrokeCaptureCountdown.Visibility != Visibility.Collapsed || StrokeCaptureTitle.Text != title || StrokeCaptureDetail.Text != detail;
            StrokeCaptureCountdown.Visibility = Visibility.Collapsed;
            StrokeCaptureTitle.Text = title;
            StrokeCaptureDetail.Text = detail;
            int token = ++_strokeHudToken;
            _ = HideStrokeHudLaterAsync(token);
        }
        else
        {
            string title = $"Recording flicks · {status.TotalKept} / {status.TargetCount}";
            string detail = status.DiscardedCount > 0 ? $"{status.Message} ({status.DiscardedCount} discarded)" : status.Message;
            changed |= StrokeCaptureCountdown.Visibility != Visibility.Collapsed || StrokeCaptureTitle.Text != title || StrokeCaptureDetail.Text != detail;
            StrokeCaptureCountdown.Visibility = Visibility.Collapsed;
            StrokeCaptureTitle.Text = title;
            StrokeCaptureDetail.Text = detail;
        }
        if (StrokeCaptureHud.Visibility != Visibility.Visible) StrokeCaptureHud.Visibility = Visibility.Visible;
        if (changed) QueueClip();

        async Task HideStrokeHudLaterAsync(int token)
        {
            await Task.Delay(6000);
            if (_closing || token != _strokeHudToken) return;
            StrokeCaptureHud.Visibility = Visibility.Collapsed;
            QueueClip();
        }
    }

    internal async void ShowNotice(string text)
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
