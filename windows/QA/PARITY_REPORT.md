# Parity and stability report (plan 025, 2026-12-07)

Machine: Windows 11 Pro build 26100, i7-5820K, default audio device WH-1000XM3 (Bluetooth), .NET SDK 10.0.404,
Claude Code 2.1.339, codex-cli 0.174.0. Companion: [SECURITY_REVIEW.md](SECURITY_REVIEW.md).

**Verdict: not ready to call 1.0.** Open: loudspeaker confirmation of the clock-drift fix (plan 028), the soak
handle criterion (plan 029: FAIL on both real-CLI runs, handles released by the end), Google
sign-in and code signing (BLOCKED), and the operator checklist below. No synthetic input was sent to the desktop, no
real call was read or recorded, nothing was tagged or released.

## Parity checklist (plan section 8)

| # | Item | Status | Evidence |
|---|---|---|---|
| 1 | Ported tests plus Windows path/URI/CLI tests | PASS | Gates at the end of this report |
| 2 | Both channels on speakers (AEC) and headphones (bypass) | UNVERIFIED live | Headset: capture and model device tests pass; two-channel real-time factor 0.195 default, 0.382 high accuracy; WER 0% on the bundled sample in both modes; self-tone excluded (-5.9 dB, include control +155.9 dB). Loudspeaker echo not tested |
| 3 | Auto-detect and auto-end on Zoom, Teams, Meet, Slack | UNVERIFIED | State machine and detector tests; device enumeration median 26.8 ms, p95 81.9 ms. No meeting app was used |
| 4 | Stealth: hidden from shares on, visible off | Automated capture PASS; per-app UNVERIFIED | Readback `0x11`, hidden in GDI and WGC with Stealth on, visible with it off |
| 5 | Brief, tips, research, Likely Next, summary, Sync Recap, memory update/undo/compact | Partial | Unit and harness tests; real CLIs with tools off (plan 019). Tools-on research and Sync Recap not run live |
| 6 | Google sign-in, meeting in the brief, sign-out revokes | BLOCKED | No OAuth client. Fakes only |
| 7 | Zero `claude`/`node` after quit or crash | PASS (crash) | `taskkill /F` mid-research: 0 of 4 descendants left. Tray quit of the app: operator |
| 8 | Signed update `win-v1.0.0` to `win-v1.0.1` with rollback | BLOCKED | No Azure Trusted Signing, `SignerPin` null. Unsigned install, `Update.exe` update and rollback were verified in plan 024 |

Screenshots (rendered from test data by the HUD device test, Stealth off): [hud](screenshots/hud.png),
[hud 2](screenshots/hud-2.png), [hud 3](screenshots/hud-3.png), [call detected](screenshots/banner-detected.png),
[auto-end](screenshots/banner-autoend.png), [notice](screenshots/banner-notice.png). They are WPF visual renders, not
screen captures of a meeting.

## Soak

### 3-hour harness replay (stub agents)

`windows/QA/soak.ps1 -Minutes 180`. This exercises the orchestrator, context store, memory and process lifetime; it
does **not** exercise audio, speech, the HUD or real CLI processes. The real-CLI run the plan asks for was not done:
three hours would have spent the owner's plan quota. Operator: `windows/QA/soak.ps1 -RealCli`.

Exit 0 after 180.5 minutes: 500 segments (the transcript's last line is at 180 min), no errors in the logs
(`tool_errors` 0).

| Criterion (after minute 15) | Verdict | Measured |
|---|---|---|
| Working set growth under 20% | PASS | 55.0 to 50.8 MB, never above 55.2 |
| Handles stable within 5% | **FAIL as written** ([plan 029](../../plans/029-soak-handle-criterion.md)) | Baseline 304; range 292-337 (-4% to +11%); 7 of 33 samples outside. Median 304, final 298, second-half mean lower than first (303 vs 313): oscillation, no growth |
| Prompt files at most active processes | PASS (trivially: stub agents start no processes) | 0 files, 0 children |

| Minute | Working set MB | Private MB | Handles | Threads | Children | Prompt files |
|---|---|---|---|---|---|---|
| 5 | 55.8 | 20.6 | 295 | 9 | 0 | 0 |
| 10 | 54.8 | 18.5 | 292 | 11 | 0 | 0 |
| 15 | 55 | 18.7 | 304 | 9 | 0 | 0 |
| 20 | 55.1 | 18.8 | 316 | 9 | 0 | 0 |
| 25 | 55.2 | 19 | 319 | 9 | 0 | 0 |
| 30 | 55.1 | 18.7 | 328 | 8 | 0 | 0 |
| 35 | 54 | 18.9 | 328 | 9 | 0 | 0 |
| 40 | 53.1 | 18.4 | 295 | 8 | 0 | 0 |
| 45 | 52.9 | 18.4 | 307 | 9 | 0 | 0 |
| 50 | 53.1 | 18.4 | 298 | 9 | 0 | 0 |
| 55 | 53 | 18.4 | 301 | 9 | 0 | 0 |
| 60 | 52.8 | 18.5 | 313 | 9 | 0 | 0 |
| 65 | 52.8 | 18.6 | 292 | 9 | 0 | 0 |
| 70 | 52.5 | 18.4 | 304 | 9 | 0 | 0 |
| 75 | 52.6 | 18.6 | 310 | 9 | 0 | 0 |
| 80 | 51.6 | 18.3 | 322 | 8 | 0 | 0 |
| 85 | 51.6 | 18.2 | 328 | 9 | 0 | 0 |
| 90 | 51.7 | 18.5 | 337 | 9 | 0 | 0 |
| 95 | 51.5 | 18.2 | 328 | 9 | 0 | 0 |
| 100 | 51.5 | 18.4 | 334 | 9 | 0 | 0 |
| 105 | 51.5 | 18.3 | 292 | 8 | 0 | 0 |
| 110 | 51.4 | 18.5 | 301 | 9 | 0 | 0 |
| 115 | 51.1 | 18.4 | 313 | 8 | 0 | 0 |
| 120 | 51.3 | 18.7 | 298 | 9 | 0 | 0 |
| 125 | 51 | 18.5 | 298 | 9 | 0 | 0 |
| 130 | 51.4 | 18.6 | 301 | 8 | 0 | 0 |
| 135 | 51.4 | 18.8 | 292 | 9 | 0 | 0 |
| 140 | 51.2 | 18.4 | 292 | 9 | 0 | 0 |
| 145 | 51.2 | 18.4 | 304 | 9 | 0 | 0 |
| 150 | 51.2 | 18.6 | 295 | 9 | 0 | 0 |
| 155 | 51.2 | 18.6 | 295 | 8 | 0 | 0 |
| 160 | 50.9 | 18.6 | 307 | 9 | 0 | 0 |
| 165 | 50.9 | 18.6 | 316 | 8 | 0 | 0 |
| 170 | 51.1 | 18.6 | 292 | 9 | 0 | 0 |
| 175 | 50.8 | 18.6 | 298 | 9 | 0 | 0 |

### Windowed handle criterion (plan 029, 2026-12-08, stub agents)

Replaces "handles stable within 5%" above: `soak.ps1` now samples every 30 s and judges 15-minute window medians. The
first rule here was that every window median must be within 5% of the first window's. The verdicts below for the stub
runs and real-CLI runs 1 and 2 were judged by that rule and stand.

**Rule loosened after the data (owner decision, 2026-12-09).** After three real-CLI runs the rule became (in
`windows/QA/SoakVerdict.ps1`): the last window's median within 5% of the first, no climb across the last three window
medians, and the swing confined to Event and Thread handles that return to their floor (needs `-HandleTypes`). Why: the
diagnostic run showed the window swings are thread-pool churn that always returns, which the every-window rule reads as
failure. It was changed after seeing the results, so a pass under it is weaker evidence than a pass under the original
rule would have been. Under the new rule, runs 1 and 2 (no handle types) read UNCONFIRMED, not PASS; the 3-hour stub run
reads UNCONFIRMED; the 45-minute stub run is INCOMPLETE (fewer than four windows).

**Second loosening after the data (owner decision, 2026-12-09, after runs 3 and 4).** Runs 3 and 4 failed the rule above
only on the timing of the last windows (last window +8.7% and +8.6% from the first; Event and Thread not at their floor
in the last window), although only Event and Thread moved and nothing grew over the run. The rule in
`windows/QA/SoakVerdict.ps1` is now a whole-run one: (a) the median handle count of the second half within 10% of the
first half's; (b) only Event and Thread handles move (any other type moving by 10 or more fails); (c) no monotonic rise
across the last three window medians. The last-window 5% check and the back-at-floor check are dropped. This is the
second change to the pass condition made after seeing data, so a pass under it is weaker evidence than a pass under the
original rule. Runs without `handle-types.csv` read UNCONFIRMED, never PASS. The per-window and per-type tables are still
printed. The recorded FAIL verdicts of runs 1 and 2 (original rule), and of runs 3 and 4 (first loosened rule, below),
are unchanged.

Verdicts under the whole-run rule (`Get-SoakVerdict` on the saved samples):

| Run | Verdict | Why |
|---|---|---|
| Real-CLI run 1 (3 h) | UNCONFIRMED | halves +3.2%, no climb; no handle types |
| Real-CLI run 2 (3 h) | UNCONFIRMED | halves +3.7%, no climb; no handle types |
| Diagnostic run 3 (2 h) | **FAIL** | halves -2.3% and only Event and Thread move, but the last three medians rise 365, 373, 386 |
| Run 4 (2 h) | **PASS** | halves +6.6% (362 to 386), last three medians 381, 380, 393 (not rising), only Event (100-165) and Thread (16-48) move |

The run 3 FAIL is a three-window rise of +5.7% that the same run's earlier windows (down to 360) do not continue; the
rule is applied as written. One run passes; the other run with handle types fails the climb check.

| Run | Verdict | Median handles per window |
|---|---|---|
| `-Minutes 180` | **PASS** | 297, 309, 309, 300, 306, 300, 300, 297, 300, 303, 300, 300 (0% to +4%) |
| `-Minutes 45` | **FAIL** | 310, 329.5, 344.5 (+6.3%, +11.1%) |
| `-Minutes 180 -RealCli`, run 1 | **FAIL** | 344.5, 386, 371.5, 377, 354.5, 359.5, 392, 371.5, 392, 388.5, 365.5, 358 (0% to +13.8%, 8 outside) |
| `-Minutes 180 -RealCli`, run 2 | **FAIL** | 344, 365.5, 367, 406.5, 372, 365, 373.5, 377, 391, 411.5, 428, 347.5 (0% to +24.4%, 10 outside) |

- Both stub runs: exit 0, no stderr output, `tool_errors` 0, no child processes or prompt files in any sample.
- The two runs ran at the same time as separate processes. The 45-minute run climbed through all three windows while
  the 3-hour run's first three read 297, 309, 309. The cause is unknown, and 45 minutes is too short to tell a climb
  from the oscillation seen in the 3-hour runs. Handle types were not listed.
- The 3-hour run rose and returned (last window 300): no sign of a leak in it.
- Working set after minute 15: 54.6 to 52.1 MB, maximum 59.9 (3-hour run).
- Stub agents start no processes, so the stub runs say nothing about handles held for real CLI runs.

Real-CLI run 1 (owner approved; Claude backend, `claude-haiku-4-5`, tools off): exit 0 after 180.7 minutes, no stderr.

- The 5-hour plan limit was hit at about minute 153; later agent turns and the final memory update failed. Not rerun.
  The ten windows before it already FAIL (7 outside).
- No sustained climb: the last window is 358 (+3.9%), single samples after minute 15 ranged 319-419 and the final one
  was 326. Plan step 3 applies to climbing medians, so handle types were not listed (`handle.exe` is not installed).
- Working set 58.8 to 61.0 MB, maximum 65.0 (under 20%). Private memory window medians rose slowly, 20.9 to 22.4 MB.
- 0-3 child processes, never more prompt files than children; no harness children or prompt files left afterwards.
- Also logged: 84 research results with `found=false` (tools are off) and 13 research JSON decode failures, where
  the model added text after the JSON block. Not investigated.
- Handle counts cover the harness process only, not its CLI children.

Real-CLI run 2 (owner approved; same settings, with the research reply decoding fix merged, no other soak or build
started by this session alongside): exit 0 after 181 minutes, no stderr, no plan-limit messages.

- Medians rose from 373.5 (minute 90-105) to 428 (minute 150-165), then fell to 347.5 (+1.0%) in the last window. The
  final sample was 319, the lowest after minute 15. The handles were released, so this is not a monotonic leak; what
  held them is unknown. Plan step 3 was not run: no handle types were listed, and `handle.exe` is not installed.
- Research decode failures: **0** (run 1: 13). All 159 research workers returned `found=false`, with tools off.
- 3 coach turns timed out after 25 s, around minute 145. The final memory update succeeded.
- Working set 58.3 to 66.9 MB (+15%, under 20%). Private memory window medians 20.3 to 21.4 MB, single samples up to
  30.4.
- 0-3 child processes, never more prompt files than children; none left afterwards.

Diagnostic run 3 (owner approved; not a verdict run; `soak.ps1 -RealCli -HandleTypes -Minutes 120`, handles by object
type every 30 s via `windows/QA/HandleTypes.ps1`, no extra tool): exit 0 after 120.8 minutes, no stderr, no plan-limit
messages, 0 research decode failures, 0 timeouts. Window medians 355, 380.5, 363.5, 394.5, 360, 365, 373, 386 (0% to
+11.1%): the same swings as runs 1 and 2, no sustained climb (first-half median 380, second-half 369.5).

| Handle type | Window medians (15 min) | Min | Max | Last |
|---|---|---|---|---|
| Event | 121, 138, 126, 148, 123, 127, 133, 142 | 99 | 162 | 99 |
| Thread | 26, 34, 29, 39, 27, 29, 32, 36 | 15 | 46 | 15 |
| File | 53 in every window | 50 | 56 | 51 |
| EtwRegistration | 95 in every window | 95 | 95 | 95 |
| Job, Process | 2 in every window | 1 | 3 | 1 |
| Key, Semaphore, Section, others | flat | | | |

- Only **Event** and **Thread** handles rise and fall. They move together (correlation 1.0, about 2 events per thread)
  and both return to their floor (Event 99, Thread 15; last sample 318 handles in total).
- **File** handles track the number of CLI children (correlation 0.96, 50-56): the pipes of the agent processes.
- Read: the swings are .NET thread-pool and timer threads being added during bursts of agent work and retired after
  idle, each holding a thread handle and about two events. They are not a leak, and not tied to the number of CLI
  children. The peak of 46 thread handles was sampled at minute 113; threads sat at 41 for several minutes in
  places, so a window median can read +10% to +24% without anything held for good.
- Judged by the new rule, this run is **FAIL**: its last window median is +8.7% from the first (outside 5%) and the last
  three medians rise (365, 373, 386), although Event (101-162, last window low 116) and Thread (17-46, last window low
  24) are back at their floor. So no real-CLI run passes the new rule yet; the run that came closest to showing the
  cause still fails it on timing of the last windows.
- Open: this is an inference from the type pattern. Which component starts the extra threads was not traced.
- The recorded FAIL verdicts of runs 1 and 2 are unchanged.

Verdict run 4 (owner approved; `soak.ps1 -RealCli -HandleTypes -Minutes 120`, judged by the merged `SoakVerdict.ps1` rule
unchanged): exit 0 after 120.7 minutes, no stderr, no plan-limit messages, 0 decode failures, 0 timeouts.

Verdict: **FAIL** (`last window 8.6% from the first (outside 5%); last three medians 381, 380, 393 (not climbing);
Event 100-165, last window low 135 (NOT back at floor); Thread 16-48, last window low 33 (NOT back at floor)`).

| Window (min) | 0-15 | 15-30 | 30-45 | 45-60 | 60-75 | 75-90 | 90-105 | 105-120 |
|---|---|---|---|---|---|---|---|---|
| Median handles | 362 | 376 | 378.5 | 355 | 388.5 | 381 | 380 | 393 |
| Delta from first | 0% | +3.9% | +4.6% | -1.9% | +7.3% | +5.2% | +5.0% | +8.6% |

| Handle type | First-window median | Last-window median | Run min | Run max | Last-window min |
|---|---|---|---|---|---|
| Event | 125 | 145 | 100 | 165 | 135 |
| Thread | 28 | 37 | 16 | 48 | 33 |
| File | 53 | 53 | 50 | 56 | 50 |
| Job, Process | 2 | 2 | 1 | 3 | 1 |
| ALPC Port, TpWorkerFactory, Semaphore | flat | flat | | | |

- Read: the window medians stay within about +9% and do not climb over the last three windows, so the rule's trend
  check passes. The rule still fails the run twice: the last window is outside 5% of the first, and Event and Thread
  were not at floor in the last window (last-window minimum 135 and 33 against run minimums 100 and 16). Only Event and
  Thread move, as in run 3. Whether the higher plateau in the second half is more threads kept after bursts or a slow
  rise cannot be told from this run: the lowest Event and Thread samples of the last window sit about 35 and 17 above
  the run floor.
- No rule or criterion was changed to fit this result. Two real-CLI runs (3 and 4) now FAIL the new rule, so the open
  item stands: a passing real-CLI run, or a decision on the rule.

### Component soaks (opt-in tests, `CUE_SOAK=1`)

| Test | Result |
|---|---|
| `SherpaIdleSoakTests`: 30 min of digital zeros, 4x real time | PASS: no text, working set flat at 315-319 MB |
| `HudChurnSoakTests`: 3000 card updates, off-screen window | PASS: managed heap flat at 4.0 MB, working set 169-181 MB, handles 756-767, about 60 ms CPU per update. Transcript drawer not exercised |
| `AecDriftSoakTests`: 3 simulated hours per clock offset | PASS for "no degradation over time"; drift causes dips, below |
| `AecBenchmarks` (`CUE_PERF=1`) | PASS: 60 s of audio in 1.89 s (budget 3 s). CI keeps `CUE_PERF` unset: shared runners are too variable for a wall-clock budget |

Echo reduction on synthetic echo (not a loudspeaker):

| Microphone clock offset | Reduction over 3 h | Minutes under 10 dB |
|---|---|---|
| 0 ppm | 143-161 dB (numerical floor; the test caps at 40 dB) | 0 of 180 |
| +50 ppm | steady 20.8 dB, no change from start to end | 0 of 180 |
| -50 ppm | about 60 dB, with one minute at 4-7 dB about every 30 min | 7 of 180 |

The table above is the state before [plan 028](../../plans/028-echo-canceller-clock-drift.md). After it, the same soak
(also with 8 ms of microphone timestamp jitter) has no minute under 28 dB at 0 or ±50 ppm; loudspeaker check open.

Feeding the speech engine faster than it decodes grows memory (unbounded chunk queue, about 3.8 MB per audio minute).
Live capture arrives at real time and decodes at about 0.2, so this is not reachable in normal use.

## Lifecycle

| Check | Status | Evidence |
|---|---|---|
| Sleep/wake during a session | UNVERIFIED | Needs the operator |
| Unplug/replug headset | UNVERIFIED | Needs the operator |
| Switch default device | UNVERIFIED | Needs the operator |
| `taskkill /F` mid-research | PASS | Real CLI, killed at 29 s: no descendants, no prompt files |
| 20 memory updates in a OneDrive vault | Simulated PASS; OneDrive UNVERIFIED | `MemorySyncContentionTests`: 20 updates while another handle holds the files, note parses, no temp files left; the owner's OneDrive was not written to |
| Capture start/stop releases the device | PASS | 20 cycles. The test now bounds handle growth only: a falling count had failed it |

## Carry-over decisions

| From | Item | Result |
|---|---|---|
| 014 | Byte-compare with a real macOS export | Operator (needs a Mac export) |
| 016 | Perf budget, drift, loudspeaker echo | Done, plan 028, operator |
| 020 | Real-call gate; idle zeros | Recordings still pending (measure with `SherpaTranscriptionEngine`; default mode unchanged). Zeros soak done; real hardware idle check open |
| 022 | Stealth surfaces | Recommend no change: the Settings copy already says Settings and the tray stay visible; accept IME and touch keyboard windows |
| 022 | Parity gaps (HUD not resizable, transcript not selectable, no pulse/hover, no per-line copy, meeting title rule, auto-end banner replaces detected) | Recommend accepting for 1.0. Owner call |
| 022 | Operator check table, popup check by screen capture | Open |
| 023 | Live Google; real ICS feeds | BLOCKED; UNVERIFIED |
| 023 | `calendar.calendarlist.readonly` scope | Recommend keeping it and including it in verification |
| 023 | "Apple Calendar" in prompts | Done (plan 027) |
| 023 | Root `README.md` status and installer text | Stale; outside this plan's paths |
| 024 | Signing, workflow run, in-app update, arm64, vpk signing of `Google.Apis*`/`Ical.Net` | BLOCKED or UNVERIFIED: `windows/RELEASING.md` "Operator checks (open)" |

## Device tests

Run with microphone and camera idle. Platform: 21 pass, 1 skip, 1 failure (`StopReleasesDevice`, a test bug, fixed and
passing on its own). App: 1 pass, 1 skip. The whole device suite was **not** rerun as one pass after that fix.

## Gates

Run from `windows/` on 2026-12-07:

- `dotnet build Cue.sln -c Release --no-incremental`: 0 warnings, 0 errors.
- `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"`: Failed 0 (App 66, Core 367 with 7 opt-in or
  documented skips, Platform 196).
- `dotnet format Cue.sln --verify-no-changes`: exit 0.

## Operator checklist

Mark each PASS or FAIL here.

1. **Check research quality** with the restricted agents (plan 026) in a real call, and decide which folders to list.
2. **Speakers:** play remote speech; no "You" lines of the other party; `aec` log shows delay under 240 ms and positive
   ERLE. Switch speakers and headphones mid-call. Leave a real device idle and confirm no text.
3. **Devices:** sleep/wake, unplug/replug the headset, switch the default device, each during a session.
4. **Meeting apps:** Zoom, Teams, Meet (Chrome, Edge), Slack, Discord, OBS, RDP, PowerPoint: detection, auto-end, and
   Stealth per the "Plan 022 operator checks" table in `plans/README.md`. A visible HUD with readback `0x11` blocks
   the release.
5. **Live agents:** one real call with brief, research, Sync Recap, memory undo and compact; then quit from the tray and
   confirm no `claude`/`node` processes.
6. **Real-CLI soak:** `pwsh windows/QA/soak.ps1 -RealCli -HandleTypes` (3 hours of plan quota). It prints the plan 029 verdict (whole-run rule); on
   FAIL, follow step 3 of that plan.
7. **Recordings:** the speech real-call gate (`windows/spikes/SttSpike/FINDINGS.md`) and call-detection scenarios.
8. **OneDrive:** memory vault in a synced folder, run several updates, open the files.
9. **Google:** create the OAuth client (`windows/RELEASING.md`), sign in, check the meeting title, sign out; try real
   Google and Outlook ICS addresses, including a moved recurring instance.
10. **Signing and release:** Azure Trusted Signing, pin the signer, run the workflow, signed update and rollback, arm64.
11. **macOS export:** compare one export byte for byte.
