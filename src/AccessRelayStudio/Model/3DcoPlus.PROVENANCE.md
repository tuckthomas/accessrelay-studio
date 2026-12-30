# DualShock 4 and Switch Pro model provenance

The meshes for `DualShock4.glb` and `SwitchPro.glb` were created by Larf for 3D Controller Overlay. The source files come from the MIT-licensed 3Dco+ fork at revision `73b3a602a0b2afeb2fc7a2e9db940f9d2004ef9c`. [Original project](https://github.com/larfingshnew/3d-controller-overlay) · [Pinned DualShock 4 source](https://github.com/Khyretos/3dco-plus/tree/73b3a602a0b2afeb2fc7a2e9db940f9d2004ef9c/assets/models/DualShock%204) · [Pinned Switch Pro source](https://github.com/Khyretos/3dco-plus/tree/73b3a602a0b2afeb2fc7a2e9db940f9d2004ef9c/assets/models/Switch%20Pro) · [MIT license](3DcoPlus.MIT.txt)

Studio's export applies the source part offsets, converts the coordinate system, normalizes the width and names 16 independent control pivots. It preserves the artist-authored normals on the adapted parts, uses new unmarked center buttons and adds positional face legends. The DualShock 4 touchpad remains visible as part of the illustration. Windows gamepad input for the model uses the standard control set shared by Studio.

To reproduce with Blender 4.5.15 LTS, run from this directory and pass the pinned archive's `assets/models` directory to the exporter.

```powershell
blender --background --factory-startup --disable-autoexec --python-exit-code 1 --python export_3dco_gamepads.py -- path/to/assets/models .
```

| Export | SHA-256 |
| --- | --- |
| DualShock4.glb | `9EAABA5F87B541E46F5C4BDD53E568B3248569514B7DEE7BF8932C7E68B03A91` |
| SwitchPro.glb | `B413B85CE6F53803163F0FFD7CF78A0F61A62442C1C203F24A9800918F4783F9` |

The outer thumb rings were moved under their stick pivots directly in these two files, with the same result as the exporter: the ring positions are stored relative to the stick. A fresh export can therefore differ in byte order and hash.
