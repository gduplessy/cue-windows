# Visual Intelligence for Windows

Plans 070–073 add an optional review window to the Windows tray app. This is a local preview. Use authorized recordings and obtain permission before live capture. The review window and its dialogs are visible when sharing a screen. Stealth applies separately to Cue's HUD.

## Getting started

1. Build the Windows solution and open **Visual Intelligence…** from the tray. This module targets Windows x64. The runtime needs uv on PATH for first-time setup. Cue's existing audio workflow does not depend on it.
2. Choose **Set up local models**. After confirmation, Cue uses uv to provision Python 3.12 and the frozen dependencies in `%LOCALAPPDATA%\Cue\Vision\runtime`. Google Face Landmarker and Pose Landmarker Lite are downloaded separately and checked against the SHA-256 digests in the installer. The scripts and lockfile ship beside the app. Model and Python binaries are not bundled. Use Cue's speech settings to install English Zipformer for recorded transcripts.
3. Choose **Open recording**. Use a local H.264/AAC MP4 up to two hours for the most predictable playback. PyAV can analyze some files that the installed Windows playback codecs cannot display. Choose another local file or transcode to MP4 if playback fails. Stop cancels analysis and leaves partial results in memory.
4. Click a transcript row, event, waveform or slider to seek. The teal line shows a smile movement coefficient. Blue shows audio level. Gold marks event onsets. The face marker follows the nose. A label points to the tracked face during a movement. Tracking gaps are explicit.
5. For **Live window**, first start an active Cue call. Select the other application's main window, then the whole window or one quadrant of a 2 × 2 grid. Cue captures the selected window with Windows Graphics Capture and crops before inference. A quadrant stays in place even if participants move. Use a single speaker view. No identity tracking or automatic speaker association is performed. A window can include notifications, shared slides or other people.
6. Stop from the HUD strip or review window. Closing the target or review, pending automatic end, leaving the active call, 12 seconds without incoming frames or the two-hour limit ends capture. Another explicit start is required. Live audio continues to use the existing call's audio scope independently of video. The review's live audio meter, quiet intervals and pitch are based on remote audio. Live transcript text can include both sides and is timestamped on delivery, so recognition latency affects alignment.
7. **Local suggestion** uses a recent movement and requires nearby speech. **Ask AI…** previews the text before sending it to Cue's configured fast coach. Only completed speech and measurements from up to 30 preceding seconds are considered. Review the excerpt for sensitive information. CLI and provider retention rules still apply. No image or audio is attached. Cue suppresses its own optional exchange trace for these requests. Ordinary live coaching, call exports and memory follow the existing call settings.
8. **Save** is opt-in. Name the review, then select **History** to reopen, delete, or select two reviews and compare. Each file is encrypted with current-user DPAPI under `%LOCALAPPDATA%\Cue\Vision\History`. Files contain the name, save date, duration, tracking time, transcript, event timing, amplitude and pitch estimates. Cue stores no media, source path or face coordinates in history. Reopened reviews support timestamp navigation without video playback. Deleting a review removes its file and leaves any current in-memory view and original recording alone.

## Interpretation and limits

- MediaPipe samples at most eight times a second for recordings and about six for live windows. Pose is sampled less often. Detection thresholds and cooldowns are heuristics. Multiple detected faces or loss of tracking suppress face events. Changes in camera, lighting, angle, compression or participant layout can create false signals.
- Head motion, eye movement, smile movement and posture are observations. They cannot establish intent, honesty, attention, agreement or emotional state. Audio may come from another person. Verify against the speech and video.
- Pitch uses short-window autocorrelation. Pace is approximate across voices, based on completed transcript segments over a rolling 30 seconds. Quiet intervals are low level periods of at least 1.2 seconds. History reports word count and quiet intervals per session minute and movement events per tracked minute. Missing exposure is unavailable. Compare recordings with similar conditions.
- The two-hour limit bounds the working set. Archive files are limited to 16 MiB. No raw audio or video is copied to disk by the analyzer. Stop and close the review to release unsaved results. The optional runtime is shared across builds under the same data root.

## Verification

Run from the Windows solution directory. The device filter opens controlled WPF windows and uses a short, authorized, single-face MP4 with English speech. It can provision the local runtime if missing.

```powershell
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
$env:CUE_VISION_CLIP = 'C:\QA\speaker.mp4'
dotnet test tests/Cue.App.Tests -c Release --no-build --filter "FullyQualifiedName~VisionTests&Category=Device"
dotnet format Cue.sln --verify-no-changes
```

The device checks cover real decoding, transcription, timestamp seeking, advancing muted playback, capture of a test window, closure and simulated call end. Backend tests use a recording test double. Before public release, validate permissioned Zoom and Teams sessions, long recordings, performance under simultaneous speech load, a real signed-in CLI, and clean-machine installation. Windows ARM64 support for the optional Python stack remains unverified.
