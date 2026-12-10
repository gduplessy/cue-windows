# Plan 003: Spike: verify the HUD can be hidden from screen sharing

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueApp/HUDPanel.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: S
- **Risk**: MED
- **Depends on**: plans/001-scaffold-windows-solution.md
- **Category**: direction
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

Cue's "Stealth" mode hides the coaching HUD from screen shares and recordings (macOS
`NSWindow.sharingType = .none`). On Windows the equivalent is `SetWindowDisplayAffinity(hwnd,
WDA_EXCLUDEFROMCAPTURE)`, but its behavior varies by capture method and window style (layered/transparent
windows, WPF's own window chrome). A user whose coach notes leak into a shared screen has a serious problem,
so this must be proven per app before building the HUD.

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

- macOS reference: `macos/Sources/CueApp/HUDPanel.swift` — `StealthFloatingPanel` is a non-activating, floating, all-Spaces panel; Stealth toggles `sharingType`.
- Windows APIs: `SetWindowDisplayAffinity` / `GetWindowDisplayAffinity` (`user32`), `WDA_EXCLUDEFROMCAPTURE = 0x11` (Windows 10 2004+), fallback `WDA_MONITOR = 0x01` (shows black instead of hiding). Extended styles `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST` via `SetWindowLongPtr(GWL_EXSTYLE)`.

## Commands you will need

| Purpose | Command | Expected |
|---|---|---|
| Build | `dotnet build windows/spikes/StealthSpike` | `0 Error(s)` |
| Run | `dotnet run --project windows/spikes/StealthSpike` | two windows appear |

## Scope

**In scope**: `windows/spikes/StealthSpike/**` (WPF app, not in `Cue.sln`), its `FINDINGS.md`.
**Out of scope**: `windows/src/**`, upstream files.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/003-spike-stealth-hud`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Build the test windows
WPF app (`dotnet new wpf -f net10.0-windows10.0.19041.0`) that opens two always-on-top tool windows labeled "OPAQUE" (normal `WindowStyle=None`) and "TRANSPARENT" (`AllowsTransparency=True`, rounded translucent background like a HUD). Each window has a toggle button "Stealth ON/OFF" that calls `SetWindowDisplayAffinity` and then displays the value read back with `GetWindowDisplayAffinity` plus the Win32 error code on failure. Apply the extended styles above in `SourceInitialized`. Neither window may steal focus when clicked (verify by typing in Notepad while clicking it).
**Verify**: build passes; on run, the readback label shows `0x11` after toggling ON.

### Step 2: Fill the capture matrix
Create `FINDINGS.md` with this table; for each capture path record `Hidden` / `Visible` / `Black box` for both windows with Stealth ON, and confirm `Visible` with Stealth OFF. Rows you cannot run yourself → `OPERATOR` with repro steps.

| Capture path | OPAQUE | TRANSPARENT |
|---|---|---|
| Zoom screen share (whole screen) | | |
| Teams (new) screen share | | |
| Google Meet in Chrome, present entire screen | | |
| Google Meet in Edge | | |
| Slack huddle screen share | | |
| Discord Go Live | | |
| OBS Display Capture (Windows Graphics Capture method) | | |
| OBS Display Capture (DXGI method) | | |
| Snipping Tool / Win+Shift+S | | |
| PrintScreen to clipboard | | |
| Remote Desktop (mstsc) session viewed from another PC | | |

### Step 3: Focus and topmost behavior
Record: does the window stay above a borderless-fullscreen browser and a PowerPoint slideshow; does clicking it move focus away from the call app (must not); does it appear in Alt+Tab (must not).

### Step 4: Go/no-go
Conclude which window style the production HUD must use, and whether a `WDA_MONITOR` fallback is needed for older builds.
**Verify**: `Select-String windows/spikes/StealthSpike/FINDINGS.md -Pattern "Go/no-go"` → 1 match.

## Test plan

Manual matrix only.

## Done criteria

- [ ] Spike builds; `FINDINGS.md` matrix filled with no blank cells
- [ ] Go/no-go recorded, including the recommended window style
- [ ] `plans/README.md` status row updated

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- `SetWindowDisplayAffinity` fails with `ERROR_INVALID_PARAMETER` for the transparent window on build ≥ 19041 — record it and continue the matrix with the opaque one; this is a key finding, not a blocker.

## Maintenance notes

- Plan 022 (HUD) consumes this. If the transparent window fails, the HUD must use an opaque window with a custom-drawn rounded region.
