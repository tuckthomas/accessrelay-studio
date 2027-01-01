# Third-party notices

The root [0BSD license](LICENSE) covers original AccessRelay Studio code. The components below retain their upstream terms.

| Component | License and provenance |
| --- | --- |
| React and React DOM | MIT. Their upstream copyright/license texts are included with the bundled desktop interface in `DesktopUi/THIRD-PARTY-NOTICES.txt`. |
| Lucide React icons | ISC. Its upstream notice is included in the same desktop interface notice file. |
| Radix UI dropdown primitives, Floating UI positioning and their runtime dependencies | MIT and the individual upstream terms collected in `DesktopUi/THIRD-PARTY-NOTICES.txt`. They provide menu positioning, focus management and keyboard navigation. |
| Three.js and addons | MIT. [Viewer notice and build information](src/AccessRelayStudio/Viewer/THIRD-PARTY-NOTICES.md) |
| Standard and Elite controller meshes | CC0 1.0 source mesh with AccessRelay adaptations. [Model provenance](src/AccessRelayStudio/Model/README.md) |
| DualShock 4 and Switch Pro meshes | MIT. [Model provenance](src/AccessRelayStudio/Model/3DcoPlus.PROVENANCE.md) |
| Xbox Remote Play gamepad report layout and test vectors | Adapted from Jim Kroon’s MIT-licensed [xbox-xcloud-player packet writer](https://github.com/unknownskl/xbox-xcloud-player/blob/a6511a645736f4988f77323284c6f0f36bf93aef/src/channel/input/packet.ts). [Bundled license](src/AccessRelayStudio/Assets/XboxPlayer-LICENSE.txt) |
| Xbox home session and authentication | C# adaptations of [Greenlight](https://github.com/unknownskl/greenlight/tree/baa4072cbe1583e76b6271a82e8eda7d46fcf9b9), the player API client and [xal-node 1.1.6-beta2](https://www.npmjs.com/package/xal-node/v/1.1.6-beta2). MIT. [Authentication license](src/AccessRelayStudio/Assets/XalNode-LICENSE.txt) |
| Optional GStreamer runtime | The direct player uses the public C ABI. The separate official Windows installer includes GStreamer and plugins under their respective licenses. [GStreamer licensing](https://gstreamer.freedesktop.org/documentation/frequently-asked-questions/licensing.html) |
| SDL 3.4.22 | zlib. The unmodified `SDL3.dll` from the [official x64 release](https://github.com/libsdl-org/SDL/releases/tag/release-3.4.22), SHA-256 `6cffcf8abea2d0368ac7685e1e9bdf02a4f8d02bc33f623801f5898de70c9aa1`. [Bundled license](src/AccessRelayStudio/Input/SDL/SDL3-LICENSE.txt) |
| NAudio | MIT. [NAudio notice](src/AccessRelayStudio/Assets/NAudio-LICENSE.md) |
| Optional Studio narration downloads | The English pack uses Kitten TTS Nano 0.8 and sherpa-onnx 2.0.4 (Apache 2.0), a US English pronunciation lexicon with CMUdict data, ONNX Runtime CPU and .NET 10. The optional saved voices add-on uses Kyutai Pocket TTS int8 (CC BY 4.0). [Attribution, conversion sources and license locations](docs/voice/narration.md#sources-and-notices). |
| Speaker detection worker | sherpa-onnx 2.0.4 (Apache 2.0), ONNX Runtime CPU (MIT) and .NET 10 ship in `SpeakerHost`. Studio includes pyannote segmentation 3.0 (MIT) and 3D-Speaker CAM++ (Apache 2.0) in `Assets/SpeakerDetection`. [Sources and pins](docs/voice/recorded-voices.md). License texts are in `SpeakerHost/Notices`. |
| Optional voice training tools | Downloaded only when a person sets up training: RVC source and models (MIT), uv (MIT or Apache 2.0), Python 3.12 (PSF) and PyTorch 2.14.1 with NVIDIA CUDA 12.6 libraries (BSD-3-Clause and NVIDIA terms), plus the Python packages listed in `tools/desktop/VoiceTraining/requirements-windows.txt`. [Sources and pins](docs/voice/voice-training.md). |
| Experimental media engine and transport | [Native dependency notices](RUST-NOTICES.txt) include str0m 0.26.0 with WinCrypto, opus-rs 0.1.42 (BSD-3-Clause), Windows bindings, and the package versions from both Cargo lockfiles. |
| Experimental controller scripts | Vendored Lua 5.4.8, mlua 0.11.6, mlua-sys 0.10.0 and lua-src 550.0.0 (MIT). [Lua and binding licenses](src/AccessRelayStudio/Assets/Lua-LICENSE.txt) ship as `Notices/Lua-LICENSE.txt`. |
| Experimental diagnostic recordings | The gzip writer uses flate2 1.2.0. The [native notices](RUST-NOTICES.txt) cover the compression dependencies, including zlib-rs 0.6.10 (Zlib). |
| Experimental inference and speech | [ort-sys 2.0.0-rc.15](RUST-NOTICES.txt) supplies API 31 declarations. The GPU runtime has separate notices in `Assets/DialogueSeparation`. The isolated Rust speech host uses sherpa-onnx 2.0.4 and ONNX Runtime CPU under the terms in `SpeakerHost/Notices` and the optional `Narration/Notices` directory. |
| MoonSharp 2.0.0 | BSD-3-Clause. [Bundled license](src/AccessRelayStudio/Assets/MoonSharp-LICENSE.md). Embedded Lua controller scripting with restricted host APIs. |
| Official Model Context Protocol C# SDK 2.4.0 | Apache-2.0. Copyright © Model Context Protocol a Series of LF Projects, LLC. [Bundled license](src/AccessRelayStudio.Mcp/Notices/ModelContextProtocol-LICENSE.txt); package source revision `4cbf42ef107763f0bc75c358af8cb2dfe47a769a`. The console MCP bridge also uses MIT .NET/Microsoft.Extensions libraries; [license](src/AccessRelayStudio.Mcp/Notices/Dotnet-LICENSE.txt). Notices are copied into the published `Mcp/Notices` directory. |
| ONNX Runtime | MIT with accompanying dependency notices. This experimental Windows branch restores `Microsoft.ML.OnnxRuntime.Gpu.Windows` 1.31.1 and its managed binding through NuGet. [ONNX Runtime license](https://github.com/microsoft/onnxruntime/blob/main/LICENSE) |
| Optional CUDA/cuDNN runtime | NVIDIA runtime dependencies are obtained separately under NVIDIA's terms; scoped local test installations are not committed to this repository. Preserve upstream notices when redistributing any approved runtime payload. |
| Offline vision training/evaluation dependencies | Separate optional Python tools use PyTorch, NumPy, Pillow, ONNX and ONNX Runtime under their upstream terms. Versions used for the synthetic workflow checks are recorded in `tools/vision/requirements-offline.txt`; no Python interpreter, training data or vision model weights are bundled with the application source. |
| Windows App SDK, Windows SDK build tools, and WebView2 | Microsoft software license terms supplied with their packages and installers. [Windows App SDK redistribution](https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/deploy-unpackaged-apps) · [WebView2 distribution](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution) |
| USB/IP transport and build helpers | The signed `usbip-win2` package is BSD-2-Clause with BSD-3-Clause CLI11. The helpers use MIT `usbip-audio` and MIT-licensed Windows bindings. Xbox device descriptors and initial status packets include BSD-3-Clause material from ViGEmBus. [Driver provenance](src/AccessRelayStudio/Audio/VirtualMicDriver/Package/USBIP-WIN2.PROVENANCE.md) · [Microphone dependencies](src/AccessRelayStudio/Audio/VirtualMicHost/README.md) · [Xbox descriptor notice](src/AccessRelayStudio/Audio/VirtualMicHost/XBOX360.PROVENANCE.md) |
| Built-in MRX speech cleanup | Copyright (c) 2023 Mitsubishi Electric Research Laboratories (MERL). The pretrained weights and audiojs ONNX export use MIT. Studio includes the [license](src/AccessRelayStudio/Audio/DialogueSeparation/MRX.LICENSE.txt) and [provenance](src/AccessRelayStudio/Audio/DialogueSeparation/README.md) in `Assets/DialogueSeparation`. |
| Optional voice models and native inference runtime | Obtain these separately under their own terms. MeanVC2’s upstream conversion includes CC BY-SA 3.0 speaker encoder components and Apache-2.0 core components. MioCodec V2 uses MIT source weights. [Exact sources and licenses](docs/voice/voice-models.md) |

Xbox, DualShock, DualSense, and Switch Pro identify compatible devices or layouts. AccessRelay Studio is an independent project.

## System.Speech

Local phrase recognition and installed Windows voice synthesis use Microsoft's `System.Speech` 10.0.0 NuGet package
([source](https://github.com/dotnet/runtime/tree/main/src/libraries/System.Speech)),
licensed under the [MIT license](src/AccessRelayStudio/Assets/SystemSpeech-LICENSE.md).
Copyright (c) .NET Foundation and Contributors. Installed Windows desktop speech
models remain licensed Windows components and are not distributed by this repository.
