using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVoiceService
{
    private readonly RustEngineSpeech.Board? _engineBoard = RustEngineSpeech.Enabled ? new() : null;
    private bool BoardEnabled => _engineBoard?.Enabled ?? (_boardTimer?.IsRunning == true);

    private void ConfigureEngineBoard(bool enabled)
    {
        if (_engineBoard is null || _disposed) return;
        enabled &= _board.Sounds.Any(sound => sound.Binding != "");
        var active = _board.Active;
        _engineBoard.Configure(new
        {
            directory = _board.DirectoryPath,
            destination = _boardRoute,
            output = _outputId ?? "",
            enabled,
            sounds = _board.Sounds.Select(sound => new
            {
                id = sound.Id.ToString("N"),
                sound.Name,
                sound.DurationMs,
                binding = sound.ProfileId == active ? Soundboard.Bindings.GetValueOrDefault(sound.Binding) : 0
            })
        }, enabled);
        SyncEngineBoard();
    }

    private void SyncEngineBoard()
    {
        if (_engineBoard is null || _disposed) return;
        _engineBoard.SetBusy(_operation is not null || _boardWave is not null,
            SpeechActive || SpeechNeedsLiveVoiceOff(_boardRoute));
    }

    private object BoardStatus()
    {
        SyncEngineBoard();
        var status = _engineBoard?.Status();
        return new
        {
            playing = status?.Playing ?? _boardPlaying,
            error = _boardError.Length == 0 ? status?.Error ?? "" : _boardError
        };
    }
}
