# Speaker detection

Studio uses the following unmodified sherpa-onnx exports locally. The license files ship under `SpeakerHost/Notices`.

- [pyannote segmentation 3.0](https://huggingface.co/pyannote/segmentation-3.0) detects speaker turns and overlap. [Pinned ONNX export](https://huggingface.co/csukuangfj/sherpa-onnx-pyannote-segmentation-3-0/tree/9403a6902bb58e3d5ae8c7e77c3422de279db2e0). MIT, pyannote-segmentation.LICENSE.txt.
- [3D-Speaker CAM++ (VoxCeleb)](https://modelscope.cn/models/iic/speech_campplus_sv_en_voxceleb_16k) groups speech from the same person. [ONNX export](https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx). Apache License 2.0, 3D-Speaker.LICENSE.txt.

| File | SHA-256 |
| --- | --- |
| segmentation.onnx | 220ad67ca923bef2fa91f2390c786097bf305bceb5e261d4af67b38e938e1079 |
| embedding.onnx | 98daf9bcf1c8abf3db374fec4c27a5eda7c58705bb3f180d057b085a72a88bb5 |

## Live captions

The default CAM++ extractor uses the local files above. Marketplace > Voice models also offers the following unmodified [sherpa-onnx exports](https://github.com/k2-fsa/sherpa-onnx/releases/tag/speaker-recongition-models). Studio checks the size and SHA-256 during installation and the hash again when starting recognition.

| Model | Original publisher | License | Export SHA-256 |
| --- | --- | --- | --- |
| NeMo TitaNet Large | [NVIDIA](https://huggingface.co/nvidia/speakerverification_en_titanet_large) | [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) | d51abcf31717ef28162f26acb9d44dd4127c3d44c9b8624f699f3425daca8e77 |
| CAM++ Chinese and English | [3D-Speaker](https://modelscope.cn/models/iic/speech_campplus_sv_zh_en_16k-common_advanced) | Apache-2.0 | aa3cfc16963a10586a9393f5035d6d6b57e98d358b347f80c2a30bf4f00ceba2 |

Custom files must be self-contained sherpa-onnx speaker embedding exports. Supply the publisher's SHA-256 and license. Studio tests the extractor in a separate process before adding it to the local model list. Voiceprints from different models are incompatible, even if their vector lengths match.

### Resident host protocols

Both hosts write `READY\n` after loading. Each request starts with a little-endian signed 32-bit count of mono 16 kHz samples, up to 192,000. Closing standard input stops the worker. Studio unloads it after five idle minutes and discards the pipe on cancellation or failure. Raw audio and results travel over redirected pipes only.

- `AccessRelay.VoiceHost.exe --studio-transcribe-v1` takes signed 16-bit PCM after the count. It returns a 32-bit byte count followed by UTF-8 text. Each request contains a complete partial or final segment. Studio associates IDs and capture times with requests and leaves confidence unset when the native model only returns text.
- `AccessRelay.SpeakerHost.exe --studio-speaker-embed-v1` takes one byte requesting optional turn detection, then signed 16-bit PCM. It returns a 32-bit dimension, that many normalized float32 values, a 32-bit turn count, and triples of 32-bit start milliseconds, end milliseconds and speaker index relative to the request. Embeddings require at least 600 ms of audio. The app additionally checks voiced duration and signal quality.

### Isolated verification

Place the two freshly built hosts, `SpeakerHost/` runtime dependencies, `Assets/SpeakerDetection/`, and a copy of a single installed ASR model with its `NeuralVoice/Engine/` beside WindowsVerification. Run `WindowsVerification.exe --caption-models-check` for CPU or `--caption-models-vulkan` for an explicit graphics backend comparison. The verifier generates synthetic speech directly into a memory stream and reports inference time separately from live gameplay latency. Missing host/model probes are marked SKIP. Repeat with each installed ASR family.
