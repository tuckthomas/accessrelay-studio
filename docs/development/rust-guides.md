# Experimental display guides

Studio reads the installed `IVisionGuideProvider.GuideControls` switches when capture starts and when the selection changes. The managed side only handles setup and presentation. The Stable build retains its existing managed provider.

## Package boundary

The Studio and Marketplace copies of `motion_v1.rs` and `live_v3.rs` must match. The Marketplace pack builder compares them against the selected Studio SDK before packaging. Rebuild all five motion companions against the matching shared SDK before deploying the Experimental channel. The existing installed asset is `runtime/<pack-id>-motion.dll`. Studio verifies the package, identity, hash and file lease before loading a companion. These are trusted in-process native extensions.

| Entry point | Version | Responsibility |
| --- | --- | --- |
| `ar_policy_v1` | `0x00010003` | Existing hold, offline pilot and pose signal roles remain 1, 2 and 4. Only an active pilot receives the guide mask and may supply [optional UI status](../extensions/native-policies.md#optional-pilot-status). |
| `ar_guides_v1` | `0x00010001` | Optional standalone observer with its own open, measure and close functions. |
| `ar_engine_preview_v1` | Display packet 2 | Delivers guide paths and the original measurement timestamp to Studio. |

The observer advertises the package ID and one to eight ordered switch IDs. The host checks each ID, the table size, and the input and output layouts. Its synchronous input borrows a tightly packed BGRA picture, dimensions, QPC timing and enabled switches. Its only response is a bounded drawing. There are no controller handles, actions, goals, history events, pose samples or HUD requests on this interface.

## Runtime behavior

* When all switches are off, Studio opens no guide companion and starts no guide thread. A later change uses the same capture transaction as start and stop. A provider failure leaves capture and controller ownership intact.
* Manual play admits one fresh picture at a time, at least 80 ms apart. Shot and grading work take priority. CPU pictures are borrowed in place. A GPU-only source uses private staging on the guide worker with a nonblocking context acquisition. The prediction thread never waits for the observer.
* During an active offline run the manual observer receives no pictures. The pilot draws from its existing measurements. Display changes leave the policy instance, action state and goal progress intact.
* Each drawing has at most 16 paths and 128 total points. Ink, estimated edges and polygon fill survive the display packet. Coordinates may extend beyond the picture so the renderer can clip edges to the fitted surface. The native and managed readers reject nonfinite or unreasonable values.
* The display retains up to eight drawings. It selects the newest measurement at or before the preview picture and checks source, dimensions, controller epoch, analysis revision and active owner. A missed manual observation may retain a drawing for 250 ms. Pilot drawings expire after 300 ms. A source change, owner change or toggle cannot extend these limits.

## Verification

The Studio source fixtures cover package identity, layer validation, malformed paths, clock skew, owner handoff, disabled state and the one-picture limit. The shared SDK fixtures exercise version and buffer checks, duplicate timestamps and unknown layers. The companion fixtures cover each layer separately, combined geometry, blank frames and camera cuts.

The isolated package and native smoke checks passed. Before enabling this channel, verify the overlays in a controlled session. Compare the same recorded frames across the Stable and Experimental overlays, including partial occlusions, zoom, resolution changes, switch changes during an active pilot and repeated capture stops. Verify that manual guides leave controller output and saved progress unchanged. Confirm that disabling every layer releases its worker and that an unavailable guide package leaves capture operational.
