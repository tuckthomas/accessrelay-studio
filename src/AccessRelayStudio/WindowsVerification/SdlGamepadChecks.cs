using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;

/// <summary>Controller recognition through the bundled SDL library, using SDL's own software gamepad.</summary>
internal static unsafe class SdlGamepadChecks
{
    private static readonly HardwareId DualSense = new(0x054C, 0x0CE6), Pad = new(0x2DC8, 0x3106), Xbox = new(0x045E, 0x0B12);

    public static void Run()
    {
        TestPaths();
        TestFilter();
        TestReading();
        Console.WriteLine("PASS controller recognition: device paths, Windows precedence, duplicate and virtual pads, button and stick layout, paddles, disconnects and shutdown");
    }

    private static void TestPaths()
    {
        Check(PhysicalGamepadInventory.InstanceId(@"\\?\HID#VID_054C&PID_0CE6&MI_03#8&1&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}")
            == @"HID\VID_054C&PID_0CE6&MI_03\8&1&0&0000", "A USB controller path was misread");
        Check(PhysicalGamepadInventory.InstanceId(@"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#9&1&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}")
            == @"hid\{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6\9&1&0&0000", "A Bluetooth controller path was misread");
        foreach (string path in new[] { "", "XInput#0", @"\\?\HID#VID_054C" })
            Check(PhysicalGamepadInventory.InstanceId(path) == "", "An unusable controller path was accepted: " + path);
    }

    private static void TestFilter()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        bool Locate(string path, out Guid container, out string transport)
        {
            container = path.StartsWith("second", StringComparison.Ordinal) ? second : first;
            transport = "Bluetooth";
            return path != "virtual";
        }
        long later = 2 * Stopwatch.Frequency;
        IReadOnlyList<RecognizedController> Settle(HardwareId[] windows, params SdlGamepadInfo[] pads)
        {
            var filter = new SdlControllerFilter(Locate);
            Check(filter.Update(pads, windows, 0).Count == 0, "A controller was taken before Windows could list it");
            return filter.Update(pads, windows, later);
        }

        SdlGamepadInfo dualSense = new(1, "DualSense", DualSense, "first"), pad = new(2, "Pad", Pad, "second");
        var found = Settle([], dualSense, pad);
        Check(found.Count == 2 && found[0].Container == first && found[0].Device is { Id: "sdl:FIRST", Name: "DualSense", Transport: "Bluetooth", IsElite: false },
            "A recognized controller was not offered");
        Check(Settle([Pad], dualSense, pad) is [{ Instance: 1 }], "A controller that Windows handles was offered twice");
        Check(Settle([], new SdlGamepadInfo(1, "Xbox", Xbox, "first")).Count == 0, "An Xbox controller left the Windows readers");
        Check(Settle([], dualSense with { Path = "virtual" }).Count == 0, "A virtual controller was offered");
        Check(Settle([], dualSense, dualSense with { Instance = 3, Path = "first again" }).Count == 1, "One controller was offered twice");

        var kept = new SdlControllerFilter(Locate);
        kept.Update([pad], [Pad], 0);
        Check(kept.Update([pad], [], later).Count == 0, "A controller changed reader when Windows stopped listing it");
        var returned = new SdlControllerFilter(Locate);
        returned.Update([dualSense], [], 0);
        string id = returned.Update([dualSense], [], later).Single().Device.Id;
        returned.Update([], [], later);
        returned.Update([dualSense with { Instance = 9 }], [], later);
        Check(returned.Update([dualSense with { Instance = 9 }], [], 2 * later) is [{ Instance: 9 } back] && back.Device.Id == id,
            "A controller lost its identity when it reconnected");
    }

    private static void TestReading()
    {
        SdlGamepads.List();
        byte* name = (byte*)Marshal.StringToCoTaskMemUTF8("AccessRelay test pad");
        try
        {
            var description = new VirtualPad
            {
                Version = (uint)sizeof(VirtualPad), Type = 1, Vendor = 0x054C, Product = 0x0DF2,
                Axes = 6, Buttons = 20, ButtonMask = (1u << 20) - 1, AxisMask = 0x3F, Name = name
            };
            uint id = SDL_AttachVirtualJoystick(&description);
            Check(id != 0, "The bundled SDL library did not start");
            using var pad = SdlGamepads.Open(id);
            nint joystick = SDL_GetJoystickFromID(id);
            Check(pad is not null && joystick != 0, "SDL did not recognize a gamepad");
            Check(pad!.HasPaddles, "Paddles were not reported");
            Check(pad.TryRead(out var idle, out var none) && idle == default && none == PaddleButtons.None, $"A resting pad was not neutral: {idle}");

            ushort[] masks = [0x1000, 0x2000, 0x4000, 0x8000, 0x0020, 0x0400, 0x0010, 0x0040, 0x0080, 0x0100, 0x0200, 0x0001, 0x0002, 0x0004, 0x0008];
            for (int button = 0; button < 20; button++)
            {
                SDL_SetJoystickVirtualButton(joystick, button, 1);
                Check(pad.TryRead(out var pressed, out var paddles), "The pad stopped reading");
                SDL_SetJoystickVirtualButton(joystick, button, 0);
                var paddle = button switch
                {
                    16 => PaddleButtons.SmallRight, 17 => PaddleButtons.SmallLeft,
                    18 => PaddleButtons.LargeRight, 19 => PaddleButtons.LargeLeft, _ => PaddleButtons.None
                };
                Check(pressed.Buttons == (button < masks.Length ? masks[button] : 0) && paddles == paddle, $"Button {button} was read as {pressed.Buttons:X4} and {paddles}");
            }

            short[] axes = [short.MaxValue, short.MinValue, short.MinValue, short.MaxValue, short.MaxValue, 0];
            for (int axis = 0; axis < axes.Length; axis++) SDL_SetJoystickVirtualAxis(joystick, axis, axes[axis]);
            Check(pad.TryRead(out var moved, out _) && moved.LeftX == short.MaxValue && moved.LeftY == short.MaxValue
                && moved.RightX == short.MinValue && moved.RightY == -short.MaxValue && moved.LeftTrigger == 255, $"Sticks or triggers were misread: {moved}");

            SDL_DetachVirtualJoystick(id);
            Check(!pad.TryRead(out _, out _), "A disconnected pad still read as connected");
            SdlGamepads.Stop();
            Check(!pad.TryRead(out _, out _) && SdlGamepads.List().Count == 0 && SdlGamepads.Open(id) is null, "Reading continued after shutdown");
        }
        finally { Marshal.FreeCoTaskMem((nint)name); }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    [StructLayout(LayoutKind.Sequential)]
    private struct VirtualPad
    {
        public uint Version;
        public ushort Type, Padding, Vendor, Product, Axes, Buttons, Balls, Hats, Touchpads, Sensors, Padding2, Padding3;
        public uint ButtonMask, AxisMask;
        public byte* Name;
        public nint TouchpadList, SensorList, UserData, Update, SetPlayerIndex, Rumble, RumbleTriggers, SetLed, SendEffect, SetSensorsEnabled, Cleanup;
    }

    [DllImport("SDL3")] private static extern uint SDL_AttachVirtualJoystick(VirtualPad* description);
    [DllImport("SDL3")] private static extern byte SDL_DetachVirtualJoystick(uint id);
    [DllImport("SDL3")] private static extern nint SDL_GetJoystickFromID(uint id);
    [DllImport("SDL3")] private static extern byte SDL_SetJoystickVirtualButton(nint joystick, int button, byte down);
    [DllImport("SDL3")] private static extern byte SDL_SetJoystickVirtualAxis(nint joystick, int axis, short value);
}
