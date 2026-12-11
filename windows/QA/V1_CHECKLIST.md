# Cue for Windows — v1.0 Operator QA Checklist

Single source of truth for manual hardware, meeting-app, live-agent, calendar, and signing/release verification gating v1.0.
Consolidates the open operator checklists previously split across `windows/QA/PARITY_REPORT.md`, `plans/README.md`, `windows/UPSTREAM_SYNC.md`, `windows/RELEASING.md`, and `plans/015-audio-contracts-and-windows-capture.md`.

## Quick start (helper script)

Run from the repository root with PowerShell 7 (`pwsh`):

```powershell
# Show all helper sub-actions
pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action Help

# 1. Run all local hardware/device automated tests in one pass
pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action DeviceTests

# 2. Launch Cue.App against an isolated --data-root in %TEMP% (quit any running Cue first)
pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action LaunchIsolated

# 3. Summarize AEC, call-detector, stealth, and WARN/ERROR counts after a QA session (no raw transcripts/tokens)
pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action SummarizeLogs -LogDir "<isolated-data-root>\Local\Cue\Logs"

# 4. Run the real-CLI soak with per-type handle sampling (spends signed-in CLI quota)
pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action Soak -Minutes 180
```

> **Isolated sessions**: `Cue.App` supports `--data-root <folder>` (`windows/src/Cue.App/App.xaml.cs`), which redirects `Roaming` (settings), `Local` (logs, models, auth), and `Documents` (exports) under `<folder>` without touching `%APPDATA%\Cue`, `%LOCALAPPDATA%\Cue`, or `Documents\Cue Calls`. Because `SingleInstance` holds a per-session mutex, quit any normal Cue copy from the tray before running `-Action LaunchIsolated`.

> **Release-blocking rules**:
> - Any meeting app or capture tool where the HUD is visible **while `GetWindowDisplayAffinity` readback is `0x11`** blocks v1.0.
> - Google OAuth (G1–G2) and Azure Trusted Signing / signed updates (G4–G7) remain **BLOCKED** until the owner provisions the OAuth client and Azure Trusted Signing (`windows/RELEASING.md`).
> - Historical automated baselines, soak runs 1–4, and carry-over product decisions remain in [PARITY_REPORT.md](PARITY_REPORT.md) and [SECURITY_REVIEW.md](SECURITY_REVIEW.md).

---

## A. Automated device tests & local harness

| ID | Check | Exact command / steps | Pass criterion | Status | Date / Notes |
|---|---|---|---|---|---|
| A1 | Full `Category=Device` suite in one uninterrupted pass | Ensure mic and camera are idle. Run `pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action DeviceTests` (runs `dotnet test Cue.sln -c Release --filter "Category=Device"` from `windows/`). | Exit 0, `Failed: 0` across Platform, Speech, and App device tests in a single run (confirms `StopReleasesDevice` + all audio/STT/detection/HUD device tests together). | [ ] PASS / FAIL / BLOCKED | |
| A2 | Real-CLI soak (plan 029 whole-run handle rule) | Run `pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action Soak -Minutes 180` (or `pwsh windows/QA/soak.ps1 -RealCli -HandleTypes -Minutes 180`; spends ~3 h of signed-in CLI plan quota). | Exit 0; `handle verdict: PASS` under `SoakVerdict.ps1` (second-half median within 10% of first half, only Event/Thread move by ≥10, no monotonic rise across last 3 windows); 0 leftover CLI children or prompt files; working set growth <20%. On FAIL, follow plan 029 step 3. | [ ] PASS / FAIL / BLOCKED | |

---

## B. Audio, speakers (AEC + plan 028 resyncs), headphones, Bluetooth HFP, sleep/wake & device hot-swap

Run against an isolated session (`-Action LaunchIsolated`) or local capture harness, then inspect logs via `-Action SummarizeLogs`. Covers `PARITY_REPORT.md` items 2–3, plan 015 manual hardware rows 2–7 + BT HFP flag, Spike 002 rows 2–7, plan 016 loudspeaker echo, plan 020 real hardware idle check, and plan 028 step 1.

| ID | Check | Exact command / steps | Pass criterion | Status | Date / Notes |
|---|---|---|---|---|---|
| B1 | Loudspeaker echo & 60-minute clock-drift session (plan 015 row 2, plan 016, plan 028 step 1) | Set default output to loudspeakers. Play remote speech/tone from a separate (non-child) app while speaking into the mic for 10 s, then run a 60-minute loudspeaker call/playback session. Run `-Action SummarizeLogs`. | Mic RMS rises ≥15 dB during speech; remote party speech does **not** appear as "You" transcript lines; `aec` log shows delay <240 ms, positive ERLE, stable clock correction ppm, and low/zero unexpected `resyncs`. | [ ] PASS / FAIL / BLOCKED | |
| B2 | Switch speakers ↔ headphones mid-call | During an active session, switch default playback between loudspeakers and headphones (wired or BT) and speak/play audio after each switch. Run `-Action SummarizeLogs`. | `aec` logs route change toggling `aec=enabled` (speakers) ↔ `aec=bypassed` (headphones); both channels continue transcribing with no crash or stall. | [ ] PASS / FAIL / BLOCKED | |
| B3 | Real hardware idle silence (plan 020) | Start a session with a real mic and loopback idle (no speech or media playing) for ≥5 minutes. | Zero hallucinated transcript lines emitted on either channel. | [ ] PASS / FAIL / BLOCKED | |
| B4 | Sleep / wake during an active session | Start a live session, put Windows to sleep for ≥15 s, wake the PC, and check the HUD and `cue.log` (`-Action SummarizeLogs`). | `call-detector` logs sleep/wake and clears stale debounce counters; session handles wake cleanly (no crash, no stuck audio thread, `"PC slept"` auto-end behavior if call absent). | [ ] PASS / FAIL / BLOCKED | |
| B5 | Unplug / replug default mic or headset mid-run (plan 015 row 5) | With a USB or BT headset/mic as default capture, capture for 60 s; unplug (or power off) at ~20 s, then replug later in the session. | Mic error logged with HRESULT (expected `0x88890004` `AUDCLNT_E_DEVICE_INVALIDATED`), automatic re-open on the new default capture device, mic frames resume cleanly (even if `SampleRate` changes), and replug works without restart. | [ ] PASS / FAIL / BLOCKED | |
| B6 | Switch default output device mid-run (plan 015 row 3) | Play media in a browser; capture 90 s; switch Windows Settings > System > Sound > Output to another endpoint at ~20 s and back at ~50 s. | Remote channel maintains ~48,000 samples/s with RMS > −60 dBFS after each switch (or logs `COMException`, re-activates, and resumes); own-process 440 Hz tone (if tested) stays < +20 dB; no permanent stall. | [ ] PASS / FAIL / BLOCKED | |
| B7 | Bluetooth A2DP → HFP switch mid-run (plan 015 row 4) | Connect a BT headset with default capture initially set to a non-BT mic (A2DP playback). Capture 120 s with media playing; start a Teams/Discord call using the BT headset mic at ~30 s, end at ~80 s. | No gap >1 s in either channel (inspect logged gap-fill sizes in `cue.log`); device-state/default-change notifications logged cleanly; capture survives both transitions. | [ ] PASS / FAIL / BLOCKED | |
| B8 | Mic privacy off / on (plan 015 row 7) | Turn OFF Windows Settings > Privacy & security > Microphone > "Let desktop apps access your microphone"; start capture/session and check System Readiness; turn it back ON and retry. | Readiness reports mic privacy denied (`MicPrivacyDenied`); `cue.log` records `0x80070005` (`E_ACCESSDENIED`) or documents silent-buffer behavior on this Windows build; remote loopback channel remains unaffected; re-enabling mic privacy restores capture. | [ ] PASS / FAIL / BLOCKED | |
| B9 | 30-minute continuous capture run (plan 015 row 6) | Run dual-channel capture for 30 minutes with media playing continuously (outside pauses). | Working set at end within ~10 MB of the t=120 s mark; 0 capture errors; no remote shortfall outside source pauses. | [ ] PASS / FAIL / BLOCKED | |
| B10 | Bluetooth Hands-Free (`IsBluetoothHandsFree`) flag & HUD hint | Select a BT headset's HFP endpoint as default and start a session; compare against A2DP-only playback (non-BT mic). | `WindowsAudioOutputRouteMonitor.Current.IsBluetoothHandsFree` logs `hfp=True` on HFP (and HUD shows the headset hands-free hint); logs `hfp=False` on A2DP-only. | [ ] PASS / FAIL / BLOCKED | |

---

## C. HUD interaction & Stealth per-app share matrix

Run **every** capture/share row (C1, C5–C10) twice: **Stealth ON** (HUD/banners must be invisible, no black rectangle) and **Stealth OFF** as a positive control (HUD/banners must be visible). Check `-Action SummarizeLogs` for any non-`0x11` readback warnings. Covers Plan 022 13-row table (`plans/README.md`), Spike 003 R1–R4, and `PARITY_REPORT.md` item 4.

> **Note on surfaces**: Settings, the tray icon, and OS IME/touch keyboard windows stay intentionally visible. Tooltips and context menus on stealth windows are suppressed so popups cannot escape `SetWindowDisplayAffinity`.

| ID | Check | Exact command / steps | Pass criterion | Status | Date / Notes |
|---|---|---|---|---|---|
| C1 | Win+Shift+S region snip & popup suppression | Show the HUD and a banner (e.g. call-detected or notice). Press `Win+Shift+S` and snip over both with Stealth ON, then Stealth OFF. Also hover/right-click HUD elements. | Stealth ON: snip shows the desktop/app behind HUD and banner with **no black box**; no tooltip or context-menu popup appears. Stealth OFF: HUD and banner appear in the snip. | [ ] PASS / FAIL / BLOCKED | |
| C2 | Non-activating HUD interaction & header drag | Place cursor in Notepad/editor and type continuously while clicking the HUD body, tip cards, and header buttons; drag the HUD by its header. | Typing continues uninterrupted in the editor (focus is not stolen); header drag repositions HUD smoothly. | [ ] PASS / FAIL / BLOCKED | |
| C3 | Absent from Alt+Tab and taskbar | With HUD and a banner open, inspect the Windows taskbar and hold `Alt+Tab`. | Neither the HUD nor any banner appears in `Alt+Tab` or on the taskbar. | [ ] PASS / FAIL / BLOCKED | |
| C4 | Ask box focus & return | With another app focused, click the HUD Ask box, type a query, press `Enter`. Repeat and press `Escape` instead. | Ask box accepts keyboard input; pressing `Enter` or `Escape` returns foreground focus to the previous app. | [ ] PASS / FAIL / BLOCKED | |
| C5 | Zoom whole-screen share (R1) | Join a Zoom call and share entire screen across each available Zoom screen-capture mode (Auto, WGC, DXGI/Legacy) with Stealth ON, then Stealth OFF. | Stealth ON: remote viewer sees desktop behind HUD (not HUD, no black box) with readback `0x11`. Stealth OFF: HUD is visible. (**Release blocker if visible at `0x11`.**) | [ ] PASS / FAIL / BLOCKED | |
| C6 | Microsoft Teams (new) screen share (R1) | Join a Teams (new) call and share entire screen with Stealth ON, then Stealth OFF. | Stealth ON: HUD hidden from remote viewer (no black box), readback `0x11`. Stealth OFF: HUD visible. (**Release blocker if visible at `0x11`.**) | [ ] PASS / FAIL / BLOCKED | |
| C7 | Google Meet in Chrome & Edge screen share (R1) | Join a Google Meet in Chrome and share entire screen (Stealth ON, then OFF). Repeat in Microsoft Edge. | Stealth ON: HUD hidden in both Chrome and Edge (no black box), readback `0x11`. Stealth OFF: HUD visible in both. (**Release blocker if visible at `0x11`.**) | [ ] PASS / FAIL / BLOCKED | |
| C8 | Slack huddle & Discord Go Live share (R1) | Share entire screen in a Slack huddle (Stealth ON, then OFF). Repeat with Discord Go Live screen share. | Stealth ON: HUD hidden in both Slack and Discord (no black box), readback `0x11`. Stealth OFF: HUD visible in both. (**Release blocker if visible at `0x11`.**) | [ ] PASS / FAIL / BLOCKED | |
| C9 | OBS Display Capture — WGC & DXGI (R2) | Open OBS Studio with Display Capture set to Windows 10 (WGC), then DXGI Desktop Duplication, testing Stealth ON and Stealth OFF for each. | Stealth ON: HUD hidden in both WGC and DXGI previews/recordings (no black box), readback `0x11`. Stealth OFF: HUD visible in both. (**Release blocker if visible at `0x11`.**) | [ ] PASS / FAIL / BLOCKED | |
| C10 | Remote Desktop (RDP) behavior (R3) | Test HUD running inside an RDP session, and HUD on the physical console viewed from an RDP client (Stealth ON, then OFF). | Behavior matches `StealthSpike/FINDINGS.md` R3 expectations; readback status accurately reflected in HUD header and logs (no silent false-positive stealth claim). | [ ] PASS / FAIL / BLOCKED | |
| C11 | PowerPoint fullscreen slideshow (R4) | Start a fullscreen PowerPoint slideshow with HUD open; click HUD body/buttons, then press Arrow/Space keys to advance slides. | HUD stays above the slideshow; clicking the HUD does **not** break slideshow keyboard focus (Arrow/Space still advance slides). | [ ] PASS / FAIL / BLOCKED | |
| C12 | Monitor unplug & DPI scale change | Move HUD onto a secondary monitor (or change display scaling % in Windows Settings), then unplug/disable that monitor or apply the DPI change. | HUD automatically clamps/moves back onto a visible work area and renders crisply without clipping or disappearing off-screen. | [ ] PASS / FAIL / BLOCKED | |
| C13 | Real-call banners, hint & meeting title | Run a real call and observe: call-detected banner, auto-end banner while HUD is hidden, notes-saved banner after export, headset hands-free hint (on BT HFP), and meeting title in HUD header. | All three banners display in bottom-right stealth host when expected (auto-end banner appears when HUD is hidden and stays updated in place), BT hint shows when on HFP, and header displays meeting title. | [ ] PASS / FAIL / BLOCKED | |

---

## D. Call detection & auto-end scenarios

Covers the 10 scenarios from `windows/UPSTREAM_SYNC.md` (plan 017) and Spike 006 (`DetectionSpike/FINDINGS.md`). Enable Auto-detect calls and Auto-end calls in Settings; verify transitions in HUD/banners and via `-Action SummarizeLogs`.

| ID | Check | Exact command / steps | Pass criterion | Status | Date / Notes |
|---|---|---|---|---|---|
| D1 | Teams (new) call, camera off | Join a Microsoft Teams (new) call with microphone active and camera OFF; stay in call ≥15 s, then hang up. | Call detected promptly as Teams; auto-end triggers cleanly after leaving the call (or quitting Teams). | [ ] PASS / FAIL / BLOCKED | |
| D2 | Zoom call, camera on | Join a Zoom call with microphone and camera ON; stay ≥15 s, then leave/end the call. | Call detected promptly as Zoom; auto-end triggers cleanly on leave/quit. | [ ] PASS / FAIL / BLOCKED | |
| D3 | Google Meet in Chrome | Join a Google Meet call in Chrome with mic active; stay ≥15 s, then leave the call. | Call detected promptly; auto-end triggers cleanly when leaving the tab/call. | [ ] PASS / FAIL / BLOCKED | |
| D4 | Google Meet in Edge | Join a Google Meet call in Microsoft Edge with mic active; stay ≥15 s, then leave the call. | Call detected promptly; auto-end triggers cleanly when leaving the tab/call. | [ ] PASS / FAIL / BLOCKED | |
| D5 | Slack huddle | Join a Slack huddle with mic active; stay ≥15 s, then leave the huddle. | Call detected promptly as Slack; auto-end triggers cleanly on leave. | [ ] PASS / FAIL / BLOCKED | |
| D6 | Discord voice channel | Join a Discord voice channel with mic active; stay ≥15 s, then disconnect. | Call detected promptly as Discord; auto-end triggers cleanly on disconnect. | [ ] PASS / FAIL / BLOCKED | |
| D7 | YouTube in Chrome, no mic (negative) | Play a YouTube video in Chrome with no active microphone session for ≥30 s. | **No** call-detected banner or false trigger. | [ ] PASS / FAIL / BLOCKED | |
| D8 | Win+H dictation / Voice Access (denylist negative) | Activate Windows `Win+H` voice typing and/or Windows Voice Access and dictate for ≥20 s. | **No** call-detected banner (suppressed by `textinputhost`/`voiceaccess` denylist). | [ ] PASS / FAIL / BLOCKED | |
| D9 | Sound Recorder recording (denylist negative) | Record audio in Windows Sound Recorder (`soundrec`) for ≥20 s. | **No** call-detected banner (suppressed by `soundrec` denylist). | [ ] PASS / FAIL / BLOCKED | |
| D10 | Zoom waiting room → join → hang up | Enter a Zoom waiting room (wait ≥20 s), get admitted into the active meeting, speak briefly, then hang up. | No premature false end while transitioning out of waiting room; active call is tracked and auto-ends cleanly after hang-up. | [ ] PASS / FAIL / BLOCKED | |

---

## E. End-to-end live call, restricted research quality, Sync Recap, memory vault & OneDrive

Covers `PARITY_REPORT.md` items 1, 5, 8; plan 021 tray/hotkeys/export; plan 026 restricted-agent research quality; plan 027 Sync Recap confirmation.

| ID | Check | Exact command / steps | Pass criterion | Status | Date / Notes |
|---|---|---|---|---|---|
| E1 | Full live call lifecycle, tray menu & global hotkeys | Launch Cue (`-Action LaunchIsolated` or main profile). Test global hotkeys (Show HUD, Start session, Clear HUD, End & Export) and tray menu items. Run one real live call through Brief, live tips, Likely Next, post-call Summary, and Markdown export. | All hotkeys and tray commands work; Brief, tips, Likely Next, and Summary render in HUD; call notes export cleanly to the exports directory (`Documents\Cue Calls` or isolated `Documents`). | [ ] PASS / FAIL / BLOCKED | |
| E2 | Restricted-agent research quality & allowed folders (plan 026) | During a real call with restricted agents enabled (`--restricted` for Claude / locked read-only Codex), trigger research turns; evaluate quality with default allowed folders and decide which user folders to configure. | Research findings are useful and grounded while respecting folder restrictions (no unauthorized file access); owner records recommended folder-list defaults. | [ ] PASS / FAIL / BLOCKED | |
| E3 | Sync Recap with in-HUD confirmation (plan 027) | After a live call finishes and produces a call report, click **Sync Recap** in the post-call HUD view. | Confirmation prompt appears **inside the HUD** once per call report before syncing; confirming executes Sync Recap cleanly and updates memory. | [ ] PASS / FAIL / BLOCKED | |
| E4 | Memory update, undo, compact & clean tray quit | Run memory update, test **Undo**, run **Compact**, then quit Cue from the system tray icon. Check Task Manager or `Get-Process claude, node -ErrorAction SilentlyContinue`. | Memory update, undo, and compact all succeed with valid Markdown; after tray quit, **zero** `claude`/`node` child processes and zero leftover prompt files remain. | [ ] PASS / FAIL / BLOCKED | |
| E5 | OneDrive-synced memory vault contention | Point the memory vault at a real OneDrive-synced folder on the PC, run several memory updates (≥5), then open the resulting `.md` files. | Every update succeeds without OneDrive sync-conflict copies, corrupted Markdown, or leftover `.tmp` files. | [ ] PASS / FAIL / BLOCKED | |

---

## F. Speech 3-call recording gate

Covers `PARITY_REPORT.md` item 7, Spike 005 (`windows/spikes/SttSpike/FINDINGS.md`), and [Plan 041](../../plans/041-spike-default-transcript-casing-and-stt-mode.md).

| ID | Check | Exact command / steps | Pass criterion | Status | Date / Notes |
|---|---|---|---|---|---|
| F1 | 3 real-call recordings WER, name recall & default casing/STT mode (plan 041) | Record 3 real calls (≥5 min each) using the Spike 002 capture tool per `windows/spikes/SttSpike/FINDINGS.md` ("OPERATOR: real-call validation"). Measure WER and proper-name recall with `SherpaTranscriptionEngine` (default Zipformer vs High Accuracy Parakeet), then execute [Plan 041](../../plans/041-spike-default-transcript-casing-and-stt-mode.md). | WER and name-recall measurements recorded for all 3 calls; owner decides v1.0 default transcript casing (ALL-CAPS vs recased/mixed-case) and default STT mode. | [ ] PASS / FAIL / BLOCKED | BLOCKED: waiting on 3 operator real-call recordings (gates plan 041) |

---

## G. Google OAuth, real ICS feeds, Azure Trusted Signing, signed update/rollback, arm64 & macOS export

Covers `PARITY_REPORT.md` items 9–11, `windows/RELEASING.md` ("Google sign-in client" & "Operator checks (open)"), plan 014 carry-over, plan 023, and plan 024.

| ID | Check | Exact command / steps | Pass criterion | Status | Date / Notes |
|---|---|---|---|---|---|
| G1 | Google OAuth sign-in, consent scopes, meeting title & Choose calendars | Provision OAuth Desktop client per `windows/RELEASING.md` ("Google sign-in client"). Sign in from Settings; create a test event 2 min ahead with a guest and start a call; open "Choose calendars", toggle selections, and restart Cue. | Consent screen lists **only** `openid`, `email`, `profile`, `calendar.events.readonly` (plus `calendar.calendarlist.readonly` when clicking "Choose calendars"); Settings displays the account; starting the call names it after the test event; calendar ticks persist across restart. | [ ] PASS / FAIL / BLOCKED | BLOCKED: no OAuth client provisioned yet (`windows/RELEASING.md`) |
| G2 | Google OAuth sign-out & external revocation | 1) Sign out from Settings, then inspect `myaccount.google.com/permissions` and `%LOCALAPPDATA%\Cue\auth`. 2) Sign back in, revoke Cue at Google while signed in, then start a call. | After sign-out: Cue is removed from Google permissions and `%LOCALAPPDATA%\Cue\auth` holds no token files. After remote revoke: next call shows **"Reconnect Google"** and still functions without crashing. | [ ] PASS / FAIL / BLOCKED | BLOCKED: depends on G1 |
| G3 | Real Google & Outlook ICS calendar feeds | Configure a real Google private ICS URL and a real Outlook/M365 ICS URL in Settings, including a calendar containing a **moved recurring instance**. Start a call near the moved instance. | Both ICS feeds parse cleanly over HTTPS, surface the upcoming meeting in the brief/title, and select the moved recurring instance at its rescheduled time. | [ ] PASS / FAIL / BLOCKED | |
| G4 | Azure Trusted Signing setup, signer pin & draft release workflow | Complete `windows/RELEASING.md` "One-time setup (owner)" and "Pin the signer". Push two test prerelease tags (e.g. `win-v0.0.1-test`, `win-v0.0.2-test`) to run `.github/workflows/windows-release.yml`. | Both test tags produce GitHub draft releases containing x64 + arm64 `Setup.exe`, `-full.nupkg`, `releases.<rid>.json`, `RELEASES-<rid>`, and `SHA256SUMS.txt`; workflow's signer-pin verification passes (including `vpk` signing of `Google.Apis*` and `Ical.Net`). | [ ] PASS / FAIL / BLOCKED | BLOCKED: Azure Trusted Signing not provisioned, `SignerPin.Current` null |
| G5 | Signed `Setup.exe` install (SmartScreen) | Download and run signed `Cue-0.0.1-win-x64-Setup.exe` on a clean Windows machine/VM. | Installs cleanly into `%LOCALAPPDATA%\CueWindows` without a SmartScreen "unknown publisher" warning. | [ ] PASS / FAIL / BLOCKED | BLOCKED: depends on G4 |
| G6 | Signed in-app update (`win-v0.0.1` → `win-v0.0.2`) | Publish two throwaway signed non-prerelease tags (`win-v0.0.1`, `win-v0.0.2`) below the real v1.0 version; install `0.0.1`, trigger Check for Updates in Cue, download, verify, and apply (delete throwaway releases afterwards). | Cue discovers `0.0.2`, verifies SHA-256 + every program file's signature against `SignerPin.Current` + version anti-replay, applies update, and relaunches on `0.0.2`. | [ ] PASS / FAIL / BLOCKED | BLOCKED: depends on G4 |
| G7 | Rollback via `Update.exe` | From the `0.0.2` install in G6, run `& "$env:LOCALAPPDATA\CueWindows\Update.exe" apply --package <full path to 0.0.1 .nupkg>`. | App cleanly rolls back to `0.0.1` and launches normally. | [ ] PASS / FAIL / BLOCKED | BLOCKED: depends on G6 |
| G8 | Windows arm64 install & smoke test | Run `Cue-<ver>-win-arm64-Setup.exe` on a real Windows arm64 machine, launch Cue, verify readiness, HUD stealth, and a short test session. | Installs, launches, loads native `sherpa-onnx` arm64 binaries, and completes a session without architecture errors. | [ ] PASS / FAIL / BLOCKED | |
| G9 | macOS export byte-for-byte comparison (plan 014) | Generate one call export on macOS upstream (`maccman/cue`) and the equivalent export on Cue for Windows from the same inputs; diff byte-for-byte (LF line endings, no BOM, frontmatter, links, chart values). | Byte-for-byte identical (or any deliberate Windows-only divergence explicitly documented in `windows/UPSTREAM_SYNC.md`). | [ ] PASS / FAIL / BLOCKED | Needs a real Mac export |
