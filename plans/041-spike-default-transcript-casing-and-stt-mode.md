# Plan 041: Spike — settle default ALL-CAPS transcript UX and STT model default before v1.0

> **Executor instructions**: This is a **design/spike plan**, not a production
> implementation plan. Do not change shipping defaults in `windows/src/` unless
> an explicit decision is approved afterward. Run every measurement step,
> record exact numbers, and produce the decision artifact. Update the status
> row in `plans/README.md` when done.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/src/Cue.Speech/SherpaTranscriptionEngine.cs windows/src/Cue.Speech/Models/ModelManifest.cs windows/spikes/SttSpike/FINDINGS.md`
> If any in-scope reference file changed since this plan was written, note the
> changes in the spike report before proceeding.

## Status

- **Priority**: P2
- **Effort**: M
- **Risk**: LOW
- **Depends on**: plans/040-v1-operator-qa-runbook-and-script.md
- **Category**: direction
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

`README.md:63`, `plans/README.md:30`, `plans/HANDOFF.md:46`, and `windows/QA/PARITY_REPORT.md:256` all leave an unresolved v1.0 product decision: default streaming mode (Zipformer 2023-06-26) outputs **ALL-CAPS, unpunctuated text** into the live HUD and exported Markdown call notes. High-Accuracy two-pass mode (Parakeet TDT 0.6B v2 + Silero VAD) is already implemented in `Cue.Speech` and produces cased, punctuated finals (~660 MB extra download, ~0.38 vs ~0.20 RTF), and sherpa-onnx also supports lightweight on-device punctuation/recasing models. This spike settles the default experience with real call audio before v1.0 ships.

## Current state

- `windows/src/Cue.Speech/Models/ModelManifest.cs` — defines `ZipformerId` (~190 MB), `ParakeetId` + `SileroVadId` (~660 MB total).
- `windows/src/Cue.Speech/SherpaTranscriptionEngine.cs` — implements `TranscriptionMode.Default` (streaming Zipformer) and `TranscriptionMode.HighAccuracy` (streaming Zipformer partials + Parakeet VAD finals).
- `windows/spikes/SttSpike/FINDINGS.md` — defines the "OPERATOR: real-call validation" gate (3 real calls ≥ 5 min each, measuring WER, proper-noun recall, latency, and RTF).
- `windows/src/Cue.App/Settings/SettingsViewModel.cs` & `ReadinessService.cs` — switching `HighAccuracy` currently requires restarting Cue.

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Build | `dotnet build Cue.sln -c Release` | exit 0, 0 warnings, 0 errors |
| Existing speech device tests | `dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~SherpaTranscriptionDeviceTests"` | all pass, `Failed: 0` |
| Full CI test suite | `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |

## Scope

**In scope** (spike & decision outputs only):
- `windows/QA/STT_UX_DECISION.md` (create — measurements, option comparison, and concrete recommendation)
- Optional throwaway benchmark harness under `windows/spikes/` ONLY if needed to time a sherpa-onnx punctuation model (never referenced by `Cue.sln`)
- `plans/README.md` (status row update only)

**Out of scope**:
- Modifying `windows/src/Cue.Speech/**` or `windows/src/Cue.App/**` production code (implementation happens in a follow-up plan once the owner picks an option).
- Committing real call recordings or personal transcripts to git (keep WAVs in `%TEMP%` only!).

## Git workflow

- Branch: `win/041-spike-default-transcript-casing-and-stt-mode` from `main`
- Commit style: `docs(win-qa): record real-call STT comparison and casing UX decision (plan 041)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Collect or verify operator real-call benchmark inputs

1. Check whether the operator has provided 3 dual-channel call WAV recordings (≥ 5 min each, captured via `AudioCaptureSpike` or `Cue.App` debug capture) as specified in `windows/spikes/SttSpike/FINDINGS.md`.
2. If real recordings are not available on disk, **STOP** and ask the operator for them (or confirm whether to evaluate using public CC-licensed multi-speaker meeting audio such as AMI/LibriSpeech clips as a secondary baseline). Never fabricate WER numbers.

**Verify**: 3 recordings present locally (outside git) and verified as readable 16 kHz / 48 kHz WAVs.

### Step 2: Benchmark the three candidate v1.0 UX options

Evaluate all three options with concrete measurements (download size, RAM delta, two-channel RTF, WER, proper-noun recall, partial-to-final latency, and exported Markdown readability):
- **Option A — Zipformer default + lightweight punctuation/casing pass:** check whether `org.k2fsa.sherpa.onnx` 2.0.3 exposes `OfflinePunctuation` (`sherpa-onnx-punct-ct-transformer-zh-en-vocab272727-2024-04-12` or English-only punctuator) and measure its download size, RAM, latency per finalized utterance, and casing/punctuation quality on Zipformer output.
- **Option B — First-run mode picker in System Readiness:** keep Zipformer (~190 MB) as "Fast (ALL-CAPS)" and Parakeet (~850 MB total) as "High Accuracy (punctuated, recommended on modern CPUs)" side by side on first-run setup instead of hiding High Accuracy under Settings > Transcription.
- **Option C — Parakeet default (with Zipformer fallback on slow CPUs):** measure whether two-channel RTF on the dev machine (`0.38` on i7-5820K) leaves comfortable headroom during a full live call with AEC + HUD + Claude CLI.

**Verify**: Every option has measured download MB, RAM MB, RTF, latency ms, and sample sanitized output comparison in `windows/QA/STT_UX_DECISION.md`.

### Step 3: Write `windows/QA/STT_UX_DECISION.md` with clear recommendation and follow-up plan outline

Include:
1. Summary table comparing Options A, B, and C across all metrics.
2. Recommendation + concrete trade-offs and open questions for the owner.
3. Exact file list and interface changes needed if the recommended option is approved as a follow-up implementation plan.

**Verify**: `git status` shows no audio files, no personal transcripts, and no unintended changes under `windows/src/`.

## Test plan

- Spike plan: verification is reproducible measurements recorded in `windows/QA/STT_UX_DECISION.md` plus `dotnet test Cue.sln -c Release --filter "Category!=Device"` exiting 0.

## Done criteria

- [ ] `windows/QA/STT_UX_DECISION.md` written with real measurements (no fabricated metrics) for Options A, B, and C
- [ ] `git status` confirms no WAV files, transcripts, or production source changes were staged/created
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- Real-call recordings are not yet available from the operator — report `BLOCKED: waiting on operator recordings` rather than fabricating metrics.
- `org.k2fsa.sherpa.onnx` 2.0.3 C# bindings do not expose `OfflinePunctuation` — record that finding directly under Option A and proceed with Options B and C.

## Maintenance notes

- Once the owner picks an option from `windows/QA/STT_UX_DECISION.md`, author a small scoped implementation plan (and update `README.md:63` once ALL-CAPS is no longer the default).
