# Plan 009: Port the call-end state machine and its models

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Audio/CallEndStateMachine.swift Sources/CueCore/Audio/CallEndModels.swift Tests/CueCoreTests/CallEndDetectionTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: LOW
- **Depends on**: plans/008-port-logger-and-text-heuristics.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 008 (binding)

- `CallEndDetectionTests.FarewellInvalidationAndLocalOnlyProtection` (Swift `CallEndDetectionTests.swift:98`) is ported with `Skip` because part 3 needs `CallEndStateMachine` and `CallEndSignalSnapshot`. In this plan: port part 3 from the Swift body kept in the test's comment, remove `Skip`, and delete the interim test `FarewellInvalidationWithoutStateMachine`.
- `FarewellState` is a `readonly record struct` (`FarewellState.None`, `FarewellState.Unilateral(channel, at)`, `FarewellState.Bilateral(at)`; `Kind`, `Channel`, `DetectedAt`). Match on `Kind` where Swift switches on the enum.
- `FarewellDetector` and `SpeechTextChangeTracker` are mutable `record struct`s (Swift `mutating`): hold them in a field or local, never a `readonly` field.

## Why this matters

Auto-ending a session at the right moment — not during a long silence, not after the user switched to
YouTube — is one of Cue's most refined behaviors, captured in a pure, deterministic state machine with 20
scenario tests (Zoom hangups, breakout rooms, muted listeners, sleep/wake, route changes). Porting it verbatim
with its tests lets the Windows detector (plan 017) feed it signals without re-deriving any timing rules.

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

Files to port:
- `Sources/CueCore/Audio/CallEndModels.swift` (350) — `SessionOrigin`, `CallEndReason`, `PendingAutoEnd`, `CalendarMeetingTiming`, `CalendarEndPrior`, `AdaptiveRMSActivityGate`, `OtherActiveCallFamily`, `CallEndSignalSnapshot`, `CallEndEvent`, `CallEndTransition`, `CallEndPath`, `CallEndPhase`.
- `Sources/CueCore/Audio/CallEndStateMachine.swift` (1005) — `public struct CallEndStateMachine` with:
  ```swift
  public init(origin: SessionOrigin, startedAt: Date)                                   // line 99
  public mutating func handleEvent(_ event: CallEndEvent, at now: Date) -> CallEndTransition   // line 124
  public mutating func evaluate(at now: Date, snapshot: CallEndSignalSnapshot) -> CallEndTransition // line 218
  ```
  It is a value type mutated in place: port it as a C# `struct` with the same methods (callers hold it in a field and call methods on it; do not make it a class).

Tests to port: `Tests/CueCoreTests/CallEndDetectionTests.swift` — every test from line 168 to the end (20 tests: `CalendarEndPrior…` at 168 through `Path 1B accelerates…` at 1262). The first four tests (lines 16–146) were ported by plan 008; append to the same `CallEndDetectionTests.cs`.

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

**In scope**: `windows/src/Cue.Core/Audio/CallEndModels.cs`, `windows/src/Cue.Core/Audio/CallEndStateMachine.cs`, `windows/tests/Cue.Core.Tests/CallEndDetectionTests.cs`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: `CallEndMonitor.swift` (depends on platform signals; plan 017), upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/009-port-call-end-state-machine origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Port `CallEndModels.swift`
Associated-value enums (`CallEndEvent`, `CallEndTransition`) → C# abstract `record` hierarchies (`abstract record CallEndEvent; sealed record RouteChanged(...) : CallEndEvent;`) so `switch` pattern matching mirrors Swift `switch`.
**Verify**: build → `0 Error(s)`.

### Step 2: Port `CallEndStateMachine.swift`
Keep every constant (grace periods, debounce seconds, countdown lengths) as a named `const double` with the Swift name. Keep private helper method order identical to the Swift file to simplify future diffs.
**Verify**: build → `0 Error(s)`.

### Step 3: Port the 20 tests
**Verify**: `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~CallEndDetectionTests"` → 24 passed (4 from plan 008 + 20).

### Step 4: Ledger — mark both Swift files `DONE`.

## Test plan

20 ported scenario tests. They simulate time by passing `now` values; never use real timers or `Task.Delay`.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `CallEndDetectionTests` → 24 passed
- [ ] `Select-String windows/src/Cue.Core/Audio/CallEndStateMachine.cs -Pattern "DateTimeOffset.(Now|UtcNow)"` → no matches

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- A test depends on `CallEndMonitor` or a platform type — skip it with `Skip = "ported in plan 017"` and list it in your report.

## Maintenance notes

- Plan 017 wires Windows signals (audio sessions, camera consent store, power events, endpoint changes) into `CallEndSignalSnapshot`; signal semantics must match the Swift field docs, not be reinterpreted.
