# Plan 002: Spike: prove dual-channel capture (mic + process loopback excluding Cue)

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueCore/Audio/ProcessAudioTap.swift macos/Sources/CueCore/Audio/MicrophoneCapture.swift macos/Sources/CueCore/Audio/DualAudioCaptureManager.swift`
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

Cue's core promise is transcribing both sides of a call: the user's mic and everything the other party says.
On macOS the "remote" channel is a Core Audio Process Tap that captures all system output except Cue's own.
The Windows equivalent — WASAPI *process loopback* in exclude mode — is the highest-risk platform API in the
port. If it misbehaves on device switches or Bluetooth, the design must change before any production code is
written. This spike answers that with evidence, in a throwaway console app.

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

- macOS behavior to match (read these Swift files for detail, do not port them here):
  - `macos/Sources/CueCore/Audio/ProcessAudioTap.swift` — global mono mixdown tap that excludes Cue's own process, wrapped in a private aggregate device; warns when the tap is silent; listens for sample-rate changes.
  - `macos/Sources/CueCore/Audio/MicrophoneCapture.swift` — mic capture that auto-restarts on route changes.
  - `macos/Sources/CueCore/Audio/DualAudioCaptureManager.swift` — starts both, delivers two streams.
- Windows API to prove (Windows 10 2004+, build 19041):
  - `ActivateAudioInterfaceAsync` with device id `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK` (the string `"VAD\\Process_Loopback"`), `IID_IAudioClient`, and a `PROPVARIANT` (`VT_BLOB`) wrapping `AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK, ProcessLoopbackParams = { TargetProcessId = <own PID>, ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE } }`.
  - The completion handler must implement `IActivateAudioInterfaceCompletionHandler` **and** `IAgileObject`; call from an MTA thread.
  - `IAudioClient::GetMixFormat` is not supported on process-loopback clients: initialize with an explicit format (try 48 kHz, 32-bit float, 2 ch) and flags `AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK`.
  - Mic: NAudio `WasapiCapture` on the default capture endpoint (shared mode), plus `IMMNotificationClient` to observe default-device changes.

## Commands you will need

| Purpose | Command | Expected |
|---|---|---|
| Build spike | `dotnet build windows/spikes/AudioCaptureSpike` | `0 Error(s)` |
| Run spike | `dotnet run --project windows/spikes/AudioCaptureSpike -- --seconds 60 --out <dir>` | writes `mic.wav`, `remote.wav`, `events.log` |

## Scope

**In scope**: `windows/spikes/AudioCaptureSpike/**` (new console project, **not** added to `windows/Cue.sln`), `windows/spikes/AudioCaptureSpike/FINDINGS.md`, `windows/Directory.Packages.props` (add `NAudio`, `Microsoft.Windows.CsWin32`).
**Out of scope**: `windows/src/**` (production code comes in plan 015), any upstream file.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/002-spike-audio-capture`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Create the console project
`dotnet new console -n AudioCaptureSpike -o windows/spikes/AudioCaptureSpike -f net10.0-windows10.0.19041.0`; add `NAudio` and `Microsoft.Windows.CsWin32` (with a `NativeMethods.txt` listing `ActivateAudioInterfaceAsync`, `IAudioClient`, `IAudioCaptureClient`, `AUDIOCLIENT_ACTIVATION_PARAMS`, `IMMDeviceEnumerator`, `IMMNotificationClient`). Set `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`.
**Verify**: `dotnet build windows/spikes/AudioCaptureSpike` → `0 Error(s)`.

### Step 2: Implement capture
- Remote: activate process loopback as described above for the spike's own PID; run an event-driven capture loop on a dedicated MTA thread; downmix to mono; write `remote.wav` (float32, 48 kHz mono).
- Mic: `WasapiCapture` → `mic.wav` (native format, mono downmix).
- `--tone` flag: the spike itself plays a 440 Hz sine through the default render device for the whole run (NAudio `WasapiOut`). This sound must be **absent** from `remote.wav` (exclusion proof).
- Log to `events.log` with timestamps: activation result HRESULT, actual formats, every `OnDefaultDeviceChanged`/`OnDeviceStateChanged`, every capture-loop error, and per-second RMS of each channel.
**Verify**: `dotnet run --project windows/spikes/AudioCaptureSpike -- --seconds 10 --tone --out $env:TEMP\acs1` → exit 0; both WAVs exist and are > 0 bytes; `events.log` contains `ActivateAudioInterfaceAsync S_OK`.

### Step 3: Run the scenario matrix (operator-assisted)
Some scenarios need a human and hardware. Write `FINDINGS.md` with this table and fill every row (`PASS`/`FAIL`/`N/A` + evidence: log line or RMS numbers). If you cannot perform a row yourself, leave it `OPERATOR` with exact repro instructions.

| # | Scenario | Pass condition |
|---|---|---|
| 1 | `--tone` + YouTube playing in a browser | `remote.wav` has YouTube, no 440 Hz (check with an FFT in the spike: report 440 Hz bin energy vs. neighbors) |
| 2 | Speak into mic while YouTube plays on speakers | `mic.wav` has voice; note echo level (motivates AEC, plan 016) |
| 3 | Change default output device mid-run (speakers → USB/BT headphones) | remote capture continues, or a clean error is logged and re-activation works |
| 4 | Bluetooth headset switches A2DP → HFP (start a call in any app) | both channels keep producing audio; record sample-rate changes |
| 5 | Unplug the default mic mid-run | mic error logged; re-open on new default succeeds |
| 6 | 30-minute run | no growing memory (report working set at start/end), no dropouts in `events.log` |
| 7 | Mic privacy toggle off ("Let desktop apps access your microphone") | report the exact error/HRESULT so the app can show a readiness hint |

### Step 4: Go/no-go
End `FINDINGS.md` with: a go/no-go line for process loopback; the re-activation strategy needed for rows 3–5; the format to standardize on; and any HRESULTs the production code must handle.
**Verify**: `Select-String windows/spikes/AudioCaptureSpike/FINDINGS.md -Pattern "Go/no-go"` → 1 match.

## Test plan

Manual matrix above. No unit tests (throwaway spike).

## Done criteria

- [ ] `dotnet build windows/spikes/AudioCaptureSpike` → `0 Error(s)`
- [ ] `FINDINGS.md` exists with all 7 rows filled (`PASS`/`FAIL`/`N/A`/`OPERATOR`) and a Go/no-go section
- [ ] `windows/Cue.sln` unchanged by this plan (`git diff main -- windows/Cue.sln` empty)
- [ ] `plans/README.md` status row updated

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- `ActivateAudioInterfaceAsync` returns `E_NOTIMPL`/`E_INVALIDARG` on a 19041+ build after checking MTA + `IAgileObject` — report the HRESULT and OS build (`[Environment]::OSVersion`).
- The 440 Hz self-tone appears in `remote.wav` (exclusion not working) — report immediately; it changes the design.

## Maintenance notes

- Plan 015 builds the production capture layer from this spike's findings; keep the spike code readable.
- If row 3 or 4 fails, plan 015 must add re-activation on `OnDefaultDeviceChanged`.
