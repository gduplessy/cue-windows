# Plan 019: Port `CallOrchestrator` and add a headless harness to run a full session from WAV files

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Agents/Orchestrator Tests/CueCoreTests/OrchestratorAndPromptsTests.swift Tests/CueCoreTests/CallEndIntegrationTests.swift Tests/CueCoreTests/MemoryOrchestratorTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: L
- **Risk**: HIGH
- **Depends on**: plans/011-port-prompt-templates.md, plans/012-port-call-context-store.md, plans/013-port-memory-store-with-windows-path-guards.md, plans/014-port-exporter-and-release-logic.md, plans/015-audio-contracts-and-windows-capture.md, plans/017-call-detection-on-windows.md, plans/018-cli-process-host-and-backends.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 012 (binding)

- Plan 012 deferred the whole of `OrchestratorAndPromptsTests.swift:1942` (`v131DeterministicCardMatchingAndPreserveExistingContent`): its `CallContextStore.activeCard` assertions are interleaved with `CallOrchestrator.upsertTipCard`. Port it here, all assertions.
- `CallContextStore` calling shape:
  - Every instance member is a method returning `Task`/`Task<T>`, including Swift's getters (`AllSegments()`, `CurrentDossier()`). Names match Swift, with no `Async` suffix; await each call.
  - `ActiveCard(matchingShortID, topicKey, query)` returns `ActiveCardSummary?`; `RollbackTranscriptCursor(to:)` and `PruneSegments(after:)` keep the Swift labels as parameter names.
  - `SetMemoryContext` takes `(string Key, string Block)` tuples.
  - `ShouldAcceptTip` reads the wall clock, as Swift does; it does not use the orchestrator's `nowProvider`.
- Done criterion: the ported test at Swift line 1942 passes.

## Carry-over from plan 013 (binding)

- Plan 013 ran before plan 011's `CalendarMeetingContext` existed. So `MarkdownMemoryStore.HydrateForCallStart` takes a plan-013 seam, `MemoryCalendarMeeting(title, notes, externalAttendees)` with `MemoryCalendarAttendee(Name, Email)`, defined at the end of `windows/src/Cue.Core/Memory/MarkdownMemoryStore.cs`.
- In this plan, where the orchestrator hydrates memory at call start (Swift passes `CalendarMeetingContext` to `hydrateForCallStart`):
  - Add an overload `HydrateForCallStart(CalendarMeetingContext? calendarMeeting, string callLabel = "")` that maps `Title`, `Notes`, and `ExternalAttendees` (name and email of the non-current-user attendees) onto the seam.
  - Either keep the seam as an internal detail, or remove it and switch the store and `MemoryStoreTests.CalendarHydrationMatching` to the real type.
- Done criterion: the orchestrator passes the real `CalendarMeetingContext`, `MemoryStoreTests` still 0 failed, and `git grep -n "plan-013 seam" windows/` lists only the places you chose to keep.

## Carry-over from plan 015 (binding)

- Inject `Cue.Core.Audio.IDualAudioCapture`. `StartAsync` throws `AudioCaptureException` with `Readiness` set to `MicPrivacyDenied`, `NoMicrophone`, `AudioServiceNotRunning`, `UnsupportedOs` or `Failed`. Map it to the Swift `start` error handling. Errors after start are logged and also reported through `onAudioRouteOrConfigChanged`; the reader then stops receiving frames.
- Fake it in tests with `AudioFrameChannel.CreateBounded()` (capacity 200, DropOldest), the same channel shape production uses.
- The remote-silence warning fires after 5 s of zeros, including zero-filled gaps, so it fires whenever no other app plays audio. This matches the macOS tap.

## Carry-over from plan 017 (binding)

- Wake presence seam: `CallEndMonitor`'s default `wakeOSAbsentChecker` answers "not absent". Composition must pass `(key, dedicated) => CallEndMonitor.DefaultWakeOSAbsentCheck(inspector.CaptureSnapshot().Processes, key, dedicated)` using `WindowsAudioProcessInspector`.
- Build the detector as `new CallDetector(new WindowsAudioProcessInspector(log), systemEvents: new WindowsSystemEvents(log), log: log)`; dispose all three. Forward `OnMonitoringSnapshot`, `OnTrackedAppTerminated`, `OnSystemWillSleep`, `OnSystemDidWake` to the monitor, and `OnLateBoundFamily` to `BindTrackedFamily`. `Start()` must be running for system events to be observed.
- Detector and monitor callbacks arrive on thread-pool threads while a shared lock is held (`CallMonitoringGate`, the stand-in for `@MainActor`). Hand work off (post, never synchronously send); do not block on another thread that calls into either class.
- Meeting name: `WindowTitleReader.ReadTitles(detectedCall.Pid)` after detection only. Never log titles unredacted.
- `CallOrchestrator` tests from `CallEndIntegrationTests.swift` go into the existing `windows/tests/Cue.Core.Tests/CallEndIntegrationTests.cs`; `StubAudioProcessInspector` and `MutableClock` are in `CallDetectorTestDoubles.cs`.

## Why this matters

`CallOrchestrator` is the brain: session lifecycle, the coach/research/brief/preempt/post-call pipeline,
tip-card management, memory read/write, soft-pause and resume. Porting it with its integration tests
completes the logic layer. A headless harness (WAV in → tips, transcript, and export out) lets the team test
the whole pipeline on Windows before any UI exists, and later drives soak tests.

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

- Swift files: `Sources/CueCore/Agents/Orchestrator/CallOrchestrator.swift` (1226) + extensions `+Briefing` (241), `+Memory` (573), `+Pipeline` (630), `+PostCall` (171), `+Research` (377). The class is `@MainActor @Observable`. Init (line 130):
  ```swift
  public init(settingsStore: SettingsStore, speechEngine: any TranscriptionEngine = AppleSpeechEngine(),
              callEndMonitor: CallEndMonitor? = nil, nowProvider: @escaping @Sendable () -> Date = { Date() },
              backendFactory: (@Sendable (AgentRole, AppSettings) -> any AgentBackend)? = nil)
  ```
- Hard-wired platform dependencies to turn into constructor-injected interfaces (C# defaults must not reference Windows types; the app's composition root passes them in):
  - `let audioManager = DualAudioCaptureManager()` (line 78) → `IDualAudioCapture` (plan 015).
  - `let questionExtractor = AppleFoundationQuestionExtractor()` (line 82) and `if currentSettings.useOnDeviceExtractor && AppleFoundationQuestionExtractor.isAvailable` (`+Pipeline.swift:296`) → `IQuestionExtractor?` defaulting to `null` (Tier 0 not available on Windows v1; the branch is skipped when null).
  - `CalendarEventProvider.fetchCurrentMeetingWithDiagnostics(…)` (`+Briefing.swift:29`) → `ICalendarProvider` (`Task<CalendarFetchResult> FetchCurrentMeetingAsync(DateTimeOffset now, CancellationToken)`) defaulting to a `NullCalendarProvider` that returns the "not authorized" result. Plan 023 provides Google.
  - `ClaudePersistentSession(…)` (lines 636, 657) and backends (1183–1191) → existing ports from plan 018 created via an injected `IAgentRuntime` factory (default uses the backends with the injected `IProcessLauncher`).
- Threading: replace `@MainActor` with a constructor-supplied `SynchronizationContext` (the WPF dispatcher context in the app; a single-threaded test context in tests). All state mutation and callbacks happen on it. `Task { @MainActor [weak self] in … }` → `_ui.Post(_ => …, null)` with a disposed-check.
- Observation: derive from `CommunityToolkit.Mvvm.ComponentModel.ObservableObject` (netstandard, OK in Core); every Swift observed `var` becomes a property raising `PropertyChanged`; collections become `ObservableCollection<T>` only if the UI needs incremental updates — otherwise replace whole immutable lists.

Tests to port:
- `OrchestratorAndPromptsTests.swift`: 313, 456, 1248, 1942 (or whatever part plan 012 deferred).
- `CallEndIntegrationTests.swift`: 282, 307, 415, 483, 730, 770.
- `MemoryOrchestratorTests.swift`: all 11. These rely on stub backends via `backendFactory` and a stub speech engine — port the stubs.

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

**In scope**: `windows/src/Cue.Core/Agents/Orchestrator/**` (one C# `partial class` file per Swift file), `windows/src/Cue.Core/Agents/{IQuestionExtractor,IAgentRuntime}.cs`, `windows/src/Cue.Core/Calendar/ICalendarProvider.cs`, the three test files, new console project `windows/tools/Cue.Harness/` (added to the solution), `windows/UPSTREAM_SYNC.md`.
**Out of scope**: WPF UI (plans 021–022), speech engine (plan 020; the harness can use a stub engine that reads a transcript `.txt` with timestamps), upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/019-port-call-orchestrator origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Interfaces + constructor + state properties
**Verify**: build → `0 Error(s)`.
### Step 2: Port the main file, then extensions in order Pipeline → Research → Briefing → PostCall → Memory
**Verify**: build after each file.
### Step 3: Port tests
**Verify**: `dotnet test windows/tests/Cue.Core.Tests` → 0 failed; count the new tests (21 expected) in the output.
### Step 4: Harness
`Cue.Harness --transcript <file.txt> [--real-cli] [--out <dir>]`: replays a timestamped transcript (`[mm:ss] you|remote: text` per line) through `InjectSimulatedUtterance` at real or accelerated speed, prints tips and workers as they change, stops the session, writes the Markdown export. `--real-cli` uses the plan-018 Windows launcher; default uses stub backends returning canned JSON.
**Verify**: `dotnet run --project windows/tools/Cue.Harness -- --transcript windows/tools/Cue.Harness/samples/demo.txt --out $env:TEMP\cueh` → exit 0 and a `.md` file in the output dir. Commit `samples/demo.txt` (a short fictional sales call, ~40 lines).
### Step 5: Ledger — all orchestrator files `DONE`.

## Test plan

21 ported integration tests + harness smoke run in CI (stub backends only).

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] Harness run succeeds in CI (add a step to `.github/workflows/windows-ci.yml`)
- [ ] `Select-String windows/src/Cue.Core -Recurse -Pattern "System.Windows|Dispatcher"` → no matches

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- A ported test relies on `@MainActor` ordering that the `SynchronizationContext` port cannot reproduce deterministically — report the test name and the race.
- The port needs a platform type not listed under "Hard-wired platform dependencies".

## Maintenance notes

- The orchestrator changes most upstream after prompts. Keep partial-class files mirroring Swift extension files so sync diffs map 1:1.
- The harness is the soak-test driver for plan 025.

## Carry-over from plan 018 (binding)

- Backends are built from one `CliHost(new JobObjectProcessLauncher(), new WindowsCliLocator())` (`Cue.Platform.Windows.Processes`): `ClaudeCLIBackend(host, path)`, `CodexCLIBackend(host, path)`, `ClaudePersistentSession(host, systemPrompt, workingDirectory, ...)`. Tests substitute `IProcessLauncher` (see `FakeProcessLauncher.cs`).
- Swift `await session.needsFreshContext()` / `currentGeneration()` / `isCurrentlyBusy()` are synchronous. `prewarm`/`sendTurn`/`trySendTurnIfIdle`/`stop` are `PrewarmAsync`/`SendTurnAsync`/`TrySendTurnIfIdleAsync`/`StopAsync`.
- New error `AgentBackendError.TurnFailed(ResultText)`: the CLI reported a failed turn (`is_error`, Codex `turn.failed`). A persistent session stays alive and the turn does not count toward recycle. Upstream returned this text as an answer; do not treat it as card content.
- On app exit call `ManagedProcessRegistry.Shared.TerminateAll()`.
- Observed on 2026-12-07 (Claude Code 2.1.337): with `--model haiku` the init event says `claude-haiku-5-5` but assistant messages and `modelUsage` report `claude-sonnet-5-5`, also with the raw CLI. Check telemetry before relying on haiku latency or cost in the harness.

## Carry-over from plan 020 (binding)

- `SherpaTranscriptionEngine` (in `Cue.Speech`) implements `ITranscriptionEngine`. Stop capture first, then await
  `StopAllAsync()`: every pending final is delivered before it returns.
- Default-mode text is UPPERCASE without punctuation (for example `PLEASE SEND THE PROPOSAL`), unlike Apple's
  cased, punctuated output. High-accuracy finals are cased and punctuated; its partials are uppercase. Check every
  heuristic that depends on case or `?` (question triggers, farewell and name matching), and decide with the owner
  whether to recase for the HUD and prompts.
