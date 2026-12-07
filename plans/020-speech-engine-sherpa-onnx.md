# Plan 020: Implement on-device transcription with sherpa-onnx, including model download and vocabulary hotwords

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Transcription/AppleSpeechEngine.swift Sources/CueCore/Transcription/TranscriptionEngine.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: MED
- **Depends on**: plans/005-spike-speech-to-text.md, plans/015-audio-contracts-and-windows-capture.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

Without transcription there is nothing for the coach to react to. macOS uses the built-in `SpeechAnalyzer`;
on Windows Cue must ship its own engine. This plan implements the engine chosen in the plan-005 spike behind
the `ITranscriptionEngine` contract, with a verified first-run model download, two concurrent channels, and
live vocabulary biasing (names from the calendar, memory, and settings).

## Current state

### Repository facts (apply to every Windows-port plan)

- This repo is `gduplessy/cue-windows`, an unofficial Windows port of the MIT-licensed macOS app `maccman/cue`. The only git remote is `origin` = `https://github.com/gduplessy/cue-windows.git`. Never add `maccman/cue` as a remote you push to.
- The macOS app is Swift 6.2 (SwiftPM): `Sources/CueCore` (logic), `Sources/CueApp` (UI), `Tests/CueCoreTests` (177 Swift Testing `@Test`s). These upstream files are the **behavioral spec** for the port. They must stay byte-for-byte untouched so upstream merges never conflict.
- All Windows code lives under `windows/` (C# / .NET 10, WPF). Layout:
  - `windows/Cue.sln`
  - `windows/src/Cue.Core/` — `net10.0`, pure logic ported 1:1 from `Sources/CueCore`, no Windows APIs
  - `windows/src/Cue.Platform.Windows/` — `net10.0-windows`, Win32/WASAPI/process/OS integration
  - `windows/src/Cue.Speech/` — speech-to-text engine adapters
  - `windows/src/Cue.App/` — WPF app (tray, HUD, settings)
  - `windows/tests/Cue.Core.Tests/` — xUnit port of the Swift tests
  - `windows/tests/Cue.Platform.Tests/` — tests needing real devices; tagged `[Trait("Category","Device")]` and excluded from CI
  - `windows/spikes/` — throwaway Phase-0 console experiments (not in the main solution build)
- Background design doc: `docs/WINDOWS_PORT_PLAN.md` (sections cited as §N). This plan is authoritative for this task if they disagree.

### Porting conventions (Swift → C#)

- **Names stay 1:1** so future upstream diffs port mechanically: Swift type `CallEndStateMachine` → C# `CallEndStateMachine`; members become PascalCase (`selectBestMeeting` → `SelectBestMeeting`, `isFinal` → `IsFinal`). Enum cases → PascalCase enum members. Keep one C# file per Swift file, same base name, in a folder mirroring `Sources/CueCore/<Folder>/`. Namespace `Cue.Core.<Folder>` (e.g. `Cue.Core.Audio`).
- Swift `struct` with value semantics → C# `record struct` or `sealed record` (use `record struct` for small hot-path values, `sealed record` otherwise). Swift `mutating func` on a value type → keep the type a `struct` and mutate in place, or return a new instance — match how the Swift caller uses it.
- Swift `actor` → `sealed class` that serializes access with a private `SemaphoreSlim(1,1)` (async methods) or `lock` (sync methods). Swift `async throws` → `Task<T>` + exceptions. `Sendable` closures → `Action<T>` / `Func<T>`.
- Swift `Codable` → `System.Text.Json` with `JsonSerializerDefaults.Web` (camelCase) so the JSON field names match the Swift ones exactly. Missing keys must decode to the same defaults the Swift `init(from:)` uses — read the Swift decoder for each type, not just the property defaults.
- `Date` → `DateTimeOffset`; `TimeInterval` → `double` seconds (keep units identical to Swift; do not switch to `TimeSpan` in ported logic). Inject time as a parameter wherever Swift does (`at now: Date`) — never call `DateTimeOffset.Now` inside logic Swift receives as a parameter.
- Regex: Swift `NSRegularExpression`/`Regex` → `System.Text.RegularExpressions.Regex` with `RegexOptions.CultureInvariant`; string comparisons use `StringComparison.Ordinal`/`OrdinalIgnoreCase` unless Swift uses locale-aware APIs.
- Every C# file ported from Swift starts with: `// Ported from Sources/CueCore/<path>.swift @ upstream 3c93cab` — the sync process (§7 of the design doc) relies on this header.
- **Tests**: each Swift `@Suite` becomes one xUnit test class in `windows/tests/Cue.Core.Tests/<SameFileName>.cs`. Each `@Test("description") func name()` becomes `[Fact(DisplayName = "description")] public void Name()` (or `async Task`). Port assertions one-for-one (`#expect(a == b)` → `Assert.Equal(b, a)`); do not weaken, merge, or drop assertions. If a Swift test is impossible on Windows (macOS-only API), port it as `[Fact(Skip = "macOS-only: <reason>")]` and add a Windows-equivalent test next to it when the plan says so.

- Read `windows/spikes/SttSpike/FINDINGS.md` (plan 005): model names, download URLs, SHA-256s, sizes, provider (CPU/DirectML), and the single-pass vs two-pass decision are binding.
- Contract (plan 015, `Cue.Core/Transcription/TranscriptionEngine.cs`): `ITranscriptionEngine { string Name; Task StartChannelAsync(AudioChannel, ChannelReader<AudioFrame>, Action<TranscriptionUpdate>, CancellationToken); Task UpdateVocabularyAsync(IReadOnlyList<string>); Task StopAllAsync(); }`. `TranscriptionUpdate(Channel, Text, IsFinal, Timestamp)`.
- Behavior reference: `Sources/CueCore/Transcription/AppleSpeechEngine.swift` (371) — one analyzer per channel; volatile results replace the previous volatile text for that channel; finals commit; vocabulary updates apply live without restarting audio; `stopAll` finalizes pending text.
- Audio arrives as mono float at the device rate; sherpa-onnx needs 16 kHz — resample (reuse the ported `StreamingLinearResampler` from the AEC if it is exposed; otherwise a windowed-sinc resampler in `Cue.Speech`).

Model management (`Cue.Speech/Models/ModelManager.cs`):
- Models live in `%LOCALAPPDATA%\Cue\models\<model-id>\`. A JSON manifest in code lists files, URLs (HTTPS, GitHub releases of `k2-fsa/sherpa-onnx` or Hugging Face only), sizes, SHA-256.
- Download with resume (`Range`), verify SHA-256 before atomically renaming the folder into place; report progress via `IProgress<ModelDownloadProgress>`; never execute downloaded content (models are data files only).
- `GetStatus()` → `NotInstalled | Downloading(pct) | Ready | Corrupt` for System Readiness (plan 021).

## Commands you will need

| Purpose | Command (run from repo root) | Expected on success |
|---|---|---|
| SDK present | `dotnet --list-sdks` | a line starting `10.` |
| Build | `dotnet build windows/Cue.sln -c Debug` | `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` |
| Tests | `dotnet test windows/Cue.sln --filter "Category!=Device"` | `Passed!` with `Failed: 0` |
| One test class | `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~<ClassName>"` | `Failed: 0` |
| Format check | `dotnet format windows/Cue.sln --verify-no-changes` | exit code 0 |
| Upstream untouched | `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` | empty output |


## Scope

**In scope**: `windows/src/Cue.Speech/**`, `windows/tests/Cue.Platform.Tests/Speech/**` (device/model tests), `windows/tests/Cue.Core.Tests/` only for pure helpers if any, `windows/Directory.Packages.props`, `windows/THIRD_PARTY_NOTICES.md` (sherpa-onnx Apache-2.0 + NOTICE; model license, e.g. Parakeet CC-BY-4.0 attribution), `windows/UPSTREAM_SYNC.md` (`AppleSpeechEngine.swift` → `REPLACED`).
**Out of scope**: UI for download progress (plan 021), orchestrator changes, upstream files.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/020-speech-engine-sherpa-onnx`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: `ModelManager` with manifest, resumable download, SHA-256 verification
**Verify**: unit tests with a local `HttpListener` serving a small file: success, resume after interruption, hash mismatch → `Corrupt` and partial files deleted.
### Step 2: `SherpaTranscriptionEngine`
Per channel: a dedicated recognizer stream and a long-running task reading the `ChannelReader`; partials → `IsFinal=false` (only when text changes); endpoint detection → `IsFinal=true`. If FINDINGS chose two-pass, re-decode each VAD segment with the offline model and emit that as the final.
**Verify**: build → `0 Error(s)`.
### Step 3: Vocabulary hotwords
`UpdateVocabularyAsync` rebuilds the hotword list (cap 200 terms, the same cap/dedupe as `VocabularyHelper` from plan 007) and applies it to new streams; if the recognizer cannot change hotwords on a live stream, recreate the stream at the next endpoint (never drop audio).
**Verify**: model test (below) shows a rare name recognized only after adding it.
### Step 4: Model tests (`[Trait("Category","Device")]`, require the downloaded model)
- `TranscribesSampleWav`: a committed 10 s 16 kHz WAV of clear speech (record one yourself or generate with Windows TTS `System.Speech` and commit it under `windows/tests/Cue.Platform.Tests/Speech/assets/`) → final text WER < 15% against its known script.
- `TwoChannelsRunConcurrently`: both channels produce finals; RTF < 0.5 on the dev machine.
- `HotwordImprovesNameRecall`.
**Verify**: `dotnet test windows/tests/Cue.Platform.Tests --filter "Category=Device&FullyQualifiedName~Speech"` → 0 failed.

## Test plan

ModelManager unit tests (CI), 3 device/model tests (local).

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `windows/THIRD_PARTY_NOTICES.md` lists sherpa-onnx and the model license with attribution text
- [ ] No model binaries committed (`git ls-files | Select-String "\.onnx$"` → nothing)

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- The FINDINGS model URL or hash no longer matches what is downloadable — report; do not substitute a different model silently.
- The sherpa-onnx NuGet package lacks a native binary for `win-arm64` — record it and continue with x64; plan 024 decides ARM64.

## Maintenance notes

- Model upgrades = new manifest entry + new hash; keep old entries for rollback.
- The WER harness from plan 005 should be rerun whenever the model or sherpa-onnx version changes.
