using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using Windows.Gaming.Input;

namespace AccessRelayStudio.Input;

public sealed record ControllerDevice(
    string Id, string Name, ushort VendorId, ushort ProductId, string Transport,
    bool IsElite, bool SupportsEliteKeypad);

public readonly record struct ControllerSample(
    bool IsConnected,
    ControllerState State,
    string Source,
    string DeviceId,
    bool IsPaddleInterfacePresent,
    string PaddleSource,
    PaddleButtons HeldPaddles,
    PaddleButtons PressedPaddles,
    long ConnectionVersion)
{
    public ControllerDevice? Device { get; init; }
    public IReadOnlyList<ControllerDevice> Devices { get; init; } = Array.Empty<ControllerDevice>();
    public bool SupportsBackgroundInput { get; init; }
    public bool PrimaryConnected { get; init; }
    public bool CompanionConnected { get; init; }
    public string CompanionDeviceId { get; init; } = "";
    public ControllerState NavigationState { get; init; }
    public bool NavigationConnected { get; init; }
    /// <summary>The Windows device container of the selected controller, or empty when it is ambiguous.</summary>
    public Guid Container { get; init; }
    public Guid CompanionContainer { get; init; }
}

/// <summary>Reads standardized physical Windows gamepads and Elite paddles, either directly
/// from the controller or through the wired Xbox Accessories keypad.</summary>
/// <remarks>Construct and dispose on the HWND thread. Poll from one engine thread.</remarks>
public sealed class EliteInputMonitor : IControllerInput
{
    private const ushort MicrosoftVendor = 0x045E;
    private const ushort EliteSeries2Usb = 0x0B00;
    private const ushort VirtualXbox360 = 0x028E;
    private const ushort GuideButtonBit = 0x0400;
    private static readonly XInputGetStateExDelegate? ReadXInputEx = LoadXInputEx();
    private readonly RawPaddleInput? _paddles;
    internal GameSwitchInput? Switches => _paddles?.Switches;
    private readonly PaddleSourceSelector _paddleSource = new();
    private readonly XboxDriverPaddles? _driverPaddles;
    private bool _profileActive;
    private readonly GameInputFallback _background;
    private readonly bool _ownsBackground;
    private bool _probeGameInput;
    private readonly RawHidGamepadInput _rawHid = new();
    private Gamepad? _gamepad;
    private SdlGamepads.SdlGamepad? _sdl;
    private readonly SdlControllerFilter _sdlFilter = new();
    private ControllerDevice? _device;
    private Guid _container;
    private bool _sdlPaddles;
    private IReadOnlyList<ControllerDevice> _devices = Array.Empty<ControllerDevice>();
    private sealed record Selection(string Id, bool Exact);
    private Selection? _selection;
    private string _source = "Searching for physical controllers";
    private string[] _lastIds = [];
    private GamepadInventory _inventory = GamepadInventory.Empty;
    private long _nextScan, _nextInventory, _inventoryDeadline;
    private long _nextBackgroundBind;
    private long _connectionVersion;
    private long _paddleVersion;
    private readonly AutoResetEvent _deviceChanged = new(false);
    WaitHandle IControllerInput.DeviceChanged => _deviceChanged;
    private int _scanRequested = 1;
    private int _disposed;
    private int _outputActive;

    public EliteInputMonitor(nint hwnd, bool monitorPaddles = true) : this(hwnd, monitorPaddles, null) { }

    internal EliteInputMonitor(nint hwnd, bool monitorPaddles, GameInputFallback? background, bool probeGameInput = false)
    {
        _paddles = monitorPaddles ? new RawPaddleInput(hwnd) : null;
        _driverPaddles = monitorPaddles ? new() : null;
        _ownsBackground = background is null;
        _background = background ?? new();
        _probeGameInput = probeGameInput;
        RawGameController.RawGameControllerAdded += OnControllerChanged;
        RawGameController.RawGameControllerRemoved += OnControllerChanged;
    }

    public void SelectDevice(string? id) => SelectDevice(id, exact: false);

    /// <param name="exact">Co-pilot assigns roles to two devices, so neither may stand in for the other.</param>
    internal void SelectDevice(string? id, bool exact)
    {
        Volatile.Write(ref _selection, string.IsNullOrWhiteSpace(id) ? null : new(id, exact));
        RequestScan();
    }

    // The choice is a preference. Windows gives one controller a different identity by cable and by
    // Bluetooth, and another controller may replace it. With several others present, the player chooses.
    internal static ControllerDevice? Choose(IReadOnlyList<ControllerDevice> devices, string selectedId) =>
        devices.FirstOrDefault(device => device.Id == selectedId) ?? (devices.Count == 1 ? devices[0] : null);

    public Action<double>? CreateVibrationSink(long connectionVersion)
    {
        if (Volatile.Read(ref _connectionVersion) != connectionVersion) return null;
        if (Volatile.Read(ref _sdl) is { } sdl) return sdl.Rumble;
        var target = Volatile.Read(ref _gamepad);
        if (target is null) return null;
        return strength => target.Vibration = new GamepadVibration { LeftMotor = strength, RightMotor = strength * .5 };
    }

    // WGI cannot disambiguate a wired Xbox 360 from Studio's matching virtual
    // identity. Reserve that identity before creating an output device.
    public void SetVirtualOutputActive(bool active)
    {
        if (Interlocked.Exchange(ref _outputActive, active ? 1 : 0) != (active ? 1 : 0))
            RequestScan();
    }

    public ControllerSample Poll()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(EliteInputMonitor));

        if (_probeGameInput)
        {
            _probeGameInput = false;
            _background.EnsureCreated();
        }
        long now = Stopwatch.GetTimestamp();
        long previousVersion = _connectionVersion;
        bool scanRequested = Interlocked.Exchange(ref _scanRequested, 0) != 0;
        if (scanRequested || now >= _nextScan)
        {
            _nextScan = now + Stopwatch.Frequency / 4;
            ScanControllers(scanRequested);
        }

        ControllerState state = default;
        bool directPaddles = _paddles is not null && _device is not null && _background.SupportsPaddles;
        var heldDirect = PaddleButtons.None;
        if (_gamepad is not null)
        {
            try
            {
                bool hasHid = _rawHid.TryRead(out var hidState);
                GamepadReading reading = default;
                bool hasBackground = (!hasHid || directPaddles) && _background.TryRead(out reading);
                state = hasHid ? hidState : ConvertReading(hasBackground ? reading : _gamepad.GetCurrentReading());
                if (hasBackground && directPaddles) heldDirect = _background.Paddles;
            }
            catch (COMException)
            {
                SetController(null, null, "Physical controller disconnected");
                RequestScan();
            }
        }
        else if (_sdl is { } sdl)
        {
            if (sdl.TryRead(out state, out heldDirect))
                directPaddles = _paddles is not null && _sdlPaddles;
            else
            {
                SetController(null, null, "Physical controller disconnected");
                RequestScan();
            }
        }

        if (_device is { } selected && IsReserved(new(selected.VendorId, selected.ProductId)))
        {
            SetController(null, null, "Xbox 360 input is ambiguous while virtual output is active");
            state = default;
        }

        var paddles = _paddles?.Sample() ?? default;
        bool supportsKeypad = _paddles is not null && _device is { SupportsEliteKeypad: true };
        if (paddles.Version != _paddleVersion)
        {
            _paddleVersion = paddles.Version;
            if (supportsKeypad)
                _connectionVersion++;
        }

        bool connected = _gamepad is not null || _sdl is not null;
        if (_driverPaddles is not null && _driverPaddles.TryRead(out var driverPaddles, out bool profileActive))
        {
            directPaddles = true;
            heldDirect |= driverPaddles;
            // Without a profile the keypad types nothing, so the next direct press counts at once.
            if (_profileActive && !profileActive) _paddleSource.Reset();
            _profileActive = profileActive;
        }
        if (!connected || previousVersion != _connectionVersion)
        {
            _paddleSource.Reset();
            directPaddles &= connected;
        }
        var (heldPaddles, pressedPaddles) = _paddleSource.Sample(connected ? heldDirect : PaddleButtons.None,
            connected && supportsKeypad ? paddles.Held : PaddleButtons.None,
            connected && supportsKeypad ? paddles.Pressed : PaddleButtons.None);
        bool guidePressed = (state.Buttons & GuideButtonBit) != 0 || (_gamepad is not null && TryReadPhysicalGuidePressed());
        // Guide drives Studio's own navigation and is never passed on from the physical controller.
        state = state with { Buttons = (ushort)(state.Buttons & ~GuideButtonBit) };
        ControllerState navigationState = guidePressed
            ? state with { Buttons = (ushort)(state.Buttons | GuideButtonBit) }
            : state;
        return new(
            connected,
            state,
            _source,
            _device?.Id ?? string.Empty,
            directPaddles || (supportsKeypad && paddles.IsPresent),
            supportsKeypad && paddles.IsPresent ? paddles.Source : directPaddles ? "Read directly from the controller"
                : supportsKeypad ? paddles.Source : "This controller does not report paddles",
            heldPaddles,
            previousVersion == _connectionVersion ? pressedPaddles : PaddleButtons.None,
            _connectionVersion)
        {
            Device = _device,
            Devices = _devices,
            PrimaryConnected = connected, NavigationState = navigationState, NavigationConnected = connected,
            Container = connected ? _container : Guid.Empty,
            SupportsBackgroundInput = _sdl is not null || _background.IsBound || _rawHid.IsBound
        };
    }

    private void OnControllerChanged(object? sender, RawGameController controller) =>
        RequestScan();

    private void RequestScan()
    {
        Interlocked.Exchange(ref _scanRequested, 1);
        // A WGI callback already queued before unsubscription can outlive the reader.
        lock (_deviceChanged)
            if (_disposed == 0) _deviceChanged.Set();
    }

    private void ScanControllers(bool refreshTopology)
    {
        try
        {
            var rawControllers = RawGameController.RawGameControllers.ToArray();
            var windowsGamepads = rawControllers.Select(ToCandidate)
                .OfType<GamepadCandidate>().ToArray();
            var ids = windowsGamepads.Select(device => device.Id).Order(StringComparer.Ordinal).ToArray();
            long now = Stopwatch.GetTimestamp();
            bool changed = refreshTopology || !ids.SequenceEqual(_lastIds);
            if (changed) _inventoryDeadline = now + 10 * Stopwatch.Frequency;
            // A controller can appear here before Windows finishes adding its device. Look again briefly.
            bool settling = _device is null && ids.Length != 0 && now < _inventoryDeadline && now >= _nextInventory;
            if (changed || settling)
            {
                _nextInventory = now + Stopwatch.Frequency;
                _lastIds = ids;
                var requested = windowsGamepads.Select(device => device.Hardware).ToHashSet();
                if (_device is { } current && (_background.IsBound || _rawHid.IsBound))
                    requested.Add(new(current.VendorId, current.ProductId));
                _inventory = PhysicalGamepadInventory.Find(requested);
            }

            var verified = new List<(ControllerDevice Device, Gamepad? Gamepad, bool UniqueIdentity)>();
            foreach (var group in windowsGamepads.GroupBy(device => device.Hardware))
            {
                var physical = _inventory.Physical.Where(device => device.Hardware == group.Key).ToArray();
                if (!CanSelectIdentity(group.Key, group.Count(), physical, _inventory.Virtual, Volatile.Read(ref _outputActive) != 0))
                    continue;

                bool uniqueIdentity = group.Count() == 1 && physical.Select(device => device.Container).Distinct().Count() == 1;
                string[] transports = physical.Select(device => device.Transport).Distinct().ToArray();
                bool elite = group.Key.Vendor == MicrosoftVendor && group.Key.Product is EliteSeries2Usb or 0x0B05 or 0x0B22;
                foreach (var candidate in group)
                {
                    string transport = transports.Length == 1 ? transports[0] : "USB or Bluetooth";
                    if (transport == "USB" && candidate.IsWireless)
                        transport = "Wireless adapter";
                    bool keypad = _paddles is not null && elite && group.Key.Product == EliteSeries2Usb && transport == "USB" && physical.Length == 1;
                    verified.Add((new(candidate.Id, candidate.Name, group.Key.Vendor, group.Key.Product, transport, elite, keypad),
                        candidate.Gamepad, uniqueIdentity));
                }
            }

            // Windows.Gaming.Input can omit the physical pad when this window loses focus.
            // Keep the same already verified device while its background handle still reads.
            var selection = Volatile.Read(ref _selection);
            string? selectedId = selection?.Id;
            if (_device is { } bound && _gamepad is { } previous && (_background.IsBound || _rawHid.IsBound) &&
                (selection is not { Exact: true } || selectedId == bound.Id))
            {
                var identity = new HardwareId(bound.VendorId, bound.ProductId);
                if (windowsGamepads.All(candidate => candidate.Hardware != identity))
                {
                    var physical = _inventory.Physical.Where(device => device.Hardware == identity).ToArray();
                    if (physical.Select(device => device.Container).Distinct().Count() == 1 &&
                        CanSelectIdentity(identity, 1, physical, _inventory.Virtual, Volatile.Read(ref _outputActive) != 0) &&
                        (_rawHid.IsBound || _background.TryRead(out _)))
                        verified.Add((bound, previous, true));
                }
            }

            var recognized = _sdlFilter.Update(SdlGamepads.List(), windowsGamepads.Select(candidate => candidate.Hardware), now);
            foreach (var pad in recognized)
                verified.Add((pad.Device, null, true));

            verified = verified.OrderByDescending(candidate => candidate.Device.SupportsEliteKeypad)
                .ThenBy(candidate => candidate.Device.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(candidate => candidate.Device.Id, StringComparer.Ordinal).ToList();
            var descriptors = verified.Select(candidate => candidate.Device).ToArray();
            if (!_devices.SequenceEqual(descriptors))
                _devices = Array.AsReadOnly(descriptors);

            string? wantedId = selection switch
            {
                null => _device?.Id,
                { Exact: true } => selection.Id,
                _ => Choose(descriptors, selection.Id)?.Id
            };
            var selected = verified.FirstOrDefault(candidate => candidate.Device.Id == wantedId);
            if (selected.Device is null && selectedId is null)
                selected = verified.FirstOrDefault();
            if (selected.Device is { } recognizedDevice && recognized.FirstOrDefault(pad => pad.Device == recognizedDevice) is { } match)
            {
                if (_sdl is null || _device != recognizedDevice)
                {
                    // SDL may already have the pad open for the previous connection.
                    SetController(null, null, "Opening controller");
                    var opened = SdlGamepads.Open(match.Instance);
                    if (opened is null) return;
                    SetController(null, recognizedDevice, Describe(recognizedDevice));
                    _sdlPaddles = opened.HasPaddles;
                    Volatile.Write(ref _sdl, opened);
                }
                _container = match.Container;
            }
            else if (selected.Device is { } device)
            {
                SetController(selected.Gamepad, device, Describe(device));
                _container = selected.UniqueIdentity ? ContainerOf(new(device.VendorId, device.ProductId)) : Guid.Empty;
                RefreshBackgroundBinding(device, selected.UniqueIdentity,
                    refreshTopology && windowsGamepads.Any(candidate => candidate.Id == device.Id));
            }
            else
                SetController(null, null, selectedId is not null ? "Selected controller is disconnected or unavailable" :
                    windowsGamepads.Length > 0 ? "Windows reported a gamepad with unverified or virtual hardware identity" :
                    rawControllers.Length > 0 ? "This controller's layout is not recognized" :
                    "Connect a controller by USB or Bluetooth");
        }
        catch (COMException)
        {
            _devices = Array.Empty<ControllerDevice>();
            SetController(null, null, "Windows controller enumeration is temporarily unavailable");
        }
    }

    private void RefreshBackgroundBinding(ControllerDevice device, bool uniqueIdentity, bool refreshTopology)
    {
        if (!uniqueIdentity)
        {
            _background.Reset();
            _rawHid.Bind(null);
            _driverPaddles?.Reset();
            _nextBackgroundBind = 0;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (refreshTopology || now >= _nextBackgroundBind)
        {
            var hardware = new HardwareId(device.VendorId, device.ProductId);
            if (refreshTopology || !_rawHid.IsBound)
            {
                _rawHid.Bind(ContainerOf(hardware));
            }
            if (refreshTopology || !_background.IsBound || _rawHid.IsBound)
                _background.Refresh(hardware, _rawHid.IsBound, _rawHid.TryRead(out _), now,
                    wantsPaddles: _paddles is not null);
            _driverPaddles?.Refresh(hardware);
            _nextBackgroundBind = now + (_background.WaitingForReport ? Stopwatch.Frequency / 4 : Stopwatch.Frequency);
        }
    }

    private Guid ContainerOf(HardwareId hardware) =>
        _inventory.Physical.Where(device => device.Hardware == hardware).Select(device => device.Container).FirstOrDefault();

    private bool IsReserved(HardwareId hardware) =>
        IsReserved(hardware, Volatile.Read(ref _outputActive) != 0);

    private static bool IsReserved(HardwareId hardware, bool outputActive) =>
        outputActive && hardware is { Vendor: MicrosoftVendor, Product: VirtualXbox360 };

    internal static bool CanSelectIdentity(HardwareId hardware, int candidateCount, PhysicalGamepad[] physical,
        IReadOnlySet<HardwareId> virtualIds, bool outputActive) =>
        candidateCount > 0 && !IsReserved(hardware, outputActive) && !virtualIds.Contains(hardware) &&
        candidateCount <= physical.Select(device => device.Container).Distinct().Count();

    private static GamepadCandidate? ToCandidate(RawGameController raw)
    {
        var gamepad = Gamepad.FromGameController(raw);
        string id = raw.NonRoamableId.TrimEnd('\0');
        if (gamepad is null || id.Length == 0)
            return null;
        string name = raw.DisplayName;
        return new(id, string.IsNullOrWhiteSpace(name) ? "Windows gamepad" : name,
            new(raw.HardwareVendorId, raw.HardwareProductId), raw.IsWireless, gamepad);
    }

    private static string Describe(ControllerDevice device) =>
        $"{device.Name} · {device.Transport} · {device.VendorId:X4}:{device.ProductId:X4}";

    private void SetController(Gamepad? controller, ControllerDevice? device, string source)
    {
        // Only the scan opens an SDL pad, right after this call.
        if (_sdl is { } previous)
        {
            Volatile.Write(ref _sdl, null);
            previous.Dispose();
        }
        if (device != _device)
        {
            _connectionVersion++;
            _background.Reset();
            _rawHid.Bind(null);
            _driverPaddles?.Reset();
            _profileActive = false;
            _nextBackgroundBind = 0;
        }
        _gamepad = controller;
        _device = device;
        _source = source;
    }

    private sealed record GamepadCandidate(string Id, string Name, HardwareId Hardware, bool IsWireless, Gamepad Gamepad);

    internal static ControllerState ConvertReading(GamepadReading reading)
    {
        ushort buttons = 0;
        void Map(GamepadButtons button, ushort target)
        {
            if ((reading.Buttons & button) != 0)
                buttons |= target;
        }

        Map(GamepadButtons.DPadUp, 0x0001);
        Map(GamepadButtons.DPadDown, 0x0002);
        Map(GamepadButtons.DPadLeft, 0x0004);
        Map(GamepadButtons.DPadRight, 0x0008);
        Map(GamepadButtons.Menu, 0x0010);
        Map(GamepadButtons.View, 0x0020);
        Map(GamepadButtons.LeftThumbstick, 0x0040);
        Map(GamepadButtons.RightThumbstick, 0x0080);
        Map(GamepadButtons.LeftShoulder, 0x0100);
        Map(GamepadButtons.RightShoulder, 0x0200);
        Map(GamepadButtons.A, 0x1000);
        Map(GamepadButtons.B, 0x2000);
        Map(GamepadButtons.X, 0x4000);
        Map(GamepadButtons.Y, 0x8000);

        return new(
            buttons, Trigger(reading.LeftTrigger), Trigger(reading.RightTrigger),
            Axis(reading.LeftThumbstickX), Axis(reading.LeftThumbstickY),
            Axis(reading.RightThumbstickX), Axis(reading.RightThumbstickY));
    }

    private static byte Trigger(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);

    private static short Axis(double value) =>
        (short)Math.Round(Math.Clamp(value, -1, 1) * (value < 0 ? 32768 : 32767));

    internal void EndPolling(List<Action>? releases = null)
    {
        if (_ownsBackground)
        {
            _background.EndPolling(releases);
            SdlGamepads.Stop();
        }
    }

    void IControllerInput.EndPolling() => EndPolling();
    void IControllerInput.EndPollingForExit(List<Action> releases) => EndPolling(releases);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        RawGameController.RawGameControllerAdded -= OnControllerChanged;
        RawGameController.RawGameControllerRemoved -= OnControllerChanged;
        lock (_deviceChanged) _deviceChanged.Dispose();
        EndPolling();
        _sdl?.Dispose();
        _rawHid.Dispose();
        _driverPaddles?.Dispose();
        _paddles?.Dispose();
    }

    private static bool TryReadPhysicalGuidePressed()
    {
        if (ReadXInputEx is null) return false;
        for (uint i = 0; i < 4; i++)
        {
            if (ReadXInputEx(i, out var xstate) == 0 && (xstate.Buttons & GuideButtonBit) != 0)
                return true;
        }
        return false;
    }

    private static XInputGetStateExDelegate? LoadXInputEx()
    {
        try
        {
            nint mod = LoadLibraryW("xinput1_4.dll");
            if (mod == 0) return null;
            nint fn = GetProcAddress(mod, 100);
            return fn == 0 ? null : Marshal.GetDelegateForFunctionPointer<XInputGetStateExDelegate>(fn);
        }
        catch
        {
            return null;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint XInputGetStateExDelegate(uint dwUserIndex, out XInputStateEx state);

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputStateEx
    {
        public uint PacketNumber;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short ThumbLX, ThumbLY, ThumbRX, ThumbRY;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll")]
    private static extern nint GetProcAddress(nint hModule, nint lpProcName);
}
