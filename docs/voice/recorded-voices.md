# Build a voice from recordings

Open **Audio & Captions**, then **Your Voices**. Use **Create reference voice** to trim a short sample or **Build from recordings** to let Studio choose the clearest parts and optionally keep extra speech for training.

1. Browse for audio or video, drop files, or paste a YouTube link with the YouTube audio add-on installed. Use up to 50 recordings and 60 minutes in total.
2. **Isolate dialogue** starts checked. Studio reduces music and background sound, then automatically finds who speaks when. Uncheck it to run speaker detection on the original audio. Changing a recording's checkbox runs detection again.
3. Use the play button beside a speaker to hear only their clean speech in order. Select a speaker to keep their speech. Selecting someone else replaces your choice. If only one usable speaker is found, Studio selects them automatically.
4. Review the result. Studio discards detected overlaps, pieces shorter than a second, clipped or very quiet audio, and speech that is hard to distinguish from background noise. Speaker detection can make mistakes. Use **Choose the pieces yourself** to listen to individual pieces and uncheck any that do not belong.
5. For a reference, choose **Trim selected speech** and save 1 to 30 seconds. For **Build from recordings**, enter a voice name and choose **Save voice**. Studio puts the clearest speech first and saves up to 30 seconds. Both paths leave the originals unchanged.

**Keep extra speech for training** also saves up to 30 minutes as `training.wav` (48 kHz mono) in the voice's folder. You can then [train the voice](voice-training.md). Ten minutes is the amount shown as the goal.

Everything runs on this PC on the CPU. Use your own voice or a voice you have permission to use.

## How it works

`SpeakerHost/AccessRelay.SpeakerHost.exe` ships with Studio. It receives 16 kHz mono audio over a private pipe, returns who spoke when, and exits. It is a separate process because Studio's capture uses a different ONNX Runtime. In a Linux check on four CPU threads, 11 minutes of audio took 75 seconds and about 335 MB of memory.

Studio ships both models in **Assets/SpeakerDetection** and their licenses in **SpeakerHost/Notices**. No separate download is needed. See the [model sources and licenses](../../src/AccessRelayStudio/Audio/SpeakerDetection/README.md).

| File | Source | License | SHA-256 |
| --- | --- | --- | --- |
| `segmentation.onnx` | [pyannote segmentation 3.0, sherpa-onnx conversion](https://huggingface.co/csukuangfj/sherpa-onnx-pyannote-segmentation-3-0/tree/9403a6902bb58e3d5ae8c7e77c3422de279db2e0) | MIT | `220ad67ca923bef2fa91f2390c786097bf305bceb5e261d4af67b38e938e1079` |
| `embedding.onnx` | [3D-Speaker CAM++ (VoxCeleb)](https://github.com/k2-fsa/sherpa-onnx/releases/tag/speaker-recongition-models) | Apache 2.0 | `98daf9bcf1c8abf3db374fec4c27a5eda7c58705bb3f180d057b085a72a88bb5` |

## Checks

```powershell
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --voice-dataset
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --voice-dataset-worker <SpeakerHost.exe> <model folder> <new voice folder> <recordings...>
```
