# Plan 010: Port agent request models, CLI launch specs, and stream parsers (with Windows-safe prompt delivery)

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Agents/AgentBackend.swift Sources/CueCore/Agents/Claude Sources/CueCore/Agents/CodexCLIBackend.swift Tests/CueCoreTests/LaunchSpecAndBackendsTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: MED
- **Depends on**: plans/008-port-logger-and-text-heuristics.md, plans/004-spike-claude-cli-on-windows.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

Cue's read-only safety during live calls is enforced entirely by the exact CLI flags it passes
(`--tools`, `--permission-mode`, `--allowedTools/--disallowedTools`, Codex `--sandbox read-only`). These
must port byte-for-byte. At the same time, upstream passes system prompts and one-shot prompts as command-line
arguments, which breaks on Windows (32,767-char limit; 8,191 via `.cmd` shims) once prompts include
transcript context. This plan ports the flag logic faithfully and adds a separate, tested Windows adapter that
moves prompt text to files/stdin.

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
- `Sources/CueCore/Agents/AgentBackend.swift` — port the pure parts only: `AgentRole`, `AgentRunRequest`, `AgentTelemetry`, `AgentRunResponse`, `AgentBackendError`, `protocol AgentBackend` (→ `IAgentBackend`), `CLIInstallationStatus`, `SubprocessLimits`. **Do not port** `CLIEnvironment`, `ManagedPipeHandle`, `SubprocessRunner` (process I/O → plan 018).
- `Sources/CueCore/Agents/Claude/ClaudeCLILaunchSpec.swift` (173) — `ClaudeCLILaunchSpec` and `buildLaunchSpec(…)`; excerpt of the security-critical branch:
  ```swift
  if !allowTools {
      args += ["--tools", "", "--strict-mcp-config", "--permission-mode", "plan",
               "--disable-slash-commands", "--setting-sources", ""]
      if !systemPrompt.isEmpty { args += ["--system-prompt", systemPrompt] }
  } else { … "--permission-mode", "dontAsk", "--allowedTools", …, "--disallowedTools", …
      if !systemPrompt.isEmpty { args += ["--append-system-prompt", systemPrompt] } }
  if !persistent, let prompt { args.append("--"); args.append(prompt) }
  ```
- `Sources/CueCore/Agents/Claude/ClaudeStreamParser.swift` (233) — `ClaudeStreamParser`, `ClaudeStreamLineBuffer`, `BoundedStderrTailBuffer`.
- `Sources/CueCore/Agents/Claude/ClaudeToolCallTracker.swift` (137).
- `Sources/CueCore/Agents/CodexCLIBackend.swift` — port the static JSONL parser (`codex exec --json` events → final message, thread ID, tool activity; around line 119) and an argument builder extracted from `run` lines 21–50 as `CodexCLIBackend.BuildArguments(request)` returning args **and** the combined prompt separately.

Windows adapter (new, informed by `windows/spikes/CliSpike/FINDINGS.md` from plan 004 — read it first):
- `Cue.Core/Agents/WindowsPromptDelivery.cs`: `static LaunchPlan Apply(ClaudeCLILaunchSpec spec, string tempDir)` returning `{ IReadOnlyList<string> Arguments, IReadOnlyDictionary<string,string> Env, string? StdinPayload, IReadOnlyList<string> TempFiles }`:
  - `--system-prompt X` → `--system-prompt-file <tempDir>\sys-<guid>.txt`; `--append-system-prompt X` → `--append-system-prompt-file …` (UTF-8, no BOM).
  - `--settings <json>` → `--settings <tempDir>\settings-<guid>.json`.
  - trailing `-- <prompt>` (one-shot) → removed; add `--input-format stream-json` and set `StdinPayload` to one JSON line `{"type":"user","message":{"role":"user","content":<prompt>}}` + `\n`.
  - If FINDINGS says a flag is unavailable, STOP (see STOP conditions) rather than falling back to argv.
- Codex: `StdinPayload = combinedPrompt` and positional prompt replaced per FINDINGS (`-` or omitted).

Tests to port: `Tests/CueCoreTests/LaunchSpecAndBackendsTests.swift` lines 8, 31, 47, 60 → `LaunchSpecAndBackendsTests.cs`. (192 `ManagedProcessRegistry` is plan 018; 232/266/315 were plan 008.) The Swift test at 60 asserts the exact argv from `buildLaunchSpec` — it must pass unchanged against the faithful port.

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

**In scope**: `windows/src/Cue.Core/Agents/{AgentBackend,CodexCLIBackend,WindowsPromptDelivery}.cs`, `windows/src/Cue.Core/Agents/Claude/{ClaudeCLILaunchSpec,ClaudeStreamParser,ClaudeToolCallTracker}.cs`, `windows/tests/Cue.Core.Tests/{LaunchSpecAndBackendsTests,WindowsPromptDeliveryTests}.cs`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: spawning processes, PATH resolution, persistent session (plan 018); upstream files.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/010-port-agent-launch-and-parsers`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Port request/response models and `IAgentBackend`
**Verify**: build → `0 Error(s)`.

### Step 2: Port `buildLaunchSpec` verbatim (`disallowedOrchestrationTools` list included)
**Verify**: ported test at Swift line 60 → passes.

### Step 3: Port stream parsers, line buffer, stderr tail buffer, tool tracker, Codex parser
**Verify**: ported tests at Swift lines 8, 31, 47 → pass.

### Step 4: Implement `WindowsPromptDelivery`
**Verify**: new `WindowsPromptDeliveryTests` pass (see Test plan).

### Step 5: Ledger — mark files (`AgentBackend.swift` as `PARTIAL: models only`).

## Test plan

New `WindowsPromptDeliveryTests.cs`:
- No-tools spec with a 50,000-char system prompt → no argument longer than 1,024 chars; file exists with exact content; arguments contain `--system-prompt-file`.
- One-shot spec → no `--` in arguments; `StdinPayload` parses as JSON with `type == "user"` and the exact prompt (including `"Priya Nair — café"` and a quote `"` and newline).
- `--settings` JSON moved to a file whose content equals the original JSON.
- All security flags (`--tools`, `""`, `--permission-mode`, `plan`/`dontAsk`, `--allowedTools`, `--disallowedTools`) are preserved in the same order.
- Every path in `TempFiles` is under `tempDir`.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] 4 ported + ≥5 new tests pass
- [ ] `Select-String windows/src/Cue.Core -Pattern "Process.Start|ProcessStartInfo" -Recurse` → no matches (no process spawning in Core)

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- `windows/spikes/CliSpike/FINDINGS.md` does not exist or shows `--system-prompt-file`/stdin unsupported — stop; prompt delivery needs a new decision.
- The ported argv test at Swift line 60 fails and the fix would require changing expected arguments — report; never change expectations.

## Maintenance notes

- Any new flag upstream adds to `buildLaunchSpec` that carries free text must get a file/stdin rule in `WindowsPromptDelivery`, with a test. Reviewers: grep the adapter for every flag that takes a prompt-sized value.
- Consider upstreaming the file/stdin approach to `maccman/cue` — it removes a macOS `ARG_MAX` risk too.
