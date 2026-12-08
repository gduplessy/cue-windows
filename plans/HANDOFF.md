# Handoff: orchestrating the Cue Windows port

Read this, then `plans/README.md` (status per plan). Snapshot: 2026-12-07, `windows-port-plan` after merging 021 and the drive-letter link fix (450 tests pass, 6 skipped).

## Ground rules from the owner

- The only remote is `origin` = `gduplessy/cue-windows`. Never push to `maccman/cue`; for upstream syncs, fetch by URL only.
- Do not wait for a "go" between plans. Start each plan when its dependencies are merged, in parallel where possible. Ask only for things that need the owner.
- Never handle credentials. Windows code lives in `windows/`; upstream Swift (`Sources/`, `Tests/`, `LICENSE`) is read-only reference.
- PR #1 (`windows-port-plan` -> `main`) is open on the fork. Do not merge it unless asked.

## State at this snapshot

- Done and merged: 001-021 (021 still needs a live end-to-end check by the owner).
- Running: 022 and 024, each in its own session and worktree. Verify and merge each when it reports.
- Next: 023 (needs the owner's Google OAuth client for sign-in), then 025 after 022-024. After 022 and 024 merge: use the icons in `windows/brand/` in the tray, app and installer (the tray still draws a blue "C").
- `README.md` describes the fork and marks the HUD and installer "in progress"; update its Status table as 022-024 land.
- If a plan session died (usage limit), either tell it to continue, or check its worktree for uncommitted work before restarting the plan.

## Loop for each finished plan branch

1. In a temporary worktree of the branch:
   - `dotnet build windows/Cue.sln -c Release --no-incremental` (CI runs these from inside `windows/`) (0 warnings, 0 errors)
   - `dotnet test windows/Cue.sln -c Release --no-build --filter "Category!=Device"` (Failed: 0)
   - `dotnet format windows/Cue.sln --verify-no-changes`
   - Scope: changes only under `windows/`, `plans/`, and `.github/workflows/windows-ci.yml`; no `.swift` files.
2. Merge into `windows-port-plan` with `--no-ff`. Expected conflicts:
   - `plans/README.md` and `windows/UPSTREAM_SYNC.md` table rows: keep whichever side of each row is not `TODO`.
   - Two "Carry-over from plan N (binding)" sections appended to the same plan: keep both.
   - If one table row was edited on both sides of a hunk, compare each row with the merge base and take the side that changed it.
3. Re-run the three gates on the merged tree, then push `HEAD:windows-port-plan`.
4. Start newly unblocked plans. Give each the gates above, tell it to add a "Carry-over" section to any later plan it leaves work for, to merge `origin/windows-port-plan` before pushing, and to push only its own branch (no PR, no merge).

## Known traps

- CI flagged analyzers (CA2026, CA2027) that local builds missed. Likely cause: it ran from the repo root, ignoring `windows/global.json`; the workflow now runs inside `windows/` and prints its SDK version. Still avoid `JsonDocument.Parse(x).RootElement`.
- The root `.gitignore` rule `*.app/` hides folders ending in `.App`; `windows/.gitignore` un-ignores `src/Cue.App/`.
- `windows/spikes/` is frozen and outside the solution. Copy code from it, never reference it.

## Waiting on the owner

- Decision: memory-note names that slugify to Windows device names (`Con`, `Nul`) are currently blocked. Recommended: keep.
- Decision (open, low urgency): Codex `exec --search` is not in the 0.156.0 help; ported as-is.
- Manual hardware checks: see "Open operator checks" in `plans/README.md`, plus those recorded by plan 015 (and later 017).
- Review before the app ships: with tools on, the research prompt tells the model to search local files and MCP servers (from plan 019; not exercised with tools on). As built in 021: research has shell (Bash, PowerShell), file reads, local MCP servers, user skills and optional web search; file-edit tools and cloud MCP are off. Recommended: limit it to owner-chosen folders (asked, not yet answered).
- Decision (open): the default speech mode outputs uppercase, unpunctuated text; recasing is undecided. Codex coach turns take about 17-19 s; Claude is recommended for the coach role.
- Google OAuth client and consent-screen verification (plan 023); Azure Trusted Signing account (plan 024).
- An hourly restart-after-usage-limit task was blocked by permission settings and does not exist.
