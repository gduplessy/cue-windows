# Plan 005: Spike: choose the on-device speech-to-text engine and model

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueCore/Transcription/TranscriptionEngine.swift macos/Sources/CueCore/Transcription/AppleSpeechEngine.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: MED
- **Depends on**: plans/002-spike-audio-capture.md
- **Category**: direction
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

macOS gives Cue a free, built-in streaming recognizer (`SpeechAnalyzer`). Windows has none of comparable
quality, so the port must ship or download a model and run it locally. The model choice drives download size,
CPU/GPU load during multi-hour calls, latency of coach tips, and accuracy on names. This spike measures the
candidates on real call audio and settles open decision #1 in `docs/WINDOWS_PORT_PLAN.md` §9.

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

- Engine contract to satisfy (`macos/Sources/CueCore/Transcription/TranscriptionEngine.swift`, full file):
  ```swift
  public struct TranscriptionUpdate: Sendable { let channel: AudioChannel; let text: String; let isFinal: Bool; let timestamp: Date }
  public protocol TranscriptionEngine: Sendable {
      var name: String { get }
      func startChannel(_ channel: AudioChannel, audioStream: sending AsyncStream<AVAudioPCMBuffer>,
                        onUpdate: @escaping @Sendable (TranscriptionUpdate) -> Void) async throws
      func updateVocabulary(_ terms: [String]) async
      func stopAll() async
  }
  ```
  Two channels run concurrently (`you`, `remote`); updates are *volatile* (partial, replaced) until `isFinal`.
- `macos/Sources/CueCore/Transcription/AppleSpeechEngine.swift` — reference behavior: per-channel analyzer, volatile + final results, vocabulary biasing re-synced live.
- Candidate stack: **sherpa-onnx** (Apache-2.0; NuGet `org.k2fsa.sherpa.onnx`) — streaming Zipformer transducer (`OnlineRecognizer`, supports hotwords with `modified_beam_search`), and NVIDIA Parakeet TDT 0.6B (CC-BY-4.0, offline: `OfflineRecognizer` on Silero-VAD segments). Optional comparison: Whisper (MIT) via whisper.cpp bindings.
- Test audio: the `mic.wav`/`remote.wav` pairs produced by the spike in plan 002 (ask the operator for 3 recordings of ≥5 minutes of real conversation with a hand-checked reference transcript, including at least 10 proper names).

## Commands you will need

| Purpose | Command | Expected |
|---|---|---|
| Build | `dotnet build windows/spikes/SttSpike` | `0 Error(s)` |
| Run | `dotnet run --project windows/spikes/SttSpike -c Release -- --model <dir> --wav <file> --ref <txt>` | prints RTF, latency, WER |

## Scope

**In scope**: `windows/spikes/SttSpike/**`, its `FINDINGS.md`, `windows/Directory.Packages.props`. Models are downloaded into `%LOCALAPPDATA%\CueSpike\models` — never commit model files (add a `.gitignore` in the spike dir for `*.onnx`, `models/`).
**Out of scope**: `windows/src/**` (plan 020 builds the real engine), upstream files.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/005-spike-speech-to-text`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Harness
Console app that streams a WAV at real-time pace (`--realtime`) or as fast as possible, resamples to 16 kHz mono, feeds the recognizer in 100 ms chunks, and logs every partial/final with wall-clock offsets. Compute: real-time factor (RTF), median and p95 delay from end-of-utterance to final, WER (Levenshtein over normalized lowercase words, punctuation stripped), and name recall (fraction of the reference's proper names spelled correctly).
**Verify**: run on any short English WAV → prints the four metrics.

### Step 2: Candidates
Download from the official sherpa-onnx GitHub releases (verify the SHA-256 published alongside, or record the hash you computed):
1. Streaming Zipformer English (smallest current release).
2. Same + hotwords list built from the reference's names (hotword score 1.5–2.0).
3. Parakeet TDT 0.6B int8 on VAD segments (offline, finals only).
4. Two-pass: (1) for partials + (3) re-decoding each VAD segment for finals.
Record download size and peak RAM for each.

### Step 3: Measure
Run every candidate on every recording, CPU only; then repeat the best two with the DirectML or CUDA provider if the NuGet build supports it (record if it does not). Two concurrent channels must also be tested: run `mic.wav` and `remote.wav` simultaneously and report total CPU%.
**Verify**: `FINDINGS.md` table with rows = candidates, columns = size, RAM, RTF (1 ch / 2 ch), final latency p50/p95, WER, name recall.

### Step 4: Recommendation
Choose the default and the optional "high accuracy" model. Note license obligations (Parakeet CC-BY-4.0 needs attribution; sherpa-onnx Apache-2.0 NOTICE) for `windows/THIRD_PARTY_NOTICES.md`.
**Verify**: `Select-String windows/spikes/SttSpike/FINDINGS.md -Pattern "Recommendation"` → 1 match.

## Test plan

Metrics only; WER code gets one sanity check in the harness (`"a b c"` vs `"a x c"` → 33.3%).

## Done criteria

- [ ] Spike builds; `FINDINGS.md` has the full metrics table and a Recommendation section with model names, URLs, SHA-256s, sizes
- [ ] `git status` shows no `.onnx` or model files staged
- [ ] `plans/README.md` status row updated

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- No candidate achieves RTF < 0.5 with two channels on CPU — report; the design may need GPU-only or a single-model compromise.
- A model's license is not clearly permissive for redistribution or download-on-first-run — report before recommending it.

## Maintenance notes

- Plan 020 implements the chosen engine behind the ported `ITranscriptionEngine`. Keep the WER harness; it becomes the regression benchmark when models change.
