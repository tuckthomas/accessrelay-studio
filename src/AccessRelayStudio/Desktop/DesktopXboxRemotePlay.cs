using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using Windows.Security.Credentials;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
#if STUDIO_PLAYBACK_FIXTURE
    private readonly XboxHomeAccount _xboxAccount = PlaybackFixture.CreateAccount();
#else
    private static readonly HttpClient XboxHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    private readonly XboxHomeAccount _xboxAccount = new(XboxHttp, new RefreshStore());
#endif
    private readonly XboxConsoleSelection _selection = new(DesktopEnvironment.DataDirectory("Preferences"));
    private IReadOnlyList<XboxConsole> _consoles => _selection.Items;
    private DateTimeOffset? _lastDiscovery;
    private long? _checkedAt;
    private CancellationTokenSource? _consoleCheck;
    private Task _discovery = Task.CompletedTask;
    private bool Discovering => !_discovery.IsCompleted;
    private bool FreshList => _checkedAt is { } ticks && Stopwatch.GetElapsedTime(ticks).TotalSeconds < 30;
    private XboxDevicePrompt? _signInPrompt;
    private XboxConsole? _console => _selection.Selected;
    private readonly XboxPlaybackOwner<XboxRemoteConnection> _playback = new();
    private XboxRemoteConnection? _xbox => _playback.Current;
    private DesktopXboxPlayer? _xboxPlayer;
    private string? _activeConsole;
    private XboxRemoteConnection? _releasedConnection;
    private bool _playerClosedByUser;
    internal Task XboxShutdown => _playback.Shutdown;
    // Voice reads this on an audio thread.
    internal XboxRemoteConnection? VoiceConnection => _playback.Current is { Stopping: false } connection ? connection : null;
    internal Func<Task>? StopAllFromPlayer { private get; init; }
    internal DesktopNarration? PlayerNarration { private get; init; }
    internal Action? PreparePlayerInput { private get; init; }
    internal PlayerFeedbackActions? PlayerFeedback { private get; init; }
    internal Action<string>? PlaybackInterrupted { private get; init; }

    internal Task StopPlayerAsync()
    {
        _playerClosedByUser = true;
        CloseDisconnectedPlayer();
        return DisconnectXboxAsync();
    }

    private async void StopFromPlayer(XboxRemoteConnection connection)
    {
        if (_disposed || _xbox != connection) return;
        try
        {
            if (StopAllFromPlayer != null) await StopAllFromPlayer();
            else await StopPlayerAsync();
            _notice = "All processing stopped.";
        }
        catch (Exception e) { _notice = "Stop All reported an error. " + e.Message; }
    }
    internal bool XboxCpuConversion { get; set; }
    internal Func<StreamOverlaySettings>? ReadStreamOverlay { private get; init; }
    internal Action? ToggleStreamOverlay { private get; init; }
    internal void RefreshStreamOverlay() => _xboxPlayer?.RefreshStreamOverlay();
    private bool _direct, _signedIn;
    private string _windowSelection = "", _consoleMessage = "";

    private sealed class RefreshStore : IXboxRefreshStore
    {
        // Signing out or renewing one channel must not replace the other channel’s saved login.
        private static string Resource => BuildInfo.Experimental ? "AccessRelayStudio.Experimental.XboxHome" : "AccessRelayStudio.XboxHome";
        private const string User = "Microsoft account";
        public string? Read()
        {
            try { var credential = new PasswordVault().Retrieve(Resource, User); credential.RetrievePassword(); return credential.Password; }
            catch (Exception e) when (e.HResult == unchecked((int)0x80070490)) { return null; }
        }
        public void Save(string value) => new PasswordVault().Add(new PasswordCredential(Resource, User, value));
        public void Clear()
        {
            var vault = new PasswordVault();
            try { vault.Remove(vault.Retrieve(Resource, User)); }
            catch (Exception e) when (e.HResult == unchecked((int)0x80070490)) { }
        }
    }

    private string DirectSourceId => _console is null ? "" : "xhome-" + Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes("xhome-webrtc-bgra-v1\ndirect-gamepad-v1\n" + _console.Id)));
    private string SelectedSourceTitle => _direct ? _console?.Name ?? "Xbox Remote Play" : SelectedSource().Title;
    internal sealed record PlayerStatus(bool Direct, bool SignedIn, IReadOnlyList<XboxConsole> Consoles, string? Selected,
        bool Connected, bool Controller, string Message, XboxDevicePrompt? Prompt, DateTimeOffset? LastDiscovery, bool Discovering, bool Closing);

    internal PlayerStatus Player
    {
        get
        {
            var connection = _xbox;
            var peer = connection is { Stopping: false } ? connection.Peer : null;
            // Media stops before session cleanup returns to the dispatcher. Keep
            // polling until Release publishes the final message and frees the player.
            bool closing = peer is null && connection is { Ready.IsCompletedSuccessfully: true };
            return new(_direct, _signedIn, _consoles, _console?.Id, peer != null,
                peer?.HasControllerOutput == true, closing ? "Closing Xbox Remote Play…" : connection?.Status ?? _consoleMessage,
                _signInPrompt, _lastDiscovery, Discovering, closing);
        }
    }

    internal Task<object?> PlayerCommandAsync(string action, string? id = null)
    {
        if (DesktopEnvironment.XboxUnavailable)
            throw new InvalidOperationException("Isolated verification does not access Xbox accounts.");
        return InvokeAsync(action, System.Text.Json.JsonSerializer.SerializeToElement(new { id }));
    }

    private object XboxSnapshot()
    {
        var state = Player;
        return new
        {
            automaticPlugin = state.Connected && _plugin?.Id == _automaticPlugin?.Id ? _automaticPlugin : null,
            windowOverlays = _windowOverlays,
            direct = state.Direct, signedIn = state.SignedIn, consoles = state.Consoles, consoleId = state.Selected,
            hasSavedConsole = _selection.HasSavedChoice,
            discovering = state.Discovering, lastDiscovery = state.LastDiscovery?.ToString("g"),
            signInCode = state.Prompt?.Code, verificationPage = state.Prompt?.VerificationUri.AbsoluteUri,
            connected = state.Connected, controllerConnected = state.Controller, closing = state.Closing,
            message = state.Message, statistics = state.Connected ? _xbox?.Stats : null
        };
    }

    private void InvalidateSource(string id)
    {
        _selectedSourceId = id; _version++; ClearPreview(); _calibration = null;
        _settings = _settings with { CaptureSourceKey = _direct ? id : WindowSourceKey(id), TrainingCapture = _settings.TrainingCapture with { Configured = false } };
        _runtime()?.SetVisionArmed(false);
    }

    private Task DisconnectXboxAsync() => _playback.DisconnectAsync();

    private DesktopXboxPlayer.DetectionRegions GetDetectionRegions()
    {
        if (_disposed || _session is not { } session) return default;
        var status = session.Status;
        if (!status.Running || status.SourceStale || status.CaptureFailed || status.CaptureWidth <= 0 || status.CaptureHeight <= 0) return default;
        var tracked = session.Tracking;
        var signal = session.Signal;
        var layout = _settings.TrainingCapture;
        bool useLayout = layout.Configured && layout.SourceWidth == status.CaptureWidth && layout.SourceHeight == status.CaptureHeight;
        var detected = signal is { Acquired: true } ? signal.Region : null;
        return new(status.CaptureWidth, status.CaptureHeight,
            tracked?.Player ?? (useLayout ? _settings.Crop : null),
            detected ?? tracked?.Meter ?? (useLayout ? layout.MeterRegion : null),
            _feedbackOcr?.SearchRegion ?? tracked?.Feedback ?? (useLayout ? layout.FeedbackRegion : null));
    }

    private DesktopXboxPlayer.PoseOverlayStatus GetPoseOverlayStatus()
    {
        if (_disposed) return new(false, false, "Pose detection is unavailable.");
        if (_profile is not { } profile) return new(false, false, "Choose a saved game profile first.");
        bool? enabled = profile.IsPoseDetectionEnabled(_settings);
        if (enabled is null) return new(false, false, "The active game add-on has no pose detection setting.");
        return new(true, enabled.Value, "");
    }

    private Task<bool> EnablePluginPoseAsync()
    {
        if (_disposed) return Task.FromResult(false);
        lock (_ocrGate)
        {
            if (_profile is not { } target) return Task.FromResult(false);
            var updated = _settings with { PluginAssistance = target.ConfigurePoseDetection(_settings, true) };
            updated.Validate();
            _settingsStore.Save(_settingsProfile, updated);
            _settings = updated;
            NotifyFeedbackChanged();
            _session?.SetPoseEnabled(true);
            _version++;
            _notice = "Pose detection enabled.";
        }
        return Task.FromResult(true);
    }

    private DesktopXboxPlayer.PoseOverlayData GetPoseOverlayData()
    {
        if (_disposed || _session is not { } session) return default;
        var status = session.Status;
        if (!status.Running || status.SourceStale || status.CaptureFailed || status.CaptureWidth <= 0 || status.CaptureHeight <= 0)
            return default;
        var tracked = session.Tracking;
        var pose = session.Pose;
        bool freshPose = pose is { } sample && sample.CaptureTicks > 0 &&
            System.Diagnostics.Stopwatch.GetElapsedTime(sample.CaptureTicks, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMilliseconds <= 1200;
        var people = freshPose ? pose!.People : null;
        var scene = session.Scene is { } view && System.Diagnostics.Stopwatch.GetElapsedTime(view.CaptureTicks).TotalMilliseconds <= 1200 ? view.People : null;
        var hands = freshPose ? pose!.Hands : null;
        return new(status.CaptureWidth, status.CaptureHeight, people, tracked?.Keypoints, true,
            _profile?.IsPoseDetectionEnabled(_settings) ?? false, hands, scene);
    }

    private void SetPoseOverlayActive(bool active)
    {
        _poseOverlayDesired = active;
        _session?.SetPoseOverlayActive(active);
    }

    internal Func<Task>? ShowPluginWorkspace { private get; init; }
    internal Func<bool>? HasPendingEdits { private get; init; }
    private sealed record AutomaticPlugin(string Id, string Name, Guid Activation);
    private AutomaticPlugin? _automaticPlugin;
    private XboxTitleInfo? _observedTitle;
    private XboxRemoteConnection? _observedConnection;
    private bool _activatingTitle;

    private async Task ObserveTitleAsync()
    {
        RefreshGuideProvider();
        if (_disposed || _activatingTitle || _xbox is not { Stopping: false, Peer: { } peer } connection
            || _xboxPlayer is not { IsClosing: false } player) return;
        var title = peer.Title;
        if (_observedConnection == connection && title == _observedTitle) return;
        if (AssistantBusy) return;
        _observedConnection = connection;
        _observedTitle = title;
        _automaticPlugin = null;
        player.HideAutomaticMenu();
        if (title is not { Focused: true, Id: > 0 }) return;

        _activatingTitle = true;
        try
        {
            // Native Remote Play can start before the Studio workspace has loaded the add-ons.
            if (_installedPlugins is { HasInventory: false } plugins)
            {
                var inventory = await Task.Run(() => new GamePackLibrary(DesktopEnvironment.GamePackDirectory).ScanPreferred());
                if (_disposed || connection != _xbox || connection.Stopping || connection.Peer?.Title != title) return;
                if (!plugins.HasInventory)
                {
                    // The player can create input before add-ons load. Resolve saved Lua steps
                    // against the same inventory as the overlay before arming assistance.
                    var activated = plugins.Activate(inventory);
                    _luaController?.ApplyInventory(activated);
                }
            }
            var match = _installedPlugins?.Player.MatchXboxTitle(title.Id);
            if (match is null)
            {
                XboxRemoteConnection.Trace($"Xbox title {title.Id}: no unique installed plugin.");
                return;
            }
            if (HasPendingEdits?.Invoke() == true || (_plugin != match &&
                (_session?.Status.Running == true || _runtime()?.VisionStatus.Armed == true || HasActiveClipRecording)))
            {
                XboxRemoteConnection.Trace($"Xbox title {title.Id}: skipped while editing or running another plugin.");
                return;
            }
            if (_plugin != match)
                await InvokeAsync("pluginSelect", System.Text.Json.JsonSerializer.SerializeToElement(new { id = match.Id }));
            if (_disposed || connection != _xbox || connection.Stopping || connection.Peer?.Title != title
                || player != _xboxPlayer || player.IsClosing || _plugin != match) return;
            _automaticPlugin = new(match.Id, match.Name, Guid.NewGuid());
            bool shown = player.ShowAutomaticMenu();
            XboxRemoteConnection.Trace($"Xbox title {title.Id}: selected {match.Id}, overlay shown={shown}.");
            if (ShowPluginWorkspace is { } show) await show();
        }
        catch (Exception e)
        {
            XboxRemoteConnection.Trace($"Xbox title {title.Id}: activation failed ({e.GetType().Name}).");
        }
        finally { _activatingTitle = false; }
    }

    private PlayerPlugins PlayerAddons(string? activePilot, string? enabledMovement)
    {
        uint title = _xbox is { Stopping: false, Peer.Title: { Focused: true } focused } ? focused.Id : 0;
        return _installedPlugins?.Player.Resolve(_direct, title, _plugin, activePilot, enabledMovement) ?? default;
    }

    private void RefreshGuideProvider()
    {
        if (_disposed || _session is null) return;
        _session.GuideProvider = PlayerAddons(_runtime()?.Autopilot.Active?.Owner.Id, null).Autopilot as IVisionGuideProvider;
        _nativeVision?.SetGuides(_session.GuideProvider);
    }

    private VisionPlayerMenu? GetPlayerMenu()
    {
        if (_disposed) return null;
        var runtime = _runtime();
        var active = runtime?.Autopilot.Active?.Owner.Id;
        var enabled = runtime?.EnabledMovementId;
        var addons = PlayerAddons(active, enabled);
        var menu = addons.Primary?.DescribePlayerMenu(_settings, runtime?.VisionStatus.Armed == true);
        if (menu is not null)
        {
            var recording = CurrentGameRecording;
            menu = PlayerRecordingControls.Add(PlayerReviewControl.Add(menu, CanReviewLastShot),
                (CanRecordGame || recording?.IsRecording == true) && !_gameRecordingStarting && recording is not { IsRecording: false, IsFinished: false },
                recording?.IsRecording == true, _session?.DiagnosticSnapshot?.IsRecording == true);
        }

        return addons.AddCompanions(menu, _settings, active, enabled);
    }

    private Task<VisionPlayerMenu?> ApplyPlayerControlFromPlayerAsync(string controlId, System.Text.Json.JsonElement value)
    {
        if (_disposed) return Task.FromResult<VisionPlayerMenu?>(null);
        return ApplyAsync();

        async Task<VisionPlayerMenu?> ApplyAsync()
        {
            if (controlId.StartsWith(VisionPlayerMenu.GuidePrefix, StringComparison.Ordinal))
            {
                var menu = GetPlayerMenu();
                var pilot = menu?.Companion ?? menu;
                if (pilot?.AutopilotId is not { } id || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                    !pilot.Controls.Any(c => c.Enabled && c.Id == controlId && c.Kind == VisionPlayerControlKind.Toggle))
                    return menu;
                var settings = new Dictionary<string, bool> { [controlId[VisionPlayerMenu.GuidePrefix.Length..]] = value.GetBoolean() };
                await InvokeAsync("autopilotConfigure", JsonSerializer.SerializeToElement(new { id, settings }));
            }
            else if (controlId.StartsWith(VisionPlayerMenu.MovementPrefix, StringComparison.Ordinal))
            {
                var menu = GetPlayerMenu();
                var movement = menu?.Movement ?? menu;
                // A title switch can replace the launcher between pointer-down and click.
                if (movement?.MovementId is not { } id || movement.Assistance?.Id != controlId ||
                    movement.AssistanceTarget is not bool enabled ||
                    value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || value.GetBoolean() != enabled)
                    return menu;
                var settings = enabled ? MovementPreferences(id) : default;
                await InvokeAsync("movementSet", JsonSerializer.SerializeToElement(new
                {
                    id, enabled, control = settings?.Text("control"), settings
                }));
            }
            else if (controlId is VisionPlayerMenu.StartAutopilot or VisionPlayerMenu.Stop)
            {
                var menu = GetPlayerMenu();
                var pilot = menu?.Companion ?? menu;
                bool start = controlId == VisionPlayerMenu.StartAutopilot;
                if (pilot?.AutopilotId is not { } id || pilot.Running == start ||
                    value.ValueKind != System.Text.Json.JsonValueKind.True) return menu;
                await InvokeAsync("autopilotSet", System.Text.Json.JsonSerializer.SerializeToElement(
                    new { id, enabled = start }));
            }
            else if (controlId is PlayerRecordingControls.Game or PlayerRecordingControls.Diagnostics)
                await SetPlayerRecordingAsync(controlId, value.ValueKind == System.Text.Json.JsonValueKind.True);
            else if (controlId == PlayerReviewControl.Id) RequestShotReview();
            else await InvokeAsync("playerControlSet", System.Text.Json.JsonSerializer.SerializeToElement(new { controlId, value }));
            return GetPlayerMenu();
        }
    }

    private void CloseDisconnectedPlayer()
    {
        if (_xboxPlayer is { } player)
        {
            _xboxPlayer = null;
            player.Destroy();
        }
    }

    private Task ReconnectPlayerAsync() =>
        _disposed ? Task.CompletedTask : InvokeAsync("xboxConnect", default);

    private Task OpenXboxPlayerAsync(XboxHomeService service, string console, CancellationToken ct)
    {
        _playerClosedByUser = false;
        bool reused = _xboxPlayer is { IsClosing: false };
        DesktopXboxPlayer? window = reused ? _xboxPlayer : null;
        XboxRemoteConnection Create()
        {
            if (window is null)
            {
                window = new DesktopXboxPlayer(_owner)
                {
                    ReadStreamOverlay = ReadStreamOverlay,
                    ToggleStreamOverlay = ToggleStreamOverlay,
                    ToggleCaptions = ToggleCaptionsAsync,
                    ReadCaptions = () => Captioning,
                    NotificationAppearance = Notifications?.Overlay ?? NotificationOverlay.Default,
                    Narration = PlayerNarration,
                    ReadRegions = GetDetectionRegions,
                    ReadGuides = () => _session?.Guides,
                    ReadPoseStatus = GetPoseOverlayStatus,
                    EnablePluginPose = EnablePluginPoseAsync,
                    ReadPoseData = GetPoseOverlayData,
                    PoseOverlayToggled = SetPoseOverlayActive,
                    ObserveTitle = ObserveTitleAsync,
                    ReadPluginMenu = GetPlayerMenu,
                    ApplyPluginControl = ApplyPlayerControlFromPlayerAsync,
                    ReconnectRequested = ReconnectPlayerAsync
                };
                window.CloseRequested += () =>
                {
                    _playerClosedByUser = true;
                    if (_xbox is { } active)
                        _playback.Stop(active);
                    else
                        CloseDisconnectedPlayer();
                };
                window.StopRequested += () =>
                {
                    if (_xbox is { } active) StopFromPlayer(active);
                    else _ = StopAllFromPlayer?.Invoke();
                };
            }
            _activeConsole = console;
            try
            {
                var history = History is { TelemetryEnabled: true } store
                    ? BeginStreamHistory(store, reused ? _previousConnectionId : null)
                    : null;
                return new XboxRemoteConnection(service.WithVideo(_selection.LoadVideo()), console, window.CreateVideoTarget(), XboxCpuConversion, history);
            }
            catch
            {
                if (!reused) window.Destroy();
                else window.ShowDisconnected("Could not start AccessRelay Remote Play.");
                throw;
            }
        }
        void Present(XboxRemoteConnection connection)
        {
            _xboxPlayer = window!;
#if STUDIO_PLAYBACK_FIXTURE
            if (PlaybackFixture.MonitorController)
#endif
                PreparePlayerInput?.Invoke();
            window!.Bind(connection, _runtime(), PlayerFeedback, _selection.SaveVideo, async connect =>
            {
                if (_disposed || !_direct || _xbox != connection || connection.Stopping || connection.Peer == null) return;
                // A reconnect or hot-plug can finish between drawing the button and clicking it.
                if (connection.ControllerAttached == connect || (connect && _runtime()?.Latest?.Input.IsConnected != true)) return;
                await PlayerCommandAsync(connect ? "connectOutput" : "xboxControllerDisconnect");
            });
#if STUDIO_PLAYBACK_FIXTURE
            PlaybackFixture.ObserveConnection(connection);
#endif
            window.Show();
            _playerRestored?.TrySetResult(true);
        }
        void Release(XboxRemoteConnection connection)
        {
            _previousConnectionId = connection.StreamHistory?.ConnectionId;
            RememberStream(connection);
            if (_observedConnection == connection)
            {
                _observedConnection = null;
                _observedTitle = null;
                _automaticPlugin = null;
            }
            _consoleMessage = _notice = connection.Status;
            bool keepOpen = !_disposed && _direct && !_playerClosedByUser && !window!.IsClosing &&
                (connection.Interruption != null || reused);
            if (keepOpen)
            {
                try { window!.ShowDisconnected(connection.Status); }
                finally
                {
                    if (!_disposed && _direct && _selectedSourceId.Length != 0) InvalidateSource("");
                    if (!_disposed && connection.Interruption is { } category) PlaybackInterrupted?.Invoke(category);
                }
                return;
            }
            if (_xboxPlayer == window) _xboxPlayer = null;
            try { window!.Destroy(); }
            finally
            {
                if (!_disposed && _direct && _selectedSourceId.Length != 0) InvalidateSource("");
                if (!_disposed && connection.Interruption is { } category) PlaybackInterrupted?.Invoke(category);
            }
        }
        return _playback.ConnectAsync(Create, Present, Release,
            () =>
            {
                if (_disposed) return;
                // The transport stays open briefly after it is asked to close.
                _releasedConnection = _xbox;
                _luaController?.Output.LeaveConsole();
            }, ct);
    }

    private bool ControllerReady => _runtime()?.HasOutput == true && (!_direct || _xbox?.ControllerAttached == true);

    // A new session selects its source after the channel is ready.
    private RustMediaPeer? NativeXboxPeer() =>
        _direct && _selectedSourceId.Length != 0 && _xbox is { Stopping: false, Peer: RustMediaPeer { AvailableToEngine: true } peer } connection
            && connection != _releasedConnection ? peer : null;

    private Output.IControllerOutput? AttachXboxController()
    {
        if (!_direct || _selectedSourceId.Length == 0 || _xbox is not { Stopping: false, Peer: { } peer } connection
            || connection == _releasedConnection) return null;
        try { return peer.AttachController(); }
        catch (InvalidOperationException) { return null; } // The channel is not accepting input yet.
    }

    private void ClearConsoles()
    {
        _selection.Clear(); _checkedAt = null; _lastDiscovery = null; _consoleMessage = "";
    }

    // Entry, manual retry and Connect share one in-flight check. This is
    // deliberately event-driven. Idle status updates never contact Xbox.
    internal void DiscoverXboxIfNeeded()
    {
        if (_disposed || DesktopEnvironment.XboxUnavailable || !_direct || !_signedIn ||
            _xbox != null || Discovering || FreshList) return;
        _ = ObserveDiscoveryAsync(RefreshConsolesAsync(_operation.Token));
    }

    private TaskCompletionSource<bool>? _playerRestored;

    /// <summary>Reopens the player that was connected when Studio closed, or checks the consoles so Connect is ready.
    /// Returns true once that player is on screen. Playback continues to connect there.</summary>
    internal async Task<bool> RestorePlayerAsync()
    {
        if (_disposed || DesktopEnvironment.IsVerification) return false;
        bool resume = _selection.TakePlayer();
        if (!_direct || !_signedIn || _xbox is not null) return false;
        if (resume)
        {
            var restored = _playerRestored = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = ResumeXboxAsync(restored);
            return await restored.Task;
        }
        DiscoverXboxIfNeeded();
        try { await _discovery; }
        catch (Exception) { /* ObserveDiscoveryAsync reports it. */ }
        return false;
    }

    private async Task ResumeXboxAsync(TaskCompletionSource<bool> restored)
    {
        try { await InvokeAsync("xboxConnect", default); }
        catch (Exception error)
        {
            if (_disposed || _xbox is not null) return;
            _consoleMessage = _notice = error switch
            {
                OperationCanceledException => "Xbox Remote Play disconnected.",
                HttpRequestException => "Xbox could not be reached. Check your connection and try again.",
                _ => error.Message
            };
        }
        finally
        {
            _playerRestored = null;
            restored.TrySetResult(false);
        }
    }

    internal void ShowOpenPlayer()
    {
        if (_xbox is { Stopping: false } && _xboxPlayer is { IsClosing: false } player) player.Show();
    }

    private async Task ObserveDiscoveryAsync(Task pending)
    {
        try { await pending; }
        catch (Exception error)
        {
            if (_disposed || !_direct || pending != _discovery) return;
            _consoleMessage = _notice = error switch
            {
                OperationCanceledException => "The operation was cancelled.",
                HttpRequestException => "Xbox could not be reached. Check your connection and try again.",
                InvalidOperationException when !_signedIn => "Your Microsoft sign-in expired. Sign in again.",
                _ => "Could not check your consoles. Choose Refresh consoles to try again."
            };
        }
    }

    private async Task CancelDiscoveryAsync()
    {
        if (!Discovering) return;
        var pending = _discovery;
        _consoleCheck?.Cancel();
        try { await pending; }
        catch (Exception) when (pending.IsCanceled || pending.IsFaulted) { /* Leaving Remote Play. */ }
    }

    private Task RefreshConsolesAsync(CancellationToken ct) =>
        Discovering ? _discovery : _discovery = DiscoverConsolesAsync(ct);

    private async Task DiscoverConsolesAsync(CancellationToken cancellation)
    {
        using var check = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _consoleCheck = check;
        _checkedAt = null;
        var ct = check.Token;
        try
        {
            // Let the picker paint and take focus before doing account work.
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            Core.BenchmarkTrace.Record("xbox.refresh");
            var service = await XboxServiceAsync(ct);
            var consoles = await service.ConsolesAsync(ct);
            ct.ThrowIfCancellationRequested();
            string? previous = _console?.Id;
            _selection.Update(consoles);
            _lastDiscovery = DateTimeOffset.Now;
            _checkedAt = Stopwatch.GetTimestamp();
            Core.BenchmarkTrace.Record("xbox.listReady", new { count = consoles.Count, selected = _console != null });
            _consoleMessage = _notice = _selection.MissingChoice ? "Your saved Xbox is unavailable. Refresh consoles or choose another Xbox."
                : consoles.Count == 0 ? "No home consoles were found for this account."
                : _console is null ? "Choose a console to connect." : "";
        }
        finally
        {
            _consoleCheck = null;
            if (!_disposed)
            {
                _signedIn = _xboxAccount.HasAccount;
                if (!_signedIn) ClearConsoles();
            }
        }
    }

    internal void SelectXboxConsole(string id)
    {
        RequireStopped();
        if (!_direct || !_signedIn || _xbox is not null)
            throw new InvalidOperationException("Disconnect before changing consoles.");
        _selection.Select(id);
        _ = PreloadLibraryAsync();
        _consoleMessage = _notice = "";
    }

    private async Task<XboxHomeService> XboxServiceAsync(CancellationToken ct)
    {
        try { return await _xboxAccount.ServiceAsync(ct); }
        catch
        {
            if (!_xboxAccount.HasAccount)
            {
                _signedIn = false;
                ClearConsoles();
            }
            throw;
        }
    }

    private async Task XboxActionAsync(string action, System.Text.Json.JsonElement args, CancellationToken ct)
    {
        // Both the native screen and the editor route here. An isolated profile must
        // never consult the user's credential vault or start an interactive sign-in.
        if ((DesktopEnvironment.XboxUnavailable && (action != "captureMode" || args.Text("id") == "xbox")) ||
            (DesktopEnvironment.IsVerification && action == "xboxSignIn"))
            throw new InvalidOperationException("Isolated verification does not access Xbox accounts.");
        if (action == "xboxShowPlayer")
        {
            ShowOpenPlayer();
            return;
        }
        if (action == "xboxControllerDisconnect")
        {
            if (_direct) { _luaController?.StopOutput(); }
            return;
        }
        RequireStopped();
        if (action == "captureMode")
        {
            string mode = args.Text("id");
            if (mode is not ("window" or "xbox")) throw new InvalidDataException("Choose a capture source.");
            bool direct = mode == "xbox";
            if (direct == _direct) return;
            if (direct)
            {
                _signedIn = _xboxAccount.HasAccount;
                if (!_signedIn) ClearConsoles();
                _windowSelection = _selectedSourceId; _consoleMessage = "";
            }
            else { _playerClosedByUser = true; CloseDisconnectedPlayer(); await CancelDiscoveryAsync(); await DisconnectXboxAsync(); }
            CloseGameOverlay();
            _direct = direct; InvalidateSource(direct ? "" : _windowSelection);
            _selection.RememberSource(direct);
            if (!direct) RefreshSources();
            _notice = direct ? "Choose your Xbox console." : "Choose a gameplay window.";
            if (direct) DiscoverXboxIfNeeded();
            return;
        }
        if (!_direct && action == "xboxSignOut")
        {
            // The account menu is available while a window is the capture source. Leave that source alone.
            ClearConsoles(); ForgetLibrary(); _xboxAccount.SignOut(); _signedIn = false;
            return;
        }
        if (!_direct) throw new InvalidOperationException("Select direct Xbox Remote Play first.");
        switch (action)
        {
            case "xboxSignIn":
                _playerClosedByUser = true; CloseDisconnectedPlayer(); await CancelDiscoveryAsync();
                if (_xbox is not null) await DisconnectXboxAsync();
                ClearConsoles(); ForgetLibrary();
                await _xboxAccount.SignInAsync(prompt =>
                {
                    _signInPrompt = prompt;
                    if (prompt is not null) Process.Start(new ProcessStartInfo(prompt.VerificationUri.AbsoluteUri) { UseShellExecute = true });
                }, ct);
                _signedIn = true;
                goto case "xboxRefresh";
            case "xboxRefresh":
                if (_xbox is not null) throw new InvalidOperationException("Disconnect before refreshing consoles.");
                await RefreshConsolesAsync(ct);
                if (action == "xboxSignIn") _ = PreloadLibraryAsync();
                break;
            case "xboxConsole":
                SelectXboxConsole(args.Text("id"));
                break;
            case "xboxConnect":
                Core.BenchmarkTrace.Record("xbox.connect");
                if (_xbox is { Stopping: false, Peer: not null } && _xboxPlayer is { } current) { current.Show(); return; }
                if (!_signedIn) throw new InvalidOperationException("Sign in to Xbox in Capture first.");
                string? prior = _console?.Id;
                _playerClosedByUser = true;
                await DisconnectXboxAsync();
                if (!FreshList) await RefreshConsolesAsync(ct);
                ct.ThrowIfCancellationRequested();
                string selected = prior is not null
                    ? (_console?.Id == prior ? prior : throw new InvalidOperationException("That console is no longer available. Choose another console."))
                    : (_console?.Id ?? throw new InvalidOperationException(_selection.MissingChoice
                        ? "Your saved Xbox is unavailable. Open Capture to choose another console."
                        : "Choose a console in Capture first."));
                var client = await XboxServiceAsync(ct);
                ct.ThrowIfCancellationRequested();
                await OpenXboxPlayerAsync(client, selected, ct);
                _selection.RememberChoice();
                InvalidateSource(DirectSourceId); _notice = "Xbox connected. Start capture to observe the stream.";
                break;
            case "xboxDisconnect": _playerClosedByUser = true; CloseDisconnectedPlayer(); await _playback.DisconnectAsync(); _consoleMessage = _notice = "Xbox disconnected."; break;
            case "xboxSignOut":
                _playerClosedByUser = true; CloseDisconnectedPlayer(); await CancelDiscoveryAsync(); await DisconnectXboxAsync(); ClearConsoles(); ForgetLibrary(); _xboxAccount.SignOut(); _signedIn = false; InvalidateSource("");
                _consoleMessage = _notice = "Signed out of Xbox."; break;
            default: throw new InvalidDataException("Unknown Xbox Remote Play command.");
        }
    }
}
