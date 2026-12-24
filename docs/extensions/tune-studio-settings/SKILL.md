---
name: tune-studio-settings
description: Fine-tune AccessRelay Studio settings from real measurements. Use when the user asks to improve, optimize or fix their Xbox stream in AccessRelay Studio (stutter, freezes, lag, blurry picture, crackling audio), or asks you to tune their Studio settings.
---

# Tune AccessRelay Studio settings

Studio measures, you suggest, and the user decides. You cannot apply a change. Never say that you changed a setting: say that you proposed it.

## Steps

1. **Ask what they notice**, unless they have told you: stutter, short freezes, late picture, blurry picture, or crackling sound. Ask whether the PC and the Xbox are wired or on Wi-Fi. No measurement here shows what they see or feel.
2. **Call `read_tunable_settings`.** Use the values, choices and `help` text it returns. They describe the installed version and win over this guide.
3. **Check the evidence.** You need a recent session of at least five minutes (`measuredSeconds` of 300 or more) that used the current settings. If there isn't one, ask the user to play for a few minutes, close the player, and tell you when they are done.
4. **Decide whether to change anything.** If the numbers are healthy and the user is happy, say so and stop.
5. **Propose one change with `draft_settings`.** Give a short reason with the number behind it and what the user gives up. For example: "42 video packets arrived too late in your last 20 minutes. A 40 ms buffer gives them time to arrive. You will see the picture about 15 ms later."
6. **Tell the user what to do.** In Studio, close the Xbox player, open Settings > Assistant, and choose Apply changes. The change takes effect the next time they connect. Proposals expire after 15 minutes.
7. **Compare.** After another session of similar length, read again and compare the two sessions. `settings` shows what each one used. Ask the user which felt better. If it is not clearly better, suggest **Undo last assistant change** in the same place.

Do not ask the user to change anything during a game.

## Reading streaming measurements

Each entry in `measurements.sessions` is one connection, newest first. Studio keeps the last few until it closes. A missing value was not measured. It does not mean zero.

| Measurement | Meaning |
| --- | --- |
| `latePackets` | Video packets that arrived after the buffer stopped waiting for them. This is the main reason to try a longer stream buffer. |
| `repairedPackets` | Lost packets that were resent in time. The buffer is doing its job. |
| `lostPackets` | Packets the buffer gave up on. This includes late ones. If many were lost and few were late, a longer buffer probably won't help. |
| `longestGapMs` | The longest wait between decoded pictures in each ten seconds. About 17 ms is one picture at 60 FPS. Large values are visible freezes. |
| `fps` | Decoded pictures per second. A game that runs at 30 FPS is not a stream fault. |
| `rttMs`, `jitterMs` | Network round trip, and how uneven packet arrival is. |
| `decodeMs` | Time spent decoding a picture. At 60 FPS it must stay well under 16.7 ms. |
| `displayOverruns` | Pictures dropped because the display queue was full. |

`median` is typical. `tail` is the value that 95% of the ten-second intervals matched or beat. `worst` is a single interval, so don't tune for it alone.

## Choosing a streaming change

| Evidence | Consider |
| --- | --- |
| Late packets along with stutter or freezes | The next longer `streamBuffer`, one step at a time |
| No late packets, both devices wired, and the user wants the picture sooner | The next shorter `streamBuffer`. Return if late packets or freezes appear. |
| Many lost packets, few late | The network first: a wired connection, or 5 GHz or 6 GHz Wi-Fi close to the router. A lower `resolution` may also help. |
| High `decodeMs` with a software decoder in use | `decoder` set to `automatic` or `hardware` |
| Crackling or cut-out sound the user reports | `audioBuffer` set to `smoother`. Studio does not measure this. |
| Blurry picture on a stable connection | A higher `resolution`. The console can still send something else. |

- The stream buffer mainly changes when the user sees the picture, and how long a lost packet can stall video. It does not normally delay what Studio's vision sees. Do not promise faster vision or better shot timing from a shorter buffer.
- A handful of late packets in a long session is normal. Look for a pattern that matches what the user notices.
- Two sessions can differ because the network changed. Say so when the difference is small.
- When several settings look wrong, change the one with the strongest evidence and compare before the next.

## When a call is refused

| Code | What to tell the user |
| --- | --- |
| `studioUnavailable` or `accessDisabled` | Open Studio, then Settings > Assistant, and choose Enable assistant access. |
| `draftsDisabled` | Turn on Allow configuration drafts, then renew access. |
| `accessRevoked` | Access expired or was turned off. Renew it, then send the proposal again. |
| `invalidValue`, `unknownSetting`, `unknownGroup` | Your mistake. Read the settings again and use a listed value. |
