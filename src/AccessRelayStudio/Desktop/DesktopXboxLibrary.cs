using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
    private static readonly TimeSpan LibraryLifetime = TimeSpan.FromMinutes(10), GameStartWait = TimeSpan.FromSeconds(45);
    private XboxLibraryResult? _libraryGames;
    private string? _libraryConsole;
    internal Action? LibraryChanged { private get; init; }
    private bool LibraryFresh => _libraryGames is not null && _libraryConsole == _console?.Id
        && Stopwatch.GetElapsedTime(_libraryAt) < LibraryLifetime;
    internal object? CachedXboxLibrary => DesktopEnvironment.XboxUnavailable || !_xboxAccount.HasAccount
        ? new { signedIn = false } : LibraryFresh ? LibraryView(_libraryGames!) : null;
    private Dictionary<uint, string> _libraryCovers = [];
    internal string? LibraryCover(uint titleId) => _libraryCovers.GetValueOrDefault(titleId);
    private long _libraryAt;
    private Task<XboxLibraryResult>? _libraryLoad;
    private Task<XboxLibraryClient>? _libraryClientLoad;
    private CancellationTokenSource _libraryAccount = new();
    private bool _libraryPlaying;

    // A different account must never see, or finish loading, the previous one's games.
    private void ForgetLibrary()
    {
        var old = _libraryAccount;
        _libraryAccount = new();
        old.Cancel(); old.Dispose();
        _libraryGames = null; _libraryConsole = null; _libraryCovers.Clear(); _libraryLoad = null; _profileCard = null;
        _libraryClientLoad = null;
    }

    private XboxProfile? _profileCard;

    // The profile menu and background library can start before either has finished signing in.
    private async Task<XboxLibraryClient> LibraryClientAsync(CancellationToken ct)
    {
        var pending = _libraryClientLoad ??= _xboxAccount.LibraryAsync(ct);
        try { return await pending; }
        finally { if (_libraryClientLoad == pending) _libraryClientLoad = null; }
    }

    private async Task<object?> LoadAccountAsync()
    {
        if (DesktopEnvironment.XboxUnavailable || !_xboxAccount.HasAccount) return new { signedIn = false };
        var ct = _libraryAccount.Token;
        try
        {
            var card = _profileCard;
            if (card is null)
            {
                card = await (await LibraryClientAsync(ct)).ProfileAsync(ct);
                ct.ThrowIfCancellationRequested();
                _profileCard = card;
            }
            return new { signedIn = true, name = card.Name, gamerscore = card.Gamerscore, imageUrl = card.ImageUrl };
        }
        // The menu still works without a picture, for example while offline.
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException
            or InvalidDataException or KeyNotFoundException)
        {
            XboxRemoteConnection.Trace($"Account: profile unavailable ({XboxLibraryClient.Reason(error)}).");
            return new { signedIn = _xboxAccount.HasAccount };
        }
    }

    // Start one shared library request without blocking navigation or sending the full library to add-ons.
    internal async Task PreloadLibraryAsync()
    {
        if (_disposed || _libraryLoad is not null) return;
        var previous = _libraryGames;
        try
        {
            await GetLibraryAsync(refresh: false);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error)
        {
            XboxRemoteConnection.Trace($"Library: preload unavailable ({XboxLibraryClient.Reason(error)}).");
        }
        if (!_disposed && !ReferenceEquals(previous, _libraryGames)) LibraryChanged?.Invoke();
    }

    private async Task<XboxLibraryResult?> GetLibraryAsync(bool refresh)
    {
        if (DesktopEnvironment.XboxUnavailable || !_xboxAccount.HasAccount)
        {
            if (_libraryGames is not null) ForgetLibrary();
            return null;
        }
        if (!refresh && LibraryFresh) return _libraryGames;
        var pending = _libraryLoad ??= ReadLibraryAsync(_libraryAccount.Token);
        try { return await pending; }
        catch (HttpRequestException error)
        {
            XboxRemoteConnection.Trace($"Library: games unavailable ({XboxLibraryClient.Reason(error)}).");
            throw new InvalidOperationException("Xbox did not return your games. Check your connection and try again.", error);
        }
        catch (InvalidOperationException) when (!_xboxAccount.HasAccount)
        {
            if (!_disposed && _libraryLoad == pending) ForgetLibrary();
            return null;
        }
        finally { if (_libraryLoad == pending) _libraryLoad = null; }
    }

    private async Task<object?> LoadLibraryAsync(bool refresh) =>
        await GetLibraryAsync(refresh) is { } library ? LibraryView(library) : new { signedIn = false };

    private static object LibraryView(XboxLibraryResult library) => new
    {
        signedIn = true, installedKnown = library.InstalledKnown,
        games = library.Games.Select(game => new
        {
            id = game.TitleId.ToString(System.Globalization.CultureInfo.InvariantCulture), name = game.Name, imageUrl = game.ImageUrl,
            lastPlayed = game.LastPlayed, installed = game.Installed, canStart = game.ProductId is not null
        }).ToArray()
    };

    private async Task<XboxLibraryResult> ReadLibraryAsync(CancellationToken ct)
    {
        // The first frame can arrive before the saved console is selected. A failed
        // discovery still permits play history, but must not cancel the library request.
        if (_console is null && Discovering)
        {
            try { await _discovery.WaitAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* Discovery reports its own errors. */ }
        }
        ct.ThrowIfCancellationRequested();
        var client = await LibraryClientAsync(ct);
        XboxLibraryResult library;
        string? console;
        do
        {
            console = _console?.Id;
            library = await Task.Run(() => client.LoadAsync(console, ct), ct);
            ct.ThrowIfCancellationRequested();
        } while (console != _console?.Id);
        _libraryConsole = console;
        _libraryGames = library; _libraryCovers = library.IndexCovers(); _libraryAt = Stopwatch.GetTimestamp();
        XboxRemoteConnection.Trace($"Library: {library.Games.Count} games, installed list {(library.InstalledKnown ? "available" : "unavailable")}.");
        return library;
    }

    /// <summary>Opens the player, then asks the console to start the game. The title message from the
    /// stream then selects a matching plugin, exactly as when the game is started on the console.</summary>
    private async Task<object?> PlayFromLibraryAsync(string id, bool replace)
    {
        if (DesktopEnvironment.XboxUnavailable) throw new InvalidOperationException("Isolated verification does not access Xbox accounts.");
        var game = _libraryGames?.Games.FirstOrDefault(item => item.TitleId.ToString(System.Globalization.CultureInfo.InvariantCulture) == id)
            ?? throw new InvalidOperationException("Refresh your library and choose the game again.");
        if (_libraryPlaying) throw new InvalidOperationException("Another game is still starting.");
        _libraryPlaying = true;
        try
        {
            var stop = _operation.Token;
            if (_xbox is { Stopping: false, Peer: not null } && _xboxPlayer is { IsClosing: false }) ShowOpenPlayer();
            else
            {
                if (!_direct) await InvokeAsync("captureMode", JsonSerializer.SerializeToElement(new { id = "xbox" }));
                await InvokeAsync("xboxConnect", default);
            }
            stop.ThrowIfCancellationRequested();
            if (_xbox is not { Stopping: false, Peer: not null } connection || _activeConsole is not { } console)
                throw new InvalidOperationException("The Xbox player closed before the game could start.");
            bool Showing() => connection.Peer?.Title is { Focused: true } title && game.TitleIds.Contains(title.Id);
            if (Showing()) return new { result = "started" };
            if (game.ProductId is not { } product) return new { result = "playerOnly" };
            // A new stream reports its title moments after it opens.
            for (int i = 0; i < 6 && connection.Peer is { Title: null }; i++) await Task.Delay(500, stop);
            if (Showing()) return new { result = "started" };
            if (!replace && connection.Peer?.Title is { Id: > 0 } current
                && _libraryGames?.Games.FirstOrDefault(item => item.TitleIds.Contains(current.Id)) is { } running && running != game)
                return new { result = "confirm", running = running.Name };
            try
            {
                var client = await _xboxAccount.LibraryAsync(stop);
                if (_xbox != connection || connection.Stopping) return new { result = "stopped" };
                await client.LaunchAsync(console, product, stop);
            }
            catch (Exception error) when (!stop.IsCancellationRequested && error is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
            {
                XboxRemoteConnection.Trace($"Library: game start refused ({XboxLibraryClient.Reason(error)}).");
                return new { result = (error as XboxConsoleRefusedException)?.Code == "RemoteManagementDisabled" ? "remoteOff" : "refused" };
            }
            long sent = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(sent) < GameStartWait)
            {
                if (_disposed || _xbox != connection || connection.Stopping) return new { result = "stopped" };
                if (Showing())
                {
                    XboxRemoteConnection.Trace($"Library: game on screen after {Stopwatch.GetElapsedTime(sent).TotalSeconds:F0} s.");
                    return new { result = "started" };
                }
                await Task.Delay(500, stop);
            }
            XboxRemoteConnection.Trace("Library: Xbox accepted the start, but the game was not seen.");
            return new { result = "unconfirmed" };
        }
        finally { _libraryPlaying = false; }
    }
}
