using System.Net.Http;
using System.Text.RegularExpressions;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Audio;

/// <summary>Lists RVC voice training with the voice models in Marketplace.</summary>
/// <param name="inUse">Why its files can't change right now, or null.</param>
internal sealed partial class VoiceTrainingPackage(VoiceTraining trainer, HttpClient http, Func<string?> inUse) : IVoiceModelPackage
{
    public string Id => "rvc-training";
    public string Name => "RVC voice training";
    public string Purpose => "Voice training";
    public string Summary => "Trains a model of one voice from your recordings, then uses it live. Start training from the voice's menu in Audio & Captions.";
    // The code and models are MIT. PyTorch for Windows includes NVIDIA's own libraries.
    public string License => "MIT, with NVIDIA CUDA libraries";
    public string SourceUrl => "https://github.com/RVC-Project/Retrieval-based-Voice-Conversion-WebUI";
    public long Bytes => VoiceTraining.DownloadBytes;
    public long InstalledBytes => VoiceTraining.InstalledBytes;
    public bool Installed => trainer.IsInstalled;
    public bool CanRemove => trainer.HasFiles;

    // Training can live on another drive than Studio, so it reads its own free space.
    public ModelFit Rate(PcHardware pc) => Rate(pc, Installed || trainer.HasFiles ? null : trainer.FreeBytes());

    internal static ModelFit Rate(PcHardware pc, long? free)
    {
        if (pc.GpuName?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) != true)
            return new("no", "Needs an NVIDIA graphics card with at least 6 GB of memory.", 0);
        if (pc.GpuBytes < VoiceTraining.MinimumGpuMegabytes << 20)
            return new("no", $"Needs at least 6 GB of video memory. {pc.GpuName} has {ModelHardware.Size(pc.GpuBytes)}.", 0);
        if (NewerCard().IsMatch(pc.GpuName)) return new("no", $"Doesn't support {pc.GpuName} yet.", 0);
        if (free < VoiceTraining.NeededBytes)
            return new("no", $"Needs {ModelHardware.Size(VoiceTraining.NeededBytes)} of free disk space. The drive has {ModelHardware.Size(free.Value)}.", 0);
        return new("good", "Your graphics card can train voices. Close games and streams while it trains.", 0);
    }

    public Task InstallAsync(Action<string, long, long> progress, CancellationToken cancellation)
    {
        RequireUnused();
        return trainer.InstallAsync(new ModelHubClient(http), progress, cancellation);
    }

    public void Remove() { RequireUnused(); _ = trainer.Remove(); }

    private void RequireUnused()
    {
        if (inUse() is { } reason) throw new InvalidOperationException(reason);
    }

    // The pinned PyTorch build has no code for these. Training checks the card itself before it starts.
    [GeneratedRegex(@"RTX (50\d\d|PRO \d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NewerCard();
}
