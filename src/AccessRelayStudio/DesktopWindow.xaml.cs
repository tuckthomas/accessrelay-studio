using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;
using AccessRelayStudio.Diagnostics;
using AccessRelayStudio.Input;
using AccessRelayStudio.Output;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using WinRT.Interop;

namespace AccessRelayStudio;

/// <summary>Thin local desktop host. Web content never owns input polling, DSP, inference or release deadlines.</summary>
public sealed partial class DesktopWindow : Window
{
    private const string AppOrigin = DesktopOrigin.Origin;
    private readonly CancellationTokenSource _lifetime = new();
    private TaskCompletionSource<bool>? _startup;
    private Task? _preferenceMigration;
    private Task<DesktopControllerService.StartupProfiles>? _profileRead;
    private string? _browserCache;
    private IDisposable? _profileHandle;
    private bool _existingProfile;
    private long _newProfileFrame;
    private const string AppUrl = AppOrigin + "/index.html";
    private readonly SharedPreviewWriter _previewWriter = new();
    private const string MediaOrigin = "https://media.accessrelay.test";
    private StudioRuntime? _runtime;
    private DesktopControllerService? _controller;
    private DesktopVisionService? _vision;
    private DesktopVoiceService? _voice;
    private readonly DesktopNarration _narration = new();
    private DesktopAssistantService? _assistant;
    private DesktopMarketplaceService? _marketplace;
    private DesktopModelService? _audioModels;
    private StudioLlmManager? _llm;
    private InstalledGamePlugins? _gamePlugins;
    private DesktopHistoryStore? _history;
    private readonly StudioNotifications _notifications;
    private int _notificationsQueued;
    private DesktopGameplayWindow? _gameplayWindow;
    private readonly SystemPerformanceMonitor _performance;
    private readonly DesktopPreferenceStore _preferences;
    private StreamOverlaySettings _streamOverlay;
    private DesktopPcLibrary? _pcLibrary;
    private DesktopPcLibrary PcLibrary => _pcLibrary ??= new(AppWindow.Id, DesktopEnvironment.DataDirectory("Preferences"));
    private bool _libraryPreloadQueued;
    private DesktopRecordingFolders? _recordingFolders;
    private bool _resourceMonitoringEnabled, _resourcePanelVisible;
    private readonly DispatcherQueueTimer _statusTimer;
    // Separate from status, which stops when the editor is unloaded behind the native home.
    private readonly DispatcherQueueTimer _autoConnectTimer;
    // The icon stays up while the last player reconnects, within these limits.
    private static readonly TimeSpan MinimumSplash = TimeSpan.FromSeconds(3), MaximumSplash = TimeSpan.FromSeconds(8);
    private DesktopSplashWindow? _splashWindow;
    private Task<bool>? _playerRestore;
    private DispatcherQueueTimer? _splashTimer;
    private long _splashStartedAt;
    private double _splashProgress = 0.08, _splashTarget = 0.12;
    private readonly HashSet<string> _requests = new(StringComparer.Ordinal);
    private CoreWebView2? _web;
    private WebView2? _browser;
    private NativeRemoteHome? _nativeHome;
    private int _homeVisit, _mediaRequests;
    private Action? _detachBrowserEvents;
    private bool _replaceBrowser;
    private bool _started, _initializing, _ready, _closing, _allowClose, _clientVisible = true;
    private bool _hasUnsavedChanges, _discardClose, _active;
    private string _page = "dashboard", _startupError = "", _theme = "light";
    private StudioTheme? _themeColors;
    private long _snapshotAt;
    private string? _lastHomeStatus;
    private string _preparedPage = "dashboard";
    private int _pageRequest;
    private IdleUpdateCheck? _addOnCheck, _studioCheck;
    private StudioUpdateService? _studioUpdates;
    private LocalAddOnUpdates? _localAddOns;

    public DesktopWindow()
    {
        _session = new(() => _web?.Environment.GetProcessInfos().Select(info => (int)info.ProcessId).ToArray() ?? []);
        // Read only. Never migrate files or create an input/device owner on the worker.
        _profileRead = DesktopControllerService.ReadProfilesAsync(_lifetime.Token);
        using (BenchmarkTrace.Measure("service.performance")) _performance = new();
        using (BenchmarkTrace.Measure("service.preferences")) _preferences = new(DesktopEnvironment.DataDirectory("Preferences"));
        using (BenchmarkTrace.Measure("desktop.xaml")) InitializeComponent();
        _resourceMonitoringEnabled = _preferences.LoadResourceMonitoring();
        _streamOverlay = _preferences.LoadStreamOverlay();
        _notifications = new(Path.Combine(DesktopEnvironment.DataDirectory("Preferences") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Preferences"), "notifications.json"));
        _notifications.Changed += QueueNotifications;
        _notifications.Delivering += notification => DispatcherQueue.TryEnqueue(() => Deliver(notification));
        Title = BuildInfo.WindowTitle;
        DesktopEnvironment.MarkVerificationHost(this);
        ExtendsContentIntoTitleBar = true; SetTitleBar(DesktopTitleBar);
        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AccessRelayStudio.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Resize(new SizeInt32(Math.Min(1536, display.Width - 24), Math.Min(960, display.Height - 24)));
        if (AppWindow.Presenter is OverlappedPresenter sizing)
        { sizing.PreferredMinimumWidth = 800; sizing.PreferredMinimumHeight = 600; }
        ApplyTheme("light");
        _statusTimer = DispatcherQueue.CreateTimer(); _statusTimer.Interval = TimeSpan.FromMilliseconds(250);
        _statusTimer.Tick += (_, _) => PublishStatus();
        _autoConnectTimer = DispatcherQueue.CreateTimer(); _autoConnectTimer.Interval = TimeSpan.FromMilliseconds(250);
        _autoConnectTimer.Tick += async (_, _) => { _controller?.UpdateOutput(); _controller?.UpdateHiding(); await AutoConnectControllerAsync(); };
        _autoConnectTimer.Start();
        DesktopRoot.Loaded += DesktopLoaded;
        DesktopReport.Click += async (_, _) => await ReviewFailureAsync();
        DesktopWebViewHelp.Click += async (_, _) =>
        {
            const string address = "https://developer.microsoft.com/microsoft-edge/webview2/#download";
            try { if (await Windows.System.Launcher.LaunchUriAsync(new Uri(address))) return; }
            catch (Exception error) { Trace.TraceWarning("Could not open WebView2 download: {0}", error.GetType().Name); }
            if (!_closing) DesktopAnnouncement.Update(DesktopLoadingText, DesktopLoading,
                "Open " + address + " in your browser to install the Evergreen Runtime.");
        };
        DesktopRetry.Click += async (_, _) => await OpenStudioAsync();
        DesktopEmergencyStop.Click += async (_, _) =>
        {
            try { await StopAllAsync(); DesktopAnnouncement.Update(DesktopLoadingText, DesktopLoading, "All processing stopped."); }
            catch (Exception error) { DesktopAnnouncement.Update(DesktopLoadingText, DesktopLoading, error.Message); }
        };
        Activated += (_, args) =>
        {
            _active = args.WindowActivationState != WindowActivationState.Deactivated;
            if (!_active) _narration.Interrupt();
            if (_active && _nativeHome?.Visible == true)
                DispatcherQueue.TryEnqueue(RestoreHomeFocus);
        };
        AppWindow.Changed += (_, _) => UpdatePresentation();
        AppWindow.Closing += ClosingAsync;
        Closed += (_, _) =>
        {
            _statusTimer.Stop(); _autoConnectTimer.Stop(); _splashTimer?.Stop(); _splashWindow?.Dispose(); _splashWindow = null; _gameplayWindow?.Close();
            _lifetime.Dispose();
            _nativeHome?.Hide();
            ReleaseBrowserOnClose();
        };
        if (!DesktopEnvironment.IsVerification && !Environment.GetCommandLineArgs().Contains("--native-home", StringComparer.Ordinal))
        {
            SetWindowCloak(true);
            try { _splashWindow = new DesktopSplashWindow(); }
            catch { SetWindowCloak(false); }
        }
    }

    private void SetWindowCloak(bool cloaked)
    {
        int value = cloaked ? 1 : 0;
        _ = DwmSetWindowAttribute(WindowNative.GetWindowHandle(this), 13 /* DWMWA_CLOAK */, ref value, sizeof(int));
    }

    private void DismissStartupSplash()
    {
        // Native Home and verification also reach this method without a splash.
        // They must never reveal or foreground the window here.
        if (_splashWindow is not { } splash) return;
        _splashWindow = null;
        splash.Dispose();
        SetWindowCloak(false);
        SetForegroundWindow(WindowNative.GetWindowHandle(this));
    }

    private async Task FinishStartupSplashAsync()
    {
        if (_splashWindow is not { } splash) return;
        bool playerOpen = false;
        if (_playerRestore is { } restore)
        {
            var remaining = MaximumSplash - splash.Elapsed;
            if (remaining > TimeSpan.Zero) await Task.WhenAny(restore, Task.Delay(remaining));
            playerOpen = restore.IsCompletedSuccessfully && restore.Result;
        }
        // An open player shows its own splash, so hand over to it at once.
        if (!playerOpen && MinimumSplash - splash.Elapsed is var minimum && minimum > TimeSpan.Zero) await Task.Delay(minimum);
        if (_closing || splash != _splashWindow) return;
        DismissStartupSplash();
        if (playerOpen) _vision?.ShowOpenPlayer();
    }

    private void DesktopLoaded(object sender, RoutedEventArgs args)
    {
        DesktopRoot.Loaded -= DesktopLoaded;
        if (_closing) return;
        if (!DesktopEnvironment.IsVerification)
            _ = LocalAddOnPipe.RunAsync(LocalAddOnPipe.NameFor(Environment.ProcessId), ApplyLocalAddOnAsync, _lifetime.Token);
        // WinUI raises Loaded inside a protected layout pass. Browser creation
        // can pump messages, so leave that pass before initializing either shell.
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            if (_closing) return;
            BenchmarkTrace.Record("desktop.queued");
            if (Environment.GetCommandLineArgs().Contains("--native-home", StringComparer.Ordinal)) await OpenNativeHomeAsync();
            else await InitializeAsync();
        }) && !_closing)
            ShowError("Studio could not schedule startup. Close the window and reopen Studio.");
    }

    private async Task PrepareControllerAsync()
    {
        _history ??= DesktopHistoryStore.Create(Environment.GetEnvironmentVariable("ACCESSRELAY_HISTORY"), () =>
            DesktopEnvironment.DataDirectory("Data") ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Data"), BuildInfo.Version);
        using (BenchmarkTrace.Measure("service.plugins"))
            _gamePlugins ??= new InstalledGamePlugins(DesktopEnvironment.GamePackDirectory, DesktopEnvironment.DataDirectory, _notifications,
                () => EnsureLlmManager(),
                (pluginId, evt) => DispatcherQueue.TryEnqueue(() =>
                {
                    if (_ready && !_closing)
                        Post(new { type = "workspaceEvent", pluginId, eventType = evt.Type, payload = evt.Payload }, "bridge.workspaceEvent");
                }), history: _history is { } store
                    ? id => new PluginHistoryChannel(store, id, () => Volatile.Read(ref _runtime)?.HistoryRunId, store.Sessions)
                    : null);
        var gamePlugins = _gamePlugins;
        if (_controller is null)
        {
            var profiles = await (_profileRead ??= DesktopControllerService.ReadProfilesAsync(_lifetime.Token));
            _profileRead = null;
            if (_closing) return;
            using var controllerTiming = BenchmarkTrace.Measure("service.controller");
            _controller = new DesktopControllerService(AppWindow.Id, profiles, new([], []), () => _runtime, StopAllAsync,
                path => _vision?.ImportGamePackModelAsync(path) ?? throw new InvalidOperationException("Vision is unavailable."),
                () => gamePlugins.ControllerAdapters, () => gamePlugins.Plugins);
        }
    }

    private async Task DiscardProfileReadAsync()
    {
        if (_profileRead is not { } pending) return;
        _profileRead = null;
        try { await pending; }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception error) { Trace.TraceError("Discarded profile read failed: {0}", error.GetType().Name); }
    }

    private static bool VerifyGameInput => DesktopEnvironment.IsVerification && BenchmarkTrace.Enabled &&
        Environment.GetCommandLineArgs().Contains("--verify-gameinput", StringComparer.Ordinal);

    private void PrepareInput()
    {
        try
        {
            if (_runtime is null)
            {
                using var inputTiming = BenchmarkTrace.Measure("service.input");
#if STUDIO_PLAYBACK_FIXTURE
                if (PlaybackFixture.TestPad is { } pad)
                {
                    _runtime = new StudioRuntime(pad, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
                    ConnectSoundboard(_runtime);
                    return;
                }
#endif
                nint hwnd = WindowNative.GetWindowHandle(this);
                if (StudioRuntime.Experimental)
                {
                    var catalog = new NativeInputCatalog(hwnd, _controller!.FeedbackSettings);
                    _runtime = new StudioRuntime(catalog, _controller.RuntimeProfile with { ScriptsEnabled = false }, _controller.Deadzone);
                    return;
                }
                var input = new CoPilotInputMonitor(new EliteInputMonitor(hwnd, true, null, VerifyGameInput),
                    background => new EliteInputMonitor(hwnd, false, background));
                var feedback = new FeedbackDispatcher(new WindowsFeedbackOutput(input));
                try
                {
                    feedback.Configure(_controller!.FeedbackSettings);
                    using (BenchmarkTrace.Measure("service.runtime"))
                        _runtime = new StudioRuntime(input, _controller!.RuntimeProfile, _controller.Deadzone, feedback);
                }
                catch { feedback.Dispose(); input.Dispose(); throw; }
                ConnectSoundboard(_runtime);
                _runtime.SetScriptsEnabled(false);
            }
        }
        catch (Exception error) { _startupError = "Controller monitoring is unavailable: " + error.Message; }
    }

    private void ConnectSoundboard(StudioRuntime runtime)
    {
        var queue = DispatcherQueue;
        // Keep file access and audio off the input thread. Bound queued work even for looping Lua.
        int pending = 0;
        runtime.SoundRequested += id =>
        {
            if (Interlocked.Increment(ref pending) > Soundboard.ScriptQueueLimit)
            {
                Interlocked.Decrement(ref pending);
                return;
            }
            if (!queue.TryEnqueue(() =>
            {
                Interlocked.Decrement(ref pending);
                if (_runtime == runtime && runtime.ScriptsEnabled) _voice?.PlayScriptSound(id);
            })) Interlocked.Decrement(ref pending);
        };
    }

    private void SetStreamOverlay(StreamOverlaySettings settings)
    {
        _preferences.SaveStreamOverlay(settings);
        _streamOverlay = settings;
        _vision?.RefreshStreamOverlay();
    }

    private void PrepareVision()
    {
        var gamePlugins = _gamePlugins!;
        using (BenchmarkTrace.Measure("service.vision"))
            _vision ??= new DesktopVisionService(AppWindow.Id, () => _runtime, () => _controller!.ActiveProfile, () => _controller!.StartOutputAsync(),
                () => gamePlugins.Plugins, gamePlugins, _controller)
            {
                Notifications = _notifications,
                History = _history,
                XboxCpuConversion = _preferences.LoadXboxCpuConversion(),
                ReadStreamOverlay = () => _streamOverlay,
                CaptionsChanged = () =>
                {
                    if (_ready && !_closing && _page == "captions" && _clientVisible) Post(new { type = "captionsChanged" });
                },
                ToggleStreamOverlay = () =>
                {
                    SetStreamOverlay(_streamOverlay with { Enabled = !_streamOverlay.Enabled });
                    if (_ready && !_closing) PublishSnapshot();
                },
                StopAllFromPlayer = StopAllAsync,
                HasPendingEdits = () => _hasUnsavedChanges,
                ShowPluginWorkspace = () => _nativeHome?.Visible == true ? OpenStudioAsync() : Task.CompletedTask,
                PlayerNarration = _narration,
                LibraryChanged = RefreshGameCovers,
                PreparePlayerInput = PrepareInput,
                PlayerFeedback = new(async () => DiagnosticPreview.Create(
                    await _session.CollectAsync("manual", _lifetime.Token), ReportContact()), OpenDraft, SaveReportAsync),
                PlaybackInterrupted = RecordPlaybackInterruption
            };
        _vision.RegisterHistory();
        _recordingFolders ??= new(AppWindow.Id, _vision, IsPlaying, () => { if (_ready && !_closing) Post(new { type = "recordingsChanged" }); });
    }

    private void QueueLibraryPreload()
    {
        if (_libraryPreloadQueued || _closing) return;
        _libraryPreloadQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_closing) return;
            _ = PcLibrary.PreloadAsync();
            _ = _vision!.PreloadLibraryAsync();
        });
    }

    private void RefreshGameCovers()
    {
        if (_preparedPage is "marketplace" or "plugins" or "gameAddon") PublishSnapshot();
    }

    private void RestoreHomeFocus()
    {
        if (!_closing && _nativeHome?.Visible == true)
            _nativeHome.RestoreKeyboardFocus(WindowNative.GetWindowHandle(this));
    }

    private async Task OpenNativeHomeAsync()
    {
        PauseBackgroundChecks();
        try
        {
            await PrepareControllerAsync();
            if (_closing) return;
            if (VerifyGameInput) PrepareInput();
            PrepareVision();
            if (_nativeHome is null)
            {
                _nativeHome = new NativeRemoteHome(_vision!, OpenStudioAsync, PrepareInput, StopAllAsync,
                    _preferences.SaveXboxCpuConversion, label => { if (_active) _narration.Focus(label); });
                DesktopContent.Children.Add(_nativeHome.View);
            }
            if (_browser is not null) _browser.Visibility = Visibility.Collapsed;
            StopDesktopSplash();
            DismissStartupSplash();
            DesktopLoading.Visibility = Visibility.Collapsed;
            int visit = ++_homeVisit;
            await _nativeHome.ShowAsync();
            UpdatePresentation();
            BenchmarkTrace.Record("native.ready");
            QueueLibraryPreload();
            if (_browser != null) _ = ReleaseHiddenEditorAsync(visit);
        }
        catch (Exception error) { if (!_closing) ShowError(error.Message); }
    }

    private async Task ReleaseHiddenEditorAsync(int visit)
    {
        try
        {
            // Keep quick switches instant. Only the optional player-first path can unload
            // an editor. A viewer shares the WebView environment and must retain it.
            await Task.Delay(TimeSpan.FromSeconds(5), _lifetime.Token);
            if (_closing || _initializing || visit != _homeVisit || _nativeHome?.Visible != true ||
                _browser is not { } browser || _web is not { } core || !_ready || _page != "dashboard" ||
                _hasUnsavedChanges || _gameplayWindow != null || _requests.Count != 0 || _mediaRequests != 0 ||
                _preferenceMigration is { IsCompleted: false } || _vision?.AssistantBusy == true ||
                _controller?.AssistantStarting == true || _vision?.HasActiveTrainingRecording == true ||
                _runtime?.Recording is { IsRecording: true } or { Pending: not null }) return;
            using var timing = BenchmarkTrace.Measure("webview.retire");
            _ready = false;
            _statusTimer.Stop();
            _detachBrowserEvents?.Invoke();
            _detachBrowserEvents = null;
            _web = null;
            _browser = null;
            try { browser.Close(); }
            finally
            {
                _profileHandle?.Dispose();
                _profileHandle = null;
                DesktopContent.Children.Remove(browser);
            }
            RestoreHomeFocus();
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception error) { Trace.TraceError("Editor release failed: {0}", error.Message); }
    }

    private async Task OpenStudioAsync()
    {
        if (_closing || _initializing) return;
        _session.BeginEditorAttempt();
        _homeVisit++;
        _clientVisible = true;
        _nativeHome?.Hide();
        if (_browser is not null) _browser.Visibility = Visibility.Visible;
        if (_ready)
        {
            UpdatePresentation(); PublishSnapshot(); PublishStatus();
        }
        else
        {
            DesktopLoading.Visibility = Visibility.Visible;
            await InitializeAsync();
        }
    }

    private async Task InitializeAsync()
    {
        if (_initializing || _closing) return;
        using var timing = BenchmarkTrace.Measure("desktop.initialize");
        _initializing = true;
        DesktopContent.Visibility = Visibility.Visible;
        DesktopWebViewHelp.Visibility = DesktopRetry.Visibility = DesktopEmergencyStop.Visibility = DesktopReport.Visibility = Visibility.Collapsed;
        StartDesktopSplash(0.12, "Starting AccessRelay Studio…");
        var startup = _startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = attempt.Token;
        Task<GamePackInventory>? scan = null;
        string failureCategory = "startup";
        try
        {
            // Validation does file I/O only. Extension factories and all HWND-bound objects stay on the UI thread.
            if (!_started)
            {
                var library = new GamePackLibrary(DesktopEnvironment.GamePackDirectory);
                scan = Task.Run(() => library.ScanPreferred(token), token);
            }
            string assets = Path.Combine(AppContext.BaseDirectory, "DesktopUi");
            if (!File.Exists(Path.Combine(assets, "index.html")))
                throw new FileNotFoundException("The installed interface files are missing. Open AccessRelay from its complete release folder.");
            if (_web is null)
            {
                string cache = DesktopEnvironment.DataDirectory("WebCache") ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "DesktopCache");
                // Fail through our own accessible recovery screen before WebView2 opens a blocking dialog.
                failureCategory = "cache";
                Directory.CreateDirectory(Path.Combine(cache, "EBWebView"));
                failureCategory = "startup";
                if (_replaceBrowser || _browser is null)
                {
                    if (_browser is not null) { _browser.Close(); DesktopContent.Children.Remove(_browser); }
                    // WinUI passes files dropped from Windows on to the page only with AllowDrop.
                    _browser = new WebView2 { AllowDrop = true };
                    DesktopContent.Children.Add(_browser);
                    _replaceBrowser = false;
                }
                var options = new CoreWebView2EnvironmentOptions();
                if (DesktopEnvironment.IsVerification)
                {
                    string[] args = Environment.GetCommandLineArgs();
                    int index = Array.IndexOf(args, "--ui-debug-port");
                    if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out int port) && port is >= 1024 and <= 65535)
                        options.AdditionalBrowserArguments = $"--remote-debugging-port={port}";
                }
                bool existing = Directory.Exists(Path.Combine(cache, "EBWebView", "Default", "Local Storage"));
                CoreWebView2Environment environment;
                failureCategory = "runtime";
                SetDesktopSplashStage(0.32, "Initializing interface engine…");
                using (BenchmarkTrace.Measure("webview.environment"))
                    environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, cache, options);
                if (_closing) return;
                using (BenchmarkTrace.Measure("webview.initialize"))
                    await _browser.EnsureCoreWebView2Async(environment);
                if (_closing) return;
                failureCategory = "startup";
                var core = _browser.CoreWebView2 ?? throw new InvalidOperationException(
                    "WebView2 could not open the interface. Try again or repair the WebView2 runtime.");
                core.Settings.AreDevToolsEnabled = DesktopEnvironment.IsVerification;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.AreDefaultScriptDialogsEnabled = false;
                core.SetVirtualHostNameToFolderMapping(DesktopOrigin.Host, assets, CoreWebView2HostResourceAccessKind.DenyCors);
                string scene = Path.Combine(AppContext.BaseDirectory, "Scene");
                if (Directory.Exists(scene)) core.SetVirtualHostNameToFolderMapping("scene.accessrelay.test", scene, CoreWebView2HostResourceAccessKind.DenyCors);
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.NewWindowRequested += (_, args) => args.Handled = true;
                core.DownloadStarting += (_, args) => args.Cancel = true;
                core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
                _browserCache = cache;
                _profileHandle?.Dispose();
                _profileHandle = OpenProfileHandle(cache);
                _existingProfile = existing;
                _newProfileFrame = 0;
                _web = core;
                core.NavigationStarting += (_, args) => args.Cancel = !TrustedPage(args.Uri);
                // The event sender can be a different managed projection. Capture this
                // exact generation for the identity guard, including after a later reopen.
                void Receive(CoreWebView2 _, CoreWebView2WebMessageReceivedEventArgs args) => MessageReceivedAsync(core, args);
                void Request(CoreWebView2 _, CoreWebView2WebResourceRequestedEventArgs args) => MediaRequestedAsync(core, args);
                void Failed(CoreWebView2 _, CoreWebView2ProcessFailedEventArgs args) => InterfaceProcessFailed(core, args);
                core.WebMessageReceived += Receive;
                core.AddWebResourceRequestedFilter(MediaOrigin + "/*", CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter("https://plugins.accessrelay.test/plugins/*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += Request;
                core.ProcessFailed += Failed;
                _detachBrowserEvents = () =>
                {
                    core.ProcessFailed -= Failed;
                    core.WebMessageReceived -= Receive;
                    core.WebResourceRequested -= Request;
                };
                core.NavigationCompleted += (_, args) =>
                {
                    if (_closing || core != _web) return;
                    BenchmarkTrace.Record("webview.navigated");
                    if (!args.IsSuccess) ShowError("The local interface could not open: " + args.WebErrorStatus, "navigation");
                };
            }
            BenchmarkTrace.Record("webview.navigate");
            SetDesktopSplashStage(0.62, "Loading workspace…");
            _resourcePanelVisible = false;
            _ready = false; _web.Navigate(AppUrl); _statusTimer.Start();
            if (!_started)
            {
                await PrepareControllerAsync();
                if (_closing) return;
                var gamePlugins = _gamePlugins!;
                var validated = await scan!;
                if (_closing) return;
                if (_controller!.ActiveProfile.GamePack is { } pin && !validated.Deferred.IsEmpty)
                {
                    var discovered = validated;
                    validated = await Task.Run(() => discovered.Resolve(token, pin), token);
                    if (_closing) return;
                }
                _controller.ApplyInventory(gamePlugins.Activate(validated));
                PrepareInput();
                SetDesktopSplashStage(0.84, "Preparing dashboard…");
                using (BenchmarkTrace.Measure("service.voice"))
                    _voice ??= new DesktopVoiceService(AppWindow.Id, () => _runtime, PublishSnapshot, () => gamePlugins.AudioSources, () => _vision?.VoiceConnection,
                        () => EnsureLlmManager().GetActivePluginProvider());
                using (BenchmarkTrace.Measure("service.marketplace"))
                    _marketplace ??= new DesktopMarketplaceService(_controller, gamePlugins, RequireMarketplaceIdle,
                        offline: DesktopEnvironment.IsVerification && Environment.GetCommandLineArgs().Contains("--ui-offline", StringComparer.Ordinal),
                        libraryCover: id => _vision?.LibraryCover(id));
                PrepareVision();
                using (BenchmarkTrace.Measure("service.assistant"))
                    _assistant ??= new DesktopAssistantService(AppWindow.Id, DispatcherQueue, _controller, _vision!, _voice,
                        () => _runtime, () => _hasUnsavedChanges, () => EnsureLlmManager().GetActivePluginProvider());
                _started = true;
                // The native home checks the consoles itself.
                if (_nativeHome is null) _playerRestore = _vision!.RestorePlayerAsync();
            }
            startup.TrySetResult(true);
        }
        catch (Exception error)
        {
            attempt.Cancel();
            await DiscardProfileReadAsync();
            if (scan != null && !scan.IsCompletedSuccessfully)
            {
                try { await scan; } catch (Exception) { /* The first startup error is reported below. */ }
            }
            if (!_closing)
            {
                if (_web == null && _browser != null) _replaceBrowser = true;
                string message = failureCategory switch
                {
                    "cache" => "Studio could not open its WebView2 data folder. Check that the cache is a writable folder and try again.",
                    "runtime" when error.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003) =>
                        "Studio could not find the Microsoft Edge WebView2 Runtime. Install or repair the Evergreen Runtime, then restart Studio.",
                    "runtime" => "Studio could not start WebView2. Try again or repair the Microsoft Edge WebView2 Runtime and restart Studio.",
                    _ => error.Message
                };
                ShowError(message, failureCategory);
            }
        }
        finally { startup.TrySetResult(false); _initializing = false; }
    }

    private static bool TrustedPage(string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.Host == DesktopOrigin.Host && uri.IsDefaultPort
        && uri.AbsolutePath is "/index.html" or "/";

    private void InterfaceProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (_closing || sender != _web) return;
        RecordFailure(args.ProcessFailedKind switch
        {
            CoreWebView2ProcessFailedKind.BrowserProcessExited => "browser",
            CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.FrameRenderProcessExited => "renderer",
            CoreWebView2ProcessFailedKind.RenderProcessUnresponsive => "unresponsive",
            CoreWebView2ProcessFailedKind.GpuProcessExited => "gpu",
            _ => "other"
        });
        string diagnostic = $"{DateTimeOffset.Now:O} {args.ProcessFailedKind}: {args.Reason}, exit {args.ExitCode}, {args.ProcessDescription}";
        Trace.TraceError("Desktop interface: {0}", diagnostic);
        if (DesktopEnvironment.DataDirectory("Diagnostics") is { } folder)
        {
            try { Directory.CreateDirectory(folder); File.AppendAllText(Path.Combine(folder, "interface.log"), diagnostic + Environment.NewLine); }
            catch (Exception) { }
        }
        // GPU and utility processes recover automatically. A browser exit closes the control,
        // so Retry must create a fresh WebView rather than navigate a closed instance.
        if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
        { _replaceBrowser = true; _web = null; }
        else if (args.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.RenderProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive or CoreWebView2ProcessFailedKind.FrameRenderProcessExited)) return;
        ShowError("The interface stopped. Choose Try opening the interface again to recover, or Stop all processing.", null);
    }

    private async void MessageReceivedAsync(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_closing || !TrustedPage(args.Source)) return;
        string[] files = DroppedFiles(args);
        // Navigation may finish before the inventory. Do not expose a partially constructed service graph.
        if (_startup is { } startup && !await startup.Task) return;
        if (_closing || sender != _web) return;
        string? id = null;
        bool registered = false, historyRead = false;
        try
        {
            string json = args.WebMessageAsJson;
            if (json.Length > 2 * 1024 * 1024) throw new InvalidDataException("The interface request is too large.");
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            var request = document.RootElement;
            id = request.Text("id");
            if (id.Length is < 1 or > 128 || id.Any(char.IsControl) || _requests.Count >= 32 || !_requests.Add(id))
                throw new InvalidDataException("The request ID is invalid or already pending.");
            registered = true;
            // Return an incompatible-client error to the original request instead of
            // leaving it waiting for an acknowledgement with a missing identifier.
            if (request.Number("protocol") != 1) throw new InvalidDataException("The interface protocol is not supported.");
            string method = request.Text("method");
            historyRead = method is "vision.historyPage" or "vision.historyAggregate" or "vision.historyDetail" or "vision.historyEvidence"
                or "vision.historySessionContext" or "vision.historyRecommendationStatus" or "vision.historyOverview";
            if (method == "app.previewFrame")
            {
                bool Current() => !_closing && _ready && sender == _web && TrustedPage(sender.Source);
                await _previewWriter.SendAsync(sender, id, _vision?.ReadMedia("preview"), Current);
                return;
            }
            using var bootstrap = method == "app.bootstrap" ? BenchmarkTrace.Measure("bridge.bootstrap") : null;
            var parameters = request.TryGetProperty("params", out var supplied) && supplied.ValueKind == JsonValueKind.Object
                ? supplied.Clone() : JsonSerializer.SerializeToElement(new { });
            object? result;
            if (!historyRead && (method.StartsWith("controller.", StringComparison.Ordinal) || method.StartsWith("vision.", StringComparison.Ordinal) || method.StartsWith("voice.", StringComparison.Ordinal))
                && method.Split('.')[1] is not ("state" or "recordGet" or "luaGet" or "trajectory" or "libraryLoad" or "accountLoad" or "gameRecordList" or "diagnosticList"))
                _assistant?.ForegroundCommand();
            if (method is "voice.start" or "vision.xboxConnect" or "vision.start")
                await (_llm?.UnloadLocalModelAsync(_lifetime.Token) ?? Task.CompletedTask);
            if (method is "controller.profileSelect" or "controller.profileCreate" or "controller.profileDuplicate"
                or "controller.profileDelete" or "controller.profileImport" or "controller.packImport"
                or "controller.packCreateSetup" or "controller.outputStart" or "controller.scriptsSet"
                or "controller.recordStart" or "controller.trainerStart" or "voice.start" or "vision.diagnosticStart" or "vision.gameRecordStart"
                or "vision.xboxConnect" or "vision.libraryPlay" or "vision.start" or "vision.recordStart" or "vision.trainingStart"
                or "vision.profileSelect" or "vision.profileDuplicate" or "vision.profileDelete" or "app.stopAll")
                PauseBackgroundChecks();
            if (method.StartsWith("workspace.", StringComparison.Ordinal))
            {
                string rest = method[10..];
                int dot = rest.IndexOf('.');
                if (dot <= 0 || dot == rest.Length - 1) throw new InvalidDataException("Invalid workspace command.");
                string pluginId = rest[..dot], action = rest[(dot + 1)..];
                var workspace = _gamePlugins?.FindWorkspacePlugin(pluginId) ?? throw new InvalidDataException("That workspace add-on is not installed.");
                result = await workspace.InvokeAsync(action, parameters, _lifetime.Token);
            }
            else if (method.StartsWith("controller.", StringComparison.Ordinal)) result = await _controller!.InvokeAsync(method[11..], parameters);
            else if (method.StartsWith("vision.", StringComparison.Ordinal)) result = await _vision!.InvokeAsync(method[7..], parameters);
            else if (method.StartsWith("captions.", StringComparison.Ordinal)) result = await _vision!.CaptionCommandAsync(method[9..], parameters);
            else if (method.StartsWith("voice.", StringComparison.Ordinal))
            {
                // The page can't see where a dropped file is, so the paths come from WebView2.
                if (method == "voice.datasetDrop")
                    parameters = JsonSerializer.SerializeToElement(new { files, isolateDialogue = parameters.Flag("isolateDialogue", true) });
                result = await _voice!.InvokeAsync(method[6..], parameters);
                if (method == "voice.profileDelete") _narration.ProfileRemoved(parameters.Id());
            }
            else result = await AppCommandAsync(method, parameters);
            bool initial = method == "app.bootstrap";
            bool sent = Post(new { type = "response", id, ok = true, result }, initial ? "bridge.initial" : "bridge.response");
            // Bootstrap already contains a full snapshot. Start the periodic interval on successful delivery.
            if (initial && sent) _snapshotAt = Stopwatch.GetTimestamp();
            if (!historyRead && !method.StartsWith("captions.", StringComparison.Ordinal) && !method.StartsWith("app.diagnostics.", StringComparison.Ordinal) && !method.StartsWith("app.recordings.", StringComparison.Ordinal)
                && !method.StartsWith("app.models.", StringComparison.Ordinal)
                && (!method.StartsWith("app.llm.", StringComparison.Ordinal) || method is "app.llm.setActive" or "app.llm.saveProvider" or "app.llm.deleteProvider" or "app.llm.providerAction")
                && !method.StartsWith("app.notifications.", StringComparison.Ordinal) && !method.StartsWith("workspace.", StringComparison.Ordinal)
                && (!method.StartsWith("app.narration.", StringComparison.Ordinal) || method is "app.narration.configure" or "app.narration.pause" or "app.narration.resume")
                && method is not ("app.firstFrame" or "app.page" or "app.bootstrap" or "app.draftState" or "app.themeSet" or "app.benchmark" or "app.poseSettings" or "app.objectSettings" or "app.resourceVisibility")) PublishSnapshot();
        }
        catch (Exception error)
        {
            Post(new { type = "response", id, ok = false, error = error is OperationCanceledException ? "The operation was cancelled." : error.Message });
            if (!historyRead) PublishSnapshot();
        }
        finally { if (registered && id is not null) _requests.Remove(id); }
    }

    private static string[] DroppedFiles(CoreWebView2WebMessageReceivedEventArgs args) =>
        [.. (args.AdditionalObjects ?? []).OfType<CoreWebView2File>().Select(file => file.Path).Where(path => path.Length > 0)];

    private async Task<object?> AppCommandAsync(string method, JsonElement args)
    {
        const string narration = "app.narration.";
        if (method.StartsWith(narration, StringComparison.Ordinal))
            return await _narration.CommandAsync(method[narration.Length..], args, _active && _ready && IsPresenting());
        if (method.StartsWith("app.diagnostics.", StringComparison.Ordinal))
            return await DiagnosticsCommandAsync(method, args);
        if (method.StartsWith("app.library.", StringComparison.Ordinal))
            return await PcLibrary.InvokeAsync(method[12..], args);
        if (method.StartsWith("app.models.", StringComparison.Ordinal))
            return await (_audioModels ??= new(() => _voice?.HoldsModels() == true || _vision?.Captioning == true, () => { _voice?.ModelsChanged(); PublishSnapshot(); },
                _voice?.ModelPackages() ?? [], onBeforeRemoveLlm: id => _llm?.UnloadIfLoadedAsync(id) ?? Task.CompletedTask))
                .InvokeAsync(method[11..], args);
        if (method.StartsWith("app.llm.", StringComparison.Ordinal))
            return await EnsureLlmManager().InvokeAsync(method[8..], args, _lifetime.Token);
        if (method.StartsWith("app.notifications.", StringComparison.Ordinal))
            return NotificationCommand(method[18..], args);
        if (method.StartsWith("app.recordings.", StringComparison.Ordinal))
            return await (_recordingFolders ?? throw new InvalidOperationException("Recording is unavailable.")).InvokeAsync(method[15..], args);
        if (method.StartsWith("app.marketplace.", StringComparison.Ordinal))
        {
            try { return await (_marketplace ?? throw new InvalidOperationException("Marketplace is unavailable.")).InvokeAsync(method[16..], args); }
            catch when (method == "app.marketplace.refresh")
            {
                _addOnCheck?.RetryLater();
                throw;
            }
        }
        if (method.StartsWith("app.assistant", StringComparison.Ordinal))
            return await (_assistant ?? throw new InvalidOperationException("The assistant adapter is unavailable.")).InvokeAsync(method[4..], args);
        switch (method)
        {
            case "app.developmentUpdatesPaused":
                bool paused = args.GetProperty("paused").GetBoolean();
                if (_studioUpdates is null || !_studioUpdates.Development)
                    throw new InvalidOperationException("Development updates are unavailable.");
                _studioUpdates.SetPaused(paused);
                _studioCheck?.SetSuspended(paused);
                return null;
            case "app.updateLocalStudio":
                if (_studioUpdates is null) throw new InvalidOperationException("Studio updates are unavailable.");
                _studioUpdates.StartLocalUpdate(() => !_hasUnsavedChanges && IdleForUpdates(), _lifetime.Token);
                return null;
            case "app.compareWithMain":
                return await (_studioUpdates ?? throw new InvalidOperationException("Studio updates are unavailable.")).CompareWithMainAsync(_lifetime.Token);
            case "app.checkStudioUpdate":
                if (_studioUpdates?.Paused == true) return null;
                _studioUpdates?.Queue();
                _studioCheck?.CheckSoon();
                return null;
            case "app.firstFrame":
                if (_ready && !_existingProfile && _newProfileFrame == 0)
                    _newProfileFrame = Stopwatch.GetTimestamp();
                InterfaceReady();
                if (_ready) QueueLibraryPreload();
                if (_ready && _web != null && _browserCache != null)
                    _preferenceMigration ??= DesktopOrigin.MigrateAsync(_web, DesktopContent, _browserCache, _existingProfile, _lifetime.Token);
                return null;
            case "app.bootstrap":
                // Existing full-state clients (including diagnostics) can still request the complete inventory.
                bool home = args.Flag("home");
                if (home) _page = _preparedPage = "dashboard";
                else
                {
                    _voice!.Prepare(); _vision!.Prepare();
                    await _controller!.EnsureHistoryAsync(_lifetime.Token);
                }
                _ready = true; StopDesktopSplash(); _ = FinishStartupSplashAsync(); DesktopLoading.Visibility = Visibility.Collapsed; UpdatePresentation();
                StartUpdateChecks();
                return Snapshot(full: !home);
            case "app.benchmark" when DesktopEnvironment.IsVerification && BenchmarkTrace.Enabled:
                // Never accept arbitrary trace messages, key values or UI content.
                switch (args.Text("stage"))
                {
                    case "commit": BenchmarkTrace.Record("home.commit"); break;
                    case "frame": BenchmarkTrace.Record("home.frame"); break;
                    case "input": BenchmarkTrace.Record("home.input"); break;
                }
                return null;
            case "app.nativeHome" when _nativeHome is not null:
                if (_page != "dashboard" || _hasUnsavedChanges || _vision!.AssistantBusy)
                    throw new InvalidOperationException("Finish the current action and return to Dashboard first.");
                if (!_vision.Player.Direct)
                {
                    _vision.RequirePluginIdle();
                }
                await OpenNativeHomeAsync(); return null;
            case "app.page":
                string page = args.Text("page", "dashboard");
                bool isWorkspacePage = page.StartsWith("workspace:", StringComparison.Ordinal)
                    && _gamePlugins?.FindWorkspacePlugin(page[10..]) is not null;
                if (!isWorkspacePage && page is not ("dashboard" or "controller" or "scripts" or "vision" or "training" or "voice" or "captions" or "library" or "plugins" or "marketplace" or "gameAddon" or "settings")) throw new InvalidDataException("Choose an available page.");
                bool resuming = !_clientVisible || page != _page;
                _page = page; _clientVisible = args.Flag("visible", true); UpdatePresentation();
                if (_vision != null) _vision.DisplayedHistoryOwner = page == "gameAddon" ? args.Text("pluginId") : null;
                int request = ++_pageRequest;
                if (!_clientVisible) return null;
                if (resuming && page is ("marketplace" or "plugins") && _marketplace?.RefreshOnReturn == true)
                    _addOnCheck?.CheckSoon();
                if (resuming && page is ("marketplace" or "plugins" or "gameAddon"))
                    _ = _vision!.PreloadLibraryAsync();
                if (resuming && page is ("vision" or "training" or "gameAddon") && !_vision!.AssistantBusy)
                    _vision.DiscoverXboxIfNeeded();
                if (page == _preparedPage)
                {
                    // Reconcile a missed snapshot on return, without duplicating the initial bootstrap.
                    if (resuming && _ready) PublishSnapshot();
                    return null;
                }
                if (page == "voice") _voice!.Prepare();
                if (page is "vision" or "training" or "gameAddon") _vision!.Prepare();
                if (!_closing && request == _pageRequest)
                {
                    _preparedPage = page;
                    PublishSnapshot(openingLibrary: page == "library");
                }
                return null;
            case "app.openXboxProfile":
                await Windows.System.Launcher.LaunchUriAsync(new Uri("https://account.xbox.com/profile")); return null;
            case "app.gameplayDetach": await DetachGameplayAsync(); return null;
            case "app.gameplayAttach": DispatcherQueue.TryEnqueue(AttachGameplay); return null;
            case "app.draftState": _hasUnsavedChanges = args.Flag("dirty"); return null;
            case "app.themeSet":
                string theme = args.Text("theme");
                if (theme is not ("light" or "dark")) throw new InvalidDataException("Choose light or dark mode.");
                // Add-ons can still be loading. The interface asks again when they are ready.
                ApplyTheme(theme, _controller?.Themes.FirstOrDefault(item => item.Id == args.Text("id") && item.Base == theme)?.Theme);
                return null;
            case "app.poseSettings":
            case "app.poseSelectionSet":
            case "app.poseBenchmark":
            case "app.poseCancel":
                return await _vision!.PoseCommandAsync(method, args);
            case "app.objectSettings":
            case "app.objectModeSet":
            case "app.objectImport":
            case "app.objectRemove":
            case "app.objectBenchmark":
                return await _vision!.ObjectCommandAsync(method, args);
            case "app.streamOverlaySet":
                SetStreamOverlay(args.Read<StreamOverlaySettings>());
                return _streamOverlay;
            case "app.xboxColorConversionSet":
                bool forceCpu = args.GetProperty("forceCpu").GetBoolean();
                _preferences.SaveXboxCpuConversion(forceCpu);
                _vision!.XboxCpuConversion = forceCpu;
                return null;
            case "app.resourceVisibility":
                _resourcePanelVisible = args.GetProperty("visible").GetBoolean();
                UpdatePresentation(); return null;
            case "app.resourceMonitoringSet":
                bool monitorEnabled = args.GetProperty("enabled").GetBoolean();
                _preferences.SaveResourceMonitoring(monitorEnabled);
                _resourceMonitoringEnabled = monitorEnabled; UpdatePresentation(); return null;
            case "app.close":
                if (!args.Flag("discard")) throw new InvalidOperationException("Confirm whether to keep editing before closing.");
                // Explicit close requests must run the same cleanup as the native close gesture.
                _discardClose = true; DispatcherQueue.TryEnqueue(async () => await CloseAsync()); return null;
            case "app.stopAll": await StopAllAsync(); return new { message = "Playback, capture, voice, scripts and controller output stopped." };
            case "app.installDriver":
                await VirtualMicDriver.InstallAsync(); return new { message = "The virtual device driver is ready." };
            case "app.probeOutput": return new { message = await Task.Run(VirtualOutput.ProbeStatus) };
            case "app.openProfilesFolder":
                Directory.CreateDirectory(_controller!.ProfileDirectory);
                await Windows.System.Launcher.LaunchFolderPathAsync(_controller.ProfileDirectory); return null;
            case "app.openVoiceProfilesFolder":
            {
                string folder = DesktopEnvironment.DataDirectory("VoiceProfiles") ?? new VoiceProfiles().DirectoryPath;
                Directory.CreateDirectory(folder); await Windows.System.Launcher.LaunchFolderPathAsync(folder); return null;
            }
            default: throw new InvalidOperationException("The interface action is not supported: " + method);
        }
    }

    private object? NotificationCommand(string action, JsonElement args)
    {
        switch (action)
        {
            case "load": return _notifications.State();
            case "read": _notifications.MarkRead(args.Text("id") is { Length: > 0 } read ? read : null); return null;
            case "dismiss": _notifications.Dismiss(args.Text("id")); return null;
            case "clear": _notifications.Clear(); return null;
            case "mute": _notifications.SetMuted(args.Text("source"), args.Flag("muted")); return null;
            case "delivery": _notifications.SetDelivery(args.EnumValue<NotificationDelivery>("delivery")); return null;
            case "overlay":
                _notifications.SetOverlay(args.Read<NotificationOverlay>());
                _vision?.UpdateNotificationOverlay(_notifications.Overlay);
                return null;
            case "withdraw": _notifications.Withdraw(NotificationSource(args).Id, args.Text("key")); return null;
            case "post":
                var (id, name) = NotificationSource(args);
                _notifications.Post(id, name, new(args.Text("message"))
                {
                    Title = args.Text("title"), Key = args.Text("key"), Tone = args.EnumValue<NotificationTone>("tone"),
                    Quiet = args.Flag("quiet"), LiveOnly = args.Flag("liveOnly"),
                    OffersPage = id != StudioNotifications.StudioSource && args.Flag("offersPage")
                });
                return null;
            default: throw new InvalidOperationException("The notification action is not supported.");
        }
    }

    private StudioLlmManager EnsureLlmManager()
    {
        if (_llm is not null) return _llm;
        string prefs = DesktopEnvironment.DataDirectory("Preferences") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Preferences");
        return _llm = new StudioLlmManager(prefs, VoiceModelOption.Downloads, aiProviders: () => _gamePlugins?.AiProviders ?? []);
    }

    // A page names its add-on. Studio supplies the name that the user sees.
    private (string Id, string Name) NotificationSource(JsonElement args)
    {
        string id = args.Text("source", StudioNotifications.StudioSource);
        if (id == StudioNotifications.StudioSource) return (id, "Studio");
        if (_gamePlugins?.Plugins.FirstOrDefault(item => item.Id == id) is { } plugin) return (id, plugin.Name);
        if (_gamePlugins?.FindWorkspacePlugin(id) is { } workspace) return (id, workspace.Id);
        throw new InvalidDataException("This add-on is not installed.");
    }

    private void Deliver(StudioNotification notification)
    {
        if (_closing) return;
        switch (_notifications.Delivery)
        {
            case NotificationDelivery.Player:
                _vision?.ShowPlayerNotice(notification.Title is { } title ? title + ". " + notification.Message : notification.Message);
                break;
            // Studio shows its own pop-up while the user is looking at it. A live result has none.
            case NotificationDelivery.Windows when !DesktopEnvironment.IsVerification && (notification.Quiet || !_active || !IsPresenting()):
                WindowsNotifications.Show(notification, () => DispatcherQueue.TryEnqueue(() => { if (!_closing) ShowFromNotification(); }));
                break;
        }
    }

    private void ShowFromNotification()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        DesktopEnvironment.Present(this);
        SetForegroundWindow(WindowNative.GetWindowHandle(this));
    }

    // Raised on any thread. A burst sends the interface one update.
    private void QueueNotifications()
    {
        if (Interlocked.Exchange(ref _notificationsQueued, 1) == 1) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            Volatile.Write(ref _notificationsQueued, 0);
            if (_ready) Post(new { type = "notifications", notifications = _notifications.State() }, "bridge.notifications");
        })) Volatile.Write(ref _notificationsQueued, 0);
    }

    private void ApplyTheme(string theme, StudioTheme? colors = null)
    {
        _theme = theme; _themeColors = colors; _gameplayWindow?.SetTheme(theme, colors);
        DesktopThemes.ApplyBrushes(theme, colors);
        bool dark = theme == "dark";
        DesktopRoot.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        var title = AppWindow.TitleBar;
        title.ButtonBackgroundColor = title.ButtonInactiveBackgroundColor = Colors.Transparent;
        title.ButtonForegroundColor = title.ForegroundColor = DesktopThemes.Color(theme, colors, "ink");
        title.ButtonHoverBackgroundColor = DesktopThemes.Color(theme, colors, "hover");
        title.ButtonPressedBackgroundColor = DesktopThemes.Color(theme, colors, dark ? "neutral-bg" : "line");
        title.ButtonInactiveForegroundColor = title.InactiveForegroundColor = DesktopThemes.Color(theme, colors, "muted");
    }

    private object Snapshot(bool full = false, bool openingLibrary = false)
    {
        if (!full && _preparedPage == "dashboard") return new
        {
            addOnUpdates = _marketplace?.UpdateSummary(), studioUpdate = _studioUpdates?.State(),
            version = BuildInfo.Version, preparedPage = "dashboard", themes = _controller!.Themes,
            workspacePlugins = _gamePlugins!.WorkspacePresentations,
            controller = _controller!.HomeState(), voice = _voice!.GetState(), vision = _vision!.HomeState(),
            settings = new { nativeHome = _nativeHome is not null, startupError = _startupError, resourceMonitoringEnabled = _resourceMonitoringEnabled,
                narration = _narration.Snapshot(),
                benchmarkTrace = DesktopEnvironment.IsVerification && BenchmarkTrace.Enabled },
            system = _performance.Latest, gameplayWindow = new { detached = _gameplayWindow is not null }
        };
        return new
        {
            addOnUpdates = _marketplace?.UpdateSummary(), studioUpdate = _studioUpdates?.State(),
            version = BuildInfo.Version, preparedPage = _preparedPage, themes = _controller!.Themes,
            controller = _controller!.GetState(), vision = _vision!.GetState(), voice = _voice!.GetState(_preparedPage == "scripts"), marketplace = _marketplace!.GetState(),
            gamePlugins = _gamePlugins!.Presentations(_marketplace!.InstalledGameCover),
            // Hand off ready lists once on entry. Periodic snapshots must stay small.
            library = openingLibrary ? new { xbox = _vision.CachedXboxLibrary, pc = _pcLibrary?.CachedLibrary } : null,
            workspacePlugins = _gamePlugins!.WorkspacePresentations,
            settings = new { xboxCpuConversion = _vision!.XboxCpuConversion, driverAvailable = VirtualMicDriver.IsAvailable, buildFolder = AppContext.BaseDirectory, appDirectory = AppContext.BaseDirectory,
                streamOverlay = _streamOverlay,
                narration = _narration.Snapshot(),
                profileDirectory = _controller!.ProfileDirectory,
                experimental = BuildInfo.Experimental, engine = BuildInfo.Experimental ? "Rust / .NET" : "C# / .NET",
                interfaceTechnology = "React / WebView2 · local bundled files", platform = "Windows x64",
                startupError = _startupError, isVerification = DesktopEnvironment.IsVerification, assistant = _assistant?.UiState(),
                benchmarkTrace = DesktopEnvironment.IsVerification && BenchmarkTrace.Enabled,
                resourceMonitoringEnabled = _resourceMonitoringEnabled },
            system = _performance.Latest, gameplayWindow = new { detached = _gameplayWindow is not null }
        };
    }

    private void PublishSnapshot() => PublishSnapshot(openingLibrary: false);

    private void PublishSnapshot(bool openingLibrary)
    {
        if (!_ready || _closing) return;
        try
        {
            if (Post(new { type = "snapshot", state = Snapshot(openingLibrary: openingLibrary) }, "bridge.snapshot"))
                _snapshotAt = Stopwatch.GetTimestamp();
        }
        catch (Exception error) { Trace.TraceError("Desktop snapshot: {0}", error.Message); }
    }

    private void PauseBackgroundChecks()
    {
        _addOnCheck?.PauseActive();
        _studioCheck?.PauseActive();
        _marketplace?.CancelRefresh();
    }

    private void RequireMarketplaceIdle()
    {
        if (_closing)
            throw new InvalidOperationException("Studio is closing.");
        if (_vision?.Player.Connected == true)
            throw new InvalidOperationException("Disconnect the Xbox player before changing add-ons.");
        _vision?.RequirePluginIdle();
    }

    // Called from the pipe worker. Services and extension factories belong to the window thread.
    private Task<LocalAddOnReply> ApplyLocalAddOnAsync(LocalAddOnRequest request)
    {
        var reply = new TaskCompletionSource<LocalAddOnReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (_startup is { } startup) await startup.Task;
                if (_closing || _controller is not { } controller || _gamePlugins is not { } plugins)
                { reply.TrySetResult(new("failed", "Studio is not ready to update add-ons.")); return; }
                _localAddOns ??= new(DesktopEnvironment.GamePackDirectory, controller, plugins, () =>
                {
                    RequireMarketplaceIdle();
                    if (_hasUnsavedChanges) throw new InvalidOperationException("Save or discard your changes in Studio.");
                }, () => { _vision?.AdoptInstalledPlugin(); PublishSnapshot(); }, _lifetime.Token);
                reply.TrySetResult(await _localAddOns.ApplyAsync(request));
            }
            catch (Exception error) { reply.TrySetResult(new("failed", error.Message)); }
        })) reply.TrySetResult(new("failed", "Studio is closing."));
        return reply.Task;
    }

    private bool IsPlaying() => _vision!.Player.Connected || _vision.HasActiveGameRecording || _vision.Capturing || _runtime?.HasOutput == true || _voice?.BusyForUpdates == true;

    private bool IdleForUpdates()
    {
        if (_closing || !_ready || _nativeHome?.Visible == true || _vision?.AssistantBusy == true ||
            _controller?.CanCheckUpdates != true ||
            _marketplace?.Busy != false || _audioModels?.Busy == true || _voice?.BusyForUpdates == true || _voice?.TrainingActive == true) return false;
        try { RequireMarketplaceIdle(); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private void StartUpdateChecks()
    {
        if (_studioUpdates is not null || _marketplace is null) return;
        _studioUpdates = new StudioUpdateService(AppContext.BaseDirectory, BuildInfo.Version,
            DesktopEnvironment.DisableUpdates, PublishSnapshot);
        if (DesktopEnvironment.DisableUpdates) return;

        var dispatcher = DispatcherQueue;
        _studioUpdates.WatchLocalPublisher(() => dispatcher.TryEnqueue(async () =>
        {
            if (!_hasUnsavedChanges && !IsPlaying() && IdleForUpdates() && StudioUpdateService.CloseRequested(AppContext.BaseDirectory))
                await CloseAsync();
        }));

        _addOnCheck = new IdleUpdateCheck(IdleForUpdates, async token =>
        {
            await _marketplace.CheckInstalledAsync(token);
            PublishSnapshot();
        }, error =>
        {
            Trace.TraceInformation("Add-on check: {0}", error.GetType().Name);
            PublishSnapshot();
        }, _lifetime.Token);
        _addOnCheck.Start(TimeSpan.FromSeconds(5));

        if (!_studioUpdates.Enabled && !_studioUpdates.Local) return;
        _studioCheck = new IdleUpdateCheck(() => !_studioUpdates.Paused && IdleForUpdates(),
            _studioUpdates.CheckAsync, _studioUpdates.Failed, _lifetime.Token,
            normalInterval: _studioUpdates.Development || _studioUpdates.Local ? StudioUpdateService.DevelopmentInterval : null);
        if (_studioUpdates.Paused) _studioCheck.SetSuspended(true);
        else _studioCheck.Start(TimeSpan.FromSeconds(10));
    }

    private async Task AutoConnectControllerAsync()
    {
        if (_closing || _vision is null || _controller is not { } controller || !controller.AutoConnectDue()) return;
        _assistant?.ForegroundCommand();
        PauseBackgroundChecks();
        await controller.AutoStartAsync();
        if (_ready && !_closing) PublishSnapshot();
    }

    private void PublishStatus()
    {
        if (!_ready || _closing || !IsPresenting()) return;
        try
        {
            Post(new { type = "status", status = new { controller = _controller!.GetStatus(dashboard: _page == "dashboard"), vision = _vision!.GetStatus(),
                voice = _voice!.GetStatus(), narration = _narration.Status, system = _performance.Latest, gameplayWindow = new { detached = _gameplayWindow is not null } } }, "bridge.status");
            if (_snapshotAt == 0 || Stopwatch.GetElapsedTime(_snapshotAt).TotalSeconds >= 5) PublishSnapshot();
        }
        catch (Exception error) { Trace.TraceError("Desktop status: {0}", error.Message); }
    }

    private bool IsPresenting() => _nativeHome?.Visible != true && _clientVisible && AppWindow.IsVisible &&
        (AppWindow.Presenter is not OverlappedPresenter presenter || presenter.State != OverlappedPresenterState.Minimized);
    private void UpdatePresentation()
    {
        _lastHomeStatus = null;
        bool visible = !_closing && _ready && IsPresenting();
        _performance.Enabled = _resourceMonitoringEnabled && _resourcePanelVisible && visible && _page == "dashboard";
        _vision?.SetVisible((_gameplayWindow is null && visible && _page is "vision" or "training" or "gameAddon") || _gameplayWindow?.IsPresenting == true);
        _voice?.SetVisible(visible && _page == "voice");
    }

    private async Task DetachGameplayAsync()
    {
        if (_web is null || _vision is null) throw new InvalidOperationException("The gameplay session is unavailable.");
        if (_vision.Player.Direct)
        {
            if (_vision.Player.Connected) await _vision.PlayerCommandAsync("xboxShowPlayer");
            return;
        }
        if (_gameplayWindow is not null) { DesktopEnvironment.Present(_gameplayWindow); return; }
        var window = new DesktopGameplayWindow(() => _vision.GetStatus(), async () =>
        {
            _assistant?.ForegroundCommand();
            await _vision.InvokeAsync("stop", JsonSerializer.SerializeToElement(new { })); PublishSnapshot();
        }, AttachGameplay, _vision.ReadMedia);
        _gameplayWindow = window;
        window.PresentationChanged += UpdatePresentation;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_gameplayWindow, window)) _gameplayWindow = null;
            UpdatePresentation(); PublishSnapshot();
        };
        UpdatePresentation();
        try { await window.OpenAsync(_web.Environment, _theme, _themeColors); }
        catch { if (ReferenceEquals(_gameplayWindow, window)) window.Close(); throw; }
    }

    private void AttachGameplay()
    {
        _gameplayWindow?.Close();
        if (!_closing)
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
            DesktopEnvironment.Present(this);
        }
    }

    private bool Post(object value, string stage = "bridge.response")
    {
        if (_web is null || _closing) return false;
        try
        {
            long before = BenchmarkTrace.Enabled ? GC.GetAllocatedBytesForCurrentThread() : 0;
            string json = JsonSerializer.Serialize(value, DesktopJson.Options);
            bool home = stage == "bridge.status" && _page == "dashboard";
            if (home && json == _lastHomeStatus) return true;
            _web.PostWebMessageAsJson(json);
            if (home) _lastHomeStatus = json;
            if (BenchmarkTrace.Enabled)
                BenchmarkTrace.Record(stage, new { bytes = Encoding.UTF8.GetByteCount(json),
                    allocated = GC.GetAllocatedBytesForCurrentThread() - before });
            return true;
        }
        catch (Exception error) { Trace.TraceError("Desktop bridge: {0}", error.Message); return false; }
    }

    private async void MediaRequestedAsync(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        _mediaRequests++;
        try { await DesktopMediaResponse.SendAsync(sender, args, Read); }
        finally { _mediaRequests--; }

        DesktopMedia? Read(Uri uri)
        {
            if (_closing || sender != _web) return null;
            if (uri.Host == "plugins.accessrelay.test")
            {
                if (_gamePlugins?.ReadUi(uri) is { } module) return new(module, "text/javascript; charset=utf-8");
                if (_gamePlugins?.ReadCover(uri) is { } cover) return new(cover.Bytes, cover.ContentType);
                return null;
            }
            if (uri.AbsolutePath.StartsWith("/marketplace/cover/", StringComparison.Ordinal)) return _marketplace?.ReadCover(uri.AbsolutePath["/marketplace/cover/".Length..]);
            if (uri.AbsolutePath.StartsWith("/vision/", StringComparison.Ordinal)) return _vision?.ReadMedia(uri.AbsolutePath[8..]);
            if (uri.AbsolutePath.StartsWith("/voice/", StringComparison.Ordinal)) return _voice?.ReadMedia(uri.AbsolutePath[7..]);
            return null;
        }
    }

    private async Task StopAllAsync()
    {
        var failures = new List<Exception>();
        _narration.Interrupt(pause: true);
        try { _assistant?.Stop(); } catch (Exception error) { failures.Add(error); }
        try { _controller?.StopOutput(); } catch (Exception error) { failures.Add(error); }
        try { _vision?.StopCaptions(); } catch (Exception error) { failures.Add(error); }
        _vision?.StopGameRecording();
        try { if (_vision is not null) await _vision.InvokeAsync("stop", JsonSerializer.SerializeToElement(new { })); } catch (Exception error) { failures.Add(error); }
        try { if (_voice is not null) await _voice.InvokeAsync("stop", JsonSerializer.SerializeToElement(new { })); } catch (Exception error) { failures.Add(error); }
        try { _runtime?.SetScriptsEnabled(false); } catch (Exception error) { failures.Add(error); }
        try { if (_llm is not null) await _llm.UnloadLocalModelAsync(); } catch (Exception error) { failures.Add(error); }
        try { if (_vision is not null) await _vision.StopPlayerAsync(); } catch (Exception error) { failures.Add(error); }
        if (failures.Count != 0) throw new AggregateException("Processing stop reported an error.", failures);
    }

    private void StartDesktopSplash(double stage, string message)
    {
        if (_closing) return;
        _splashStartedAt = Stopwatch.GetTimestamp();
        _splashProgress = Math.Clamp(stage, 0.08, 0.96);
        _splashTarget = _splashProgress;
        DesktopSplashProgressTrack.Visibility = Visibility.Visible;
        DesktopSplashProgressFill.Width = Math.Clamp(248 * _splashProgress, 12, 248);
        DesktopLoadingText.Text = message;
        if (_splashTimer is null)
        {
            _splashTimer = DispatcherQueue.CreateTimer();
            _splashTimer.Interval = TimeSpan.FromMilliseconds(16);
            _splashTimer.Tick += (_, _) => AdvanceDesktopSplash();
        }
        _splashTimer.Start();
    }

    private void SetDesktopSplashStage(double stage, string message)
    {
        if (_closing) return;
        _splashTarget = Math.Max(_splashTarget, Math.Clamp(stage, 0.08, 0.96));
        DesktopLoadingText.Text = message;
    }

    private void StopDesktopSplash()
    {
        _splashTimer?.Stop();
        DesktopSplashGlowScale.ScaleX = DesktopSplashGlowScale.ScaleY = 1.0;
        DesktopSplashGlow.Opacity = 0.16;
        DesktopSplashIconTransform.TranslateY = 0;
    }

    private void AdvanceDesktopSplash()
    {
        if (_closing || DesktopLoading.Visibility != Visibility.Visible || DesktopSplashProgressTrack.Visibility != Visibility.Visible)
        {
            _splashTimer?.Stop();
            return;
        }
        double elapsed = Stopwatch.GetElapsedTime(_splashStartedAt).TotalSeconds;
        double pulse = 0.5 + 0.5 * Math.Sin(elapsed * 2.8);
        DesktopSplashGlowScale.ScaleX = DesktopSplashGlowScale.ScaleY = 0.92 + 0.16 * pulse;
        DesktopSplashGlow.Opacity = 0.10 + 0.18 * pulse;
        DesktopSplashIconTransform.TranslateY = -2.5 * Math.Sin(elapsed * 2.2);

        double driftCeiling = Math.Min(0.95, _splashTarget + 0.10);
        double target = Math.Max(_splashTarget, _splashProgress + (driftCeiling - _splashProgress) * 0.014);
        _splashProgress += (target - _splashProgress) * 0.20;
        DesktopSplashProgressFill.Width = Math.Clamp(248 * _splashProgress, 12, 248);
    }

    private void ShowError(string message, string? category = "startup")
    {
        PauseBackgroundChecks();
        if (category != null) RecordFailure(category);
        _resourcePanelVisible = false;
        _ready = false;
        StopDesktopSplash();
        DismissStartupSplash();
        DesktopSplashProgressTrack.Visibility = Visibility.Collapsed;
        DesktopContent.Visibility = Visibility.Collapsed;
        DesktopLoading.Visibility = Visibility.Visible;
        DesktopWebViewHelp.Visibility = category == "runtime" && !DesktopEnvironment.IsVerification
            ? Visibility.Visible : Visibility.Collapsed;
        DesktopAnnouncement.Update(DesktopLoadingText, DesktopLoading, message);
        DesktopRetry.Visibility = DesktopEmergencyStop.Visibility = DesktopReport.Visibility = Visibility.Visible; UpdatePresentation();
        (DesktopWebViewHelp.Visibility == Visibility.Visible ? DesktopWebViewHelp : DesktopRetry).Focus(FocusState.Keyboard);
    }

    private async void ClosingAsync(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        await CloseAsync();
    }

    // The renderer list can be empty after our last controller closes even
    // though a second Studio is still using the same browser. Each live editor
    // shares a zero-byte file. Windows releases the handle even after a crash.
    private static IDisposable? OpenProfileHandle(string cache)
    {
        try
        {
            return File.OpenHandle(Path.Combine(cache, "studio-windows"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.ReadWrite);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private bool OtherEditorOpen()
    {
        if (_browserCache is null) return false;
        try
        {
            using var probe = File.OpenHandle(Path.Combine(_browserCache, "studio-windows"), FileMode.Open,
                FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException error) when ((error.HResult & 0xffff) == 32) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private void ReleaseBrowserOnClose()
    {
        if (_browser is not { } browser) return;
        using var timing = BenchmarkTrace.Measure("webview.close");
        _ready = false;
        _browser = null;
        _web = null;
        if (_detachBrowserEvents is { } detach) Cleanup(detach);
        _detachBrowserEvents = null;
        Cleanup(browser.Close);
        _profileHandle?.Dispose();
        _profileHandle = null;
    }

    // A WebView2 exit subscription can delay the UI dispatcher after the
    // browser has already exited. For an ordinary close, register process
    // waits before releasing the controller. A snapshot never authorizes a
    // profile move or deletion. Only BrowserProcessExited can confirm that.
    private static Task[] ObserveBrowserGroup(CoreWebView2Environment environment, uint browserId,
        CancellationToken cancellation)
    {
        if (DesktopEnvironment.IsVerification && BenchmarkTrace.Enabled &&
            Environment.GetCommandLineArgs().Contains("--verify-browser-fallback", StringComparer.Ordinal)) return [];
        try
        {
            var ids = environment.GetProcessInfos().Select(info => checked((int)info.ProcessId)).Distinct().ToArray();
            if (!ids.Contains(checked((int)browserId))) return [];
            return ids.Select(WaitForProcessAsync).ToArray();
        }
        catch (Exception error)
        {
            BenchmarkTrace.Record("webview.snapshot.failed", new { type = error.GetType().Name });
            return [];
        }

        async Task WaitForProcessAsync(int id)
        {
            using var process = Process.GetProcessById(id);
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        }
    }

    private static async Task ObserveBrowserExitAsync(Task[] waits, TaskCompletionSource<string> exited,
        CancellationToken cancellation)
    {
        try
        {
            await Task.WhenAll(waits).ConfigureAwait(false);
            BenchmarkTrace.Record("webview.observer.exited");
            exited.TrySetResult("webview.processesExited");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            BenchmarkTrace.Record("webview.observer.failed", new { type = error.GetType().Name });
        }
    }

    private void ShowClosing(string message)
    {
        DesktopAnnouncement.Update(DesktopLoadingText, DesktopLoading, message);
        DesktopWebViewHelp.Visibility = DesktopRetry.Visibility = DesktopEmergencyStop.Visibility = DesktopReport.Visibility = Visibility.Collapsed;
        DesktopContent.Visibility = Visibility.Collapsed;
        DesktopLoading.Visibility = Visibility.Visible;
    }

    private async Task CloseBrowserAsync()
    {
        if (_web is not { } core || _initializing) return;
        // Keep pumping messages during runtime shutdown. The SDK event is
        // authoritative for profile release. We never modify the profile here.
        using var observing = new CancellationTokenSource();
        Task observer = Task.CompletedTask;
        var exited = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CoreWebView2Environment? subscribed = null;
        uint browserId = 0;
        void OnExit(CoreWebView2Environment _, CoreWebView2BrowserProcessExitedEventArgs args)
        {
            if (args.BrowserProcessId == browserId) exited.TrySetResult("webview.released");
        }
        try
        {
            // Closing a newly created profile immediately after its first frame
            // can stall the runtime for over six seconds. Give it only the
            // remainder of that first 1.6 s, while other resources shut down.
            // Never wait on startup, on an existing profile or before a frame.
            if (_newProfileFrame != 0)
            {
                var remaining = TimeSpan.FromMilliseconds(1600) - Stopwatch.GetElapsedTime(_newProfileFrame);
                if (remaining > TimeSpan.Zero)
                {
                    using var settling = BenchmarkTrace.Measure("webview.newProfile");
                    ShowClosing("Closing Studio… Finishing the browser session.");
                    await Task.Delay(remaining);
                }
            }
            var environment = core.Environment;
            browserId = core.BrowserProcessId;
            var waits = ObserveBrowserGroup(environment, browserId, observing.Token);
            if (waits.Length > 0) observer = ObserveBrowserExitAsync(waits, exited, observing.Token);
            // A helper may disappear between enumeration and registration.
            // Arrange the fallback before Close and drain even a partial set.
            if (waits.Length == 0 || waits.Any(wait => wait.IsFaulted))
            {
                BenchmarkTrace.Record("webview.observer.unavailable");
                environment.BrowserProcessExited += OnExit;
                subscribed = environment;
            }
            ReleaseBrowserOnClose();
            using var timing = BenchmarkTrace.Measure("webview.release");
            if (OtherEditorOpen())
            {
                BenchmarkTrace.Record("webview.shared");
                return;
            }
            // The controller is closed and we have no pending profile operations.
            // Observe a normal exit, but do not hold Studio open for a late helper.
            BenchmarkTrace.Record(await exited.Task.WaitAsync(TimeSpan.FromMilliseconds(750)));
        }
        catch (TimeoutException)
        {
            BenchmarkTrace.Record(OtherEditorOpen() ? "webview.shared" : "webview.release.timeout");
        }
        catch (Exception error)
        {
            BenchmarkTrace.Record("webview.release.failed", new { type = error.GetType().Name });
        }
        finally
        {
            observing.Cancel();
            await observer;
            if (subscribed is not null) Cleanup(() => subscribed.BrowserProcessExited -= OnExit);
            ReleaseBrowserOnClose();
        }
    }

    private async Task CloseAsync()
    {
        if (_closing) return;
        bool unfinishedRecording = _runtime?.Recording is { } recording && (recording.IsRecording || recording.Pending is not null);
        if (_ready && (_hasUnsavedChanges || unfinishedRecording || _vision?.HasActiveTrainingRecording == true) && !_discardClose)
        { Post(new { type = "closeRequested" }); return; }
        using var timing = BenchmarkTrace.Measure("desktop.close");
        BenchmarkTrace.Record("desktop.close.accepted");
        _closing = true; _lifetime.Cancel(); _statusTimer.Stop(); _autoConnectTimer.Stop(); _gameplayWindow?.Close();
        var narrationClosed = _narration.DisposeAsync();
        _assistant?.BeginClosing();
        Task browserClosed = Task.CompletedTask;
        try
        {
            using (BenchmarkTrace.Measure("close.output.stop")) Cleanup(() => _controller?.StopOutput());
            // Start draining input while the other services stop. Keep window
            // subscriptions alive until the output and session tasks have finished.
            _runtime?.BeginApplicationExit();
            using (BenchmarkTrace.Measure("close.assistant.stop")) _assistant?.Stop();
            _pcLibrary?.Dispose();
            _audioModels?.Dispose();
            Cleanup(() => _gamePlugins?.DisposeWorkspaces());
            Cleanup(() => _llm?.Dispose());
            if (_recordingFolders is not null) await _recordingFolders.DisposeAsync();
            using (BenchmarkTrace.Measure("close.marketplace")) _marketplace?.Dispose();
            using (BenchmarkTrace.Measure("close.controller")) Cleanup(() => _controller?.Dispose());
            using (BenchmarkTrace.Measure("close.vision")) Cleanup(() => _vision?.Dispose());
            using (BenchmarkTrace.Measure("close.voice")) Cleanup(() => _voice?.Dispose());
            await narrationClosed;
            await DiscardProfileReadAsync();
            if (_preferenceMigration != null) await _preferenceMigration;
            browserClosed = CloseBrowserAsync();
            if (_vision is not null) using (BenchmarkTrace.Measure("close.xbox")) await _vision.XboxShutdown;
            // Finishing the file takes a moment. Without it the video still plays, up to its last second.
            if (_vision is not null) await Task.WhenAny(_vision.GameRecordingShutdown, Task.Delay(TimeSpan.FromSeconds(30)));
            if (_assistant is not null) using (BenchmarkTrace.Measure("close.assistant")) await _assistant.DisposeAsync();
            try { if (_controller is not null) using (BenchmarkTrace.Measure("close.output.wait")) await _controller.WaitForOutputAsync(); } catch (Exception) { }
        }
        finally
        {
            if (_runtime is { } runtime)
            {
                try
                {
                    await runtime.DisposeAsync();
                }
                catch (Exception error) { Trace.TraceError("Controller shutdown failed: {0}", error.Message); }
                _runtime = null;
            }
            if (_vision != null) await _vision.DrainFeedbackAsync();
            if (_history != null)
                using (BenchmarkTrace.Measure("close.history")) await _history.StopAsync();
            using (BenchmarkTrace.Measure("close.performance")) Cleanup(() => _performance.Dispose());
            await browserClosed;
            // A declined unsaved-work prompt never reaches this point. The helper waits for process exit.
            Cleanup(() => _studioUpdates?.ApplyAfterExit());
            Cleanup(() => _studioUpdates?.Dispose());
            Cleanup(_notifications.Dispose);
            _allowClose = true; Close();
        }
    }

    private static void Cleanup(Action action)
    {
        try { action(); }
        catch (Exception error) { Trace.TraceError("Desktop shutdown cleanup: {0}", error.Message); }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);
}
