using System.Diagnostics;
using AccessRelayStudio.Core;
using Windows.Gaming.Input;

namespace AccessRelayStudio.Input;

/// <summary>Setup metadata only. The native owner opens physical readers, polls buttons
/// and handles device loss, including while the desktop has stopped refreshing.</summary>
internal sealed class NativeInputCatalog(nint editor, FeedbackSettings feedback) : IControllerInput
{
    internal readonly record struct Choice(ControllerDevice? Device, Guid Container);
    internal nint Editor { get; } = editor;
    internal FeedbackSettings Feedback { get; set; } = feedback;
    internal GameSwitchSettings Keys { get; set; } = new();
    internal SwitchNavigationSettings Navigation { get; set; } = new();
    private readonly SdlControllerFilter _sdl = new();
    private Choice[] _inventory = [];
    private string? _selected;
    internal IReadOnlyList<ControllerDevice> Devices { get; private set; } = [];
    public CoPilotSettings CoPilotSettings { get; private set; } = new();

    internal Choice[] Discover()
    {
        var choices = new List<Choice>();
        var standard = RawGameController.RawGameControllers
            .Where(raw => Gamepad.FromGameController(raw) is not null)
            .Select(raw => new { Id = raw.NonRoamableId.TrimEnd('\0'), raw.DisplayName, raw.IsWireless,
                Hardware = new HardwareId(raw.HardwareVendorId, raw.HardwareProductId) })
            .Where(raw => raw.Id.Length > 0).ToArray();
        var inventory = PhysicalGamepadInventory.Find(standard.Select(p => p.Hardware).ToHashSet());
        foreach (var group in standard.GroupBy(p => p.Hardware))
        {
            var key = group.Key;
            var devices = inventory.Physical.Where(p => p.Hardware == key).DistinctBy(p => p.Container).ToArray();
            if (!EliteInputMonitor.CanSelectIdentity(key, group.Count(), devices, inventory.Virtual, outputActive: false)) continue;
            foreach (var physical in devices)
            {
                if (!Usable(physical.Container)) continue;
                // An opaque WGI id cannot be assigned to one of two identical devices.
                // In that case bind only by verified container, never by enumeration order.
                bool unique = devices.Length == 1 && group.Count() == 1;
                var source = group.First();
                bool elite = key.Vendor == 0x045E && key.Product is 0x02E3 or 0x0B00 or 0x0B05 or 0x0B22;
                string transport = physical.Transport == "USB" && unique && source.IsWireless ? "Wireless adapter" : physical.Transport;
                string name = string.IsNullOrWhiteSpace(source.DisplayName) ? "Windows gamepad" : source.DisplayName;
                string id = unique ? source.Id : $"physical:{physical.Container:N}";
                if (!unique) name += " · " + id[^6..];
                choices.Add(new(new(id, name, key.Vendor, key.Product, transport, elite,
                    unique && elite && key.Product == 0x0B00 && transport == "USB"), physical.Container));
            }
        }
        // SDL metadata covers hardware without a standard Windows gamepad layout.
        // Do not pump the SDL input queue from the desktop.
        foreach (var item in _sdl.Update(SdlGamepads.List(update: false), standard.Select(p => p.Hardware), Stopwatch.GetTimestamp()))
            if (Usable(item.Container)) choices.Add(new(item.Device, item.Container));
        return choices.DistinctBy(c => c.Container).OrderByDescending(c => c.Device!.SupportsEliteKeypad)
            .ThenBy(c => c.Device!.Name).ThenBy(c => c.Device!.Id, StringComparer.Ordinal).ToArray();
    }

    private static bool Usable(Guid id) => id != Guid.Empty && id != new Guid("00000000-0000-0000-FFFF-FFFFFFFFFFFF");
    internal void Publish(Choice[] inventory)
    {
        if (_inventory.SequenceEqual(inventory)) return;
        _inventory = inventory;
        Devices = inventory.Select(c => c.Device!).ToArray();
    }
    internal Choice Primary => CoPilotSettings.Enabled ? Find(CoPilotSettings.PrimaryDeviceId) :
        !string.IsNullOrEmpty(_selected) ? Find(_selected) : _inventory.Length == 1 ? _inventory[0] : default;
    internal Choice Companion => CoPilotSettings.Enabled ? Find(CoPilotSettings.CompanionDeviceId) : default;
    private Choice Find(string id) => _inventory.FirstOrDefault(c => c.Device?.Id == id);
    public void ConfigureCoPilot(CoPilotSettings settings)
    {
        settings.Validate();
        if (settings.Enabled && (Find(settings.PrimaryDeviceId).Device is null || Find(settings.CompanionDeviceId).Device is null))
            throw new InvalidOperationException("Choose two connected physical controllers.");
        if (settings.PrimaryDeviceId.Length != 0) _selected = settings.PrimaryDeviceId;
        CoPilotSettings = settings;
    }
    public void SelectDevice(string? id)
    {
        if (CoPilotSettings.Enabled) throw new InvalidOperationException("Use Co-pilot to change either controller.");
        if (!string.IsNullOrEmpty(id) && Find(id).Device is null) throw new InvalidOperationException("Reconnect the selected physical controller.");
        _selected = id;
    }
    public ControllerSample Poll() => throw new InvalidOperationException("Only the native session can read controllers.");
    public void SetVirtualOutputActive(bool active) { }
    public void Dispose() => SdlGamepads.Stop();
}
