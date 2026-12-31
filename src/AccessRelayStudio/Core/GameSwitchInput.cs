using System.Collections.Immutable;

namespace AccessRelayStudio.Core;

internal sealed record GameSwitchBinding(string Key, ControlId Control);
internal sealed record GameSwitchPress(string DeviceId, string Key);

internal sealed record GameSwitchSettings
{
    public bool Enabled { get; init; }
    public string DeviceId { get; init; } = "";
    public ImmutableArray<GameSwitchBinding> Bindings { get; init; } = [];

    public void Validate()
    {
        if (Bindings.IsDefault || Bindings.Length > GameSwitchInput.Keys.Length || DeviceId is null
            || (Bindings.IsEmpty ? Enabled || DeviceId.Length != 0 : DeviceId.Length != 64 || !DeviceId.All(Uri.IsHexDigit))
            || Bindings.Any(b => b is null || !GameSwitchInput.Keys.Contains(b.Key)
                || !Enum.IsDefined(b.Control) || ControlMap.Paddles.Contains(b.Control))
            || Bindings.DistinctBy(b => b.Key).Count() != Bindings.Length)
            throw new InvalidDataException("Choose a supported switch key once per device and a controller button or trigger.");
    }
}

// The window thread handles device changes and key events. The polling thread
// consumes a compact snapshot, including taps shorter than one polling interval.
internal sealed class GameSwitchInput
{
    internal static readonly ImmutableArray<string> Keys =
        ["Space", "Enter", "NumpadEnter", "Left", "Up", "Right", "Down",
         "F13", "F14", "F15", "F16", "F17", "F18", "F19", "F20", "F21", "F22", "F23", "F24"];

    internal static int KeyIndex(ushort key, bool extended) => key switch
    {
        0x20 => 0,
        0x0D => extended ? 2 : 1,
        >= 0x25 and <= 0x28 => 3 + key - 0x25,
        >= 0x7C and <= 0x87 => 7 + key - 0x7C,
        _ => -1
    };

    private readonly object _gate = new();
    private readonly uint[] _targets = new uint[Keys.Length];
    private Dictionary<nint, string> _devices = [];
    private TaskCompletionSource<GameSwitchPress?>? _detect;
    private bool _editor;
    private uint _held, _pressed, _blocked;
    private nint _device;
    private long _version;
    private GameSwitchSettings _settings = new();
    internal bool Enabled => Volatile.Read(ref _settings).Enabled;
    internal bool Connected { get { lock (_gate) return _device != 0; } }

    internal void Configure(GameSwitchSettings settings)
    {
        settings.Validate();
        lock (_gate)
        {
            var device = settings.Enabled ? Find(settings.DeviceId) : 0;
            if (settings.Enabled && device == 0)
                throw new InvalidOperationException("Reconnect the switch device or detect it again.");
            if (device != _device) _held = 0;
            _device = device;
            _blocked = _held;
            _pressed = 0;
            Array.Clear(_targets);
            foreach (var binding in settings.Bindings)
                _targets[Keys.IndexOf(binding.Key)] = (uint)binding.Control;
            _version++;
            Volatile.Write(ref _settings, settings);
        }
    }

    private nint Find(string id) => _devices.FirstOrDefault(pair => pair.Value == id).Key;

    internal void SetDevices(Dictionary<nint, string> devices)
    {
        lock (_gate)
        {
            _devices = devices;
            if (!Enabled) return;
            var next = Find(_settings.DeviceId);
            if (next == _device) return;
            _device = next;
            _blocked |= _held;
            _held = _pressed = 0;
            _version++;
        }
    }

    internal void SetEditorActive(bool active)
    {
        lock (_gate)
        {
            _editor = active;
            if (!active) _detect?.TrySetResult(null);
            _blocked |= _held;
            _pressed = 0;
        }
    }

    internal async Task<GameSwitchPress?> DetectAsync(CancellationToken cancellation)
    {
        var pending = new TaskCompletionSource<GameSwitchPress?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_editor) throw new InvalidOperationException("Bring the Studio editor into focus to detect a switch.");
            if (_detect != null) throw new InvalidOperationException("Switch detection is already running.");
            _detect = pending;
        }
        try { return await pending.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
        finally { lock (_gate) _detect = null; }
    }

    internal void KeyEvent(nint device, int index, bool released)
    {
        if (index < 0 || device == 0) return;
        lock (_gate)
        {
            if (_editor && !released && _detect != null && _devices.TryGetValue(device, out var id))
                _detect.TrySetResult(new(id, Keys[index]));
            if (_device != device || _targets[index] == 0) return;
            uint bit = 1u << index;
            if (released)
            {
                _held &= ~bit;
                _blocked &= ~bit;
            }
            else if ((_held & bit) == 0)
            {
                _held |= bit;
                if (_editor) _blocked |= bit;
                else if ((_blocked & bit) == 0) _pressed |= bit;
            }
        }
    }

    internal (bool Connected, uint Mask, long Version) Sample()
    {
        if (!Enabled) return (false, 0, Volatile.Read(ref _version));
        lock (_gate)
        {
            uint keys = (_held | _pressed) & ~_blocked, mask = 0;
            _pressed = 0;
            while (keys != 0)
            {
                mask |= _targets[System.Numerics.BitOperations.TrailingZeroCount(keys)];
                keys &= keys - 1;
            }
            return (_device != 0, mask, _version);
        }
    }

    internal static ControllerState Merge(ControllerState pad, uint mask)
    {
        if (mask == 0) return pad;
        ushort buttons = (ushort)(pad.Buttons | mask);
        if ((buttons & 3) == 3) buttons &= 0xfffc;
        if ((buttons & 12) == 12) buttons &= 0xfff3;
        return pad with
        {
            Buttons = buttons,
            LeftTrigger = (mask & (uint)ControlId.LeftTrigger) != 0 ? byte.MaxValue : pad.LeftTrigger,
            RightTrigger = (mask & (uint)ControlId.RightTrigger) != 0 ? byte.MaxValue : pad.RightTrigger
        };
    }
}
