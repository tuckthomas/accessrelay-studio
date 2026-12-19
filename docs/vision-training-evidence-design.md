# Training evidence in Studio

Studio records raw frame data and controller samples, tracks timing and supports interval review. The selected implementation owns game-specific tracking, feedback and label extraction. Its evidence guide, training scripts and experiments live in [Marketplace](https://github.com/tuckthomas/accessrelay-marketplace).

Keep the following together when copying a recording.

- Keep the manifest, ordered frame index, original pixels and stream dimensions. Do not merge frames from separate capture sessions.
- Keep capture timestamps, source dimensions, the profile fingerprint and per-frame tracking context with the raw controller samples. Observed controls, requested output and submitted output describe different events.
- Keep raw footage when a preparation step creates new crops. A failed or skipped frame must remain visible in the preparation results.
- Preserve the original evidence and review decisions independently. Use frame timestamps for reviewed targets and leave uncertain events unlabelled. Intervals must be distinct, bounded and non-overlapping. Check identity before accepting a target.
- Keep related clips and overlapping footage in the same split. Reserve independent sessions for evaluation and separate validation for the actual execution provider and controller hardware.

Existing clips use the persisted keys `shots`, `shotId`, `targetReleaseTicks` and `isTargetShot`. These names remain readable across application updates. The host does not infer a target from the name or a controller button. Refer to [the capture and model workflow](vision-model-workflow.md) for the runtime contract.
