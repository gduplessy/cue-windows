# Plan 012: Port `CallContextStore`, the live-call memory of the agent pipeline

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Agents/ContextStore.swift Tests/CueCoreTests/OrchestratorAndPromptsTests.swift Tests/CueCoreTests/PersistenceAndSecurityTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: MED
- **Depends on**: plans/011-port-prompt-templates.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 011 (binding)

- Plan 011 created `windows/src/Cue.Core/Agents/ContextStore.cs` as a **seam**: `public sealed partial class CallContextStore` that holds only the nested `ActiveCardSummary` record struct, because `PromptTemplates.ResearchWorkerPrompt(existingCard:)` takes it.
- In this plan:
  - Port the rest of `CallContextStore` into that same file. Keep `ActiveCardSummary` as it is: tests in `OrchestratorAndPromptsTests` already construct it. Keep `partial` unless you also fold in plan 013's helper file (next section).
  - Replace the file's "SEAM from plan 011" header comment with the normal port header.
  - Set the `ContextStore.swift` row in `windows/UPSTREAM_SYNC.md` from PARTIAL to DONE.
- Other things already in place from plan 011:
  - `SwiftTimeZone` (internal, `Models/SwiftTimeZone.cs`).
  - `PromptTemplates.CueMemoryBlock`.
  - The JSON DTOs, registered in `CueJsonContext`.

## Carry-over from plan 013 (binding)

- Plan 013 needed four static helpers of `CallContextStore` before this plan runs, so it ported them early as a partial class in `windows/src/Cue.Core/Agents/ContextStore.TextHelpers.cs`: `SemanticTokens`, `ExtractEntityKeys`, `LevenshteinDistance`, `AreEntityTokensMatching` (Swift `ContextStore.swift:1190-1270`), plus their private dependencies (stopword and generic-token sets, `QueryEntity`, `ExtractEntities`, `IsProperNounCased`, `PhoneticEntityKey`).
- In this plan:
  - Declare `CallContextStore` in `ContextStore.cs` as `public sealed partial class CallContextStore`.
  - Do not port those members again. If a test shows one of them is wrong, fix it in `ContextStore.TextHelpers.cs`.
  - You may move them into `ContextStore.cs` and delete `ContextStore.TextHelpers.cs`, provided `MemoryStoreTests` still pass.
  - Set the `windows/UPSTREAM_SYNC.md` row for `ContextStore.swift` to list both files.
- Done criterion: `dotnet test --filter "FullyQualifiedName~MemoryStoreTests"` still 0 failed, and each of the four method names is defined exactly once under `windows/src`.

## Why this matters

`CallContextStore` is the shared state of a live call: the transcript delta cursor, research query
de-duplication (so the same question is not researched twice), tip cooldowns, the living topic-card registry,
bounded memory for multi-hour calls, and cross-call memory hydration. It is 1.8k lines of pure logic with
dense tests. Every agent tier reads or writes it, so it must be exact before the orchestrator is ported.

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

- `Sources/CueCore/Agents/ContextStore.swift` (1780) — `ResearchFinding`, `public actor CallContextStore`. Uses `CardLink`, `TranscriptSegment`, `CallDossier`, `TipCard`, `CardVisual` (plan 007) and `PromptTemplates` (plan 011).
- Swift `actor` → C# `sealed class CallContextStore` whose public methods are `async Task` and serialize through a private `SemaphoreSlim _gate = new(1,1)` (`await _gate.WaitAsync(); try { … } finally { _gate.Release(); }`). Synchronous Swift `nonisolated` members stay synchronous.
- If plan 011 introduced a narrow `ICallContextSnapshot` interface, `CallContextStore` implements it.

Tests to port:
- `Tests/CueCoreTests/OrchestratorAndPromptsTests.swift`: lines 58, 85, 129, 343, 557, 608, 981, 1127, 2101, 2276, 2608 (CallContextStore) and line 1942 if it only needs `CallContextStore.activeCard` (its `CallOrchestrator.upsertTipCard` half → plan 019; split the test only if the Swift test is clearly two independent halves, otherwise defer the whole test to 019).
- `Tests/CueCoreTests/PersistenceAndSecurityTests.swift`: lines 110 and 152 involve both `CallContextStore` and `CallExporter` — defer them to plan 014.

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

**In scope**: `windows/src/Cue.Core/Agents/ContextStore.cs`, `windows/tests/Cue.Core.Tests/OrchestratorAndPromptsTests.cs`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: orchestrator, exporter, upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/012-port-call-context-store origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Port `ResearchFinding` and the store's state + bounds constants
**Verify**: build → `0 Error(s)`.

### Step 2: Port methods in source order (transcript cursor → research dedupe → tips/cooldowns → topic registry → digests → memory hydration)
Semantic query dedupe uses token-overlap scoring; copy the tokenizer and stop-word lists verbatim.
**Verify**: build → `0 Error(s)`.

### Step 3: Port the listed tests
**Verify**: `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~OrchestratorAndPromptsTests"` → 0 failed.

### Step 4: Concurrency test (new)
`CallContextStoreSerializesConcurrentWriters`: 50 parallel tasks append segments and register queries; afterwards counts and cursors are consistent (no lost updates, no exceptions).
**Verify**: passes 20 times in a row: `1..20 | % { dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~SerializesConcurrentWriters" --nologo -v q }` → every run `Failed: 0`.

### Step 5: Ledger.

## Test plan

~12 ported tests + 1 concurrency test.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] Ported CallContextStore tests + concurrency test pass

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- A Swift test relies on actor reentrancy semantics (interleaving across `await`) that a non-reentrant `SemaphoreSlim` would deadlock — report the test; do not make the lock reentrant ad hoc.

## Maintenance notes

- Bounds (max segments/findings/cards) protect multi-hour calls; plan 025's soak test verifies them on Windows.
