# Spike 006 findings: Windows signals for "a call started/ended"

Plan: `plans/006-spike-call-detection.md`. Machine: Windows 11 Pro 26100.9711 (cumulative update KB5127690
installed 2026-10-14), .NET SDK 10.0.404, NAudio.Wasapi 2.2.1. Runs: 2026-12-07 UTC.

**Headline:** per-process WASAPI audio sessions work well, and they are the signal to build on. The
consent-store registry signal that the plan assumed is **dead on this build**: Windows no longer writes
`LastUsedTimeStart/Stop`. Mic "in use" must therefore come from capture-endpoint sessions. Camera state
needs a different API (see the recommendation at the end).

## How to run

```powershell
dotnet run --project windows/spikes/DetectionSpike -- --out <dir> [--poll-ms 250] [--duration <s>] [--redact-titles] [--quiet]
```

- This writes `<dir>\timeline.csv` with the columns `utc, source (session|consent|window), endpoint, pid, exe, parentExe, state, detail`. It runs until Ctrl+C or until `--duration` ends.
- The console prints a one-line summary each time the state changes: active render/capture sessions and the exes holding the mic and camera.
- `detail` holds `via=push|poll|initial`. For new sessions it also holds `marker=--type=… --utility-sub-type=…`, the Chromium/Electron child marker, plus `root=<same-exe ancestor>` and `sid=<session-identifier tail>`.
- `--redact-titles` replaces window titles with `<redacted HASH len=N>`. Use it whenever a timeline might be shared.
- Helper modes: `--play-tone <s>` plays a quiet 440 Hz tone from this process, and `--capture <s>` opens the default mic and discards the samples.
- `selftest.ps1 -Out <dir>` runs the recorder and drives the self-drivable scenarios. It also writes `markers.csv` with ground-truth event times. Browsers run in throwaway `--user-data-dir` profiles, using `assets/playback.html` (playback with no mic) and `assets/fakecall.html` (getUserMedia plus remote-audio playback, then "hang up" with the tab left open).
- Each loop iteration runs `sessions.Poll` (median 16 ms, p95 76 ms over 9 active endpoints) and a registry scan of the consent store (median 28 ms). Both costs are printed on exit.

Raw timelines are not committed: they contain session rows from unrelated apps and the user's own window titles. The excerpts below are summaries, with unrelated processes redacted.

## Key observations

1. **Consent store is not updated any more (blocker for that signal).**
   - On this machine, the newest `LastUsedTimeStart/Stop` value anywhere under `HKCU\…\CapabilityAccessManager\ConsentStore` is from 2026-10-14 05:03 UTC. That is the day KB5127690 was installed.
   - Since then, mic use by `DetectionSpike.exe` (`--capture`), `chrome.exe` and `msedge.exe` (getUserMedia) created **no** entry and changed **no** value. `msedge.exe` has never had an entry.
   - HKLM has no in-use values either. The likely new home, `C:\ProgramData\Microsoft\Windows\CapabilityAccessManager\`, denies access to a standard user.
   - Both recorded runs contain 0 `consent` rows, while capture sessions are clearly Active.
   - The recorder still watches the registry (push via `RegNotifyChangeKeyValue`, plus polling), so the operator can confirm this on other builds.
   - Consequence: this is the inverse of the plan's STOP condition. Capture sessions work and the consent store does not. The mic signal must come from **capture sessions only**.
   - The consent store keeps two uses: on older builds, and as historical evidence of exe names. Each versioned install folder gets its own key (for example `…\app-1.0.x\Discord.exe`), so match on the **exe file name**, never on the path.
2. **Capture sessions identify the process that holds the mic, with sub-second push latency.**
   - Self-test (`--capture 8`): session `Active` 0.7 s after the launch marker (including .NET start-up), and `Expired` before the end marker.
   - Chrome and Edge getUserMedia: a capture session appears on the utility process `--type=utility --utility-sub-type=audio.mojom.AudioService`, the same PID that owns the render session. It goes `Active` when the mic opens and `Inactive` about 0.1–0.5 s after the tracks stop. The tab stays open.
   - The session stays in the enumeration as `Inactive` until the audio-service process exits, so **use `State == Active`, not session presence**.
3. **Render sessions are a noisy "output" signal for browsers.**
   - After the page paused, Chrome kept its render session `Active` (silent) for more than 10 s, and after hang-up until the browser closed.
   - `IAudioMeterInformation` peak makes the difference: the `Audible`/`Silent` rows.
   - This is harmless for duplex rules, because they also require input. It does mean "output Active" does not mean "someone is talking".
4. **Browsers are distinguishable: playback vs. call.**
   - Playback (scenario 7) produces only a render session on the audio-service PID.
   - A web call adds an `Active` **capture** session on the same PID.
   - Tabs cannot be told apart, because one audio-service process serves every tab of a profile. Any mic use in a browser with output open looks like a call. macOS has the same limitation.
5. **Exe attribution is direct.**
   - Browser audio runs in a child that has the **same exe name** (`chrome.exe`, `msedge.exe`). Matching on the session PID's exe name is therefore enough; the parent walk is not needed.
   - The session-identifier tail (`chrome.exe%b{…}`) also carries the exe name, so attribution does not need WMI.
   - Open question (operator): whether new Teams and WhatsApp (WebView2-based) own their sessions as `ms-teams.exe` / `WhatsApp.Root.exe`, or as a `msedgewebview2.exe` child. The `parentExe` column answers this. If the owner is `msedgewebview2.exe`, attribute it through the parent.
6. **Push vs. poll.**
   - `IAudioSessionNotification::OnSessionCreated` and `IAudioSessionEvents::OnStateChanged` delivered every transition, in under 1 s.
   - In a 250 ms race, poll won once (Edge capture-session creation was observed by enumeration before the queued push event drained). Push missed nothing that mattered.
   - **Hazard found:** run 1 deadlocked. A session callback blocked on a lock that the poll thread held while it was inside `RefreshSessions()`, and the audio service serialises callbacks against session-manager calls. Fix: callbacks only enqueue; never block or call session-manager APIs inside them.
7. **Many endpoints exist.**
   - This machine has 7 active render endpoints and 2 active capture endpoints: Bluetooth headset, Steam virtual devices, HDMI, S/PDIF.
   - Calls can use a non-default mic, so every *active* capture endpoint must be enumerated, and endpoints re-scanned on device change (`IMMNotificationClient`; in NAudio 3.x `MMDeviceEnumerator.CreateNotificationClient`).
8. **Background noise to filter.**
   - The system-sounds session (PID 0, `IsSystemSoundsSession`).
   - `TextInputHost.exe` and `steam.exe` permanently hold `Inactive` render and capture sessions.
   - Cue's own process: when plan 015 opens the mic and process loopback, Cue will have its own capture session, so exclude the own PID, as the Swift code excludes `ownBundleID`.
   - During the runs, sibling spikes (`AudioCaptureSpike.exe`, plus an `osk.exe` session) were active and appear in the timeline as unrelated sessions.

### Self-test timeline (run 2, seconds from first marker, unrelated rows removed)

| t (s) | Ground truth | Signal row |
|---|---|---|
| 0.00 / 8.97 | tone process start / exit | render `Active` (initial scan) / `Expired` 8.97 (push) |
| 13.05 | `--capture 8` launched | capture `Active` 13.77 (push OnSessionCreated) |
| 21.99 | capture process exited | capture `Expired` 21.97 (push), `Gone` 22.12 (poll) |
| 26.11 | Chrome (isolated profile) opens playback page | render `Inactive`→`Active` 29.89/30.58 (push), `Audible` 33.05; **no capture session** |
| ~38 | page pauses audio | `Silent` 43.21; render session stays **`Active`** |
| 44.51 | fake-call page opened | capture `Inactive` 47.98 → `Active` 49.10 (push) on the same audio-service PID; render `Active` |
| ~64.1 | hang-up (tracks stopped, tab open) | capture `Inactive` 64.53 (push); render stays `Active`, `Silent` 66.94 |
| 68.35 | browser closed | render `Expired` 70.44 (push); both sessions `Gone` ~70.5–70.9 |
| 75.33 | Edge playback page | render `Active` 79.14 (push OnSessionCreated); no capture |
| 93.80 | Edge fake call | capture created 95.60 (poll won the race), `Active` 95.64 (push) |
| ~110.6 | hang-up | capture `Inactive` 110.71 (push) |
| 117.32 | Edge closed | capture `Expired` 119.02 (push), `Gone` 119.08 |

Window titles: the browser's root PID (`root=chrome.exe#…`, not the audio PID) carries the page title. The redacted hash changed exactly when the fake-call window opened and when it changed title to "hung up". Meeting names for browsers therefore come from the root PID's windows.

## Scenarios

Status: PASS = run here and classified as expected. OPERATOR = needs a meeting app or account, or driving OS UI on the user's behalf. Run the recorder during the scenario, ≥60 s including join and hang-up:
`dotnet run --project windows/spikes/DetectionSpike -- --out timelines\<n>-<name> --redact-titles`, and note the wall-clock times of join and hang-up.

| # | Scenario | Expected | Status | Result / repro steps |
|---|---|---|---|---|
| 1 | Teams (new) call, camera off | call | OPERATOR | Start the recorder, start a Teams call (Meet now) with the camera off, talk for 30 s, hang up, wait 15 s, Ctrl+C. Check: a capture session `Active` on `ms-teams.exe` **or** on a `msedgewebview2.exe` whose `parentExe` is `ms-teams.exe` (decides family attribution); end = capture `Inactive`/`Expired` at hang-up. Teams is packaged (`MSTeams_8wekyb3d8bbwe`). |
| 2 | Zoom call, camera on | call | OPERATOR | Start the recorder, join a Zoom test meeting (zoom.us/test) with the camera on, 30 s, leave, wait 15 s. Check: the capture session is owned by `Zoom.exe` (or by the `CptHost.exe`/`aomhost64.exe` helpers); no `consent` webcam row is expected (consent store dead, see observation 1), so camera state stays unverified. Note whether the camera light was on, for plan 017's camera source. |
| 3 | Google Meet in Chrome | call | OPERATOR (proxy PASS) | Proxy: `fakecall.html` in Chrome gave a capture session `Active` on the `chrome.exe` audio-service utility PID, ending within ~0.5 s of hang-up (timeline above). Operator: in your normal Chrome, open meet.new, join, 30 s, leave (tab open 15 s), close the tab. Confirm the same pattern, and that the root-PID window title shows the Meet name. |
| 4 | Google Meet in Edge | call | OPERATOR (proxy PASS) | Proxy: same as #3 with `msedge.exe` (timeline above). Operator: same steps in Edge. |
| 5 | Slack huddle | call | OPERATOR | Start the recorder, start a huddle in any channel, 30 s, leave, wait 15 s. Check: a capture session on `slack.exe` (an Electron child with `marker=--type=utility …`, or the main process) plus a render `Active` session; end on leaving the huddle while Slack stays open. |
| 6 | Discord voice channel | call | OPERATOR | Start the recorder, join a voice channel, 30 s, disconnect, wait 15 s. Check: the capture session belongs to `Discord.exe`. Discord keeps the mic open while connected even when muted or idle; record whether the session goes `Inactive` on mute. |
| 7 | YouTube in Chrome, no mic | not a call | PASS (proxy) | `playback.html` (an `<audio>` element in an isolated Chrome profile) produced only a render session (`chrome.exe`, `--utility-sub-type=audio.mojom.AudioService`), and **no capture session** → duplex rule fails → not a call. During the run, the user's own Chrome showed the same shape for unrelated tab audio: render `Active`/`Audible`, no capture. Step 1 verification (a render `Active` row for `chrome.exe`) is met. Operator may repeat with a real youtube.com video. |
| 8 | Windows dictation (Win+H) / Voice Access | not a call (denylist) | OPERATOR | Start the recorder, focus Notepad, press Win+H, dictate 15 s, close the voice-typing bar; then start Voice Access (`VoiceAccess.exe`) for 15 s. Expected: the capture session is on `TextInputHost.exe` (it already holds an `Inactive` capture session at rest; its consent identity is the packaged `MicrosoftWindows.Client.CBS_cw5n1h2txyewy`), and then on `VoiceAccess.exe`. Both must be denylisted. |
| 9 | Voice Recorder app recording | not a call (denylist) | OPERATOR | Start the recorder, open Sound Recorder (`SoundRec.exe`, package `Microsoft.WindowsSoundRecorder_8wekyb3d8bbwe`), record 20 s, stop. Expected: a capture session `Active` on `SoundRec.exe` with no render activity → not a call (also denylisted). |
| 10 | Zoom waiting room → join → hang up | start at join, end at hang-up | OPERATOR | Needs a second account as host with the waiting room enabled. Start the recorder, join as guest (waiting room) for 30 s, have the host admit you, talk 30 s, leave. Record the three wall-clock times. Check: whether Zoom opens the mic (capture `Active`) **in the waiting room** (that would start detection too early) or only on admission; end = capture `Inactive`/`Expired` at leave. |

## Windows exe family table (draft for plan 017; keep it data-driven)

"Observed" means seen on this machine (installed binaries, package manifests, consent-store history, or recorder sessions). "Documented" means the vendor's known exe name, not seen here.

| Family | Kind | Exe names (match on file name, case-insensitive) | Evidence |
|---|---|---|---|
| Microsoft Teams (new) | dedicated | `ms-teams.exe` (package `MSTeams_8wekyb3d8bbwe`); possibly audio via `msedgewebview2.exe` child | Observed (manifest, consent history); session owner OPERATOR #1 |
| Microsoft Teams (classic) | dedicated | `Teams.exe` | Documented (retired product) |
| Zoom | dedicated | `Zoom.exe`, `CptHost.exe` (share host), `aomhost64.exe`, `airhost.exe`, `Zoom_launcher.exe` | Observed in `%APPDATA%\Zoom\bin`; `Zoom.exe` in mic/cam consent history |
| Webex | dedicated | `CiscoCollabHost.exe`, `webexmta.exe`, `atmgr.exe`, `CiscoWebexStart.exe` | Documented |
| Slack | duplex | `slack.exe` (Electron; versioned `app-x.y.z` folders) | Observed (install, mic/cam consent history) |
| Discord | duplex | `Discord.exe` (Electron; versioned folders), also `DiscordPTB.exe`, `DiscordCanary.exe` | Observed `Discord.exe` (consent history) |
| Signal | duplex | `Signal.exe` | Documented |
| WhatsApp | duplex | `WhatsApp.Root.exe` (package `5319275A.WhatsAppDesktop_cv1g1gvanyjgm`), legacy `WhatsApp.exe` | Observed (manifest), **not** `WhatsApp.exe` as the plan assumed |
| Telegram | duplex | `Telegram.exe` | Documented |
| Chrome | duplex | `chrome.exe` (audio in `--type=utility --utility-sub-type=audio.mojom.AudioService` child) | Observed (sessions) |
| Edge | duplex | `msedge.exe` (same utility-child pattern) | Observed (sessions) |
| Firefox | duplex | `firefox.exe` (audio in a `firefox.exe` child) | Documented |
| Brave / Arc / Zen / Opera / Vivaldi | duplex | `brave.exe`, `Arc.exe`, `zen.exe`, `opera.exe`, `vivaldi.exe` | Documented |
| WebView2 host | resolve via parent | `msedgewebview2.exe`: attribute to the parent's family; ignore when the parent is unknown | Observed (consent history) |
| Denylist: OS dictation/voice | denylist | `TextInputHost.exe` (Win+H voice typing), `VoiceAccess.exe`, `SpeechUXWiz.exe` | Observed |
| Denylist: recorders/DAW/streaming | denylist | `SoundRec.exe`, `Audacity.exe`, `obs64.exe`, `ffmpeg.exe` | `SoundRec.exe`, `ffmpeg.exe` observed; others documented |
| Denylist: third-party dictation | denylist | `Wispr Flow.exe` (mac `wispr`), plus `whisper`/`dictat`/`speech` substrings carried over from Swift | Observed `Wispr Flow.exe` |
| Denylist candidates: meeting note-takers / assistants | denylist (they open the mic *during* calls and must neither trigger a call nor be picked over the real app) | e.g. `Granola.exe`, `cluely.exe`, `Poised.exe` | Candidates; validate per product |
| Self | exclude | Cue's own PID (and `DetectionSpike.exe` / `AudioCaptureSpike.exe` in dev) | n/a |

## Go/no-go

**GO.** Build `LiveAudioProcessInspector` for Windows (plan 017) on WASAPI session enumeration, with these decisions:

- **Poll, not push, as the source of truth:** a **2 s poll** of `IAudioSessionManager2::GetSessionEnumerator` across all active render and capture endpoints.
  - This matches `CallDetector`'s 2 s interval and 2-poll debounce, so the ported state machine stays unchanged.
  - The cost is negligible: median 16 ms per full enumeration over 9 endpoints.
  - Push (`OnSessionCreated` / `OnStateChanged`) works with sub-second latency. It is optional, as a "poll now" nudge to cut start latency, and only if its callbacks are enqueue-only (deadlock observed otherwise).
  - Re-scan endpoints on `IMMNotificationClient` device events, or every poll.
- **Mapping onto `AudioInspectionSnapshot`, with no change to the detector logic:**
  - `processes`: one `AudioProcessSnapshot` per PID that owns at least one session, excluding PID 0 / system sounds and the own PID.
    - `bundleID` := the lower-cased exe file name. Resolve it from the session PID with `QueryFullProcessImageName`, or from the session-identifier tail. For `msedgewebview2.exe`, use the parent's exe name.
    - `isRunningInput` := any **capture**-endpoint session for that PID with `State == Active`.
    - `isRunningOutput` := any **render**-endpoint session for that PID with `State == Active`.
    - Use `nil` when enumeration throws (device invalidated / `AUDCLNT_E_*`), mirroring the Swift "transient IPC error".
  - Family table: port `AppFamily` with Windows exe-name prefixes (table above) in place of bundle IDs. Chromium-style utility children need no special case, because they share the browser's exe name. Carry the denylist substrings over and add the Windows names above.
  - `cameraHot`: the consent store cannot supply it on current Windows 11. Return `nil` until a camera source exists; `CallDetector` already treats `nil` as "use last known", default false.
    - Effect: duplex apps need input + output, which every real call has. Dedicated apps need input only.
    - For camera, evaluate `MFCreateSensorActivityMonitor` (`IMFSensorActivitiesReportCallback`, Windows 10 1809+, per-process camera streaming state, push-based) in plan 017. Verify it during OPERATOR scenario #2.
- **Drop the consent store as a live signal.** Keep a read-only fallback only if a future build writes it again: cheap, and the recorder logs whether it fires.
- **Window titles:** take them from the family's **root** process (for browsers, the same-exe ancestor of the audio PID), via `EnumWindows`/`GetWindowTextW`. Only fetch them when a call is detected, and never log them unredacted.
- **Open risks for the OPERATOR runs:**
  - (a) Teams/WhatsApp session ownership by a WebView2 child (#1).
  - (b) Zoom opening the mic in the waiting room (#10). If it does, start detection early, as on macOS.
  - (c) Discord holding the mic while idle in a channel (#6). Expected to count as a call, as on macOS.
