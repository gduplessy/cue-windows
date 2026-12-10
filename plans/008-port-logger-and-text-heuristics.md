# Plan 008: Port the logger and the transcript/speech text heuristics

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueCore/Logging/CueLogger.swift macos/Sources/CueCore/Transcription/TranscriptCleaner.swift macos/Sources/CueCore/Agents/QuestionExtractor.swift macos/Sources/CueCore/Audio/FarewellDetector.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: LOW
- **Depends on**: plans/007-port-models-and-settings.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 007 (binding)

- Plan 007 ported `SettingsStore` without `CueLogger`. Instead, `SettingsStore` takes an optional `ISettingsStoreLog` (`LogWarning`, `LogError`, `SetLLMTraceEnabled`). Each call site is marked `// Windows:`.
- In this plan:
  - Implement `ISettingsStoreLog` on top of the ported `CueLogger`, as an adapter or by having the logger implement the interface directly.
  - Make the composition root and tests pass the real logger.
  - Add a test that a settings decode failure reaches the logger.
- Keep the interface. It is the injection seam later plans rely on, so do not inline `CueLogger` back into `SettingsStore`.
- Done criterion: `git grep -n "ISettingsStoreLog" windows/src` shows an implementation backed by `CueLogger`.
## Why this matters

The logger is used by almost every later component. The text heuristics decide what counts as real speech:
`TranscriptCleaner` removes echo and streaming duplicates, `HeuristicSpeechTrigger` decides when a sentence
is worth sending to the AI coach (cost and latency), and `FarewellDetector` drives auto-ending calls. They are
pure, heavily tested, and Windows-independent, so they port mechanically and early.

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

### Porting conventions (Swift → C#)

- **Names stay 1:1** so future upstream diffs port mechanically: Swift type `CallEndStateMachine` → C# `CallEndStateMachine`; members become PascalCase (`selectBestMeeting` → `SelectBestMeeting`, `isFinal` → `IsFinal`). Enum cases → PascalCase enum members. Keep one C# file per Swift file, same base name, in a folder mirroring `macos/Sources/CueCore/<Folder>/`. Namespace `Cue.Core.<Folder>` (e.g. `Cue.Core.Audio`).
- Swift `struct` with value semantics → C# `record struct` or `sealed record` (use `record struct` for small hot-path values, `sealed record` otherwise). Swift `mutating func` on a value type → keep the type a `struct` and mutate in place, or return a new instance — match how the Swift caller uses it.
- Swift `actor` → `sealed class` that serializes access with a private `SemaphoreSlim(1,1)` (async methods) or `lock` (sync methods). Swift `async throws` → `Task<T>` + exceptions. `Sendable` closures → `Action<T>` / `Func<T>`.
- Swift `Codable` → `System.Text.Json` with `JsonSerializerDefaults.Web` (camelCase) so the JSON field names match the Swift ones exactly. Missing keys must decode to the same defaults the Swift `init(from:)` uses — read the Swift decoder for each type, not just the property defaults.
- `Date` → `DateTimeOffset`; `TimeInterval` → `double` seconds (keep units identical to Swift; do not switch to `TimeSpan` in ported logic). Inject time as a parameter wherever Swift does (`at now: Date`) — never call `DateTimeOffset.Now` inside logic Swift receives as a parameter.
- Regex: Swift `NSRegularExpression`/`Regex` → `System.Text.RegularExpressions.Regex` with `RegexOptions.CultureInvariant`; string comparisons use `StringComparison.Ordinal`/`OrdinalIgnoreCase` unless Swift uses locale-aware APIs.
- Every C# file ported from Swift starts with: `// Ported from macos/Sources/CueCore/<path>.swift @ upstream 3c93cab` — the sync process (§7 of the design doc) relies on this header.
- **Tests**: each Swift `@Suite` becomes one xUnit test class in `windows/tests/Cue.Core.Tests/<SameFileName>.cs`. Each `@Test("description") func name()` becomes `[Fact(DisplayName = "description")] public void Name()` (or `async Task`). Port assertions one-for-one (`#expect(a == b)` → `Assert.Equal(b, a)`); do not weaken, merge, or drop assertions. If a Swift test is impossible on Windows (macOS-only API), port it as `[Fact(Skip = "macOS-only: <reason>")]` and add a Windows-equivalent test next to it when the plan says so.

Files to port:
- `macos/Sources/CueCore/Logging/CueLogger.swift` (577) — singleton `CueLogger.shared`; rotating `cue.log`; per-session JSONL traces (keep last 30, mirrored to `latest-session.jsonl`); opt-in LLM traces (`…-llm.jsonl`, owner-only `0600`, keep last 15). Public API includes `info/warn/error(category, message)`, `startSessionTrace(label:backend:)`, `endSessionTrace()`, `recordMetric`, `recordLLMExchange`, `setLLMTraceEnabled`, `flush()`, `sha256Prefix(_:)`. Log dir on macOS: `~/Library/Logs/Cue`.
- `macos/Sources/CueCore/Transcription/TranscriptCleaner.swift` (205) — `TranscriptCleaningDecision`, `TranscriptCleaner`.
- `macos/Sources/CueCore/Agents/QuestionExtractor.swift` — port **only** `ExtractedIntent`, `QuestionExtractionResult` (top of file) and `HeuristicSpeechTrigger` (starts at line 41, `public enum HeuristicSpeechTrigger {`). Do **not** port `GenerableIntent`, `GenerableExtraction`, or `AppleFoundationQuestionExtractor` (line 513 onward; Apple Foundation Models, Tier 0 — out of scope for v1).
- `macos/Sources/CueCore/Audio/FarewellDetector.swift` (361) — `FarewellState`, `FarewellUtteranceKind`, `FarewellDetector`, `SpeechTextChangeTracker`.

Windows decisions:
- Log directory: `Path.Combine(CuePaths.LocalAppData(), "Cue", "Logs")` (add a `Logs` provider to `CuePaths` from plan 007).
- "0600" → on Windows create LLM trace files with an owner-only ACL: in Core keep a hook `Func<string, Stream> CreateOwnerOnlyFile` defaulting to a normal `FileStream`; plan 021 (app composition root) replaces it with a DACL-setting implementation in `Cue.Platform.Windows`. The Swift test that checks `0600` permissions asserts the hook was used instead (see Test plan).

Tests to port:
- `macos/Tests/CueCoreTests/AudioAndDetectorTests.swift` lines 89, 112, 148 (TranscriptCleaner) → `AudioAndDetectorTests.cs`.
- `macos/Tests/CueCoreTests/OrchestratorAndPromptsTests.swift` lines 105, 764, 1625 (HeuristicSpeechTrigger) → `OrchestratorAndPromptsTests.cs`.
- `macos/Tests/CueCoreTests/CallEndDetectionTests.swift` lines 16, 65, 98, 146 (FarewellDetector, SpeechTextChangeTracker) → `CallEndDetectionTests.cs`.
- `macos/Tests/CueCoreTests/LaunchSpecAndBackendsTests.swift` lines 232, 266, 315 (CueLogger) → `LaunchSpecAndBackendsTests.cs`.

## Commands you will need

| Purpose | Command (run from repo root) | Expected on success |
|---|---|---|
| SDK present | `dotnet --list-sdks` | a line starting `10.` |
| Build | `dotnet build windows/Cue.sln -c Debug` | `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` |
| Tests | `dotnet test windows/Cue.sln --filter "Category!=Device"` | `Passed!` with `Failed: 0` |
| One test class | `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~<ClassName>"` | `Failed: 0` |
| Format check | `dotnet format windows/Cue.sln --verify-no-changes` | exit code 0 |
| Upstream untouched | `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` | empty output |


## Scope

**In scope**: `windows/src/Cue.Core/Logging/CueLogger.cs`, `windows/src/Cue.Core/Transcription/TranscriptCleaner.cs`, `windows/src/Cue.Core/Agents/QuestionExtractor.cs` (partial port, see above), `windows/src/Cue.Core/Audio/FarewellDetector.cs`, `windows/src/Cue.Core/Platform/CuePaths.cs` (add `Logs`), the four test files named above, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: Apple Foundation Models extractor; `CallEndStateMachine` (plan 009); upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/008-port-logger-and-text-heuristics origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Port `CueLogger`
Constructor parameters must allow tests to inject the directory and limits exactly as the Swift `init` at line 100 does. Writes are serialized on a background `Channel<…>` consumer; `Flush()` blocks until drained.
**Verify**: `dotnet test … --filter "FullyQualifiedName~LaunchSpecAndBackendsTests"` → 3 passed.

### Step 2: Port `TranscriptCleaner`
Unicode normalization: Swift folds combining marks; use `string.Normalize(NormalizationForm.FormD)` and strip `UnicodeCategory.NonSpacingMark`, matching the Swift steps exactly.
**Verify**: `--filter "FullyQualifiedName~AudioAndDetectorTests"` → 3 passed.

### Step 3: Port `HeuristicSpeechTrigger`
Copy every word list and threshold verbatim (filler sets, question starters, entity heuristics).
**Verify**: `--filter "FullyQualifiedName~OrchestratorAndPromptsTests"` → 3 passed.

### Step 4: Port `FarewellDetector` and `SpeechTextChangeTracker`
Time is passed in (`Date`) in Swift; keep it as a `DateTimeOffset` parameter.
**Verify**: `--filter "FullyQualifiedName~CallEndDetectionTests"` → 4 passed.

### Step 5: Ledger — mark the four Swift files in `UPSTREAM_SYNC.md` (QuestionExtractor as `PARTIAL: HeuristicSpeechTrigger only`).

## Test plan

13 ported tests as listed. For the `0600` assertion in the LLM-trace test, assert that the injected `CreateOwnerOnlyFile` hook was invoked for the trace path (and keep the original assertion text in a comment).

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] 13 new tests pass
- [ ] `Select-String windows/src/Cue.Core/Agents/QuestionExtractor.cs -Pattern "FoundationModels|Generable"` → no matches

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- A ported test fails because of a regex or Unicode behavior difference you cannot resolve without changing the expected strings — report the input, expected, and actual values; never edit expectations.

## Maintenance notes

- Upstream tunes the heuristic word lists often; the sync diff for these files must be ported verbatim.
- Tier 0 (`AppleFoundationQuestionExtractor`) is deliberately not ported; its two Swift tests (`OrchestratorAndPromptsTests.swift:799, 844`) are skipped in plan 011.
