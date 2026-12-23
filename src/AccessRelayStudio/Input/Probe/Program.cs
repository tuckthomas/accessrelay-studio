using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using Windows.Gaming.Input;

if (args.Length >= 2 && args[0] == "--lifecycle-json")
{
    string lifecyclePath = args[1];
    bool worker = false, specifiedHold = false;
    int hold = 250;
    for (int i = 2; i < args.Length; i++)
    {
        if (args[i] == "--worker" && !worker) worker = true;
        else if (args[i] == "--hold-ms" && !specifiedHold && ++i < args.Length &&
            int.TryParse(args[i], out hold) && hold is >= 0 and <= 120_000) specifiedHold = true;
        else throw new ArgumentException("Expected --lifecycle-json new-report.json [--hold-ms 0..120000] [--worker].");
    }
    // No HWND, output, rumble or account/device identifiers. Exercise both APIs even with no pad.
    var controllers = RawGameController.RawGameControllers.Where(c => Gamepad.FromGameController(c) != null).ToArray();
    HardwareId? hardware = controllers.Length == 1 ? new(controllers[0].HardwareVendorId, controllers[0].HardwareProductId) : null;
    var timings = new List<object>();
    void Measure(bool redist)
    {
        var watch = Stopwatch.StartNew();
        var input = redist ? GameInputBackground.TryCreateRedist() : GameInputBackground.TryCreateInbox();
        double create = watch.Elapsed.TotalMilliseconds;
        string backend = redist ? "redist" : "inbox";
        if (input is null) { timings.Add(new { backend, available = false, create }); return; }
        double bind = 0, poll = 0, unbind = 0;
        int reads = 0;
        bool bound = false;
        try
        {
            watch.Restart(); input.Bind(hardware); bind = watch.Elapsed.TotalMilliseconds;
            Thread.Sleep(hold);
            if (hardware is not null && !input.IsBound) input.Bind(hardware);
            bound = input.IsBound;
            watch.Restart();
            for (int i = 0; i < 100; i++) if (input.TryRead(out _)) reads++;
            poll = watch.Elapsed.TotalMilliseconds;
            watch.Restart(); input.Bind(null); unbind = watch.Elapsed.TotalMilliseconds;
        }
        finally { watch.Restart(); input.Dispose(); }
        double dispose = watch.Elapsed.TotalMilliseconds;
        timings.Add(new { backend, available = true, version = GameInputBackground.RuntimeVersion(redist),
            create, bind, bound, poll, reads, unbind, dispose, thread = Environment.CurrentManagedThreadId });
    }
    foreach (bool redist in new[] { true, false })
    {
        if (!worker) { Measure(redist); continue; }
        Exception? failure = null;
        var owner = new Thread(() => { try { Measure(redist); } catch (Exception error) { failure = error; } });
        owner.Start();
        owner.Join();
        if (failure != null) throw new InvalidOperationException("Worker lifecycle failed.", failure);
    }
    using var file = new FileStream(lifecyclePath, FileMode.CreateNew);
    JsonSerializer.Serialize(file, new { utc = DateTime.UtcNow, units = "ms", pads = controllers.Length, worker, hold, timings },
        new JsonSerializerOptions { WriteIndented = true });
    return;
}

const int MessageOnlyWindow = -3;
var hwnd = CreateWindowExW(0, "STATIC", "AccessRelay Studio input probe", 0, 0, 0, 0, 0,
    MessageOnlyWindow, 0, 0, 0);
if (hwnd == 0)
    throw new InvalidOperationException($"Could not create the diagnostic message window ({Marshal.GetLastPInvokeError()}).");

try
{
    ControllerSample sample;
    using (var monitor = new EliteInputMonitor(hwnd))
    {
        sample = Task.Run(() =>
        {
            try
            {
                _ = monitor.Poll();
                Thread.Sleep(1000);
                return monitor.Poll();
            }
            finally { monitor.EndPolling(); }
        }).GetAwaiter().GetResult();
    }
    if (args is ["--background-backends-json", var backendsPath])
    {
        var device = sample.Device ?? throw new InvalidOperationException("No verified physical gamepad is available.");
        var results = new List<object>();
        foreach (string factoryName in new[] { nameof(GameInputBackground.TryCreateInbox), nameof(GameInputBackground.TryCreateRedist) })
        {
            var began = System.Diagnostics.Stopwatch.StartNew();
            using var backend = factoryName == nameof(GameInputBackground.TryCreateInbox)
                ? GameInputBackground.TryCreateInbox() : GameInputBackground.TryCreateRedist();
            var readings = new List<object>();
            for (int i = 0; i < 200; i++)
            {
                if (i % 50 == 0 && backend?.IsBound == false)
                    backend.Bind(new HardwareId(device.VendorId, device.ProductId));
                if (backend?.TryRead(out var reading) == true)
                    readings.Add(new { reading.Timestamp, reading.RightThumbstickX, reading.RightThumbstickY, reading.Buttons });
                Thread.Sleep(10);
            }
            results.Add(new { backend = factoryName, created = backend is not null,
                bound = backend?.IsBound == true, elapsedMs = began.Elapsed.TotalMilliseconds, readings });
        }
        string destination = Path.GetFullPath(backendsPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(output, new { capturedAtUtc = DateTimeOffset.UtcNow,
            scope = "Read-only background input backend comparison. No controller output or rumble.", results },
            new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine($"SUCCESS Saved read-only background backend comparison to {destination}");
        return;
    }
    if (args is ["--inventory-json", var inventoryPath])
    {
        string destination = Path.GetFullPath(inventoryPath);
        if (File.Exists(destination)) throw new IOException("Inventory export never overwrites an existing report.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string? IdentityHash(string id) => id.Length == 0 ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
        var exportReport = new
        {
            schemaVersion = 1, capturedAtUtc = DateTimeOffset.UtcNow,
            scope = "Read-only physical input discovery; no output, rumble or audio action was requested.",
            hardwareAcceptanceComplete = false, sample.IsConnected, sample.Source, sample.SupportsBackgroundInput,
            sample.IsPaddleInterfacePresent, selectedIdentitySha256 = IdentityHash(sample.DeviceId),
            devices = sample.Devices.Select(device => new { device.Name, device.Transport, device.VendorId, device.ProductId,
                device.IsElite, device.SupportsEliteKeypad, identitySha256 = IdentityHash(device.Id) })
        };
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(output, exportReport, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }
    else if (args.Length != 0) throw new ArgumentException("Usage: EliteInputProbe [--inventory-json|--background-backends-json|--lifecycle-json new-report.json]");
    Console.WriteLine($"Physical gamepad selected: {sample.IsConnected} · {sample.Source}");
    Console.WriteLine($"Verified selectable gamepads: {sample.Devices.Count}");
    Console.WriteLine($"Paddles available: {sample.IsPaddleInterfacePresent} · {sample.PaddleSource}");
    foreach (var raw in RawGameController.RawGameControllers)
        Console.WriteLine($"WGI: {raw.DisplayName} {raw.HardwareVendorId:X4}:{raw.HardwareProductId:X4}");
    Console.WriteLine($"Raw keyboard devices: {RawPaddleInput.ReadDeviceList().Count(device => device.Type == 1)}");

    var mapped = new ushort[] { 0x6F, 0x6A, 0x6D, 0x6B }.Select(RawPaddleInput.MappedKey);
    if (!mapped.SequenceEqual(new[] { PaddleButtons.SmallLeft, PaddleButtons.SmallRight, PaddleButtons.LargeLeft, PaddleButtons.LargeRight })
        || RawPaddleInput.MappedKey(0x58) != PaddleButtons.None
        || RawPaddleInput.IsControllerKeyboard(@"\\?\HID#HIDMAESTRO_VID_045E_PID_0B02&IG_00#123")
        || RawPaddleInput.IsControllerKeyboard(@"\\?\HID#VID_9999&PID_0B02&IG_00#123"))
        throw new InvalidOperationException("Keyboard source filtering or key mapping failed.");

    var physical = EliteInputMonitor.ConvertReading(new GamepadReading
    {
        Buttons = GamepadButtons.X | GamepadButtons.DPadLeft,
        LeftThumbstickX = -1,
        LeftThumbstickY = 1,
        RightTrigger = 1
    });
    if (physical != new ControllerState(0x4004, 0, 255, short.MinValue, short.MaxValue, 0, 0))
        throw new InvalidOperationException("Windows gamepad conversion lost a passthrough control.");
    if (RawHidGamepadInput.HasAnyNonZero(new byte[16], 16) ||
        !RawHidGamepadInput.HasAnyNonZero([0, 0x80, 0, 0x80], 4))
        throw new InvalidOperationException("Raw HID zero-report filter failed.");
    using (var rawHid = new RawHidGamepadInput())
        rawHid.Bind(Guid.Empty);
    Console.WriteLine("PASS controller-keyboard filter, four numpad mappings and physical X/left-stick conversion.");

    var usb = new HardwareId(0x045E, 0x028E);
    var bluetooth = new HardwareId(0x054C, 0x09CC);
    if (!PhysicalGamepadInventory.TryReadHardwareId(@"USB\VID_045E&PID_028E\4&1234", out var usbId) || usbId != usb ||
        !PhysicalGamepadInventory.TryReadHardwareId(@"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&09CC\8&1234", out var btId) || btId != bluetooth ||
        !PhysicalGamepadInventory.TryReadHardwareId(@"SWD\HIDMAESTRO_VID_045E_PID_028E&IG_00\HM_123", out var virtualId) || virtualId != usb ||
        !PhysicalGamepadInventory.IsVirtualNode(@"SWD\HIDMAESTRO_VID_045E_PID_028E&IG_00\HM_123") ||
        !PhysicalGamepadInventory.IsVirtualNode(@"ROOT\VIGEMBUS\0000") ||
        PhysicalGamepadInventory.ClassifyTransport(false, false, false) is not null ||
        PhysicalGamepadInventory.ClassifyTransport(true, true, false) != "Bluetooth")
        throw new InvalidOperationException("Hardware identity or transport parsing failed.");

    PhysicalGamepad[] physicalGamepads = [new(usb, Guid.NewGuid(), "USB")];
    var none = new HashSet<HardwareId>();
    if (!EliteInputMonitor.CanSelectIdentity(usb, 1, physicalGamepads, none, false) ||
        EliteInputMonitor.CanSelectIdentity(usb, 2, physicalGamepads, none, false) ||
        EliteInputMonitor.CanSelectIdentity(usb, 1, [], none, false) ||
        EliteInputMonitor.CanSelectIdentity(usb, 1, physicalGamepads, none, true) ||
        EliteInputMonitor.CanSelectIdentity(usb, 1, physicalGamepads, new HashSet<HardwareId> { usb }, false) ||
        !EliteInputMonitor.CanSelectIdentity(bluetooth, 1, [new(bluetooth, Guid.NewGuid(), "Bluetooth")], none, true))
        throw new InvalidOperationException("A virtual or ambiguous identity was accepted, or a physical controller was blocked.");
    Console.WriteLine("PASS physical USB/Bluetooth parsing, virtual rejection, ambiguous-source rejection, and Xbox 360 output reservation.");

    var presentUsbIdentities = RawPaddleInput.ReadDeviceList()
        .Select(device => RawPaddleInput.ReadDeviceName(device.Handle))
        .OfType<string>()
        .Select(name => PhysicalGamepadInventory.TryReadHardwareId(name.Replace('#', '\\'), out var hardware) ? hardware : default)
        .Where(hardware => hardware != default)
        .ToHashSet();
    var inventory = PhysicalGamepadInventory.Find(presentUsbIdentities);
    Console.WriteLine($"Read-only Configuration Manager matched {inventory.Physical.Length} physical USB/Bluetooth device identities.");

    if (RawPaddleInput.IsControllerKeyboard(sample.PaddleSource))
    {
        using var input = new RawPaddleInput(hwnd);
        var keyboard = RawPaddleInput.ReadDeviceList().Single(device =>
            device.Type == 1 && RawPaddleInput.ReadDeviceName(device.Handle) == sample.PaddleSource);
        input.ProcessKeyboardEvent(0, 0x6B, 0);
        if (input.Sample().Pressed != PaddleButtons.None)
            throw new InvalidOperationException("A different keyboard triggered a paddle.");
        input.ProcessKeyboardEvent(keyboard.Handle, 0x6B, 0);
        input.ProcessKeyboardEvent(keyboard.Handle, 0x6B, 1);
        var tap = input.Sample();
        if (tap.Held != PaddleButtons.None || tap.Pressed != PaddleButtons.LargeRight || input.Sample().Pressed != PaddleButtons.None)
            throw new InvalidOperationException("A complete tap between polls did not produce exactly one edge.");
        input.ProcessKeyboardEvent(keyboard.Handle, 0x6B, 0);
        var press = input.Sample();
        input.ProcessKeyboardEvent(keyboard.Handle, 0x6B, 0);
        var repeat = input.Sample();
        if (press.Pressed != PaddleButtons.LargeRight || repeat.Held != PaddleButtons.LargeRight || repeat.Pressed != PaddleButtons.None)
            throw new InvalidOperationException("A held key retriggered its paddle.");
        Console.WriteLine("PASS simulated raw events using the enumerated device handle, including a fast tap and repeat suppression.");
    }
}
finally
{
    DestroyWindow(hwnd);
}

[DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
static extern nint CreateWindowExW(uint extendedStyle, string className, string name, uint style,
    int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

[DllImport("user32.dll")]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool DestroyWindow(nint hwnd);
