# Live voice effects

Voice adjustments update the running voice as the controls move, for every
destination. No Apply action or audio restart is needed. The interface sends
the latest edit every 40 ms at most, with one request in flight; intermediate
positions are coalesced and the final position is retained. Errors appear beside
the controls and another edit retries. Opening Voice never starts capture.

Save voice settings stores the chain in an effects voice or attaches it to the
selected AI reference voice. Existing reference clips and old effects profiles
remain compatible. Live adjustment changes the current session; saving a named
voice remains explicit. Presets, bypass and reset also update live.

## Send your voice to the Xbox

Choose **Xbox player** in **Audio & Captions** and select **Send voice to Xbox**. Studio sends
the processed voice through its own Xbox player as chat audio, so it needs no virtual
microphone. You can start Voice before or after the player connects. Studio asks the
Xbox to open chat audio the first time you talk in a session.

The page says whether the player is not connected, chat audio is still opening, the
Xbox did not accept the voice, or the voice is being sent. The player log,
`Diagnostics/XboxRemotePlay.log`, records the console's answer and the voice packets sent, never the audio.

**Virtual microphone** is a Windows microphone for other apps, such as Discord or the
Xbox app. Studio's own player does not read it.

## Record and play back

**Try this voice** plays your processed voice while you talk. On speakers the
microphone picks that sound up again and it echoes. **Record** avoids this: it runs
the same voice and effects without opening the playback device, and the button
becomes **Stop recording**. Stopping plays the take through the selected playback
device, and **Play recording** repeats it. Effects changed while recording apply from
that moment on; they do not change a finished take.

A take can be up to 5 minutes long. It stays in memory only, and is replaced by the
next recording or cleared when Studio closes.

## Compare effects

Use **Try this voice** with headphones. Turn off **Bypass effects** and set
**Effects mix** to 100% to hear the entire chain. Use the On/Off button on each
effect to compare it at the same level. The gate closes below its threshold.
The compressor reduces peaks above its threshold and starts at −32 dB when
first switched on. A ratio of 1:1 leaves the signal unchanged.

**Bypass pre EQ** and **Bypass post EQ** let you compare each curve separately
while keeping the other effects active. Speech often has little energy at 31 Hz
or 16 kHz. Try cutting 1 kHz by 12 dB while speaking, then switch bypass on
and off for that EQ. Reset clears the curve.

## Controls

| Area | Implemented controls |
| --- | --- |
| Voice character | Pitch ±12 semitones; independent timbre/envelope shift; timbre strength; wet/dry mix; output gain; bypass |
| EQ | Ten bands each before pitch/timbre and after effects, ±20 dB, with independent bypass and reset |
| Cleanup | Low cut, 50/60 Hz hum and second-harmonic filtering, noise gate, peak compressor, high-frequency de-esser, adaptive spectral noise reduction |
| Character effects | Robot/ring modulation, harmony interval/mix, detune, growl, nasal, breathy, monotone, expressive pitch variation, delayed animal-style pitch modulation |
| Modulation | Chorus rate/mix, phaser, vibrato, tremolo rate/depth, gapper rate/depth, underwater filtering |
| Distortion and space | Level-tracking distortion and bit depth, diode and octave-up mode, sample-rate reduction, echo delay/feedback/mix, diffuse reverb with adjustable decay and mix |
| Starting voices | Natural, Warm, Bright, Deep, Radio, Giant, Small character, Robot, Alien, Telephone, Broadcast, Cavern, Underwater |

The same effects are available after AI reference conversion. Pre EQ means before
the DSP pitch/timbre stage, not before the AI model. Pitch/timbre, harmony and pitch
variation use buffered spectral processing and add their processing delay. Noise
reduction estimates stationary noise; it is not a trained speech-isolation model.
Monotone and expressive pitch are mutually exclusive and depend on voiced pitch
tracking. These are independent DSP implementations, with no claim of matching a
competitor's proprietary algorithms or perceptual quality. MorphVOX's calibration
wizard, soundboard/background playback, global hotkeys, skins and proprietary
downloadable packs are separate capabilities outside this voice-transformation
update. No third-party voice assets or model weights were added.

## Comparison sources

- [MorphVOX pitch, timbre and pre/post EQ](https://screamingbee.com/docs/morphvoxpro5/tweakpanel)
- [MorphVOX voice effects](https://screamingbee.com/docs/morphvoxpro5/voiceeffectspanel)
- [EasyEffects](https://github.com/wwmm/easyeffects) for cleanup, dynamics, EQ and live effect controls.
- [Lyrebird](https://github.com/lyrebird-voice-changer/lyrebird) for live preset/pitch workflows; this project is archived.

## Focused verification

`--xbox-voice-loopback` sends a generated tone through the real player connection to a
second local peer that opens chat audio late. It checks the decoded tone, a pause and
that game video and audio continue. It does not use a console.

The voice page checks cover immediate changes, no Apply button, coalescing, final
edit delivery, errors/retry, reference-voice effects, selection ordering and
existing clip editing. The offline native checks use the actual VoiceSignal and
processor with generated audio: neutral/bypass/mute behavior, each effect's output,
finite sample bounds, pitch versus timbre, mains attenuation, noise attenuation,
intonation tracking, timed echo repetitions, diode octave-up, old settings and
saved profile roundtrips. They do not activate a microphone or claim listening
acceptance on the user's devices.

```powershell
pnpm --dir src/AccessRelayStudio/DesktopUi exec vitest run src/pages/VoicePage.test.tsx
dotnet run --project src/AccessRelayStudio/WindowsVerification/WindowsVerification.csproj -c Release --artifacts-path artifacts/VoiceEffectsChecks -- --voice-effects-only
```
