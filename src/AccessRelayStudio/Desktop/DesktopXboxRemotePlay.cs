using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using EliteScriptStudio.RemotePlay;
using Windows.Security.Credentials;

namespace EliteScriptStudio.Desktop;

internal sealed partial class DesktopVisionService
{
#if STUDIO_PLAYBACK_FIXTURE
    private readonly XboxHomeAccount _xboxAccount = PlaybackFixture.CreateAccount();
#else
    private static readonly HttpClient XboxHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    private readonly XboxHomeAccount _xboxAccount = new(XboxHttp, new RefreshStore());
#endif
    private IReadOnlyList<XboxConsole> _consoles = [];
    private DateTimeOffset? _lastDiscovery;
    private XboxDevicePrompt? _signInPrompt;
    private XboxConsole? _console;
    private readonly XboxPlaybackOwner<XboxRemoteConnection> _playback = new();
    private XboxRemoteConnection? _xbox => _playback.Current;
    private DesktopXboxPlayer? _xboxPlayer;
    internal Task XboxShutdown => _playback.Shutdown;
    internal Func<Task>? StopAllFromPlayer { private get; init; }

    internal Task StopPlayerAsync()
    {
        _playback.ForgetController();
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
    private bool _direct, _signedIn;
    private string _windowSelection = "", _consoleMessage = "";

    private sealed class RefreshStore : IXboxRefreshStore
    {
        private const string Resource = "AccessRelayStudio.XboxHome";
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
        bool Connected, bool Controller, string Message, XboxDevicePrompt? Prompt, DateTimeOffset? LastDiscovery);

    internal PlayerStatus Player => new(_direct, _signedIn, _consoles, _console?.Id,
        _xbox is { Stopping: false, Peer: not null }, _xbox?.Peer?.HasControllerOutput == true,
        _xbox?.Status ?? _consoleMessage, _signInPrompt, _lastDiscovery);

    internal Task<object?> PlayerCommandAsync(string action, string? id = null)
    {
        if (DesktopEnvironment.XboxUnavailable)
            throw new InvalidOperationException("Isolated verification does not access Xbox accounts.");
        return InvokeAsync(action, System.Text.Json.JsonSerializer.SerializeToElement(new { id }));
    }

    private object XboxSnapshot() => new
    {
        direct = _direct, signedIn = _signedIn, consoles = _consoles, consoleId = _console?.Id,
        signInCode = _signInPrompt?.Code, verificationPage = _signInPrompt?.VerificationUri.AbsoluteUri,
        connected = _xbox is { Stopping: false, Peer: not null }, controllerConnected = _xbox?.Peer?.HasControllerOutput == true,
        message = _xbox?.Status ?? _consoleMessage, statistics = _xbox?.Stats
    };

    private void InvalidateSource(string id)
    {
        _selectedSourceId = id; _version++; ClearPreview(); _calibration = null;
        _settings = _settings with { CaptureSourceKey = _direct ? id : WindowSourceKey(id), TrainingCapture = _settings.TrainingCapture with { Configured = false } };
        _runtime()?.SetVisionArmed(false);
    }

    private Task DisconnectXboxAsync() => _playback.DisconnectAsync();

    private Task<bool> OpenXboxPlayerAsync(XboxHomeService service, string console, CancellationToken ct)
    {
        DesktopXboxPlayer? window = null;
        XboxRemoteConnection Create()
        {
            window = new DesktopXboxPlayer(_owner);
            try { return new XboxRemoteConnection(service, console, window.Handle, XboxCpuConversion); }
            catch { window.Destroy(); throw; }
        }
        void Present(XboxRemoteConnection connection)
        {
            _xboxPlayer = window!;
            window!.CloseRequested += () => _playback.Stop(connection, console);
            window.StopRequested += () => StopFromPlayer(connection);
#if STUDIO_PLAYBACK_FIXTURE
            PlaybackFixture.ObserveConnection(connection);
#endif
            window.Show();
        }
        void Release(XboxRemoteConnection connection)
        {
            _xboxPlayer = null;
            _consoleMessage = connection.Status;
            try { window!.Destroy(); }
            finally
            {
                if (!_disposed && _direct && _selectedSourceId.Length != 0) InvalidateSource("");
            }
        }
        return _playback.ConnectAsync(console, Create, Present, Release,
            () => { if (!_disposed) _luaController?.StopOutput(); }, ct);
    }

    private void ClearConsoles()
    {
        _console = null; _consoles = []; _lastDiscovery = null; _consoleMessage = "";
        _playback.ForgetController();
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
            if (_xbox is { Stopping: false } && _xboxPlayer is { } player) player.Show();
            return;
        }
        if (action == "xboxControllerDisconnect")
        {
            if (_direct) { _playback.ForgetController(); _luaController?.StopOutput(); }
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
                _luaController?.StopOutput();
            }
            else { await DisconnectXboxAsync(); _playback.ForgetController(); }
            _direct = direct; InvalidateSource(direct ? "" : _windowSelection);
            if (!direct) RefreshSources();
            _notice = direct ? "Choose your Xbox console." : "Choose a gameplay window.";
            return;
        }
        if (!_direct) throw new InvalidOperationException("Select direct Xbox Remote Play first.");
        switch (action)
        {
            case "xboxSignIn":
                if (_xbox is not null) await DisconnectXboxAsync();
                ClearConsoles();
                await _xboxAccount.SignInAsync(prompt =>
                {
                    _signInPrompt = prompt;
                    if (prompt is not null) Process.Start(new ProcessStartInfo(prompt.VerificationUri.AbsoluteUri) { UseShellExecute = true });
                }, ct);
                _signedIn = true;
                goto case "xboxRefresh";
            case "xboxRefresh":
                Core.BenchmarkTrace.Record("xbox.refresh");
                try
                {
                    var service = await XboxServiceAsync(ct);
                    var consoles = await service.ConsolesAsync(ct);
                    ct.ThrowIfCancellationRequested(); _consoles = consoles;
                    _lastDiscovery = DateTimeOffset.Now;
                    Core.BenchmarkTrace.Record("xbox.listReady");
                    if (_xbox is null) _console = consoles.FirstOrDefault(x => x.Id == _console?.Id) ?? consoles.FirstOrDefault();
                    _consoleMessage = _notice = consoles.Count == 0 ? "No home consoles were found for this account." : "Choose a console to connect.";
                }
                finally
                {
                    _signedIn = _xboxAccount.HasAccount;
                    if (!_signedIn) ClearConsoles();
                }
                break;
            case "xboxConsole":
                if (_xbox is { Ended: false }) throw new InvalidOperationException("Disconnect before changing consoles.");
                if (_console?.Id != args.Text("id")) _playback.ForgetController();
                _console = _consoles.FirstOrDefault(x => x.Id == args.Text("id")) ?? throw new InvalidOperationException("Refresh the console list.");
                break;
            case "xboxConnect":
                Core.BenchmarkTrace.Record("xbox.connect");
                if (_console is null) throw new InvalidOperationException("Choose a console first.");
                if (_xbox is { Stopping: false, Peer: not null } && _xboxPlayer is { } current) { current.Show(); return; }
                await DisconnectXboxAsync();
                var client = await XboxServiceAsync(ct);
                ct.ThrowIfCancellationRequested();
                bool resumeController = await OpenXboxPlayerAsync(client, _console.Id, ct);
                InvalidateSource(DirectSourceId); _notice = "Xbox connected. Start capture to observe the stream.";
                if (resumeController) await _connectOutput();
                break;
            case "xboxDisconnect": await _playback.DisconnectAsync(_console?.Id); _consoleMessage = _notice = "Xbox disconnected."; break;
            case "xboxSignOut":
                await DisconnectXboxAsync(); ClearConsoles(); _xboxAccount.SignOut(); _signedIn = false; InvalidateSource("");
                _consoleMessage = _notice = "Signed out of Xbox."; break;
            default: throw new InvalidDataException("Unknown Xbox Remote Play command.");
        }
    }
}
