# Plan 040: Consolidate v1.0 operator QA checklists into one runbook and helper script

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/QA/PARITY_REPORT.md plans/README.md windows/UPSTREAM_SYNC.md windows/RELEASING.md`
> If any in-scope file changed since this plan was written, compare the
> "Current state" excerpts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P2
- **Effort**: S
- **Risk**: LOW
- **Depends on**: plans/032-handle-leaks-and-wasapi-lifecycle.md, plans/034-cli-readiness-probes-and-git-bash.md, plans/038-wpf-hud-banners-settings-and-windows-polish.md, plans/039-licenses-ci-release-soak-and-docs-hygiene.md
- **Category**: direction
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

All automated checks are green, so the single largest remaining gate between `win-v0.1.0-preview.1` and a solid v1.0 release is manual hardware, meeting-app, and signing/OAuth verification. Today those open operator checks are scattered across five different files (`windows/QA/PARITY_REPORT.md`, `plans/README.md`, `windows/UPSTREAM_SYNC.md`, `windows/RELEASING.md`, and `plans/015-audio-contracts-and-windows-capture.md`), with duplicated Stealth/detection/AEC rows and drifted commands. Consolidating them into one ordered runbook (`windows/QA/V1_CHECKLIST.md`) plus a lightweight PowerShell helper (`windows/QA/run-qa.ps1`) gives the maintainer one clear path to sign off v1.0 without touching `Cue.App` runtime code.

## Current state

Open operator checks currently live in five places:
- `windows/QA/PARITY_REPORT.md:280-300` — 11-item Operator checklist (research quality, speakers/AEC, sleep/wake & device hot-swap, meeting apps, live agents, real-CLI soak, recordings, OneDrive, Google/ICS, signing & release, macOS export).
- `plans/README.md:48-77` — Spike 002/003/005/006 operator checks + 13-row "Plan 022 operator checks (production HUD)" table.
- `windows/UPSTREAM_SYNC.md:86-101` — 10-row "Call detection: manual verification (plan 017)" table.
- `windows/RELEASING.md` — "Operator checks (open)" for Azure Trusted Signing, OAuth client, signed in-app update/rollback, and arm64.
- `plans/015-audio-contracts-and-windows-capture.md` — Bluetooth HFP and audio device hot-swap checks.
- Note: `Cue.App` already supports `--data-root <path>` (`windows/src/Cue.App/Program.cs` / `CompositionRoot.cs`) for isolated QA sessions without polluting the owner's real `%APPDATA%\Cue` or `Documents\Cue Calls`.

## Commands you will need

Run from repo root:

| Purpose | Command | Expected on success |
|---|---|---|
| PowerShell syntax parse check | `pwsh -NoProfile -Command "[void][System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path 'windows/QA/run-qa.ps1'), [ref]\$null, [ref]\$e); if (\$e.Count) { \$e; exit 1 }"` | exit 0, no parse errors |
| Dry-run help check | `pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action Help` | prints usage and exits 0 |
| Full CI test suite (from `windows/`) | `dotnet test Cue.sln -c Release --filter "Category!=Device"` | all pass, `Failed: 0` |

## Scope

**In scope**:
- `windows/QA/V1_CHECKLIST.md` (create)
- `windows/QA/run-qa.ps1` (create)
- `windows/QA/PARITY_REPORT.md` (point Operator checklist section to `V1_CHECKLIST.md`, preserving historical report data)
- `plans/README.md` (point open operator tables to `V1_CHECKLIST.md` + update plan 040 status row)
- `windows/UPSTREAM_SYNC.md` (point call-detection manual table to `V1_CHECKLIST.md`)

**Out of scope**:
- Any file under `windows/src/` or `macos/`.
- Modifying historical soak measurements in `windows/QA/PARITY_REPORT.md`.

## Git workflow

- Branch: `win/040-v1-operator-qa-runbook-and-script` from `main`
- Commit style: `docs(win-qa): consolidate v1.0 operator checklist and add QA helper script (plan 040)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Audit all 5 existing operator checklists and author `windows/QA/V1_CHECKLIST.md`

1. Read every open operator item across:
   - `windows/QA/PARITY_REPORT.md:280-300`
   - `plans/README.md:48-77`
   - `windows/UPSTREAM_SYNC.md:86-101`
   - `windows/RELEASING.md`
   - `plans/015-audio-contracts-and-windows-capture.md`
2. Deduplicate them into one ordered, numbered `windows/QA/V1_CHECKLIST.md` grouped by session type so the operator can execute related checks in one sitting:
   - **A. Automated device tests & local harness** (`Category=Device` suite + `soak.ps1 -RealCli -HandleTypes`)
   - **B. Audio, speakers (AEC + plan 028 resyncs), headphones, Bluetooth HFP, sleep/wake & device hot-swap**
   - **C. HUD interaction & Stealth per-app share matrix** (Win+Shift+S, Alt+Tab, AskBox focus, Zoom, Teams, Meet Chrome/Edge, Slack, Discord, OBS WGC/DXGI, RDP, PowerPoint, monitor unplug/DPI)
   - **D. Call detection & auto-end scenarios** (the 10 scenarios from `UPSTREAM_SYNC.md` incl. denylist + Zoom waiting room)
   - **E. End-to-end live call, restricted research quality, Sync Recap, memory vault & OneDrive**
   - **F. Speech 3-call recording gate** (links to plan 041)
   - **G. Google OAuth, real ICS feeds, Azure Trusted Signing, signed update/rollback, arm64, macOS export byte-compare**
3. Every row must have: ID, Check, Exact command/steps, Pass criterion, Status (`[ ] PASS / FAIL / BLOCKED`), and Date/Notes column. Verify zero items were dropped from any of the 5 source files.

**Verify**: Cross-check each of the 5 source lists against `windows/QA/V1_CHECKLIST.md` — every unique check is present once.

### Step 2: Create `windows/QA/run-qa.ps1` helper script

Create `windows/QA/run-qa.ps1` supporting clean sub-actions (`-Action Help | DeviceTests | LaunchIsolated | SummarizeLogs | Soak`):
- `DeviceTests`: runs `dotnet test Cue.sln -c Release --filter "Category=Device"` from `windows/` and reports pass/fail/skip summary.
- `LaunchIsolated`: builds and launches `Cue.App` with an isolated `--data-root "$env:TEMP\cue-qa-<timestamp>"` (verify exact CLI flag name in `windows/src/Cue.App/Program.cs` before writing!) and prints the data-root + log folder path.
- `SummarizeLogs`: takes `-LogDir` (defaults to latest session/log under `%LOCALAPPDATA%\Cue\Logs` or an isolated data root) and prints a concise summary of `aec` lines (min/median/max ERLE, delay ms, total `resyncs`), `call-detector` transitions, `stealth` readbacks, and `ERROR`/`WARN` counts — never printing raw transcript text or tokens.
- `Soak`: invokes `windows/QA/soak.ps1 -RealCli -HandleTypes` with configurable `-Minutes` (default `120`).

**Verify**:
```powershell
pwsh -NoProfile -Command "[void][System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path 'windows/QA/run-qa.ps1'), [ref]\$null, [ref]\$e); if (\$e.Count) { \$e; exit 1 }"
pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action Help
```
→ Both exit 0 with zero parse errors.

### Step 3: Link existing checklists to `windows/QA/V1_CHECKLIST.md`

Update the operator-checklist pointers in `windows/QA/PARITY_REPORT.md`, `plans/README.md`, and `windows/UPSTREAM_SYNC.md` so `windows/QA/V1_CHECKLIST.md` is the single source of truth (keeping historical results untouched).

**Verify** (from `windows/`):
```powershell
dotnet test Cue.sln -c Release --filter "Category!=Device"
```
→ Exit 0, `Failed: 0`.

## Test plan

- PowerShell AST parser check on `windows/QA/run-qa.ps1` (0 syntax errors).
- `pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action Help` exits 0.
- `SummarizeLogs` tested against a tiny synthetic temp log file containing sample `aec`, `stealth`, and `WARN` lines — exits 0 and prints expected summary counts.

## Done criteria

- [ ] `windows/QA/V1_CHECKLIST.md` exists and covers every open operator check from all 5 prior locations
- [ ] `windows/QA/run-qa.ps1` passes PowerShell parser check and `-Action Help` + synthetic `SummarizeLogs` smoke check
- [ ] `windows/QA/PARITY_REPORT.md`, `plans/README.md`, and `windows/UPSTREAM_SYNC.md` point to `windows/QA/V1_CHECKLIST.md`
- [ ] No files outside the in-scope list are modified (`git status`)
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- `windows/src/Cue.App/Program.cs` uses a different flag name than `--data-root` (or does not support isolated data roots) — inspect `Program.cs` first and use the exact existing flag, or report if none exists.
- Any automated test in `Cue.App.Tests` asserts specific headings/text inside `PARITY_REPORT.md` or `UPSTREAM_SYNC.md` that your link edit would break.

## Maintenance notes

- As the owner completes manual checks toward v1.0, update `windows/QA/V1_CHECKLIST.md` directly so there is never more than one checklist to maintain.
