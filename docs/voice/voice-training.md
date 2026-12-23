# Train a voice

Training makes a model of one voice from its recordings. Live speech is then changed with that model instead of a short reference clip.

1. [Build a voice from recordings](recorded-voices.md) with **Keep extra speech for training** on. Training needs at least one minute of clean speech. Ten minutes or more usually sounds closer.
2. Under **Your voices**, open the voice's menu and choose **Train this voice**.
3. The first time, choose **Get RVC training in Marketplace** and install it. It downloads about 3.6 GB and takes about 6.8 GB of disk space. Then choose **Start training**.
4. When the voice shows **Trained**, choose **Use this voice**. Studio picks the trained model, and you can switch back to another model under **Reference model**.

Training runs in the background and can be stopped. It cannot run while voice processing is on, and AI voices cannot start until it finishes. Closing Studio stops it. The voice only changes once training has finished.

Use your own voice or a voice you have permission to use. Recordings and trained models stay on this PC.

## Requirements

- An NVIDIA graphics card with at least 6 GB of memory. RTX 50 cards are not supported yet, because the pinned PyTorch build has no code for them.
- In a test on an RTX 2070, 11 minutes of speech took about 9 minutes for the standard 20 rounds and used about 4.4 GB of graphics memory. **Train for longer** runs 60 rounds.

## How it works

Studio uses [RVC](https://github.com/RVC-Project/Retrieval-based-Voice-Conversion-WebUI) (v2, 48 kHz, with pitch). `VoiceTraining/studio_voice.py` ships with Studio and calls RVC's own model code. It differs from RVC's scripts in these ways:

- It keeps all of the speech. RVC's splitter dropped the end of each section.
- The lookup of similar sounds compares every sound on the graphics card, without a separate index library.
- The output follows the loudness of your speech.
- Your pitch is moved to the trained voice's usual pitch automatically.

| Location | Content |
| --- | --- |
| `%LOCALAPPDATA%\AccessRelayStudio\VoiceTraining` | Private Python, PyTorch, RVC and its base models. Removing RVC voice training in Marketplace deletes it. Trained voices are kept. Nothing is added to PATH or the registry. |
| The voice's folder, `voice-model.pth` | The trained model, in RVC's format. |
| The voice's folder, `voice-sounds.npy` | The sounds of the recordings, used for the lookup. |

Every download is pinned by SHA-256: the tools and models in `Audio/VoiceTraining.cs`, and the packages in `tools/desktop/VoiceTraining/requirements-windows.txt`.

## Checks

```powershell
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --voice-dataset
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --voice-training <new folder> tools/desktop/VoiceTraining
```

The second one downloads the real tools and trains one round on the processor. GitHub runs it when the training code changes. Add two 48 kHz mono WAV files, a long recording of one person and some speech to convert, to do a full training run on this PC's graphics card. The result is `converted.wav` in the new folder.
