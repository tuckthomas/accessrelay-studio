# Game recordings

Choose **Capture**, then **Record game**, to save a whole game. Recording works with or without the
preview, and continues when a shot ends, when assistance is turned off and when the preview stops.
**Stop recording** finishes the file. **Stop All** also saves and ends the recording. So does closing Studio,
after you confirm.

| Source | How it is saved |
| --- | --- |
| Xbox Remote Play | The received H.264 pictures are written as they arrive. Nothing is decoded or encoded again, so quality, size and frame rate match the stream. A 1440p stream uses about 11.5 GB an hour. |
| PC window | The graphics card captures and encodes the window at up to 60 pictures a second. This uses at most about 27 GB an hour and usually much less. |

Sound is not recorded. Overlays that Studio draws are not in the video. A PC window includes its title
bar, the same area the preview analyzes.

In the player, open the plugin's controls to find **Record game** and **Record diagnostics**. Studio adds
these switches to every plugin's menu, docked or floating. They are independent: turning one off leaves the
other running. A short message in the player says when a recording is saved or stops early.

## Folder and disk space

Recordings go to `Videos\AccessRelay Studio` until you choose another folder in **Settings**, **Recording**.
Diagnostics have their own **Change folder** in **Settings**, **Diagnostics**. Recordings that already exist stay in the earlier folder.
The Capture page shows the space used, the space left and about how long you can still record. **Delete**
asks first and removes the files permanently. A recording stops, and is saved, when the drive has 5 GiB left.

If Studio or Windows stops unexpectedly, `game.mp4` still plays up to about its last second. The list
marks it as interrupted.

## Move finished recordings to another drive

In **Settings**, **Recording** and **Diagnostics** each have a folder that finished recordings are moved to.
Any folder that Windows can write to works, such as another disk, a network share, or a cloud drive with a
drive letter. Studio always records to this PC first, so a slow connection cannot interrupt a recording.

- Studio creates `AccessRelay Studio\Recordings` and `AccessRelay Studio\Diagnostics` in the chosen folder.
  Each recording gets its own folder, such as `2026-12-22 21.04 Example Game`. If that name is taken, Studio adds
  a number. It never replaces something that is already there.
- Only recordings made after you choose the folder move by themselves. **Move** in a list moves an older one.
- Moving waits while Studio is connected to a console, previewing, recording or sending controller input.
- Studio reads the copy back and compares every file (SHA-256) before it removes the original. It keeps the
  original when a file is open, has changed, does not match or does not fit.
- If the drive is not connected, the recording stays on this PC and Studio keeps trying. Unfinished moves
  continue after Studio restarts.

A cloud drive usually accepts files into a cache on this PC and uploads them afterwards. Studio can check the
copy in that cache, but not the upload. The cache needs room for the whole recording.

The choices and the list of moved recordings are in
`%LOCALAPPDATA%\AccessRelayStudio\Preferences\recording-folders.json`.

## What is in a recording folder

| File | Contents |
| --- | --- |
| `game.mp4` | H.264 video with the real time of each picture. A changed picture size, or a drive that stopped answering, continues in `game-2.mp4` and so on. |
| `recording.json` | Start time, source, the selected plugin and its profile (`context.profile`), the plugin's own notes (`context.notes`), and one entry for each video file. |
| `frames.csv` | One row for each picture: time in the recording, PC clock, the source's own timestamp, size, and the file that holds it. |
| `controller.csv` | One row for each change: the physical controller, held paddles, and the state sent to the game. |

`pc_ticks` uses `Stopwatch` ticks at `stopwatchFrequency`, the same clock as
[diagnostic recordings](vision-diagnostic-recordings.md). `video_ms` counts from `startTicks`. For an Xbox,
a picture's time is its arrival at the decoder. For a window it is when Windows displayed it.
`missedFrames` counts pictures the drive could not accept in time.

An Xbox sends complete pictures only now and then. A recording asks for one so it can begin, which
usually takes a moment. Some video players are slow to jump around in these files.

## Use from a plugin

A plugin interface can use the same `command` and `status` it already receives. No runtime contract change
is needed. Check that `status.gameRecording` exists before offering it, because older Studio versions do
not have it.

| Command | Arguments |
| --- | --- |
| `gameRecordStart` | Optional `context`, an object of up to 16 KB such as the game mode. Studio stores it as `context.notes`. |
| `gameRecordStop` | None |
| `gameRecordOpen` | Optional `id` |
| `gameRecordList` | None. Returns the folder, the space used and the saved recordings. |
| `diagnosticStart` | `wholeGame: true` saves the game beside the shot clips, with the same optional `context`. `diagnosticStop` then ends both. |

`status.gameRecording` has `available`, `starting`, `forDiagnostics` and `current`. `current` describes the
running or last recording: `id`, `folder`, `isRecording`, `isFinished`, `failed`, `message`, `seconds`,
`bytes`, `frames`, `missedFrames`, `width`, `height` and `freeBytes`. Only one recording runs at a time.
Leave deleting recordings to the Capture page, and the folders to Settings.

## Checks

```powershell
$checks = "src/AccessRelayStudio/WindowsVerification/WindowsVerification.csproj"
dotnet run --project $checks -c Release -- --game-recording $newFolder
dotnet run --project $checks -c Release -- --game-recording-large $newFolder 4.6
dotnet run --project $checks -c Release -- --game-recording-window $newFolder $windowHandle 20
dotnet run --project $checks -c Release -- --recording-moves $newFolder $newFolderOnAnotherDrive
dotnet run --project $checks -c Release -- --recording-schedule $withoutRecording
dotnet run --project $checks -c Release -- --recording-schedule $withRecording $newFolder
```

The last two run the same 30 scheduled shots against a local 1080p60 stream. Compare `StartLatenessMs` and
`AnchorLatenessMs` over several runs of each.
