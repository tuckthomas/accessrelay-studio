using System.Runtime.InteropServices;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Input;

internal readonly record struct SdlGamepadInfo(uint Instance, string Name, HardwareId Hardware, string Path);

/// <summary>Recognizes controllers that Windows has no standard gamepad layout for, such as
/// PlayStation, Nintendo Switch and many generic pads, using SDL's drivers and layout list.</summary>
/// <remarks>Shared by the primary and co-pilot readers. SDL allows calls from any thread; the lock
/// keeps shutdown from freeing a pad that is being read. Xbox controllers stay with the Windows readers.</remarks>
internal static class SdlGamepads
{
    private const uint GamepadSubsystem = 0x2000;
    private static readonly (string Name, string Value)[] Hints =
    [
        ("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1"),
        ("SDL_JOYSTICK_THREAD", "1"), // The polling thread has no message loop for device notifications.
        ("SDL_XINPUT_ENABLED", "0"), ("SDL_JOYSTICK_WGI", "0"), ("SDL_JOYSTICK_RAWINPUT", "0"), ("SDL_JOYSTICK_GAMEINPUT", "0"),
        ("SDL_JOYSTICK_HIDAPI_XBOX", "0"),
        ("SDL_NO_SIGNAL_HANDLERS", "1")
    ];
    private static readonly object Gate = new();
    private static bool _attempted, _started;

    /// <summary>Lists the recognized controllers. Starts SDL on first use and returns nothing if it cannot load.</summary>
    public static IReadOnlyList<SdlGamepadInfo> List(bool update = true)
    {
        lock (Gate)
        {
            if (!Start()) return [];
            if (update) SDL_UpdateGamepads();
            nint ids = SDL_GetGamepads(out int count);
            if (ids == 0) return [];
            try
            {
                var found = new List<SdlGamepadInfo>(count);
                for (int i = 0; i < count; i++)
                {
                    uint id = (uint)Marshal.ReadInt32(ids, i * sizeof(int));
                    string path = Text(SDL_GetGamepadPathForID(id));
                    if (path.Length == 0) continue;
                    string name = Text(SDL_GetGamepadNameForID(id));
                    found.Add(new(id, name.Length == 0 ? "Controller" : name,
                        new(SDL_GetGamepadVendorForID(id), SDL_GetGamepadProductForID(id)), path));
                }
                return found;
            }
            finally { SDL_free(ids); }
        }
    }

    public static SdlGamepad? Open(uint instance)
    {
        lock (Gate)
        {
            if (!_started) return null;
            nint handle = SDL_OpenGamepad(instance);
            return handle == 0 ? null : new SdlGamepad(handle);
        }
    }

    /// <summary>Call once polling has ended. Later calls find no controllers.</summary>
    public static void Stop()
    {
        lock (Gate)
        {
            _attempted = true;
            if (!_started) return;
            _started = false;
            SDL_QuitSubSystem(GamepadSubsystem);
        }
    }

    private static bool Start()
    {
        if (_attempted) return _started;
        _attempted = true;
        try
        {
            foreach (var (name, value) in Hints) SDL_SetHint(name, value);
            _started = SDL_InitSubSystem(GamepadSubsystem);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
        return _started;
    }

    private static string Text(nint value) => Marshal.PtrToStringUTF8(value) ?? "";

    /// <summary>One open controller. Close it before opening its replacement.</summary>
    internal sealed class SdlGamepad(nint handle) : IDisposable
    {
        private static readonly (int Button, ushort Mask)[] Buttons =
        [
            (0, 0x1000), (1, 0x2000), (2, 0x4000), (3, 0x8000), // Bottom, right, left, top face buttons as A, B, X, Y
            (4, 0x0020), (5, 0x0400), (6, 0x0010), (7, 0x0040), (8, 0x0080), // View, Guide, Menu, stick clicks
            (9, 0x0100), (10, 0x0200), (11, 0x0001), (12, 0x0002), (13, 0x0004), (14, 0x0008) // Bumpers, D-pad
        ];
        private static readonly (int Button, PaddleButtons Paddle)[] Paddles =
            [(16, PaddleButtons.SmallRight), (17, PaddleButtons.SmallLeft), (18, PaddleButtons.LargeRight), (19, PaddleButtons.LargeLeft)];
        private nint _handle = handle;

        public bool HasPaddles
        {
            get { lock (Gate) return Usable && Paddles.Any(paddle => SDL_GamepadHasButton(_handle, paddle.Button)); }
        }

        private bool Usable => _started && _handle != 0;

        public bool TryRead(out ControllerState state, out PaddleButtons paddles)
        {
            state = default;
            paddles = PaddleButtons.None;
            lock (Gate)
            {
                if (!Usable) return false;
                SDL_UpdateGamepads();
                if (!SDL_GamepadConnected(_handle)) return false;
                ushort buttons = 0;
                foreach (var (button, mask) in Buttons)
                    if (SDL_GetGamepadButton(_handle, button)) buttons |= mask;
                foreach (var (button, paddle) in Paddles)
                    if (SDL_GetGamepadButton(_handle, button)) paddles |= paddle;
                state = new(buttons, Trigger(SDL_GetGamepadAxis(_handle, 4)), Trigger(SDL_GetGamepadAxis(_handle, 5)),
                    SDL_GetGamepadAxis(_handle, 0), Up(SDL_GetGamepadAxis(_handle, 1)),
                    SDL_GetGamepadAxis(_handle, 2), Up(SDL_GetGamepadAxis(_handle, 3)));
                return true;
            }
        }

        public void Rumble(double strength)
        {
            lock (Gate)
                if (Usable) SDL_RumbleGamepad(_handle, (ushort)(Math.Clamp(strength, 0, 1) * 65535), (ushort)(Math.Clamp(strength, 0, 1) * 32767), 5000);
        }

        public void Dispose()
        {
            lock (Gate)
            {
                // Stopping SDL already closed every pad.
                if (Usable) SDL_CloseGamepad(_handle);
                _handle = 0;
            }
        }

        // SDL sticks are positive downward. Studio's are positive upward.
        internal static short Up(short value) => (short)Math.Min(short.MaxValue, -value);
        internal static byte Trigger(short value) => (byte)(Math.Max((int)value, 0) * 255 / short.MaxValue);
    }

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_SetHint([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_InitSubSystem(uint flags);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_QuitSubSystem(uint flags);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_free(nint memory);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_UpdateGamepads();
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern nint SDL_GetGamepads(out int count);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern nint SDL_GetGamepadNameForID(uint id);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern nint SDL_GetGamepadPathForID(uint id);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern ushort SDL_GetGamepadVendorForID(uint id);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern ushort SDL_GetGamepadProductForID(uint id);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern nint SDL_OpenGamepad(uint id);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_CloseGamepad(nint gamepad);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GamepadConnected(nint gamepad);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GamepadHasButton(nint gamepad, int button);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GetGamepadButton(nint gamepad, int button);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)] private static extern short SDL_GetGamepadAxis(nint gamepad, int axis);
    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_RumbleGamepad(nint gamepad, ushort low, ushort high, uint durationMs);
}
