using AccessRelayStudio.Core;

namespace AccessRelayStudio.Input;

/// <summary>Chooses one paddle source so a press never starts two scripts.</summary>
/// <remarks>A saved Xbox Accessories profile can type a keypad key while the controller also
/// reports the paddle itself, and the two may name different paddles. The keypad owns input once
/// it is used. A complete direct press without a keypad key hands ownership back.</remarks>
internal sealed class PaddleSourceSelector
{
    private PaddleButtons _direct, _held;
    private bool _keypadOwns, _keypadDuringPress;

    public (PaddleButtons Held, PaddleButtons Pressed) Sample(
        PaddleButtons direct, PaddleButtons keypadHeld, PaddleButtons keypadPressed)
    {
        bool keypad = (keypadHeld | keypadPressed) != PaddleButtons.None;
        if (_direct == PaddleButtons.None)
            _keypadDuringPress = false;
        _keypadDuringPress |= keypad;

        var pressed = direct & ~_direct;
        if (keypad && !_keypadOwns)
        {
            _keypadOwns = true;
            pressed = keypadPressed & ~_held;
        }
        else if (_keypadOwns)
        {
            pressed = keypadPressed;
            if (direct == PaddleButtons.None && _direct != PaddleButtons.None && !_keypadDuringPress)
                _keypadOwns = false;
        }

        _direct = direct;
        _held = _keypadOwns ? keypadHeld : direct;
        return (_held, pressed);
    }

    public void Reset()
    {
        _direct = _held = PaddleButtons.None;
        _keypadOwns = _keypadDuringPress = false;
    }
}
