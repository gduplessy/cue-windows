# Plan 018: Run the Claude/Codex CLIs on Windows: resolver, Job-Object process host, backends, persistent session

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Agents/AgentBackend.swift Sources/CueCore/Agents/Claude/ClaudeCLIBackend.swift Sources/CueCore/Agents/Claude/ClaudePersistentSession.swift Sources/CueCore/Agents/CodexCLIBackend.swift Sources/CueCore/Agents/ManagedProcessRegistry.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: L
- **Risk**: HIGH
- **Depends on**: plans/004-spike-claude-cli-on-windows.md, plans/010-port-agent-launch-and-parsers.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

Everything the coach says comes from CLI child processes. They must start fast (a warm persistent session),
stream output reliably, respect timeouts and output caps, carry large prompts safely (plan 010 adapter), and
never be left running — including MCP-server grandchildren — if Cue quits or crashes. Upstream only sends
SIGTERM to direct children. Windows Job Objects with kill-on-close give a stronger guarantee.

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

- Read `windows/spikes/CliSpike/FINDINGS.md` (plan 004): the launch variant (expected: V2, `CreateProcessW` suspended → assign to job → resume), resolver order, prompt delivery, and minimum CLI versions are binding.
- Swift to port (process plumbing): `AgentBackend.swift` — `CLIEnvironment` (247–330: enriched PATH, `resolveExecutable(named:overridePath:)`, `detectInstalledCLIs`, `checkInstalledCLIs`, `preflightCheck(settings:)`), `ManagedPipeHandle`, `SubprocessResult`, `SubprocessRunner.run(executable:arguments:workingDirectory:timeoutSeconds:onLine:)` (567–670: bounded stdout/stderr, timeout clamp `max(5, min(t, 86400))`, cancellation); `ClaudeCLIBackend.swift` (135); `ClaudePersistentSession.swift` (548: actor; starts process with `buildLaunchSpec(persistent: true…)`, writes `{"type":"user","message":{"role":"user","content":…}}\n` per turn at lines 462–474, recycles after `maxTurnsBeforeRecycle`, `needsFreshContext()`); `CodexCLIBackend.run`; `ManagedProcessRegistry.swift` (49: register/unregister/`activeCount`/`terminateAll`).
- Design split:
  - Core: `IProcessLauncher { IManagedProcess Start(ProcessLaunchSpec spec); }` and `IManagedProcess : IAsyncDisposable { int Id; Stream StandardInput; Stream StandardOutput; Stream StandardError; Task<int> WaitForExitAsync(CancellationToken); void Kill(); }`. Port `SubprocessRunner`, `ClaudeCLIBackend`, `ClaudePersistentSession`, `CodexCLIBackend.RunAsync`, `ManagedProcessRegistry` on top of it, applying `WindowsPromptDelivery.Apply` (plan 010) to every Claude launch and deleting temp prompt files when the process exits. Port `CLIEnvironment` as `CliEnvironment` with an injected `ICliLocator`.
  - Platform: `JobObjectProcessLauncher : IProcessLauncher` (one Job Object per launched CLI, `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, `CREATE_NO_WINDOW`, UTF-8 pipes; disposing the handle kills the tree), `WindowsCliLocator : ICliLocator` (override path → `%USERPROFILE%\.local\bin\<name>.exe` → `where.exe` hits; npm `.cmd`/`.ps1` shims resolved to `node.exe <cli.js>`; never `cmd.exe`). Also detect Git for Windows (`bash.exe` via `CLAUDE_CODE_GIT_BASH_PATH`, `%ProgramFiles%\Git\bin\bash.exe`) for System Readiness.
  - `ManagedProcessRegistry.TerminateAll()` disposes every job handle (whole trees die). Because the job handles are owned by Cue, a Cue crash also closes them and kills the trees.

Tests to port: `LaunchSpecAndBackendsTests.swift:192` (registry — adapt to `IManagedProcess` fakes) and `OrchestratorAndPromptsTests.swift:1730` (`needsFreshContext()` on a fresh session).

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

**In scope**: `windows/src/Cue.Core/Agents/{AgentBackend,CliEnvironment,SubprocessRunner,ManagedProcessRegistry,CodexCLIBackend}.cs`, `windows/src/Cue.Core/Agents/Claude/{ClaudeCLIBackend,ClaudePersistentSession}.cs`, `windows/src/Cue.Platform.Windows/Processes/**`, new test-helper console project `windows/tests/Cue.TestChildTree/` (spawns a child of itself N levels deep, then sleeps), tests in both test projects, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: orchestrator (plan 019), UI readiness panel (plan 021), upstream files.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/018-cli-process-host-and-backends`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Core process abstractions + `SubprocessRunner` port (with a fake `IProcessLauncher` scripted to emit lines, hang, or overflow)
**Verify**: new Core tests: timeout fires (`AgentBackendError.TimedOut`), stdout cap sets `StdoutTruncated`, cancellation kills the fake.
### Step 2: Port `ClaudeCLIBackend`, `CodexCLIBackend.RunAsync`, `ClaudePersistentSession`, `ManagedProcessRegistry`
**Verify**: ported tests (192, 1730) pass; persistent-session fake test: 3 turns produce 3 results, recycle after `maxTurnsBeforeRecycle`.
### Step 3: `JobObjectProcessLauncher` + `WindowsCliLocator`
**Verify**: Platform test `KillingJobKillsGrandchildren`: start `Cue.TestChildTree --depth 3`, wait until 4 processes exist, dispose → within 2 s none of the 4 PIDs exist. (Runs in CI; not a Device test.)
### Step 4: Real-CLI smoke test (`[Trait("Category","Device")]`)
One-shot `claude` call with a 40,000-char prompt through the full stack returns a result; a persistent session answers 2 turns; after disposing, no `claude`/`node` descendants remain.
**Verify**: passes locally with Claude Code installed and logged in.
### Step 5: Ledger.

## Test plan

Fake-launcher unit tests (timeouts, caps, cancellation, recycle, temp-file cleanup), 2 ported tests, process-tree kill test, real-CLI smoke test.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `KillingJobKillsGrandchildren` passes in CI
- [ ] `Select-String windows/src -Recurse -Pattern "cmd.exe"` → no matches outside comments

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- FINDINGS chose a variant other than V2 or reported survivors — report before implementing.
- The real-CLI smoke test needs the user to log in — stop; never handle credentials.

## Maintenance notes

- Upstream changes to `ClaudePersistentSession` (recycle policy, turn timeouts) port into Core; the Windows launcher should rarely change.
- Watch for orphaned temp prompt files in `%TEMP%\Cue\prompts` during soak (plan 025).
