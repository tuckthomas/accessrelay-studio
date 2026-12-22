# Recorded controller training

Studio provides shared recording, assignment and retiming controls to installed packages. Marketplace owns the list of actions, labels, instructions, feedback options and adjustment values. See [Marketplace](../extensions/marketplace.md) for installation and the [plugin SDK](../extensions/installed-game-plugins.md) for calibration services.

A trainer declares up to eight named actions. Choose a controller profile linked to the exact package version and manifest. For each action, capture a physical baseline and enter feedback. Conversion generates a standalone Lua recording. Assign a free controller input to replay it. Adjusting durations or applying feedback leaves the Run scripts setting unchanged.

The shared editor supports one face-button press and release or a right-stick hold followed by release or a recorded stroke. It replays the selected input only. Other controls stay live. Only a measured stroke has an editable stroke duration. The editor retains the original frames, protects custom Lua edits, bounds corrections and prevents duplicate input assignments. Retiming preserves the order and minimum duration of the recorded samples.

The manifest and saved training format retain the keys `shots`, `shotId` and `shotInput` for compatibility. Studio treats IDs as opaque. It assigns no game-specific meaning to those names. The package supplies each action’s instructions and correction table. Existing profiles and saved Lua can be loaded without an installed game.

Run the shared editor and recording checks from the Studio root.

```powershell
pnpm --dir src/AccessRelayStudio/DesktopUi test src/ControllerTrainer.test.tsx
dotnet run --project src/AccessRelayStudio/Verification -c Release -- --controller-trainer
```
