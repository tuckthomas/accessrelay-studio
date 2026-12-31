# Switch access and Narrator

## Play with keyboard switches

In **Controls > Accessibility > Alternative inputs**, connect a switch interface, pedal or sip-and-puff device configured as a Windows keyboard. A gamepad is optional. If the device presents as a gamepad, use the controller selector or Co-pilot controllers instead.

1. Choose **Detect switch** and press the switch within ten seconds while Studio has focus. Supported keys are Space, Enter, number pad Enter, arrows and F13 through F24. Windows also passes these keys to the active app, so prefer an unused key.
2. Choose the controller action. Repeat detection for additional keys on the same device. Remove all assignments to change devices.
3. Select **Enable gameplay switches** and **Save switch assignments**. Release the controls, choose **Start controller** if needed, and focus the game or Remote Play window. Switch presses in the Studio editor stay out of gameplay.
4. To hold a button between presses, select that action under **Sticky buttons**. Press F9 to stop output.

A switch shares its button with the physical controllers. Opposite D-pad directions cancel. Triggers reach full pressure. Merged presses can activate mappings and appear in recordings. Editing active assignments pauses scripts and disables vision assistance. A device disconnect clears its input. Release held switches before pressing again after a stop or reconnect.

Studio saves the assignments and a hash of the keyboard device path locally across profiles. Enable switches each launch. If Windows assigns a different device path, remove the old assignments and detect the device again. Detection ignores letters, digits and recovery shortcuts. For editor scanning, use the separate navigation settings below.

## Choose a switch

Open **Settings** and select **Switch navigation**. Choose **Keyboard switches** for a device that emits keystrokes, or **Primary physical controller** for a controller button, trigger or paddle. Studio can use Space, Enter, number pad Enter, Tab and F13 through F24. Keep the key your device emits separate from shortcuts you need while scanning.

- **One switch** moves focus automatically. Choose a select control and set the scan interval between 300 and 5,000 ms. Selecting a control or moving focus starts a full interval.
- **Two switches** use distinct step and select controls. The keyboard defaults are Enter to step and Space to select.
- **Switch debounce** ignores repeated presses within the selected time. Release the switch between presses.

Choose **Start scanning**. F8 starts or stops scanning with the saved settings. Escape or **Stop scanning** ends it. Scanning stops if Studio loses focus. With a controller, Studio pauses gameplay output during navigation. Release held controls before returning to gameplay.

Select a slider or choice to move to its adjustment controls. The current value is available to the screen reader there. Select **Finish editing** to return. An open action menu includes **Close menu** while scanning. Text entry still needs an input method such as an on-screen keyboard.

## Screen reader navigation

[Studio narration](../voice/narration.md) can read focus changes and common status updates through your default playback device. Enable it in **Settings**. It automatically yields to Windows Narrator. **F9** also pauses Studio narration until you resume it or restart Studio.

The **Studio pages** navigation landmark contains the page buttons. The active button identifies the current page. The main landmark uses that page's name. Dialogs and menus keep the scan inside the open controls. A change to focus from another input method moves the scan target with it.

In the separate Remote Play window, F10 opens streaming controls, F11 toggles full screen, and F9 stops output. Escape backs out of an open panel before leaving full screen. Volume, controller connection, feedback preparation and temporary messages use Windows accessibility announcements. The editor's switch scanner does not scan a separate native window.

## Hardware acceptance

Real-device acceptance is separate from code and browser coverage. Record the Studio build, Windows build, Narrator mode, display scale and the type of switch or controller. Leave account, device serial and profile identifiers out of reports.

| Action | Expected result |
| --- | --- |
| Enter Studio and change pages with Narrator | It can identify the page and its controls. A page change is announced without reading background updates repeatedly. |
| Open a dialog and an action menu with a switch | Focus remains in the active surface. Dismissal returns to the trigger. No action fires on an old target. |
| Hold, release and press a keyboard switch or adaptive controller | One press produces one action. Automatic mode needs only a select switch. |
| Adjust a choice or slider, then finish | The value is available after each change and focus returns to the field. |
| Disconnect the primary switch controller while a second controller is connected | Scanning stops. A held control cannot select a new target on reconnect. |
| Use contrast themes, reduced motion and 200% scale | Focus and toggle state remain visible. Scrolling reaches the last controls and the scanner leaves room for its target. |
| Open streaming controls and change the volume | The action and updated level are available without reaching a hover-only control. |
| Retry a failed editor start | Recovery actions are accessible and the unavailable editor is excluded from navigation. |
