# Plan 025: Run the security hardening pass, multi-hour soak, and v1.0 parity QA

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- windows`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P2
- **Effort**: M
- **Risk**: LOW
- **Depends on**: plans/022-hud-stealth-cards-banners.md, plans/023-sign-in-with-google-and-calendar.md, plans/024-packaging-signing-updates.md
- **Category**: tests
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 016 (binding)

- Perf budget: `windows/tests/Cue.Core.Tests/AecBenchmarks.cs` is opt-in. Run it on idle hardware (`$env:CUE_PERF = '1'`, then `dotnet test windows/Cue.sln -c Release --filter "Category=Perf"`); it must process 60 s of audio in < 3 s. Then decide whether CI sets `CUE_PERF=1`.
- Real loudspeaker echo is unverified (the development machine's default output was a Bluetooth headset). On loudspeakers, play remote speech during a session and check: no "You" transcript of the remote party, and the `aec` log line `Stopped (... delay=…ms, erle=…dB)` shows a delay under 240 ms and a positive ERLE. Also switch speakers/headphones mid-call.
- Soak: the canceller aligns by sample count, as upstream does, so mic/render clock drift is only corrected when the reference leads by 100 ms. Compare ERLE near the start and end of the 3-hour soak; file a follow-up plan if it degrades.

## Why this matters

Cue runs for hours during real calls on the user's machine, launches AI agents with access to local tools,
writes files from untrusted speech, and opens links. Before calling the port 1.0, this plan verifies the
security boundaries, long-run stability (memory, handles, orphaned processes), and the parity checklist
against the macOS app.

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

- Parity checklist (from `docs/WINDOWS_PORT_PLAN.md` §8, inlined):
  - All ported tests pass, plus Windows-specific tests for paths/URIs/CLI resolution.
  - Both channels transcribed on speakers (AEC on) and headphones (AEC bypassed).
  - Auto-detect + auto-end on Zoom, Teams, Meet (Chrome/Edge), Slack.
  - HUD absent from Zoom/Teams/Meet/OBS shares with Stealth on, present with it off.
  - Brief, coach tips, research workers, Likely Next, post-call summary, Sync Recap, memory update/undo/compact.
  - Sign in with Google → current meeting, attendees and Meet link appear in the brief; sign-out revokes.
  - Zero `claude`/`node` processes after quit or crash.
  - Signed auto-update `win-v1.0.0` → `win-v1.0.1` with rollback.
- Tools: `windows/tools/Cue.Harness` (plan 019) for scripted sessions; Sysinternals `handle.exe`/Process Explorer or `Get-Process | Select HandleCount, WorkingSet64` for leak checks.

## Commands you will need

| Purpose | Command | Expected |
|---|---|---|
| All tests | `dotnet test windows/Cue.sln` (on a machine with devices + model + CLI, so Device tests run too) | `Failed: 0` |
| Soak | `dotnet run --project windows/tools/Cue.Harness -c Release -- --transcript <3h transcript> --real-cli --speed 1` | exit 0 |

## Scope

**In scope**: new tests anywhere under `windows/tests/`, `windows/QA/PARITY_REPORT.md` (new), `windows/QA/SECURITY_REVIEW.md` (new), small fixes **only** if each is a one-file change with a regression test; anything larger becomes a new plan.
**Out of scope**: feature work, upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/025-hardening-soak-and-parity-qa origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Security review → `windows/QA/SECURITY_REVIEW.md`
Check and record evidence for: memory vault guards (plan 013 tests + attempt 10 new malicious names via `Cue.Harness` utterances); `LinkLauncher` (plan 022); prompt delivery never puts transcript text on argv (inspect a running `claude` command line with `Get-CimInstance Win32_Process -Filter "Name='claude.exe'" | Select CommandLine` — must not contain transcript text); live-call agents are read-only (inspect flags in the same command line: `--permission-mode plan`/`dontAsk` with `--disallowedTools` including `Edit,Write`); LLM traces owner-only (`Get-Acl`); tokens DPAPI-protected (plan 023); no secrets in git history (`git log -p | Select-String "GOCSPX-|ya29\.|-----BEGIN"`).
**Verify**: every item marked PASS/FAIL with evidence.
### Step 2: Soak (3 hours)
Generate a 3-hour transcript by concatenating `samples/demo.txt` variations; run the harness with `--real-cli`; sample every 5 min: working set, handle count, thread count, child process count, `%TEMP%\Cue\prompts` file count.
**Verify**: working set growth < 20% after the first 15 min; handles stable ±5%; temp prompt files ≤ active processes; record the table in `PARITY_REPORT.md`.
### Step 3: Lifecycle
Sleep/wake during a session; unplug/replug headset; switch default device; kill Cue with `taskkill /F` mid-research → afterwards zero `claude`/`node` descendants; OneDrive-redirected Documents vault: run 20 memory updates while OneDrive syncs, no corruption (files parse).
**Verify**: each recorded PASS/FAIL.
### Step 4: Parity checklist → `PARITY_REPORT.md` with evidence per item (screenshots with Stealth OFF, logs)
### Step 5: File follow-up plans for every FAIL (new `plans/NNN-*.md` using the same template) and update `plans/README.md`.

## Test plan

This plan is the test plan; new automated tests are added for any bug fixed during it.

## Done criteria

- [ ] `windows/QA/SECURITY_REVIEW.md` and `windows/QA/PARITY_REPORT.md` exist, every item has PASS/FAIL + evidence
- [ ] Every FAIL has a follow-up plan file
- [ ] `dotnet test windows/Cue.sln` → `Failed: 0` on the QA machine
- [ ] `plans/README.md` status row updated

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- A security item FAILs in a way that exposes user data or code execution — stop QA, report immediately with repro steps.

## Maintenance notes

- Re-run Steps 1–3 before every minor release and after every upstream sync that touches agents, memory, or links.

## Carry-over from plan 020 (binding)

- Real-call validation gate is still pending operator recordings (plan 020 step 6, rule in
  `windows/spikes/SttSpike/FINDINGS.md`). Changing the default mode is one value (`SpeechOptions.DefaultMode`) and
  needs the owner's approval. The spike harness picked the fp32 Zipformer decoder; the app ships the pinned int8
  decoder and always decodes with `modified_beam_search`, so measure with `SherpaTranscriptionEngine`.
- Soak: long idle remote audio (digital zeros) must yield no text; check on real hardware too.

## Carry-over from plan 022 (binding)

- Run the "Plan 022 operator checks" table in `plans/README.md`. A HUD visible in any app with Stealth on and
  readback `0x11` is a release blocker: stop and report.
- Popups are separate windows that display affinity does not cover. The HUD and banners create none; keep it so in
  any change (no `ToolTip`, `ContextMenu`, `ComboBox`, chart tooltips). Check with a screen capture, not by reading code.
- Not covered by Stealth, by design of 022: the Settings window, the tray menu and its tooltip, and the text-service
  windows Windows may show while typing in the Ask box (IME candidates, touch keyboard). Decide whether the Stealth
  copy or the product needs to change.
- Soak: watch memory and CPU with a long transcript and many card updates (sections are rebuilt when their values
  change, and charts are recreated with their card).
- Parity gaps against upstream, to accept or fix: HUD is not resizable; transcript text is not selectable; no pulse or
  hover animations; no per-line copy; meeting title only for sessions started from a detected call with exactly one
  window title; the auto-end banner replaces a pending call-detected banner without restoring it.
- `QA`: Debug builds have a tray item "Debug: Inject Demo Cards".

## Carry-over from plan 024 (binding)

- Code signing is BLOCKED: `SignerPin.Current` is null and Azure Trusted Signing is not configured, so the parity
  item "Signed auto-update `win-v1.0.0` → `win-v1.0.1` with rollback" cannot pass until the owner does
  `windows/RELEASING.md` "One-time setup" and "Pin the signer". Work through its "Operator checks (open)".
- Never exercised: `.github/workflows/windows-release.yml` on GitHub, signing through vpk (including whether it
  keeps existing Microsoft signatures), the in-app download-verify-apply-relaunch path, and arm64 on arm64.
- Security review must also cover the updater: `ReleaseUpdater.cs`, `Cue.Platform.Windows/Updates/**`. Known
  limits: non-program files in a package are protected by checksum only; rollback is manual (`Update.exe apply`).

## Carry-over from plan 023 (binding)

- Live Google sign-in is BLOCKED: no OAuth client. Nothing has talked to Google. Once the owner does
  `windows/RELEASING.md` "Google sign-in client", run its checklist and the plan 023 manual verification, and
  confirm the HUD header shows the meeting title. Parity items that need a calendar cannot pass before that.
- The ICS fallback has only read a fixture feed. Try a real Google and a real Outlook address, including a
  recurring meeting with a moved instance and a non-IANA time zone name.
- "Choose calendars" requests `calendar.calendarlist.readonly`, which plan 023 did not list (`events.readonly`
  cannot list calendars). Keep it, with verification covering it, or drop the picker.
- Security review must also cover `Cue.Platform.Windows/Google/**`, `Calendar/**`, `Cue.Core/Logging/LogRedactor.cs`
  and the OAuth step in `windows-release.yml`. Known limits: redaction is pattern-based (a private feed address
  without `.ics` or `/private-` is not matched; the code never logs it); names and meeting titles are still logged;
  DPAPI protects tokens from other users, not from other programs of the same user.
- Unverified in packaging: `Google.Apis*.dll` and `Ical.Net.dll` ship unsigned and must be signed by vpk for the
  signer check to pass; `Newtonsoft.Json.dll` and `NodaTime.dll` keep their publishers, which
  `UpdatePackageVerifier` now allows for those file names only. The release package check confirms both.
- Prompts still say "Apple Calendar" (upstream literals, `UPSTREAM_SYNC.md`). Changing them is a separate commit
  with snapshot test updates.
- The root `README.md` status table was not updated by plan 023 (outside its allowed paths).
