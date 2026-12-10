# Plan 006: Spike: find reliable Windows signals for 'a call started/ended'

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueCore/Audio/CallDetector.swift macos/Sources/CueCore/Audio/AudioProcessInspector.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: MED
- **Depends on**: plans/001-scaffold-windows-solution.md
- **Category**: direction
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

Cue auto-detects calls (banner "Start Cue?") and auto-ends sessions using per-app audio activity and
camera state. macOS exposes per-process "is running input/output" from Core Audio; Windows exposes audio
*sessions* per endpoint plus a privacy-store record of which app uses the mic/camera. Browsers are
the hard case: the audio comes from a utility process, and a tab playing YouTube looks like a call to a naive
detector. This spike records real signal timelines so the production detector (plan 017) is built on
evidence instead of guesses.

## Current state

### Repository facts (apply to every Windows-port plan)

- This repo is `gduplessy/cue-windows`, an unofficial Windows port of the MIT-licensed macOS app `maccman/cue`. The only git remote is `origin` = `https://github.com/gduplessy/cue-windows.git`. Never add `maccman/cue` as a remote you push to.
- The macOS app is Swift 6.2 (SwiftPM): `macos/Sources/CueCore` (logic), `macos/Sources/CueApp` (UI), `macos/Tests/CueCoreTests` (177 Swift Testing `@Test`s). These upstream files are the **behavioral spec** for the port. They must stay byte-for-byte untouched so upstream merges never conflict.
- All Windows code lives under `windows/` (C# / .NET 10, WPF). Layout:
  - `windows/Cue.sln`
  - `windows/src/Cue.Core/` — `net10.0`, pure logic ported 1:1 from `macos/Sources/CueCore`, no Windows APIs
  - `windows/src/Cue.Platform.Windows/` — `net10.0-windows`, Win32/WASAPI/process/OS integration
  - `windows/src/Cue.Speech/` — speech-to-text engine adapters
  - `windows/src/Cue.App/` — WPF app (tray, HUD, settings)
  - `windows/tests/Cue.Core.Tests/` — xUnit port of the Swift tests
  - `windows/tests/Cue.Platform.Tests/` — tests needing real devices; tagged `[Trait("Category","Device")]` and excluded from CI
  - `windows/spikes/` — throwaway Phase-0 console experiments (not in the main solution build)
- Background design doc: `docs/WINDOWS_PORT_PLAN.md` (sections cited as §N). This plan is authoritative for this task if they disagree.

- `macos/Sources/CueCore/Audio/AudioProcessInspector.swift` — the abstraction the detector consumes:
  ```swift
  public struct AudioProcessSnapshot: Sendable, Equatable {
      public let pid: pid_t; public let bundleID: String
      public let isRunningInput: Bool; public let isRunningOutput: Bool }
  public protocol AudioProcessInspecting: Sendable { func captureSnapshot() async -> AudioInspectionSnapshot }
  ```
  (`AudioInspectionSnapshot` also carries camera state; read the file for its exact fields.)
- `macos/Sources/CueCore/Audio/CallDetector.swift` — app families: *dedicated* call apps (Zoom, Teams, FaceTime, Webex, Around: mic input alone counts) vs *duplex* apps (Slack, Discord, Signal, WhatsApp, Telegram, browsers: need input AND (output OR camera)); denylist of dictation/recording tools; 2-poll debounce at a 2 s poll interval.
- Windows signals to evaluate:
  - `IAudioSessionManager2` on every active render **and** capture endpoint: `GetSessionEnumerator` → per session `IAudioSessionControl2::GetProcessId`, `GetState` (Active/Inactive/Expired); push via `RegisterSessionNotification` (call `GetSessionEnumerator` once first; MTA) and per-session `IAudioSessionEvents::OnStateChanged`.
  - Privacy store: `HKCU\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{microphone,webcam}\NonPackaged\<exe path with '\' replaced by '#'>` values `LastUsedTimeStart`/`LastUsedTimeStop` (FILETIME QWORD); "in use" ⇔ `LastUsedTimeStop == 0`. Packaged apps appear under `ConsentStore\<capability>\<PackageFamilyName>`. Push via `RegNotifyChangeKeyValue` on the subtree.
  - Window titles for a PID via `EnumWindows` + `GetWindowThreadProcessId` + `GetWindowTextW` (meeting names).

## Commands you will need

| Purpose | Command | Expected |
|---|---|---|
| Build | `dotnet build windows/spikes/DetectionSpike` | `0 Error(s)` |
| Run | `dotnet run --project windows/spikes/DetectionSpike -- --out <dir>` | writes `timeline.csv` until Ctrl+C |

## Scope

**In scope**: `windows/spikes/DetectionSpike/**`, its `FINDINGS.md`.
**Out of scope**: `windows/src/**`, upstream files.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/006-spike-call-detection`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Recorder
Log every signal change to `timeline.csv` with columns `utc, source (session|consent|window), endpoint, pid, exe, parentExe, state, detail`. For each session PID also resolve the parent process exe (browsers' audio runs in a child `--type=utility` process; record its command line marker). Print a one-line live summary to the console.
**Verify**: start the recorder, play a YouTube video in Chrome for 10 s, stop → `timeline.csv` contains a render-endpoint `Active` row for `chrome.exe`.

### Step 2: Scenario capture (operator-assisted)
Record one timeline per scenario (≥60 s, including join and hang-up). Mark rows you cannot run as `OPERATOR` with repro steps.

| # | Scenario | Expected classification |
|---|---|---|
| 1 | Teams (new) call, camera off | call |
| 2 | Zoom call, camera on | call |
| 3 | Google Meet in Chrome | call |
| 4 | Google Meet in Edge | call |
| 5 | Slack huddle | call |
| 6 | Discord voice channel | call |
| 7 | YouTube in Chrome, no mic | not a call |
| 8 | Windows Voice Access / dictation (Win+H) | not a call (denylist) |
| 9 | Voice Recorder app recording | not a call (denylist) |
| 10 | Zoom "waiting room" then join, then hang up | start at join, end at hang-up |

### Step 3: Analysis
For each scenario report: which signal fires first at start/end, latency vs. the real event, false positives, and whether browser calls are distinguishable from playback (capture-endpoint session for the browser + mic consent `LastUsedTimeStop==0`).
Draft the exe-name family table for Windows (dedicated: `ms-teams.exe`, `Zoom.exe`, `CptHost.exe`, Webex exes; duplex: `slack.exe`, `Discord.exe`, `Signal.exe`, `WhatsApp.exe`, `Telegram.exe`, `chrome.exe`, `msedge.exe`, `firefox.exe`, `brave.exe`, `Arc.exe`; denylist candidates) with the exact exe names observed.

### Step 4: Go/no-go
Recommend: push vs. poll (and the poll interval if any), and how to map Windows signals onto `AudioInspectionSnapshot` fields so the ported `CallDetector` logic can stay unchanged.
**Verify**: `Select-String windows/spikes/DetectionSpike/FINDINGS.md -Pattern "Go/no-go"` → 1 match.

## Test plan

Timelines + analysis in `FINDINGS.md`.

## Done criteria

- [ ] Spike builds; `FINDINGS.md` has all 10 scenarios filled, the family table, and Go/no-go
- [ ] Timelines are summarized, not committed raw if > 1 MB
- [ ] `plans/README.md` status row updated

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- Session enumeration returns no capture sessions for any app while a call is active — report; the mic signal must then come from the consent store only.

## Maintenance notes

- Plan 017 implements `LiveAudioProcessInspector` for Windows from these findings. App exe names change (e.g. Teams classic → new Teams); keep the family table data-driven.
