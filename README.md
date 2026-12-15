# Caption Scribe

Caption Scribe captures live captions from meetings and conversations using on-screen OCR and stitches
them into a running, timestamped transcript. Everything runs locally on your PC — no cloud services, no
meeting bot, no accounts.

It was built primarily for Microsoft Teams live captions, but it works with any application whose captions
render on screen.

## Features

- **Live caption capture** — point it at a screen region and it OCRs the captions on an interval,
  de-duplicating and stitching the scrolling text into one continuous transcript.
- **Timestamps** — optional, either per line or only at the start of each speaker's turn.
- **Autosave** — periodically appends finalized lines to a rolling file, so a crash loses very little. The startup cache prompt shows combined transcript and audio size and appears above the configured file count or 1 GiB.
- **Save & clean up** — export to `.txt`/`.md`, with an optional cleanup pass that fixes common OCR
  mistakes (e.g. `f`→`t` misreads) and collapses repeated speaker names.
- **Region tools** — drag-select a capture region on any monitor, highlight it, and re-select quickly.
- **System tray** — runs minimized to the tray; Play, Pause, Stop, and New Scribe from the
  right-click menu, or the same controls in the main window.
- **Run on startup** — optional; launches in the tray when you sign in to Windows. A later
  double-click reuses the running instance.
- **Participants image (experimental)** — optionally builds a PNG of meeting participants (avatar + name)
  from the captured region. Off by default; enable it under **Settings**.
- **Meeting audio (experimental)** — optionally records meeting playback (Teams process loopback when the
  Teams window is found, otherwise the default playback device) into a crash-safe WAV in the autosave folder.
  Optional microphone recording is a separate stream. Microphone access follows Windows **Settings ▸ Privacy &
  security ▸ Microphone ▸ Let desktop apps access your microphone**; there is no in-app consent prompt. If access
  is disabled, captions and loopback continue. Off by default. Status and a small meter show when audio is recording.
  Pause inserts a 750 ms gap on resume. If Teams capture fails, the default playback device may include other apps.
  **Audio unavailable** can indicate a failed device or three minutes without any initial sound.
  Stop/Save mixes playback and mic into an MP3 beside the transcript, with M4A and then WAV as fallbacks.
  Long recordings roll over at 1 GiB per stream. If Windows cannot encode one file, keep all numbered WAV parts
  together. You can group the transcript and audio in a meeting folder.
  If no caption text was recognized, Save and Stop can export audio alone. If audio export fails or omits
  a track, Stop keeps the scribe available. Use **Save Scribe** to retry after resolving the warning.
  Turning off Capture Audio stops the recording clock until you turn it back on.
- **Audio disk budget (GB)** — Settings defaults to 10 GB (1–1000 GB). Retained autosave WAVs, microphone
  recordings and temporary export WAVs share the budget. The status bar says **Audio disk budget almost full**
  at 90%. At the limit, **Audio stopped** shows the reason and captions continue. Free space in the autosave
  folder or raise the budget, then pause and press Play. Reaching the budget never deletes recordings.
  Startup removes autosave WAVs older than seven days and temporary exports older than one day.
  The 1 GiB startup prompt is separate. When space is tight, Save can export a closed single stream directly.
  If a snapshot or mix cannot fit, Save warns you and keeps the transcript and original autosaves.
  **Settings ▸ Clear autosave folder** protects the current transcript and its playback and microphone parts.
- **Exit and logs** — normal Exit waits for the final autosave. Windows logoff allows up to one second for
  shutdown cleanup. Logs rotate at 10 MiB per file and retain up to ten files.
- **No cloud dependencies** — capture, OCR, and storage all happen on this PC.

## Requirements

- Windows 10, build 19041 (2004) or later, Windows 11
- [.NET 8 SDK]
   - Install via winget (quiet, command-line): `winget install --id Microsoft.DotNet.SDK.8 -e`
     Or download and run installer from: https://dotnet.microsoft.com/download/dotnet/8.0
- A Windows OCR language pack (**Settings ▸ Time & language ▸ Language & region**). Most English installs
  already include one.

## Build & run

```powershell
# from the repository root
dotnet build
dotnet run --project CaptionScribe.csproj
```

Or open `CaptionScribe.sln` in Visual Studio 2022 and press **F5**.

## Usage

1. In your meeting app (e.g. Teams), turn on **live captions**.
2. In Caption Scribe, pick a capture region — the **Select** toolbar button, **Settings ▸ Select Capture
   Region**, or click the region readout at the top — then drag a box over the caption area (any monitor).
3. Start capturing: the **Play** button, **Space**, the centre prompt, **File ▸ Active**, or tray **Play**.
   The transcript fills in live. **Pause** stops capture without saving; **Stop** clears the scribe once saving succeeds.
4. Use **Save** or **Stop** to choose a meeting title and destination. A transcript also offers a cleanup pass.

**Tips for accuracy:** increase the caption font size in the source app, draw the region snugly around just
the caption lines, and raise the **Upscale factor** (Settings) if lines are being missed. Very large regions
are scaled down before OCR. If capture pauses after repeated errors, check the region and press Play.

While capturing, the window shows the last 200 lines. **Show All Output** (when idle or paused) shows up to
10,000 lines; the full transcript is always saved.

## Settings

**Always on Top** keeps the main window above other windows and defaults to on. Change it in
Settings and click Save, or right-click the tray icon and select **Always on Top** to toggle it
immediately. Both controls save the `AlwaysOnTop` preference in your user settings.

Defaults live in [`appsettings.json`](appsettings.json); your changes are saved per-user under
`%APPDATA%\CaptionScribe\settings.json`. Notable settings include run on startup (tray at Windows sign-in),
the capture interval, upscale factor, OCR enhancement, timestamps, autosave interval/folder, default save
folder, the experimental participants capture, and experimental meeting-audio capture (off by default).

## Tests

```powershell
dotnet test
```

The suite has unit tests covering transcript aggregation/formatting/cleanup, settings, view-models, OCR
pixel conversion, frame-buffer pooling, startup registration, participant collection and audio capture/export.
Set `$env:CAPTIONSCRIBE_TEST_LARGE_WAV='1'` before `dotnet test` to include the optional 4 GB WAV test.
It needs at least 4 GB free in the temporary folder.

## Project layout

- `Core/` — cross-cutting infrastructure: `Mvvm`, `Logging`, `Interop` (Win32), `Shell` (tray).
- `Models/` — settings and transcript data types.
- `Services/` — capture, OCR, transcript aggregation/cleanup, autosave, and participants.
- `ViewModels/` — MVVM view-models.
- `Views/` — WPF windows and WinForms overlays.
- `CaptionScribe.Tests/` — xUnit tests.

## Privacy

Caption Scribe reads pixels from a screen region you choose and runs OCR locally (Windows OCR). Transcripts
are written only to folders you pick (or the per-user autosave folder). Nothing is sent off the machine.
The app has no third-party runtime packages.

## License

[MIT](LICENSE) © 2026 Musters Consulting
