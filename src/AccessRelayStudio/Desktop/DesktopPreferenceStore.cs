using System.Text.Json;

namespace AccessRelayStudio.Desktop;

internal sealed record StreamOverlaySettings(
    bool Enabled = true, bool RoundTrip = true, bool Jitter = true, bool PacketLoss = true,
    bool PacketsLost = false, bool JitterBuffer = false, bool Resolution = true, bool Fps = true,
    bool Bitrate = true, bool Decode = false, bool FramesDropped = false, bool Codec = false, bool Decoder = false)
{
    internal bool HasSelection => RoundTrip || Jitter || PacketLoss || PacketsLost || JitterBuffer ||
        Resolution || Fps || Bitrate || Decode || FramesDropped || Codec || Decoder;
}

internal sealed class DesktopPreferenceStore
{
    private readonly string _directory;
    private string PathName => Path.Combine(_directory, "desktop-preferences.json");

    internal DesktopPreferenceStore(string? directory = null) => _directory = directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Preferences");

    internal bool LoadResourceMonitoring() => Read("resourceMonitoringEnabled", whenMissing: true, whenDamaged: false);
    internal bool LoadXboxCpuConversion() => Read("xboxCpuConversion", whenMissing: false, whenDamaged: false);

    internal StreamOverlaySettings LoadStreamOverlay() =>
        Read("streamOverlay", new StreamOverlaySettings(), new StreamOverlaySettings());

    private T Read<T>(string key, T whenMissing, T whenDamaged)
    {
        if (!File.Exists(PathName)) return whenMissing;
        try
        {
            if (new FileInfo(PathName).Length > 1024) return whenDamaged;
            using var value = JsonDocument.Parse(File.ReadAllText(PathName));
            return value.RootElement.TryGetProperty(key, out var item)
                ? item.Deserialize<T>(DesktopJson.Options) ?? whenDamaged : whenDamaged;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        { return whenDamaged; }
    }

    internal void SaveResourceMonitoring(bool enabled) => Save(enabled, LoadXboxCpuConversion(), LoadStreamOverlay());
    internal void SaveXboxCpuConversion(bool enabled) => Save(LoadResourceMonitoring(), enabled, LoadStreamOverlay());
    internal void SaveStreamOverlay(StreamOverlaySettings overlay) => Save(LoadResourceMonitoring(), LoadXboxCpuConversion(), overlay);

    private void Save(bool resourceMonitoringEnabled, bool xboxCpuConversion, StreamOverlaySettings streamOverlay)
    {
        Directory.CreateDirectory(_directory);
        string temporary = Path.Combine(_directory, "desktop-preferences-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(
                new { resourceMonitoringEnabled, xboxCpuConversion, streamOverlay }, DesktopJson.Options));
            File.Move(temporary, PathName, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
