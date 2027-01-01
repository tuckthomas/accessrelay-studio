# Voice models and speech cleanup

AccessRelay Studio includes voice effects and background music removal. You can download additional models for reference voices, text to speech and speech to text.

## Remove background music offline

Open **Audio & Captions** → **Your Voices** → **Create reference voice**. Browse for a file, drop an audio or video clip, or enter a YouTube link with the YouTube audio add-on installed.

**Isolate dialogue** starts checked. Studio uses the bundled MRX model on your CPU before it automatically finds speakers. Uncheck it to skip cleanup. Preview each speaker, choose one, then trim their speech. [Both import workflows](recorded-voices.md) leave the originals unchanged. Cleanup and speaker detection work offline. Getting audio from a link still needs internet access.

Studio ships the [model and MIT license](../../src/AccessRelayStudio/Audio/DialogueSeparation/) in `Assets/DialogueSeparation` along with the [ONNX Runtime](https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime.Gpu.Windows/1.31.1) notices. If the model is missing, repair or reinstall Studio.

## Add models in Studio

Open **Marketplace** and set **Category** to **Voice models**, **Text to speech models** or **Speech to text models**. **Audio & Captions** also has a button that opens each one. No compiler, Python or website account is needed. Each optional model downloads from its publisher to this PC.

- **Voice models** lists the models that Studio can run, and other downloads that the Audio & Captions page uses, such as voice training tools. **Text to speech models** lists the ones that say what you type, and **Speech to text models** the ones that write down a clip. Each shows its size, license, date, and how well it suits this PC's graphics memory, memory and disk space.
- **Find more voice models** searches public models on Hugging Face or ModelScope. Studio reads the start of each upload's model files, then says whether it can run them and why not. File names don't count. **See files** lists the ones you can install. Studio runs GGUF files made for audio.cpp in the families it supports, which the page lists. Each result shows a short description from the publisher's own page, and Hugging Face's scan result. A file that the scan marks as unsafe or suspicious gets a warning, and Studio asks before installing it. **Not scanned** means that there is no result, not that the upload is safe. ModelScope doesn't share scan results. AccessRelay hasn't checked community uploads. Your search words go to the website you choose.
- **Sort by** orders the models by date. **Published** is the day the maker's own Hugging Face page was created, which can be a little before the public release. **Uploaded** is the day that this copy's page was created, which can be long after the model came out. ModelScope can sort by the latest update, but not by upload date.
- **Voice clip** appears on models that copy a saved voice. It gives the length that the maker recommends and the most speech the model uses, or says that the maker doesn't recommend a length. For a community upload, Studio reads these from the upload's page and `config.json`, then from those of the original model that it names. **Audio & Captions** shows the lengths for your installed models while you trim a clip, and tells you when a saved voice is too short or too long for the model you choose.
- **Test speed** runs an installed voice model for a moment. Live voice needs each 160 ms of speech to take less than 160 ms.

A stopped download continues where it left off. Studio accepts a file only if its size and SHA-256 match the listing. Studio keeps optional voice models in `NeuralVoice/Models` across updates, repairs and uninstalls. If you unzip Studio into a new folder by hand, copy `NeuralVoice` across. The first voice model also adds the audio.cpp engine to `NeuralVoice/Engine`. `AccessRelay.VoiceHost.exe` runs each model in its own process.

MeanVC2 changes a voice as a stream. MioCodec V2, Tone Color, Seed-VC and Chatterbox change whole clips, so Studio runs them again for each 160 ms on the last second or so of speech and joins the results. That is more work: Seed-VC and Chatterbox need a fast graphics card.

Voice models need a graphics driver with Vulkan. The memory figures are estimates, so use **Test speed** to be sure.

## Text to speech

Install a **Text to speech** model in Marketplace, then open **Audio & Captions** and choose **Text to Speech**. Type a message and press Enter. Studio says it in your headphones, in your Xbox game or party chat, or through the virtual microphone. **Say it again** repeats the last message, and **Save as WAV** keeps it.

Some models speak in their own voice, some copy a voice from **Your voices**, and some do both. Higgs Audio v3, OmniVoice, Qwen3-TTS and VoxCPM 0.5B copy a voice only when Studio also has the words said in its clip. See **Speech to text** below. Use a voice only with its owner's permission.

The first message takes longer, because the model has to load. Studio unloads it after 5 minutes without a message. A message can have up to 1,000 characters. Live voice and typed speech can't use the Xbox chat or the virtual microphone at the same time.

| Model | Voice | Download | Terms |
| --- | --- | --- | --- |
| Phonon (English), Soprano, Supertonic 3 | Its own | 85, 123 and 454 MB | Apache-2.0, Apache-2.0 and OpenRAIL-M with use restrictions |
| Chatterbox Turbo | Its own | 699 MB | MIT |
| MOSS-TTS-Nano | Its own or a saved one | 193 MB | Apache-2.0 |
| PocketTTS (English), Sopro V2 Turbo | A saved one | 128 and 318 MB | CC BY 4.0 and Apache-2.0 |
| XTTS v2 | A saved one | 568 MB | Coqui Public Model License, non-commercial use only |
| VoxCPM 0.5B | Its own, or a saved one with its words | 848 MB | Apache-2.0 |
| OmniVoice | Its own, or a saved one with its words | 1.4 GB | CC BY-NC, non-commercial use only |
| Qwen3-TTS 1.7B | A saved one with its words | 2.7 GB | Apache-2.0 |
| VoxCPM2 | Its own or a saved one | 3 GB | Apache-2.0 |
| Higgs Audio v3 | Its own, or a saved one with its words | 5.1 GB | Boson Higgs TTS 3 License, research and non-commercial use only |
| MOSS-TTS-Local v1.5 | Its own or a saved one | 7.5 GB | Apache-2.0 |

### Voice clip lengths

Studio saves clips of 1 to 30 seconds.

| Model | Recommended | Most it uses |
| --- | --- | --- |
| Seed-VC | [1 to 30 seconds](https://raw.githubusercontent.com/Plachtaa/seed-vc/main/README.md) | 25 seconds |
| Chatterbox | [5 to 20 seconds](https://www.resemble.ai/learn/models/chatterbox) | 10 seconds |
| Sopro V2 Turbo | [5 to 20 seconds](https://huggingface.co/samuel-vitorino/sopro-v2-turbo) | 10 seconds |
| XTTS v2 | [6 seconds](https://huggingface.co/coqui/XTTS-v2) to 30 seconds | 30 seconds |
| PocketTTS | Not stated | [30 seconds](https://kyutai-labs.github.io/pocket-tts/CLI%20Commands/export_voice) |
| OmniVoice | [3 to 10 seconds](https://raw.githubusercontent.com/k2-fsa/OmniVoice/HEAD/README.md) | Not stated |
| VoxCPM2 | [5 to 30 seconds](https://voxcpm.readthedocs.io/en/latest/usage_guide.html) | Not stated |
| Qwen3-TTS | [3 seconds](https://huggingface.co/Qwen/Qwen3-TTS-12Hz-1.7B-Base) or longer | Not stated |
| MeanVC2, MioCodec, Tone Color, MOSS-TTS-Nano, MOSS-TTS-Local, VoxCPM 0.5B, Higgs Audio v3 | Not stated | Not stated |

The most a model uses comes from its settings or from the audio.cpp code that runs it. These values are in `Core/AudioModelCatalog.cs`.

Files and SHA-256 values are fixed in `Core/AudioModelCatalog.cs`. XTTS and Phonon need more than one file, and Studio installs them together. Models that need the separate eSpeak NG library, such as Kokoro, Piper and Kitten, don't run in Studio yet.

## Speech to text

Install a **Speech to text** model in Marketplace, and Studio writes down the words in a clip when you save a voice in **Audio & Captions**, **Your Voices**. This works for a single clip and for a voice built from recordings. For a voice you saved earlier, open its menu and choose **Words in the clip**, then **Write them down for me**. The same place lets you read, fix or type the words. If a text to speech model needs words that are missing, Studio writes them down before the first message.

It runs on the processor for a few seconds, on this PC, and then closes. With several models installed, Studio uses the largest one.

| Model | Languages | Download | Terms |
| --- | --- | --- | --- |
| Moonshine Tiny, Medium | English | 60 and 316 MB | MIT |
| Parakeet v3 | English and 24 other European languages | 916 MB | CC BY 4.0 |
| Qwen3-ASR 0.6B | Many, including Chinese, Japanese and Korean | 1.2 GB | Apache-2.0 |

## Setup command

Use PowerShell 7 to add MeanVC2 or MioCodec V2 to a Windows x64 build you published yourself. Close Studio first. Replace `./artifacts/Run` with the folder containing `AccessRelayStudio.exe` if needed. The script verifies each download against its pinned SHA-256.

For **MeanVC2** and **MioCodec V2**, run the setup command in an **x64 MSVC developer shell** with Visual Studio 2022 Build Tools or later and the Desktop development with C++ workload. Install Microsoft's x64 Visual C++ Redistributable version 14.44 or later on the machine that runs the app. The setup command builds each host from the C++ in this repository and places the verified `audiocpp.dll` next to it. [Visual Studio Build Tools](https://learn.microsoft.com/en-us/cpp/build/building-on-the-command-line) · [Microsoft x64 Visual C++ Redistributable](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist)

```powershell
./scripts/Install-VoiceModels.ps1 -PublishDirectory ./artifacts/Run -Model MeanVC2
```

MeanVC2 tries Vulkan and can fall back to CPU. MioCodec V2 requires a Vulkan-capable GPU with a Vulkan driver. Building its GGUF also needs Python with PyTorch and safetensors. The following environment uses the versions verified for the checkpoint conversion. [PyTorch installation](https://pytorch.org/get-started/locally/)

```powershell
$voiceTools = Join-Path $env:LOCALAPPDATA 'AccessRelayStudio/VoiceTools'
python -m venv $voiceTools
$voicePython = Join-Path $voiceTools 'Scripts/python.exe'
& $voicePython -m pip install --index-url https://download.pytorch.org/whl/cpu torch==2.13.0
& $voicePython -m pip install safetensors==0.8.0
./scripts/Install-VoiceModels.ps1 -PublishDirectory ./artifacts/Run -Model MioCodec -Python $voicePython
```

You can select multiple models with `-Model MeanVC2,MioCodec`. Verified downloads are reused from `%LOCALAPPDATA%\AccessRelayStudio\AssetCache\voice` or a directory passed with `-CacheDirectory`. If the command finds a file with the wrong hash, replace that cache entry with the pinned upstream file. Start Studio after setup to refresh the model choices.

## Files and licenses

| Model | Files installed under the publish folder | Terms |
| --- | --- | --- |
| MRX (built in) | `Assets/DialogueSeparation/mrx.int8.onnx` | MIT, MERL checkpoint and audiojs ONNX export. [Checkpoint license](https://github.com/merlresearch/cocktail-fork-separation/blob/19b3de827ebc4bfb014570cf92dd32b4ee3b6921/.reuse/dep5) · [ONNX export](https://huggingface.co/audiojs/mrx/tree/dedc823a0bea2ed085d19e8b7f32589d35169ee8) |
| MeanVC2 | `NeuralVoice/MeanVC2/meanvc2-120ms-40ms-q4_k.gguf`, `audiocpp.dll`, `PlaySignal.MeanVC2Host.exe` | ASLP's core, vocoder and ASR checkpoints are Apache 2.0. The converted UniSpeech speaker tensors are CC BY-SA 3.0. The combined GGUF carries component-specific terms. [ASLP checkpoints](https://huggingface.co/ASLP-lab/MeanVC2/tree/39cdd19522fe896c227da691314d9a0e3b995486) · [UniSpeech license](https://github.com/microsoft/UniSpeech/blob/main/LICENSE) · [GGUF source](https://huggingface.co/audio-cpp/audio.cpp-gguf/tree/a27679cead37af35763d022bf632cd024ffaf482/MeanVC2-GGUF) |
| MioCodec V2 | `NeuralVoice/MioCodec/miocodec-25hz-44khz-v2-q8_0.gguf`, `audiocpp.dll`, `PlaySignal.MioCodecHost.exe` | MIT-licensed Aratako MioCodec and the official TorchAudio redistribution of MIT-licensed Microsoft WavLM Base+. Setup combines the two checkpoints and quantizes them locally. [Aratako model](https://huggingface.co/Aratako/MioCodec-25Hz-44.1kHz-v2/tree/67faba34153fe74e6665991c432a7327e23c5c1c) · [WavLM license](https://docs.pytorch.org/audio/2.0.0/generated/torchaudio.pipelines.WAVLM_BASE_PLUS.html) |
| Tone Color (in Studio) | `model.gguf` in its own folder under `NeuralVoice/Models` | MIT, from the OpenVoice project. [OpenVoice license](https://github.com/myshell-ai/OpenVoice/blob/main/LICENSE) |
| Seed-VC (in Studio) | `model.gguf` in its own folder under `NeuralVoice/Models` | GPL-3.0. [Seed-VC license](https://github.com/Plachtaa/seed-vc/blob/main/LICENSE) |
| Chatterbox (in Studio) | `model.gguf` in its own folder under `NeuralVoice/Models` | MIT. [Chatterbox license](https://github.com/resemble-ai/chatterbox/blob/master/LICENSE) |

The reference voice models use audio.cpp v0.9.4 under Apache 2.0 with its third-party notices. The setup command copies the notices and the applicable model licenses alongside each model. The Microsoft Visual C++ Redistributable has separate Microsoft terms. [audio.cpp release](https://github.com/0xShug0/audio.cpp/releases/tag/v0.9.4) · [Microsoft redistribution terms](https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files)

## SHA-256 pins

| Asset | SHA-256 |
| --- | --- |
| [MRX ONNX export](https://huggingface.co/audiojs/mrx/resolve/dedc823a0bea2ed085d19e8b7f32589d35169ee8/mrx.int8.onnx) | `d876c92d224f5d8cd2207d528b23369da895a6de71fb24132416fcb16f9f8424` |
| [MeanVC2 Q4_K GGUF](https://huggingface.co/audio-cpp/audio.cpp-gguf/resolve/a27679cead37af35763d022bf632cd024ffaf482/MeanVC2-GGUF/meanvc2-120ms-40ms-q4_k.gguf) | `29e0b2f519c96242a72632a471eb18f3f3a0f82d699274a40a2974fb196538aa` |
| [MioCodec V2 safetensors](https://huggingface.co/Aratako/MioCodec-25Hz-44.1kHz-v2/resolve/67faba34153fe74e6665991c432a7327e23c5c1c/model.safetensors) | `8e319ef2231bad184f17cb73fd5a21b685c25c6c1622ef33ed9271187e81cd4a` |
| [MioCodec V2 configuration](https://huggingface.co/Aratako/MioCodec-25Hz-44.1kHz-v2/resolve/67faba34153fe74e6665991c432a7327e23c5c1c/config.yaml) | `bfabffffaaa5709b8dc69585111ee3d53c1b0609c23d293cd1b4903eafa5bec1` |
| [TorchAudio WavLM Base+ checkpoint](https://download.pytorch.org/torchaudio/models/wavlm_base_plus.pth) | `136a3e720c04f2c77bf7a4dc6a3868b14d5a2c145a988114b733cb1a8428be98` |
| [audio.cpp Windows x64 Vulkan C API portable SDK](https://github.com/0xShug0/audio.cpp/releases/download/v0.9.4/audio-v0.9.4-lib-windows-x64-vulkan-portable.zip) | `04536d037f665527c2bb9b2e5fbaeeac53cafba82024cda7a427c49dae000a78` |
| [audio.cpp Windows x64 Vulkan portable converter](https://github.com/0xShug0/audio.cpp/releases/download/v0.9.4/audio-v0.9.4-bin-windows-x64-vulkan-portable.zip) | `295ca309160e59ec3ce3cff0e07edb6709e28d43b4c0a5ad76760938ae6a4e5c` |
| [MeanVC2 full precision GGUF](https://huggingface.co/audio-cpp/audio.cpp-gguf/resolve/a27679cead37af35763d022bf632cd024ffaf482/MeanVC2-GGUF/meanvc2-120ms-40ms-fp32.gguf) (in Studio) | `340d5dd63cdd9d44045cdc4b394cccf677ae870a9ce4ed18f0007c8788e65245` |
| [MioCodec V2 8-bit GGUF](https://huggingface.co/audio-cpp/audio.cpp-gguf/resolve/11e3c47bb075d56ca5ecce2a71efd10a912188a9/MioCodec-25Hz-44.1kHz-v2-GGUF/miocodec-25hz-44khz-v2-q8_0.gguf) (in Studio) | `f785604da457327caf26e4f0fc14bd4b8aac20116d6612e9076a386071f3a05b` |
| [MioCodec V2 16-bit GGUF](https://huggingface.co/audio-cpp/audio.cpp-gguf/resolve/11e3c47bb075d56ca5ecce2a71efd10a912188a9/MioCodec-25Hz-44.1kHz-v2-GGUF/miocodec-25hz-44khz-v2-f16.gguf) (in Studio) | `6b921c62f66839ca6849e53252987a76b44950f1f3e2e0c03bcd34526a4558f4` |
| [Tone Color 16-bit GGUF](https://huggingface.co/audio-cpp/audio.cpp-gguf/resolve/11e3c47bb075d56ca5ecce2a71efd10a912188a9/Tone-Color-VC-GGUF/tone-color-vc-f16.gguf) (in Studio) | `7dcaff0888e2cdc3468a5a402287edb4f04c461e38a0e7ce69bf73a5c227fe70` |
| [Seed-VC 8-bit GGUF](https://huggingface.co/audio-cpp/audio.cpp-gguf/resolve/11e3c47bb075d56ca5ecce2a71efd10a912188a9/SeedVC-MLX-GGUF/seed-vc-mlx-q8_0.gguf) (in Studio) | `17aaccb16e230a5b105187b7bccf3a67ec9899047cddac255c335c73091a88c8` |
| [Chatterbox 8-bit GGUF](https://huggingface.co/audio-cpp/audio.cpp-gguf/resolve/11e3c47bb075d56ca5ecce2a71efd10a912188a9/Chatterbox-GGUF/chatterbox-q8_0.gguf) (in Studio) | `45d71d8d248ba831014813bbbbba74c7d786dd9447c02090fe05c44344f69453` |
| `audiocpp.dll` extracted from the pinned SDK | `0789dcaaf524070a25d5266e1326e60aa6bbfcb58dfafdd8de2c99171bcb30fd` |

The MioCodec converter embeds input path labels and the configuration directory name in the generated GGUF. Setup verifies the input hashes and prints the generated file's SHA-256. Whole-file hashes can vary with metadata even when all 597 tensor payloads match.
