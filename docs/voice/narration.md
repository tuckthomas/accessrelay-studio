# Studio narration for Windows

Go to **Settings → Studio narration** and choose **On demand**. Pick a voice and select **Preview voice**. Speech goes to the default Windows playback device. The installed Windows default voice works without a download. Windows voices also offer a speed control.

| Mode | What runs |
| --- | --- |
| Off (default) | No narration session, model, worker, audio device or focus listener in the web interface. |
| On demand | Opens the selected voice for a spoken message. After 30 seconds of inactivity Studio releases the voice, worker and cached audio. |
| Keep ready | Preloads one voice. Playback starts only when there is a message. Useful when the first message would otherwise arrive too late. |

Choose **Pages and controls**, **Status updates**, or both. Stop All (F9) or **Pause narration** silences speech and releases the voice. Use **Resume narration** to start again. Pause lasts for the current Studio session. Select **Off** to keep it disabled across restarts.

## Optional English voices

Close this copy of Studio before adding or removing packs. Extract the ZIP files into the folder containing `AccessRelayStudio.exe`. Each ZIP starts with `Narration`. If prompted, merge the two Narration folders.

1. **Narration-English-x64.zip** adds Jasper and Luna. Check for `Narration\AccessRelay.NarrationHost.exe` and `Narration\English`.
2. **Narration-SavedVoices-x64.zip** is an optional addition to the English pack. It adds `Narration\Profiles`. There are no recordings in either ZIP.
3. Reopen Studio. Under **Audio & Captions → Your Voices**, choose **Create reference voice** to save a clean recording if needed. You can browse for a file or drop one into the window. Use your own voice or a voice you have permission to use. Pick the saved voice in **Studio narration**. A saved effects preset has no reference recording and cannot be selected here.

The English models run locally on the CPU, one at a time. They require no cloud account, microphone, virtual device, live voice conversion, recognition service or translation session. No Studio narration voice is installed into Windows. To remove saved-voice support, remove only the pack's `Narration\Profiles` directory while Studio is closed. Removing the optional `Narration` directory removes both packs without deleting your voice library. Choose a Windows voice if an optional voice becomes unavailable.

**Which voice should I use?** Try Jasper or Luna for natural English speech. A Windows voice usually responds fastest during rapid switch scanning. Keep ready avoids model startup but each new phrase still takes time. Short or unusual labels can be mispronounced, especially with a reference voice. Preview on your hardware. For commands using an open microphone, headphones help keep playback out of the microphone.

## What is spoken

Studio reads focused control labels and selected states, page names, and common controller, voice and Remote Play events. Moving focus replaces older messages. Losing focus interrupts speech. Input field contents, passwords and raw error details are excluded. A control label can contain a device, setup or profile name. Use headphones when others should not hear labels.

Windows Narrator and other screen readers keep their existing accessibility information. While Windows Narrator is running in this Windows session, Studio skips automatic speech to avoid duplicates. An explicit preview is still available. With a different screen reader, leave Studio narration off if speech overlaps. Studio narration covers the app, not other applications, game dialogue or the Windows desktop.

Preferences live in `narration.json` in Studio's local Preferences folder. They store the voice ID, mode, volume, speed and cue options. A saved profile supplies up to its first ten seconds of mono audio through a private pipe. The worker holds one voice. Studio may retain up to 12 completed short focus phrases in memory for replay. Closing or releasing the voice clears that cache. There is no narration recording or transcript history.

## Building and testing from source

Use PowerShell 7.5 or later on Windows x64 with the .NET 10 SDK. Choose a new output path. Omit `-IncludeSavedVoices` for just the smaller English pack. Omit `-Download` to require already cached model, runtime and license files. Normal .NET restore still applies.

```powershell
.\scripts\Publish-NarrationPack.ps1 -Cache D:\StudioCache -OutputDirectory D:\VoicePacks -Download -IncludeSavedVoices
Expand-Archive D:\VoicePacks\Narration-English-x64.zip D:\VoiceTest
Expand-Archive D:\VoicePacks\Narration-SavedVoices-x64.zip D:\VoiceTest
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --narration-only
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --narration-pack D:\VoiceTest\Narration D:\VoiceTest\NewSamples
```

The pack check uses a new sample directory and a synthetic reference. It renders to memory and WAV files, waits for the real 30-second idle timeout and checks the owned worker exits. It does not play audio or access your voice library.

## Sources and notices

- [KittenML Kitten TTS Nano 0.8 FP32](https://huggingface.co/KittenML/kitten-tts-nano-0.8-fp32), Apache 2.0. [sherpa-onnx's conversion](https://k2-fsa.github.io/sherpa/onnx/tts/kitten.html) includes the stock voices. Studio selects Jasper and Luna. See `English/LICENSE`.
- The [sherpa-onnx US English lexicon](https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/lexicon-en-us.txt) includes pronunciations derived from CMUdict. See `Notices/cmudict.LICENSE.txt`. Studio expands numbers and common labels before pronunciation lookup.
- [Kyutai Pocket TTS](https://huggingface.co/kyutai/pocket-tts), converted to ONNX by [KevinAHM](https://huggingface.co/KevinAHM/pocket-tts-onnx) and distributed in the [sherpa-onnx int8 release](https://k2-fsa.github.io/sherpa/onnx/tts/pocket.html). These quantized weights are included unchanged in the saved voices add-on under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). See `Profiles/LICENSE` and `Profiles/README.md`.
- The English pack includes [sherpa-onnx 2.0.4](https://www.nuget.org/packages/org.k2fsa.sherpa.onnx/2.0.4), ONNX Runtime CPU, a trimmed .NET 10 runtime, and Studio's own worker. See the bundled `Notices` folder for licenses and dependency notices.
