using System.Net.Http;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Audio;

/// <summary>Lists speaker detection with the voice models in Marketplace.</summary>
internal sealed class SpeakerDetectionPackage(SpeakerDetection detection, HttpClient http) : IVoiceModelPackage
{
    public string Id => "speaker-detection";
    public string Name => "Speaker detection";
    public string Purpose => "Voices from recordings";
    public string Summary => "Tells people apart in your recordings, so you can build a voice from one of them.";
    public string License => "MIT and Apache-2.0";
    public string SourceUrl => "https://github.com/k2-fsa/sherpa-onnx";
    public long Bytes => SpeakerDetection.DownloadBytes;
    public long InstalledBytes => SpeakerDetection.DownloadBytes;
    public bool Installed => detection.IsInstalled;
    public bool CanRemove => detection.HasFiles;

    public ModelFit Rate(PcHardware pc) => !Installed && pc.FreeDiskBytes < Bytes * 2
        ? new("no", $"Needs {ModelHardware.Size(Bytes * 2)} of free disk space. This drive has {ModelHardware.Size(pc.FreeDiskBytes)}.", 0)
        : new("good", "Runs on your processor, only while you build a voice.", 0);

    public Task InstallAsync(Action<string, long, long> progress, CancellationToken cancellation) =>
        detection.InstallAsync(http, percent => progress("model", Bytes * percent / 100, Bytes), cancellation);

    public void Remove() => detection.Remove();
}
