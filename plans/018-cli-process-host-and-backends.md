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

## Spike 004 decisions

Settled by `windows/spikes/CliSpike/FINDINGS.md` (plan 004, verdict **GO**). These are binding for this plan. The spike code in `windows/spikes/CliSpike/` is the reference implementation; port it, do not re-derive it.

- **Launch method: V2, no alternatives.** `CreateProcessW(CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT)` → `AssignProcessToJobObject` (job has `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) → `ResumeThread`. Result: **0 survivors** for both a fake `cmd /c ping -t` tree (3 procs) and real `claude` with 7 MCP servers (9 procs) after `taskkill /F` of the host (FINDINGS "Cleanup"). V1 (`Process.Start` then assign) is rejected: V1-delayed leaked `PING.EXE` + `conhost.exe`, which proves the race. Reference: `ProcessHost.StartV2` and `JobObject` in `windows/spikes/CliSpike/ProcessHost.cs`.
- **V2 details that are load-bearing** (FINDINGS "Cleanup"):
  - `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` limits inheritance to exactly the 3 child pipe ends. Without it, concurrent launches inherit each other's pipe handles and stdout never reaches EOF.
  - Parent pipe ends are marked non-inheritable (`SetHandleInformation(h, HANDLE_FLAG_INHERIT, 0)`); child ends are closed in the parent right after `CreateProcessW`.
  - If `AssignProcessToJobObject` fails, `TerminateProcess` the suspended child and throw; never resume an unjobbed child.
  - Environment block: UTF-16, sorted case-insensitively, `KEY=VALUE\0` entries, final extra `\0`.
  - Command line: `CommandLineToArgvW`-compatible quoting (`CommandLine.Append`); an empty argument becomes `""`. The spike's `quote-test` round-trips `""`, embedded quotes, trailing backslashes, JSON and non-ASCII. Refuse a command line ≥ 32,767 chars with `Win32Exception(206)` before calling `CreateProcessW`.
  - stdio: plain `FileStream` over the anonymous pipe handles (buffer size 1), blocking reads on background threads; no overlapped I/O is needed (FINDINGS "Persistent session"). Exit is observed with `RegisterWaitForSingleObject` on the process handle.
  - One job per launched CLI. **Never** put the Cue process itself into a kill-on-close job.
- **Orderly shutdown works:** closing stdin ends a stream-json session with exit code 0 within 10 s; disposing the job then kills anything left.
- **Resolution** (FINDINGS "CLI resolution", `windows/spikes/CliSpike/CliResolver.cs`): override path → `%USERPROFILE%\.local\bin\<name>.exe` → each `where.exe <name>` hit. `.exe` is launched directly. `.cmd`, `.ps1`, `.bat` **and extensionless** npm shims are unwrapped by regex-parsing the sibling `<name>.cmd` for `%dp0%\node_modules\…\*.js`, falling back to the known entry (`claude` → `node_modules\@anthropic-ai\claude-code\cli.js`, `codex` → `node_modules\@openai\codex\bin\codex.js`); `node.exe` comes from the shim's directory, else `where.exe node`. On the spike machine `claude` resolved to the native `claude.exe`, `codex` to `node.exe` + `codex.js`. Launch `codex.js`, **not** the vendored `codex-win32-x64\…\codex.exe` (internal layout). `cmd.exe` is never used to launch a CLI.
- **Environment scrub for every `claude` launch** (FINDINGS "Environment hygiene"; `Commands.ScrubbedEnv` in `windows/spikes/CliSpike/Program.cs`): remove `CLAUDECODE`, `CLAUDE_PID`, `CLAUDE_EFFORT`, `ANTHROPIC_BASE_URL`, and every variable starting (case-insensitively) with `CLAUDE_CODE_`, `CLAUDE_AGENT_SDK`, or `CLAUDE_PREVIEW`. Without the scrub, a Cue started from a terminal or app that hosts a Claude Code session runs the child CLI inside that session's auth proxy and plumbing. Upstream does not scrub; this is a Windows addition. Apply launch-spec overrides (`MAX_THINKING_TOKENS`, `ENABLE_CLAUDEAI_MCP_SERVERS`) after the scrub. Do not scrub for `codex`.
- **Prompt delivery** comes from plan 010's `WindowsPromptDelivery` (system prompt via `--system-prompt-file`/`--append-system-prompt-file`, one-shot prompt as one stream-json line on stdin then stdin closed, Codex prompt on stdin with `-`). Never put user or transcript text on argv.
- **Minimum CLI versions:** Claude Code **≥ 2.1.299**, codex-cli **≥ 0.156.0** (verified; older versions unverified). **Probe the hidden flags; do not trust the version string.** `claude --system-prompt-file <missing path>` prints `Error: System prompt file not found: <path>` when the flag exists and `error: unknown option` when it does not; same for `--append-system-prompt-file` (`Append system prompt file not found`). The probe fails before the auth step, so it costs no tokens.
- **Auth failures are per-turn, not process exits.** An expired login yields a `result` event with `is_error: true` and text starting `Failed to authenticate` (seen: "OAuth session expired and could not be refreshed"). A live persistent session picks up a refreshed login without a restart (FINDINGS "Persistent session").
- **Persistent session timings** (haiku, tool-less, V2): `system/init` 3.8 s after launch and before any stdin is read; turn 1 ≈ 5.6 s (cold); later turns ≈ 1.3–2.0 s; the process survives a 300 s idle. `duration_api_ms` in `result` is cumulative per session.
- **Git Bash** (FINDINGS "Git Bash"): Claude Code 2.1.299 finds Git's bash at the standard install location even with every `\Git\` PATH entry removed; an invalid `CLAUDE_CODE_GIT_BASH_PATH` is silently ignored; tool modes get the `PowerShell` tool (plan 010). Git for Windows is **recommended, not required**. Behaviour with Git genuinely uninstalled is unverified.
- **Codex gotchas:** a broken default model in the user's `config.toml` fails with `400 model_not_found …` — the `-m` setting must override it and the error text must reach the user. `item.completed` items of `type:"error"` and MCP transport errors on stderr are non-fatal; only `turn.failed` or a top-level `error` event means failure.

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

- `windows/spikes/CliSpike/FINDINGS.md` (plan 004) chose **V2** with 0 survivors; the launch sequence, resolver order, environment scrub, prompt delivery and minimum CLI versions are summarized in "Spike 004 decisions" above and are binding. Reusable spike code: `ProcessHost.cs` (`StartV2`, `JobObject`, `CommandLine.Append`, `BuildEnvironmentBlock`), `CliResolver.cs`, `ProcessTree.cs` (Toolhelp snapshot + descendants, useful for the tree-kill test), `StreamJson.cs` (`JsonLineReader`), `NativeMethods.txt` (the CsWin32 API list V2 needs), and `Program.cs` (`ScrubbedEnv`, `Persistent`, `QuoteTest`). The spike pins CsWin32 0.3.371 in its own `.csproj` only because plan 001 had not run; this plan uses the central version in `windows/Directory.Packages.props`.
- Swift to port (process plumbing): `AgentBackend.swift` — `CLIEnvironment` (247–330: enriched PATH, `resolveExecutable(named:overridePath:)`, `detectInstalledCLIs`, `checkInstalledCLIs`, `preflightCheck(settings:)`), `ManagedPipeHandle`, `SubprocessResult`, `SubprocessRunner.run(executable:arguments:workingDirectory:timeoutSeconds:onLine:)` (567–670: bounded stdout/stderr, timeout clamp `max(5, min(t, 86400))`, cancellation); `ClaudeCLIBackend.swift` (135); `ClaudePersistentSession.swift` (548: actor; starts process with `buildLaunchSpec(persistent: true…)`, writes `{"type":"user","message":{"role":"user","content":…}}\n` per turn at lines 462–474, recycles after `maxTurnsBeforeRecycle`, `needsFreshContext()`); `CodexCLIBackend.run`; `ManagedProcessRegistry.swift` (49: register/unregister/`activeCount`/`terminateAll`).
- Design split:
  - Core: `IProcessLauncher { IManagedProcess Start(ProcessLaunchSpec spec); }` and `IManagedProcess : IAsyncDisposable { int Id; Stream StandardInput; Stream StandardOutput; Stream StandardError; Task<int> WaitForExitAsync(CancellationToken); void Kill(); }`. `ProcessLaunchSpec` carries `Executable`, `PrefixArgs` (e.g. `cli.js`), `Arguments`, `EnvironmentOverrides` (`string?` values; `null` removes a variable), `WorkingDirectory`. Port `SubprocessRunner`, `ClaudeCLIBackend`, `ClaudePersistentSession`, `CodexCLIBackend.RunAsync`, `ManagedProcessRegistry` on top of it:
    - Every Claude launch: `WindowsPromptDelivery.Apply` (plan 010) → merge `CliEnvironment.ClaudeScrubOverrides(parentEnv)` with the plan's `Env` (spec overrides win) → launch. One-shot: write `StdinPayload` (UTF-8, no BOM), then close stdin. Persistent: write each turn with `WindowsPromptDelivery.UserTurnLine` (do not hand-roll a second serializer).
    - Temp prompt files: persistent sessions delete them after the `system/init` event or on exit, whichever comes first; one-shots delete them on exit. Deletion failures are logged, not thrown.
    - Every Codex launch: `CodexCLIBackend.BuildArguments` → `WindowsPromptDelivery.ApplyCodex` → launch with no env scrub → write the combined prompt to stdin, close stdin.
    - Persistent shutdown: close stdin, wait up to 10 s for exit, then dispose the process (job close kills what remains). A `result` event with `is_error: true` is a failed turn, not a dead session: do not recycle or restart on it.
    - Port `CLIEnvironment` as `CliEnvironment` with an injected `ICliLocator`. Add the pure helper `ClaudeScrubOverrides(IReadOnlyDictionary<string,string> parentEnv)` returning `name → null` for each variable listed in "Spike 004 decisions", and `IsAuthFailure(string resultText)` (`StartsWith("Failed to authenticate", Ordinal)`) for System Readiness (plan 021 renders it as "run `claude` and /login").
  - Platform: `JobObjectProcessLauncher : IProcessLauncher` ports `ProcessHost.StartV2` + `JobObject` exactly as listed in "Spike 004 decisions" (one Job Object per launched CLI, `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, `CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT`, `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`, anonymous pipes; disposing the handle kills the tree). Generate the Win32 surface with CsWin32 from a `NativeMethods.txt` copied from the spike (`allowMarshaling: false`). `WindowsCliLocator : ICliLocator` ports `CliResolver` (override path → `%USERPROFILE%\.local\bin\<name>.exe` → `where.exe` hits; `.cmd`/`.ps1`/`.bat`/extensionless npm shims resolved to `node.exe <entry.js>`; never `cmd.exe`).
  - Platform readiness probes (`WindowsCliProbe`, consumed by `CliEnvironment.checkInstalledCLIs`/`preflightCheck` and later plan 021):
    - Claude: run `claude --version` (informational only) and the two missing-file probes (`--system-prompt-file` / `--append-system-prompt-file` pointing at a non-existent path under the temp dir), with the scrubbed environment and a 15 s timeout. `Supported` only if stderr/stdout contains `System prompt file not found` / `Append system prompt file not found` respectively; `unknown option` means unsupported. Report "Claude Code ≥ 2.1.299 required" when either probe fails, whatever the version string says.
    - Codex: run `codex exec --help` and require the stdin text (`read from stdin`) as the capability signal; `codex --version` is informational (minimum 0.156.0).
    - Git for Windows (`bash.exe` via `CLAUDE_CODE_GIT_BASH_PATH`, then `%ProgramFiles%\Git\bin\bash.exe`): report **recommended, not required**. Never treat a missing Git as a blocker. Set `CLAUDE_CODE_GIT_BASH_PATH` on launches only when the user configured a non-standard `bash.exe` in Cue settings (re-add it after the scrub, because the scrub removes every `CLAUDE_CODE_*`).
  - `ManagedProcessRegistry.TerminateAll()` disposes every job handle (whole trees die). Because the job handles are owned by Cue, a Cue crash also closes them and kills the trees (proven with `taskkill /F` of the host, FINDINGS "Cleanup").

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

**In scope**: `windows/src/Cue.Core/Agents/{AgentBackend,CliEnvironment,SubprocessRunner,ManagedProcessRegistry,CodexCLIBackend}.cs`, `windows/src/Cue.Core/Agents/Claude/{ClaudeCLIBackend,ClaudePersistentSession}.cs`, `windows/src/Cue.Platform.Windows/Processes/**` (including its `NativeMethods.txt`/`NativeMethods.json`), `Microsoft.Windows.CsWin32` in `windows/Directory.Packages.props` if not already present, new test-helper console project `windows/tests/Cue.TestChildTree/` (references `Cue.Platform.Windows`; modes: `--depth N` spawns a child of itself N levels deep, then sleeps; `--echo <text>` prints one line and exits; `--print-env <NAME>` prints the variable or `<unset>`; `--host-jobbed --depth N` launches `--depth N` through `JobObjectProcessLauncher`, prints the child PID, then sleeps), tests in both test projects, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: orchestrator (plan 019), UI readiness panel (plan 021), upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/018-cli-process-host-and-backends origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Core process abstractions + `SubprocessRunner` port (with a fake `IProcessLauncher` scripted to emit lines, hang, or overflow)
Include `CliEnvironment.ClaudeScrubOverrides` and `CliEnvironment.IsAuthFailure`.
**Verify**: new Core tests: timeout fires (`AgentBackendError.TimedOut`), stdout cap sets `StdoutTruncated`, cancellation kills the fake; `ClaudeScrubOverrides` maps `CLAUDECODE`, `CLAUDE_PID`, `CLAUDE_EFFORT`, `ANTHROPIC_BASE_URL`, `CLAUDE_CODE_ENTRYPOINT`, `claude_agent_sdk_version` (mixed case), `CLAUDE_PREVIEW_X` to `null` and leaves `PATH`, `ANTHROPIC_API_KEY`, `CLAUDE_CONFIG_DIR` untouched; `IsAuthFailure("Failed to authenticate: OAuth session expired …")` is true.
### Step 2: Port `ClaudeCLIBackend`, `CodexCLIBackend.RunAsync`, `ClaudePersistentSession`, `ManagedProcessRegistry`
**Verify**: ported tests (192, 1730) pass; persistent-session fake test: 3 turns produce 3 results, recycle after `maxTurnsBeforeRecycle`; fake test: the launched spec has no argument longer than 1,024 chars and no `--` for a 40,000-char one-shot prompt, stdin receives exactly one line and is then closed; fake test: an `is_error: true` result does not recycle the session; fake test: temp prompt files are deleted after `system/init` (persistent) and after exit (one-shot); fake test: Codex launch args end with `-` and stdin receives the combined prompt; fake test: launch env for Claude contains the scrub `null`s and the spec overrides, and Codex env contains no scrub entries.
### Step 3: `JobObjectProcessLauncher` + `WindowsCliLocator` + `WindowsCliProbe`
Port from `windows/spikes/CliSpike/ProcessHost.cs` (`StartV2`, `JobObject`, `CommandLine`, `BuildEnvironmentBlock`) and `CliResolver.cs`. Do not port `StartV1`.
**Verify**: Platform tests (run in CI; not Device tests):
- `KillingJobKillsGrandchildren`: start `Cue.TestChildTree --depth 3`, wait until 4 processes exist, dispose → within 2 s none of the 4 PIDs exist.
- `HostCrashKillsTree`: start `Cue.TestChildTree --host-jobbed --depth 3` with plain `Process.Start`, read the printed child PID, wait until its tree exists, `Process.Kill()` the host → within 3 s none of the descendant PIDs exist (mirrors the spike's `taskkill /F` check; `ProcessTree.Descendants` from the spike is a usable PID collector).
- `ConcurrentLaunchesReachEof`: from parallel threads, start a long-lived `Cue.TestChildTree --depth 0` (sleeps) and a `Cue.TestChildTree --echo hi`; the echo child's stdout must reach EOF within 5 s while the sleeper is still alive (without `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` the sleeper inherits the echo child's pipe end and EOF never arrives).
- `CommandLineQuotingRoundTrips`: `CommandLine.Append` output parsed by `CommandLineToArgvW` returns the original list for `""`, `a"b`, `C:\path\`, `{"alwaysThinkingEnabled":false}`, `Priya Nair — café` (port of the spike's `quote-test`).
- `CommandLineLimitThrows206`: a 40,000-char argument → `Win32Exception` with `NativeErrorCode == 206` and no process started.
- `EnvironmentOverridesApplied`: with `CUE_TEST_REMOVE=1` set in the test process, children launched via `Cue.TestChildTree --print-env` with overrides `{ "CUE_TEST_FOO": "bar", "CUE_TEST_REMOVE": null }` print `bar` and `<unset>` respectively.
- Locator unit tests against a temp directory containing a fake `<name>.cmd` (`"%dp0%\node_modules\x\cli.js"`), an extensionless sibling and a `node.exe` placeholder → resolves to that `node.exe` + script; a `<name>.exe` in a fake `.local\bin` wins over `where.exe` hits.
### Step 4: Real-CLI smoke test (`[Trait("Category","Device")]`)
- One-shot `claude` call (tool-less, `--model haiku`) with a 40,000-char prompt through the full stack returns a `result` that contains `Priya Nair — café`.
- A persistent session answers 2 turns; closing stdin ends it with exit code 0 within 10 s.
- After disposing, no descendants of the launched PID remain.
- Both hidden-flag probes report `Supported` on the installed Claude Code (≥ 2.1.299).
- Optional, when `codex` is installed: `codex exec` with a 40,000-char prompt on stdin (`-`) returns an `agent_message`. If the user's default model fails with `model_not_found`, pass a working model via the Cue model setting rather than editing the user's `config.toml`.
**Verify**: passes locally with Claude Code installed and logged in, with Cue's test runner started from a terminal that may itself be inside a Claude Code session (the scrub must make that irrelevant).
### Step 5: Ledger.
Mark `CLIEnvironment` as `PORTED + Windows additions: env scrub, hidden-flag probes`, and record the open items (Git-absent behaviour unverified; `codex exec --search` unverified) in `windows/UPSTREAM_SYNC.md`.

## Test plan

Fake-launcher unit tests (timeouts, caps, cancellation, recycle, temp-file cleanup, env scrub, auth-failure turn, stdin-only prompt delivery, Codex `-`), 2 ported tests, process-tree kill tests (dispose and host-crash), concurrent-launch EOF test, quoting and 32,767-limit tests, locator tests, real-CLI smoke test (Claude one-shot + persistent + probes; Codex optional).

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `KillingJobKillsGrandchildren`, `HostCrashKillsTree`, `ConcurrentLaunchesReachEof`, `CommandLineQuotingRoundTrips`, `CommandLineLimitThrows206` pass in CI
- [ ] `Select-String windows/src -Recurse -Pattern "cmd.exe"` → no matches outside comments
- [ ] `Select-String windows/src -Recurse -Pattern "AssignProcessToJobObject"` → exactly one call site, preceded by `CREATE_SUSPENDED` creation and followed by `ResumeThread` (no V1 path)
- [ ] The Step 2 fake test proves a one-shot Claude launch carries no `--` and no prompt text on argv (the faithful `buildLaunchSpec` port in Core still emits `--`; `WindowsPromptDelivery` removes it)

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- FINDINGS no longer says V2 with 0 survivors — report before implementing. (As of 2026-12-06 it says V2, 0/3 and 0/9 survivors; this condition is not triggered.)
- Any process-tree test shows a survivor — stop; do not fall back to V1 or add `taskkill`-style sweeps.
- The real-CLI smoke test needs the user to log in (a `result` with `Failed to authenticate`) — stop; never handle credentials. The operator runs `claude` and `/login`.
- A hidden-flag probe reports `unknown option` on the installed Claude Code — stop and report the version; do not add an argv fallback.
- Making the smoke test pass appears to need `CLAUDE_CODE_GIT_BASH_PATH`, Git on PATH, or `cmd.exe` — stop and report (contradicts FINDINGS "Git Bash").

## Maintenance notes

- Upstream changes to `ClaudePersistentSession` (recycle policy, turn timeouts) port into Core; the Windows launcher should rarely change.
- Watch for orphaned temp prompt files in `%TEMP%\Cue\prompts` during soak (plan 025).
- The scrub list is based on variables observed under Claude Code 2.1.299. When a new Claude Code release adds session variables, extend `ClaudeScrubOverrides` and its test.
- Hidden flags can disappear without a version bump; the readiness probe, not the version string, is the source of truth.
- Open from spike 004: behaviour of the Bash tool with Git for Windows genuinely uninstalled (needs a clean VM; plan 025).

## Carry-over from plan 010 (binding)

- `ClaudeCLIBackend` and `CodexCLIBackend` are declared `public sealed partial class` in Cue.Core (statics only). Add the `IAgentBackend` implementation as another partial part in Cue.Core, or wrap them from Cue.Platform.Windows; do not redeclare the statics.
- `IAgentBackend.RunAsync(AgentRunRequest, Action<string>? onStatus, CancellationToken)` is the port of Swift `run`. `AgentBackendError` is an exception hierarchy (`AgentBackendError.CliNotFound`, `.ProcessLaunchFailed`, `.NonZeroExit`, `.TimedOut`, `.EmptyOutput`).
- Launch Claude with `WindowsPromptDelivery.Apply(ClaudeCLIBackend.BuildLaunchSpec(...), tempDir)` and Codex with `WindowsPromptDelivery.ApplyCodex(CodexCLIBackend.BuildArguments(request)...)`. Write `LaunchPlan.StdinPayload` as UTF-8 without BOM, then close stdin for one-shots. Delete `LaunchPlan.TempFiles` after `system/init` (persistent) or on exit (one-shot). Merge `LaunchPlan.Env` over the scrubbed parent environment.
- The adapter keeps `--tools ""` as a real empty argv entry; your command-line quoting must emit it as `""`.
- Persistent turns: use `WindowsPromptDelivery.UserTurnLine(content)` for every turn (one serializer).
- `CodexCLIBackend.ExtractStatus` is `internal`; call it from Cue.Core or make it public if the backend lives in Cue.Platform.Windows.
- OPEN: `codex exec --search` is not in `codex exec --help` 0.156.0; the flag is still emitted as upstream does. Verify before enabling Codex web search.
