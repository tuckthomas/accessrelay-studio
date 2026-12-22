# Switch access and Narrator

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
