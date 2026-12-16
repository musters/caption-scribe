# Caption Scribe

Caption Scribe uses Windows OCR to read live captions or chat from a screen region you select.
It combines overlapping lines into a running transcript. It was designed for Microsoft Teams
and works with other apps that display capturable text. No account or meeting bot is required.

## Features

- **Live transcript** — follow the last 200 lines while capturing. When paused or idle,
  **Edit ▸ Show All Output** displays up to 10,000 lines. Save and Copy use the full transcript.
- **Timestamps** — optionally show the capture time at the first line and likely speaker names,
  or whenever the capture time changes to a new second.
- **Export** — save as `.txt` or `.md`. Optional cleanup corrects common OCR mistakes and
  collapses repeated speaker names. Copy puts plain text on the clipboard.
- **Tray controls** — play, pause, stop, start a new scribe, select or highlight a region,
  and toggle **Always on Top** (on by default). Optional launch at Windows sign-in starts
  in the tray. Launching the app again opens the existing window. If you move the executable,
  re-enable **Run Caption Scribe on startup** and save to register its new location.
- **Experimental extras** — save a PNG of names and avatars detected in the region, record
  playback, or include a microphone track. All three are off by default.

## Requirements

- Windows 10 or 11. The project targets Windows build 19041 and declares 18362 as its minimum
  supported platform version in [CaptionScribe.csproj](CaptionScribe.csproj).
- A Windows OCR language pack for one of your profile languages. Check **Time & language**
  in Windows Settings. Capture requires OCR even if you only want the audio.
- The [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) to build from source.
  You can install it with `winget install --id Microsoft.DotNet.SDK.8 -e`.

## Build & run

Run these commands in PowerShell from the repository root.

```powershell
dotnet build
dotnet test
dotnet run --project CaptionScribe.csproj
```

You can also open `CaptionScribe.sln` in Visual Studio 2022 and press **F5**.

## Usage

1. Turn on live captions in your meeting app. Keep them visible and uncovered.
2. Click **Select** or the region readout and drag a box around the caption area on any monitor.
   Use **Highlight** to check the selection.
3. Press **Play** or **Space** to start. **Pause** keeps the current scribe available to resume.
   Closing the window hides it in the tray and leaves capture running. Use **Exit** to quit.
4. **Save Scribe** exports without stopping capture. **Stop** pauses capture and offers to save
   if there is text or recorded audio. Cancelling leaves the scribe paused. Stop clears it
   only after all requested files and the final autosave succeed. If a transcript, audio
   or participant image fails to save, resolve the warning and retry with **Save Scribe**.

Save takes a snapshot of the transcript, audio and participants before opening the dialogs.
New captions and audio continue into the live scribe. Before writing, Caption Scribe lists
existing files it may replace, including grouped files, images and possible audio fallbacks.
Decline to keep those files unchanged.

For better OCR, enlarge the captions in the source app and select just the caption lines.
Large or very wide regions are scaled to fit the Windows OCR limits. **Settings ▸ Capture
Diagnostics** can help identify a capture-protected window. After five consecutive capture errors,
check the region and press **Play** to resume.

## Meeting audio (experimental)

Enable **Settings ▸ Capture Audio** to record playback alongside captions. OCR remains the
source of the transcript. The app looks for a Teams window owned by `ms-teams` or `Teams`.
If it cannot find or open that process, it records the default playback device, which can
include notifications and other apps. Check the status bar for the active source.

**Record microphone** adds a separate track and requires Capture Audio. Windows controls desktop
microphone access under **Microphone** in its privacy settings. There is no in-app permission prompt.
If access is denied, playback and OCR can continue. The status bar and meter reflect activity
across both sources. **Audio unavailable** can indicate a playback failure or three minutes
without initial sound when the mic is inactive.

Turning off Capture Audio stops the recording clock. Resuming adds 750 ms of silence.
**Only capture while Teams is in front of the region** affects OCR only. Use **Pause** to stop
both OCR and recording.

Save mixes the available tracks into MP3, with M4A and then WAV as fallbacks. You can group the
outputs in a meeting folder. Each recording stream rolls over at 1 GiB of PCM. Keep numbered
WAV parts together if Windows cannot encode a single file. With recorded audio and no recognized
text, Save and Stop can export audio alone.

## Autosave and recovery

Use a dedicated autosave folder. The default is `%APPDATA%\CaptionScribe\autosave`.
**About ▸ About** shows the current transcript path. A folder change takes effect on the next
scribe or app launch. Keep exports elsewhere. Cleanup recognizes timestamped autosave names
such as `scribe-20261020-143000.txt`, their audio parts and temporary export filenames.

- Text autosave runs every minute by default. Periodic saves and Pause hold back the latest
  20 lines for OCR revisions. A short scribe may have no text file yet. Clear, New Scribe and
  normal Exit attempt a final flush. If that write fails during Clear or New Scribe, the
  current scribe stays available. Check the folder and free space, then retry. Windows logoff
  allows up to one second for cleanup.
- Playback and microphone audio use separate WAV files. At startup the app attempts to repair
  incomplete WAV headers and removes autosave WAVs older than seven days and temporary audio
  exports older than one day. Optional text cleanup removes transcripts older than 30 days.
- A manual launch offers cleanup when the combined transcript and WAV count exceeds the
  configured threshold (500 by default) or their size reaches 1 GiB. Sign-in launches skip
  the prompt. **Clear…** in the Settings dialog preserves the current scribe and its audio parts.
- Retained WAVs and temporary audio exports share a 10 GB budget by default (1–1000 GB).
  A warning appears at 90%. At the limit, audio stops and captions continue. Free space or
  raise the budget, then pause and press Play. Save can export a closed single track directly
  if a temporary copy would exceed the budget.

## Privacy

Caption Scribe processes screen pixels and audio locally and has no third-party runtime packages.
The app does not upload recordings or transcripts. Folder sync and clipboard sharing depend on
your PC's configuration. Logs are under `%APPDATA%\CaptionScribe\logs` and rotate at 10 MiB
with up to ten files retained.

## Tests

Run `dotnet test` from the repository root. The xUnit suite covers transcript processing,
settings, view models, OCR pixel conversion, bitmap reuse, startup registration, participants
and audio capture and export. To include the optional large WAV test, set
`$env:CAPTIONSCRIBE_TEST_LARGE_WAV='1'` first. Allow more than 4 GB free in the temporary folder.

## Project layout

- `Core/` — MVVM infrastructure, logging, Win32 interop, tray and single-instance handling.
- `Models/` — settings, capture region, participants and transcript data.
- `Services/` — capture, OCR, transcript processing, participants, audio, autosave and export.
- `ViewModels/` — window state, commands and export workflow.
- `Views/` — WPF windows and WinForms overlays.
- `CaptionScribe.Tests/` — xUnit tests.
- [Backlog](docs/BACKLOG.md) — open issues and completed work.

## License

[MIT](LICENSE) © 2026 Musters Consulting
