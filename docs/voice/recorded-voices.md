# Build a voice from recordings

Go to **Voice → Your voices → Build from recordings**.

1. **Add recordings.** Browse, drop files or use a YouTube link with the YouTube audio add-on. Add up to 50 recordings and 60 minutes in total. **Isolate dialogue** starts checked. You can uncheck it for individual recordings before finding speakers.
2. **Find speakers.** Studio isolates dialogue locally in the checked recordings, then uses that audio for speaker detection, playback, the saved voice and any training clips. Long recordings can take some time. Multiple speakers require the separate 36 MB speaker detection models. Studio then tells voices apart across all the recordings, so the same person keeps one entry. If only one person talks, turn on **Only one person talks in these recordings**. That needs no download.
3. **Pick a person.** Play each speaker to check. Choose two entries if one person was heard as two.
4. **Save.** Studio splices the clearest speech into a reference of up to 30 seconds. Open **Choose the pieces yourself** to leave pieces out.

Studio drops speech where people overlap, pieces shorter than a second, clipped or very quiet audio, and speech that is not clearly above the background. The clearest piece opens the reference because some models only listen to the start.

**Keep extra speech for training** also saves up to 30 minutes as `training.wav` (48 kHz mono) in the voice's folder. You can then [train the voice](voice-training.md). Ten minutes is the amount shown as the goal.

Everything runs on this PC on the CPU. Use your own voice or a voice you have permission to use.

## How it works

`SpeakerHost/AccessRelay.SpeakerHost.exe` ships with Studio. It receives 16 kHz mono audio over a private pipe, returns who spoke when, and exits. It is a separate process because Studio's capture uses a different ONNX Runtime. In a Linux check on four CPU threads, 11 minutes of audio took 75 seconds and about 335 MB of memory.

The models are stored in `%LOCALAPPDATA%\AccessRelayStudio\SpeakerDetection`. Delete that folder to remove them.

| File | Source | License | SHA-256 |
| --- | --- | --- | --- |
| `segmentation.onnx` | [pyannote segmentation 3.0, sherpa-onnx conversion](https://huggingface.co/csukuangfj/sherpa-onnx-pyannote-segmentation-3-0/tree/9403a6902bb58e3d5ae8c7e77c3422de279db2e0) | MIT | `220ad67ca923bef2fa91f2390c786097bf305bceb5e261d4af67b38e938e1079` |
| `embedding.onnx` | [3D-Speaker CAM++ (VoxCeleb)](https://github.com/k2-fsa/sherpa-onnx/releases/tag/speaker-recongition-models) | Apache 2.0 | `98daf9bcf1c8abf3db374fec4c27a5eda7c58705bb3f180d057b085a72a88bb5` |

## Checks

```powershell
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --voice-dataset
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --voice-dataset-worker <SpeakerHost.exe> <model folder> <new voice folder> <recordings...>
```
