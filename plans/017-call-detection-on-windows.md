# Plan 017: Port `CallDetector`/`CallEndMonitor` and feed them Windows signals

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Audio/CallDetector.swift Sources/CueCore/Audio/CallEndMonitor.swift Sources/CueCore/Audio/AudioProcessInspector.swift Tests/CueCoreTests/AudioAndDetectorTests.swift Tests/CueCoreTests/CallEndIntegrationTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: L
- **Risk**: HIGH
- **Depends on**: plans/006-spike-call-detection.md, plans/009-port-call-end-state-machine.md, plans/015-audio-contracts-and-windows-capture.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

Auto-detect ("A Teams call started — start Cue?") and auto-end are what make Cue usable without
babysitting. The decision logic is pure and tested in Swift (`CallDetector`, `CallEndMonitor`); only the
signal source is macOS-specific. This plan ports the logic to `Cue.Core` behind the existing
`AudioProcessInspecting` seam, swaps macOS bundle IDs for a Windows app-family table, and implements the
Windows inspector, app-exit and power events using the plan-006 spike findings.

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

- Read `windows/spikes/DetectionSpike/FINDINGS.md` (plan 006) first: its family table, browser handling, and push-vs-poll recommendation are binding.
- Swift seam (`Sources/CueCore/Audio/AudioProcessInspector.swift`):
  ```swift
  public struct AudioProcessSnapshot { pid: pid_t; bundleID: String; isRunningInput: Bool; isRunningOutput: Bool }
  public struct AudioInspectionSnapshot { processes: [AudioProcessSnapshot]?; cameraHot: Bool? }   // nil = transient error
  public protocol AudioProcessInspecting: Sendable { func captureSnapshot() async -> AudioInspectionSnapshot }
  ```
- `Sources/CueCore/Audio/CallDetector.swift` (789): `init(inspector:pollIntervalSeconds: 2.0, nowProvider:)`; callbacks `onCallDetected`, `onCallEnded`, `onMonitoringSnapshot`, `onTrackedAppTerminated`, `onSystemWillSleep`, `onSystemDidWake`; `setMode`, `bindTrackedFamily`, `setCueSessionActive`, `dismissCurrentDetection`, `resetDebounceState`, `start`, `stop`, `pollOnce`; statics `familyInfo(forBundleID:)` (595), `evaluateActiveCall` (608), `evaluateMonitoringSnapshot` (618). It subscribes to `NSWorkspace` sleep/wake/terminate notifications internally — on Windows these come from an injected `ISystemEvents` (below).
- `Sources/CueCore/Audio/CallEndMonitor.swift` (706): wraps `CallEndStateMachine` (plan 009) and records snapshots, route changes, sleep/wake, audio levels, volatile/final speech, calendar timing, user actions; `tick(at:)`.

Design:
- Core: port `AudioProcessInspector.swift` types (rename `bundleID` → `AppId`, documented as "macOS bundle id / Windows exe name or package family name"); port `CallDetector` and `CallEndMonitor` 1:1, except the family table becomes data in `Cue.Core/Audio/AppFamilies.cs` with Windows identifiers from FINDINGS (keep the same `familyKey` strings as Swift, e.g. the Zoom family key, so `CallEndMonitor.defaultWakeOSAbsentCheck` and prompts keep working). Inject `ISystemEvents { event Action<DateTimeOffset> WillSleep; event Action<DateTimeOffset, double> DidWake; event Action<int /*pid*/> ProcessExited; void WatchProcess(int pid); }`.
- Platform: `WindowsAudioProcessInspector : IAudioProcessInspecting` (audio sessions on all render+capture endpoints + consent store for camera/mic, browser utility processes mapped to their browser exe), `WindowsSystemEvents : ISystemEvents` (`RegisterSuspendResumeNotification` or `SystemEvents.PowerModeChanged`; `Process.WaitForExitAsync` / `RegisterWaitForSingleObject` for watched PIDs), `WindowTitleReader` (`EnumWindows` → title of the tracked PID's main visible window, for `activeCallName`).
- If FINDINGS recommends push events, implement them **inside** the inspector (cache latest state from events; `CaptureSnapshot()` returns the cache) so the ported 2 s poll logic and its debounce tests stay unchanged.

Tests to port, with identifier substitution (replace each macOS bundle id in fixtures with the Windows id of the same family from `AppFamilies.cs`, keeping everything else identical):
- `AudioAndDetectorTests.swift`: 247, 291, 362, 441, 496, 548.
- `CallEndIntegrationTests.swift`: 86, 170, 612, 663 (the `CallOrchestrator` ones are plan 019).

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

**In scope**: `windows/src/Cue.Core/Audio/{AudioProcessInspector,AppFamilies,CallDetector,CallEndMonitor,SystemEvents}.cs`, `windows/src/Cue.Platform.Windows/Detection/**`, matching tests in `Cue.Core.Tests` and `Cue.Platform.Tests`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: orchestrator wiring (plan 019), banners/UI (plan 022), upstream files.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/017-call-detection-on-windows`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Port inspector types + `AppFamilies` (Windows table from FINDINGS; add a test that every Swift family key still exists unless documented as macOS-only, e.g. FaceTime)
**Verify**: build + `AppFamiliesTests` pass.
### Step 2: Port `CallDetector` with `ISystemEvents`
**Verify**: 6 ported detector tests pass.
### Step 3: Port `CallEndMonitor`
**Verify**: 4 ported integration tests pass.
### Step 4: Windows inspector, system events, window titles
**Verify**: build; device test `DetectsActiveRenderSessionForCurrentProcess` (play a tone from the test process → a snapshot lists the test exe with `IsRunningOutput == true`) passes locally.
### Step 5: Ledger.

## Test plan

10 ported tests (identifier-substituted), AppFamilies coverage test, 1–3 device tests.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] Ported detector/monitor tests pass with unchanged timing constants

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- A ported test cannot pass without changing debounce/timing constants — report; the Windows signal adapter must change instead.
- FINDINGS shows browser calls cannot be told apart from playback — report; product decision needed.

## Maintenance notes

- App exe names drift (Teams classic → new Teams `ms-teams.exe`). Keep `AppFamilies.cs` the single place to update, with a changelog comment.
