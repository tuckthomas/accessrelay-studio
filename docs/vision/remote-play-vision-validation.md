# Vision validation

Run these checks from the Studio root. They work without a Marketplace checkout or an installed game. Use a Windows machine with the desktop build prerequisites for the Windows checks.

## Reproducible checks

~~~powershell
python -m unittest discover -s tools/architecture -p test_game_ownership.py -v
python tools/architecture/check_game_ownership.py
dotnet run --project src/AccessRelayStudio/Verification -c Release -- --vision-only
dotnet run --project tools/vision/Verification -c Release
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --no-capture
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --direct-stream
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --signal-context
~~~

Run the [published build checks](../extensions/installed-game-plugins.md) after packaging. Review the local model and its validation evidence before enabling output. Record the exact capture source, selected profile, camera, model hash and execution provider.

## End-to-end checks

- With no package installed, start and stop a preview. Confirm that recording, inference and output remain inactive until explicitly enabled.
- With a compatible package, check saved-profile selection and replay, camera changes, interrupted capture and recovery. Keep the original recording and any pinned package versions.
- Verify cancellation on lost input or stale frames. Confirm that a cancelled or superseded attempt cannot change a later correction.
- Use [diagnostic recordings](vision-diagnostic-recordings.md) to distinguish capture delays, inference time and controller dispatch. Verify physical delivery on the target hardware.

[Marketplace](https://github.com/tuckthomas/accessrelay-marketplace) maintains the implementation-specific fixtures and historical validation reports. Synthetic checks cannot establish in-game detection accuracy, gameplay latency or physical controller delivery.
