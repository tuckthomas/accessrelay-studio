using System.Diagnostics;

namespace AccessRelayStudio.Input;

internal sealed record RecognizedController(ControllerDevice Device, uint Instance, Guid Container);

/// <summary>Keeps the SDL controllers that Windows' own gamepad reader does not handle.</summary>
internal sealed class SdlControllerFilter(SdlControllerFilter.Locate? locate = null)
{
    internal delegate bool Locate(string path, out Guid container, out string transport);

    private const ushort MicrosoftVendor = 0x045E;
    private readonly Locate _locate = locate ?? PhysicalGamepadInventory.TryDescribe;
    // Windows can stop listing a pad while Studio is in the background, so once is enough.
    private readonly HashSet<HardwareId> _windowsHandles = [];
    private readonly Dictionary<uint, long> _firstSeen = [];
    private readonly Dictionary<uint, RecognizedController?> _known = [];

    public IReadOnlyList<RecognizedController> Update(IReadOnlyList<SdlGamepadInfo> pads, IEnumerable<HardwareId> windowsGamepads, long now)
    {
        _windowsHandles.UnionWith(windowsGamepads);
        foreach (uint gone in _firstSeen.Keys.Except(pads.Select(pad => pad.Instance)).ToArray())
        {
            _firstSeen.Remove(gone);
            _known.Remove(gone);
        }

        var result = new List<RecognizedController>();
        foreach (var pad in pads)
        {
            _firstSeen.TryAdd(pad.Instance, now);
            if (pad.Hardware.Vendor == MicrosoftVendor || _windowsHandles.Contains(pad.Hardware)) continue;
            // Give Windows time to list a pad it handles itself, so the reader does not change mid-use.
            if (now - _firstSeen[pad.Instance] < Stopwatch.Frequency) continue;
            if (!_known.TryGetValue(pad.Instance, out var controller))
            {
                // The path stays the same for a pad that returns on the same connection.
                controller = _locate(pad.Path, out var container, out string transport)
                    ? new(new("sdl:" + pad.Path.ToUpperInvariant(), pad.Name, pad.Hardware.Vendor, pad.Hardware.Product, transport, false, false), pad.Instance, container)
                    : null;
                _known.Add(pad.Instance, controller);
            }
            // One pad can appear once for each driver that found it.
            if (controller is not null && (controller.Container == Guid.Empty || result.All(other => other.Container != controller.Container)))
                result.Add(controller);
        }
        return result;
    }
}
