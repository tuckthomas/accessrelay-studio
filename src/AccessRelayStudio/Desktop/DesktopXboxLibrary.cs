using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
    private static readonly TimeSpan LibraryLifetime = TimeSpan.FromMinutes(10), GameStartWait = TimeSpan.FromSeconds(45);
    private XboxLibraryResult? _libraryGames;
    private long _libraryAt;
    private Task<XboxLibraryResult>? _libraryLoad;
    private CancellationTokenSource _libraryAccount = new();
    private bool _libraryPlaying;

    // A different account must never see, or finish loading, the previous one's games.
    private void ForgetLibrary()
    {
        var old = _libraryAccount;
        _libraryAccount = new();
        old.Cancel(); old.Dispose();
        _libraryGames = null; _libraryLoad = null; _profileCard = null;
    }

    private XboxProfile? _profileCard;

    private async Task<object?> LoadAccountAsync()
    {
        if (DesktopEnvironment.XboxUnavailable || !_xboxAccount.HasAccount) return new { signedIn = false };
        var ct = _libraryAccount.Token;
        try
        {
            var card = _profileCard;
            if (card is null)
            {
                card = await (await _xboxAccount.LibraryAsync(ct)).ProfileAsync(ct);
                ct.ThrowIfCancellationRequested();
                _profileCard = card;
            }
            return new { signedIn = true, gamertag = card.Gamertag, gamerscore = card.Gamerscore, imageUrl = card.ImageUrl };
        }
        // The menu still works without a picture, for example while offline.
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException
            or InvalidDataException or KeyNotFoundException)
        {
            XboxRemoteConnection.Trace($"Account: profile unavailable ({XboxLibraryClient.Reason(error)}).");
            return new { signedIn = _xboxAccount.HasAccount };
        }
    }

    private async Task<object?> LoadLibraryAsync(bool refresh)
    {
        if (DesktopEnvironment.XboxUnavailable || !_xboxAccount.HasAccount) return new { signedIn = false };
        XboxLibraryResult library;
        if (!refresh && _libraryGames is { } saved && Stopwatch.GetElapsedTime(_libraryAt) < LibraryLifetime) library = saved;
        else
        {
            var pending = _libraryLoad ??= ReadLibraryAsync(_libraryAccount.Token);
            try { library = await pending; }
            catch (HttpRequestException error)
            {
                XboxRemoteConnection.Trace($"Library: games unavailable ({XboxLibraryClient.Reason(error)}).");
                throw new InvalidOperationException("Xbox did not return your games. Check your connection and try again.", error);
            }
            catch (InvalidOperationException) when (!_xboxAccount.HasAccount) { return new { signedIn = false }; }
            finally { if (_libraryLoad == pending) _libraryLoad = null; }
        }
        return new
        {
            signedIn = true, installedKnown = library.InstalledKnown,
            games = library.Games.Select(game => new
            {
                id = game.TitleId.ToString(System.Globalization.CultureInfo.InvariantCulture), name = game.Name, imageUrl = game.ImageUrl,
                lastPlayed = game.LastPlayed, installed = game.Installed, canStart = game.ProductId is not null
            }).ToArray()
        };
    }

    private async Task<XboxLibraryResult> ReadLibraryAsync(CancellationToken ct)
    {
        var client = await _xboxAccount.LibraryAsync(ct);
        var library = await client.LoadAsync(_console?.Id, ct);
        ct.ThrowIfCancellationRequested();
        _libraryGames = library; _libraryAt = Stopwatch.GetTimestamp();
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
