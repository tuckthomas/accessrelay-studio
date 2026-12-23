# Use a YouTube link as a voice clip

Paste a link in **Voice → Your voices → Create reference voice** or **Build from recordings**, then choose **Get audio**. Studio downloads the audio and uses it like a file you added.

The first use downloads yt-dlp and Deno (68 MB). Studio does not include them.

## Permission

[YouTube's terms](https://www.youtube.com/static?template=terms) don't allow downloading unless YouTube's service allows it, or YouTube and the rights holder give permission. They also restrict automated access. Use your own videos or ones you have permission to use. The same applies to the voice in the video.

## Limits

- One video per link, up to 60 minutes. In **Build from recordings**, the 60 minutes cover all the recordings together.
- Private, age-restricted, members-only, copy-protected, removed and region-blocked videos don't work. Neither do live streams until YouTube has the finished recording. Studio never signs in or uses your browser's cookies.
- YouTube sometimes refuses downloads from a connection. Try later or add a file.

## How it works

`Core/YouTubeAudio.cs` takes the video ID from the link and gives only that ID to yt-dlp. It asks for the AAC audio track in MP4, which Windows can read without FFmpeg. If there is none, it uses a small MP4 video that includes sound.

The audio goes in `%TEMP%\AccessRelayStudio.YouTubeAudio`. It is deleted when you remove it, clear the editor, build the voice, or close Studio. After a crash, leftovers older than a day are deleted the next time Studio starts.

The tools are in `%LOCALAPPDATA%\AccessRelayStudio\YouTubeAudio`. Delete that folder to remove them.

| Tool | Source | License | Version |
| --- | --- | --- | --- |
| yt-dlp | [Official releases](https://github.com/yt-dlp/yt-dlp/releases) | Unlicense. The Windows program includes GPLv3+ parts. | Newest. Checked against the release's own SHA-256 list. |
| Deno | [Official releases](https://github.com/denoland/deno/releases) | MIT | 2.9.10, pinned by SHA-256 in the code. |

YouTube changes often stop older yt-dlp versions from working. Studio looks for a new version once a week when a link is used, and after a failure it doesn't recognize. The checksum list comes from the same place as yt-dlp, so it catches a damaged download but not a compromised yt-dlp release.

## Checks

```powershell
dotnet run --project src/AccessRelayStudio/Verification -c Release -- --youtube-audio
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --youtube-audio
dotnet run --project src/AccessRelayStudio/Verification -c Release -- --youtube-audio-live <new folder>
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --youtube-audio-link <new folder> <link>
```

`--youtube-audio-live` downloads the real tools and asks YouTube for a video that does not exist. Only `--youtube-audio-link` downloads audio, and it deletes it afterwards. Give it a video you have permission to use.
