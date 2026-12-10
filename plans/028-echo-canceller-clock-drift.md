# Plan 028: Keep echo cancellation through microphone/render clock drift

> **Executor instructions**: confirm on real loudspeakers first (step 1); if no loss is audible there, mark REJECTED.

## Status

- **Priority**: P2
- **Effort**: M
- **Risk**: MED (touches the ported canceller's alignment)
- **Depends on**: operator loudspeaker check
- **Category**: correctness
- **Planned at**: plan 025, 2026-12-07

## Why this matters

`windows/tests/Cue.Core.Tests/AecDriftSoakTests.cs`, three simulated hours: with the microphone clock 50 ppm slow, one
minute in every ~30 averages 4-7 dB of echo reduction (normally ~60 dB), because the canceller realigns only when the
reference leads by 100 ms (`MaxLiveLeadSamples`, as upstream). With the clock 50 ppm fast, reduction is a steady
~21 dB. Neither gets worse over time. The remote party could appear as "You" during a loss.

## Steps

1. On loudspeakers, run a 60-minute session with remote speech; record the `aec` log line and any "You" lines of the
   remote party.
2. In `EchoCancellationStage` (Windows-only), compare reference and microphone sample counts against capture time and
   resample or insert/drop reference samples continuously, so the canceller's lead stays near zero. Leave the ported
   canceller untouched.
3. Tighten the soak: no minute under 10 dB, and make that an assertion.

**Verify**: `$env:CUE_SOAK = '1'; dotnet test tests/Cue.Core.Tests -c Release --filter "Category=Soak"` → `Failed: 0`.

## STOP conditions

- The fix needs changes inside `AcousticEchoCanceller*.cs`: report first.

## Done criteria

- [x] Soak assertion added and passing at 0, +50 and -50 ppm; the five ported AEC tests unchanged and passing.

## Result (2026-12-07)

- Step 1 (loudspeaker confirmation) was **not run**: it needs the operator. Steps 2 and 3 were done without it, on the
  synthetic evidence, so the REJECTED branch of the executor note is still open.
- `EchoCancellationStage` feeds one reference duration per microphone duration and reads the reference along its own
  timestamps at a rate that follows the microphone capture times (slow loop, 0.02 rad/s, limited per term to
  1000 ppm). An error over 30 ms lasting 0.5 s (dropped audio) jumps instead. `AcousticEchoCanceller*.cs` unchanged.
- Soak, 180 simulated minutes per case, worst minute (jitter = microphone capture time late by up to 8 ms):
  0 ppm 34.1 dB; +50 ppm 34.1 dB; -50 ppm 33.5 dB; +50 ppm jittered 28.0 dB; -50 ppm jittered 31.1 dB. Estimated
  correction within 0.5 ppm of the true offset; no resyncs.
- Operator check: run step 1. The `aec` "Stopped" log line now ends with `clock=<n>ppm, resyncs=<n>`; resyncs that
  grow steadily during an undisturbed session would mean real callback jitter exceeds what was simulated.
