using System.Diagnostics;
using System.Text;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Audio;

/// <summary>Writes down the words in a saved voice's clip with a downloaded speech to text model. The selected build's local speech worker transcribes the clip and exits.</summary>
internal static class SpeechTranscriber
{
    private static string Host => RemotePlay.RustEngineSpeech.Enabled ? "accessrelay_speech_host.exe" : "AccessRelay.VoiceHost.exe";

    /// <summary>The model to use. The largest installed one hears best.</summary>
    internal static InstalledAudioModel? Installed() =>
        !VoiceModelOption.Downloads.HasEngine || !File.Exists(Path.Combine(AppContext.BaseDirectory, Host)) ? null
            : VoiceModelOption.Downloads.Read().Where(model => AudioModelCatalog.Family(model.Family)?.Purpose == AudioModelCatalog.SpeechToText).MaxBy(model => model.TotalBytes);

    internal static ProcessStartInfo HostCommand(InstalledAudioModel model, string clip)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, Host)) { WorkingDirectory = AppContext.BaseDirectory };
        foreach (string argument in (string[])["--transcribe", clip, "--engine", VoiceModelOption.Downloads.EngineDirectory,
            "--family", model.Family, "--model", VoiceModelOption.Downloads.WeightsPath(model)])
            start.ArgumentList.Add(argument);
        return start;
    }

    internal static async Task<string> ReadAsync(ProcessStartInfo start, CancellationToken cancellation)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.RedirectStandardInput = RemotePlay.RustEngineSpeech.Enabled;
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows could not start the voice host.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var words = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            string detail = (await errors.ConfigureAwait(false)).Trim();
            if (process.ExitCode != 0) throw new InvalidOperationException(detail.Length == 0 ? "The speech to text model stopped." : detail.Length > 500 ? detail[^500..] : detail);
            string text = string.Join(' ', (await words.ConfigureAwait(false)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length == 0 ? throw new InvalidDataException("No words were heard in this clip.")
                : text.Length > VoiceProfiles.MaxTranscript ? text[..VoiceProfiles.MaxTranscript] : text;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new TimeoutException("The speech to text model took too long."); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }
}
