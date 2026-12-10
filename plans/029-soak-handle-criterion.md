# Plan 029: Settle the soak's handle-count criterion

> **Executor instructions**: Follow the steps, run each verification, honor the STOP conditions, update the row in
> `plans/README.md`.

## Status

- **Priority**: P3
- **Effort**: S
- **Risk**: LOW
- **Depends on**: plans/025-hardening-soak-and-parity-qa.md
- **Category**: tests
- **Planned at**: plan 025, 2026-12-07

## Why this matters

Plan 025 asks for handles stable within 5% after minute 15. The 3-hour stub replay ranged 292-337 around a baseline
of 304 with no upward trend (table in `windows/QA/PARITY_REPORT.md`). Single samples against one baseline cannot tell
oscillation (likely thread-pool and GC timing, not verified) from a slow leak, and the real-CLI run has not been done.

## Steps

1. In `windows/QA/soak.ps1`, sample handles every 30 s and report the median of each 15-minute window.
   **Verify**: a `-Minutes 45` stub run prints three medians.
2. Run the 3-hour soak with `-RealCli` (operator approval: it spends plan quota).
   **Verify**: every window median after the first is within 5% of the first window's, or go to step 3.
3. If medians climb, list handle types with Sysinternals `handle.exe -s -p <pid>` at the start and end and fix the
   owner of the growing type.

## Outcome (2026-12-09)

Step 1 done. Step 2 run three times with `-RealCli` (two 3-hour runs, one 2-hour diagnostic with handle types); see
`windows/QA/PARITY_REPORT.md`. Step 3 became a per-type sampler (`windows/QA/HandleTypes.ps1`, no `handle.exe`): only
Event and Thread handles swing, together, and return to their floor. The criterion was then loosened by owner decision
(`windows/QA/SoakVerdict.ps1`, rule in its header), then a second time to a whole-run rule. Run 4 passes it; the diagnostic run 3 fails it on a rising last three windows.

## STOP conditions

- The growth is inside a third-party library or the runtime.

## Done criteria

- [x] PASS or FAIL against the windowed criterion recorded in `windows/QA/PARITY_REPORT.md`
