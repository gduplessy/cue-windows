# Handoff: orchestrating the Cue Windows port

Read this, then `plans/README.md` (status per plan). Snapshot: post-PR #1 (`main`) and unsigned preview release `win-v0.1.0-preview.1`.

## Ground rules from the owner

- The only remote is `origin` = `gduplessy/cue-windows`. Never push to `maccman/cue`; for upstream syncs, fetch by URL only.
- Do not wait for a "go" between plans. Start each plan when its dependencies are merged, in parallel where possible. Ask only for things that need the owner.
- Never handle credentials. Windows code lives in `windows/`; upstream Swift (`macos/Sources/`, `macos/Tests/`, `LICENSE`) is read-only reference.
- PR #1 (`windows-port-plan` -> `main`) is merged. Feature and hardening branches now target `main`.

## State at this snapshot

- Done and merged: 001-024. 023 works against fakes only: live Google sign-in is blocked on the owner's OAuth client (`windows/RELEASING.md`). Open for the owner: live end-to-end call (021), operator checks in `plans/README.md` (022), signing setup and signer pin in `windows/RELEASING.md` (024).
- 025: reports in `windows/QA/`, including the 3-hour stub soak. The real-CLI soak and operator checks are not done.
- 026, 027 and 028 (code) are done. Rerun the `Restricted` Device tests after any Claude or Codex CLI update. 028 needs the owner: a loudspeaker session (its step 1) and a watch on `resyncs` in the `aec` log line. 029 (soak handle criterion): original rule FAILed on two real-CLI runs; a diagnostic run showed only Event and Thread handles swing and return (thread-pool churn, not a leak); the rule was loosened by the owner twice after the data (`windows/QA/SoakVerdict.ps1`, now a whole-run rule: halves within 10%, only Event and Thread move, no monotonic rise over the last three windows). Under it run 4 (120 min, real CLI) PASSes and run 3 FAILs on a rising last three windows; runs 1 and 2 are UNCONFIRMED. One more passing real-CLI run would firm it up.
- Follow-up hardening plans (030+): intermittent tests (`CommandLineLimitThrows206`, `ConcurrentLaunchesReachEof`) fixed in 030; prompt delimiter escaping fixed in 031; see `plans/README.md` for full status.
- `README.md` describes the fork; keep its Status table current as work lands.
- If a plan session died (usage limit), either tell it to continue, or check its worktree for uncommitted work before restarting the plan.

## Loop for each finished plan branch

1. In a temporary worktree of the branch (run `dotnet` commands from `windows/` so `windows/global.json` applies):
   - `dotnet build Cue.sln -c Release --no-incremental` (0 warnings, 0 errors)
   - `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` (Failed: 0)
   - `dotnet format Cue.sln --verify-no-changes`
   - Scope: changes only under in-scope Windows/workflow/doc paths; never modify `macos/` or `windows/spikes/`.
2. Merge into `main` with `--no-ff` (or fast-forward as appropriate). Expected conflicts:
   - `plans/README.md` and `windows/UPSTREAM_SYNC.md` table rows: keep whichever side of each row is not `TODO`.
   - Two "Carry-over from plan N (binding)" sections appended to the same plan: keep both.
   - If one table row was edited on both sides of a hunk, compare each row with the merge base and take the side that changed it.
3. Re-run the three gates on the merged tree, then push `HEAD:main` when ready.
4. Start newly unblocked plans with the gates above and scope boundaries clearly stated.

## Known traps

- CI flagged analyzers (CA2026, CA2027) that local builds missed. Likely cause: it ran from the repo root, ignoring `windows/global.json`; the workflow now runs inside `windows/` and prints its SDK version. Still avoid `JsonDocument.Parse(x).RootElement`.
- The root `.gitignore` rule `*.app/` hides folders ending in `.App`; `windows/.gitignore` un-ignores `src/Cue.App/`.
- `windows/spikes/` is frozen and outside the solution. Copy code from it, never reference it.

## Waiting on the owner

- Decision: memory-note names that slugify to Windows device names (`Con`, `Nul`) are currently blocked. Recommended: keep.
- Manual hardware checks: see "Open operator checks" in `plans/README.md`, plus those recorded by plan 015 (and later 017).
- Research and brief agents are restricted by default since plan 026 (see `windows/QA/SECURITY_REVIEW.md` S1). Their prompts still mention shell and MCP lookups; the adapter appends a no-shell note. Not exercised in a real call.
- Decision (open): the default speech mode outputs uppercase, unpunctuated text; recasing is undecided. Codex coach turns take about 17-19 s; Claude is recommended for the coach role.
- Google OAuth client and consent-screen verification (plan 023); Azure Trusted Signing account (plan 024).
- Decision: 023 added the `calendar.calendarlist.readonly` scope for the calendar picker (recommended: keep, or drop the picker).
- An hourly restart-after-usage-limit task was blocked by permission settings and does not exist.
