using AccessRelayStudio.Core;
using AccessRelayStudio.Input;

namespace AccessRelayStudio.RemotePlay;

internal enum PlayerCommand { Open, ToggleGuide, Previous, Next, Select, Back }

// The stream can retain its output while the physical controller is unplugged.
internal readonly record struct XboxPlayerControllerState(bool Streaming, bool Detected, bool Attached)
{
    internal bool ShowPrompt => Streaming && (!Detected || !Attached);
    internal bool CanConnect => Streaming && Detected && !Attached;
}

/// <summary>Shares the runtime's physical sample. Only the player dispatcher
/// touches XAML. The polling thread owns edge detection and the release gate.</summary>
internal sealed class XboxOverlayNavigation(Action<PlayerCommand> post)
{
    private const ushort Chord = (ushort)(ControlId.View | ControlId.Menu);
    private const ushort GuideButton = 0x0400;
    private const int ChordMs = 90;
    private int _mode; // 0 inactive, 1 grip, 2 overlay
    private ushort _pending, _previous;
    private long _began, _repeatAt;
    private bool _passed, _captured, _previousGuide;
    private int _direction;

    internal event Action<int>? ViewChanged;
    internal int View => Volatile.Read(ref _mode);
    internal void Forward(PlayerCommand command) => post(command);
    internal void SetView(bool focused, bool expanded)
    {
        int mode = !focused ? 0 : expanded ? 2 : 1;
        if (Interlocked.Exchange(ref _mode, mode) != mode) ViewChanged?.Invoke(mode);
    }

    internal bool Sample(ref ControllerSample input, long now)
    {
        int mode = Volatile.Read(ref _mode);
        var state = input.NavigationConnected ? input.NavigationState : default;
        ushort keys = state.Buttons;
        bool guideDown = input.NavigationConnected && (keys & GuideButton) != 0;
        bool guideRising = guideDown && !_previousGuide;
        _previousGuide = guideDown;

        if (guideRising && mode != 0)
        {
            if (mode == 1 && Interlocked.CompareExchange(ref _mode, 2, 1) == 1)
            {
                _pending = 0; _passed = false;
                _captured = true; _previous = keys; _repeatAt = now + 420;
                post(PlayerCommand.ToggleGuide);
                return true;
            }
            if (mode == 2)
            {
                _pending = 0; _passed = false;
                _captured = true; _previous = keys; _repeatAt = now + 420;
                post(PlayerCommand.ToggleGuide);
                return true;
            }
        }

        ushort pair = (ushort)(keys & Chord);
        if (mode == 1 && input.NavigationConnected && !_captured)
        {
            // Hold only the two candidate buttons briefly. Replay a single tap
            // even if the user released it before the chord window elapsed.
            if (!_passed && pair == Chord && (_pending == 0 || now - _began <= ChordMs)
                && Interlocked.CompareExchange(ref _mode, 2, 1) == 1)
            {
                mode = 2;
                post(PlayerCommand.Open);
            }
            else
            {
                if (!_passed && _pending == 0 && pair != 0) { _began = now; _pending = pair; }
                if (_pending != 0)
                {
                    bool flush = pair != _pending || now - _began >= ChordMs;
                    input = input with { State = input.State with
                    {
                        Buttons = (ushort)((input.State.Buttons & ~pair) | (flush ? _pending | pair : 0))
                    } };
                    if (flush) { _pending = 0; _passed = true; }
                }
                if (pair == 0) _passed = false;
                return false;
            }
        }
        _pending = 0; _passed = false;
        if (mode != 2)
        {
            // Never forward the A or B that dismissed the menu to the game.
            if (!_captured) return false;
            if (!input.IsConnected || (ControlMap.PressedMask(input.State, input.HeldPaddles | input.PressedPaddles) == 0
                && Math.Abs((int)input.State.LeftX) < 12000 && Math.Abs((int)input.State.LeftY) < 12000))
                _captured = false;
            return true;
        }

        int direction = Direction(state);
        ushort rising = (ushort)(keys & ~_previous);
        if (_captured)
        {
            if ((rising & (ushort)ControlId.B) != 0) post(PlayerCommand.Back);
            else if ((rising & (ushort)ControlId.A) != 0) post(PlayerCommand.Select);
            else if (direction != 0 && (direction != _direction || now >= _repeatAt))
            {
                post(direction > 0 ? PlayerCommand.Next : PlayerCommand.Previous);
                _repeatAt = now + (direction != _direction ? 420 : 150);
            }
        }
        else _repeatAt = now + 420;
        _captured = true; _direction = direction; _previous = keys;
        return true;
    }

    private static int Direction(ControllerState state)
    {
        if ((state.Buttons & (ushort)(ControlId.DPadLeft | ControlId.DPadUp)) != 0) return -1;
        if ((state.Buttons & (ushort)(ControlId.DPadRight | ControlId.DPadDown)) != 0) return 1;
        int axis = Math.Abs((int)state.LeftX) >= Math.Abs((int)state.LeftY) ? state.LeftX : -state.LeftY;
        return axis > 18000 ? 1 : axis < -18000 ? -1 : 0;
    }
}
