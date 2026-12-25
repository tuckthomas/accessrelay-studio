# Speaker detection

Studio uses the following unmodified sherpa-onnx exports locally. The license files ship under `SpeakerHost/Notices`.

- [pyannote segmentation 3.0](https://huggingface.co/pyannote/segmentation-3.0) detects speaker turns and overlap. [Pinned ONNX export](https://huggingface.co/csukuangfj/sherpa-onnx-pyannote-segmentation-3-0/tree/9403a6902bb58e3d5ae8c7e77c3422de279db2e0). MIT, pyannote-segmentation.LICENSE.txt.
- [3D-Speaker CAM++ (VoxCeleb)](https://modelscope.cn/models/iic/speech_campplus_sv_en_voxceleb_16k) groups speech from the same person. [ONNX export](https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx). Apache License 2.0, 3D-Speaker.LICENSE.txt.

| File | SHA-256 |
| --- | --- |
| segmentation.onnx | 220ad67ca923bef2fa91f2390c786097bf305bceb5e261d4af67b38e938e1079 |
| embedding.onnx | 98daf9bcf1c8abf3db374fec4c27a5eda7c58705bb3f180d057b085a72a88bb5 |
