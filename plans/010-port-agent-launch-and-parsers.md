# Plan 010: Port agent request models, CLI launch specs, and stream parsers (with Windows-safe prompt delivery)

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueCore/Agents/AgentBackend.swift macos/Sources/CueCore/Agents/Claude macos/Sources/CueCore/Agents/CodexCLIBackend.swift macos/Tests/CueCoreTests/LaunchSpecAndBackendsTests.swift`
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

## Spike 004 decisions

Settled by `windows/spikes/CliSpike/FINDINGS.md` (plan 004, verdict **GO**). These are binding for this plan; you do not need to re-derive them.

- **Never put prompt text on argv.** A 40,038-char prompt on argv fails in `Process.Start` with Win32 error **206** ("The filename or extension is too long") before any process exists (FINDINGS "Prompt size", case A). Every system prompt, one-shot prompt and Codex prompt moves to a temp file or stdin.
- **Claude system prompt → hidden file flags.** `--system-prompt-file <path>` (tool-less mode, replaces `--system-prompt`) and `--append-system-prompt-file <path>` (tool modes, replaces `--append-system-prompt`) exist in Claude Code 2.1.299, but are **not** listed in `--help` (FINDINGS "Flag inventory"). Both passed end to end with a 40k system prompt and a non-ASCII round-trip (cases C1/C2). Files are UTF-8 **without BOM**.
- **Claude one-shot prompt → stdin.** Drop `-- <prompt>`, add `--input-format stream-json`, write exactly one line `{"type":"user","message":{"role":"user","content":<prompt>}}\n`, then close stdin (case B, PASS at 40k with `Priya Nair — café` round-tripping). Persistent sessions already use `--input-format stream-json`; do not add it twice.
- **`--settings {"alwaysThinkingEnabled":false}` stays on argv.** It is tiny and was passed as a JSON string in every passing spike run (FINDINGS "Go/no-go"). This supersedes the earlier idea of moving it to a file.
- **`--tools ""` must be a real empty argv entry** (FINDINGS "Flag inventory": init then reports `tools: []`). The adapter must keep the empty string as its own list element; quoting it as `""` on the command line is plan 018's job.
- **Codex prompt → stdin via `-`.** `codex exec --json --skip-git-repo-check --sandbox … [-m model] -` with the combined prompt on stdin passed at 40k with non-ASCII (case D). Use `-` as the positional; **never** pass a positional prompt and stdin together, because Codex then appends stdin as a `<stdin>` block (`codex exec --help`, quoted in FINDINGS "Flag inventory").
- **Tool modes add `PowerShell` next to `Bash`.** Claude Code 2.1.299 has a built-in `PowerShell` tool (`--tools "Bash,PowerShell"` → init `tools:["Bash","PowerShell"]`), so command execution does not depend on Git for Windows (FINDINGS "Git Bash"). This is a Windows-only rewrite in the adapter; `buildLaunchSpec` stays byte-for-byte. Keep upstream's broad `Bash` allow: a narrowed `Bash(echo:*)`-style rule denies commands containing `$VAR` expansion in `dontAsk` mode.
- **Codex stream: `item.completed` items with `type:"error"` are non-fatal warnings** (unknown config keys, skills budget). Only `turn.failed` or a top-level `error` event mean failure (FINDINGS "Prompt size", notes). The faithful parser port already ignores them; lock that in with a test.
- **Out of this plan (owned by plan 018):** launching (V2 `CreateProcessW` suspended → Job Object → resume), the environment scrub of `CLAUDECODE`/`CLAUDE_CODE_*`/…, temp-file deletion timing, CLI resolution, hidden-flag probing for System Readiness, and minimum CLI versions (Claude Code ≥ 2.1.299, codex-cli ≥ 0.156.0).
- **Open item, not settled by the spike:** `codex exec --search` (upstream adds it when `allowTools && allowWebSearch`) is **not listed** in `codex exec --help` for 0.156.0. See Step 4 and STOP conditions.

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
- `macos/Sources/CueCore/Agents/AgentBackend.swift` — port the pure parts only: `AgentRole`, `AgentRunRequest`, `AgentTelemetry`, `AgentRunResponse`, `AgentBackendError`, `protocol AgentBackend` (→ `IAgentBackend`), `CLIInstallationStatus`, `SubprocessLimits`. **Do not port** `CLIEnvironment`, `ManagedPipeHandle`, `SubprocessRunner` (process I/O → plan 018).
- `macos/Sources/CueCore/Agents/Claude/ClaudeCLILaunchSpec.swift` (173) — `ClaudeCLILaunchSpec` and `buildLaunchSpec(…)`; excerpt of the security-critical branch:
  ```swift
  if !allowTools {
      args += ["--tools", "", "--strict-mcp-config", "--permission-mode", "plan",
               "--disable-slash-commands", "--setting-sources", ""]
      if !systemPrompt.isEmpty { args += ["--system-prompt", systemPrompt] }
  } else { … "--permission-mode", "dontAsk", "--allowedTools", …, "--disallowedTools", …
      if !systemPrompt.isEmpty { args += ["--append-system-prompt", systemPrompt] } }
  if !persistent, let prompt { args.append("--"); args.append(prompt) }
  ```
- `macos/Sources/CueCore/Agents/Claude/ClaudeStreamParser.swift` (233) — `ClaudeStreamParser`, `ClaudeStreamLineBuffer`, `BoundedStderrTailBuffer`.
- `macos/Sources/CueCore/Agents/Claude/ClaudeToolCallTracker.swift` (137).
- `macos/Sources/CueCore/Agents/CodexCLIBackend.swift` — port the static JSONL parser (`codex exec --json` events → final message, thread ID, tool activity; around line 119) and an argument builder extracted from `run` lines 21–50 as `CodexCLIBackend.BuildArguments(request)` returning args **and** the combined prompt separately.

Windows adapter (new; decisions from `windows/spikes/CliSpike/FINDINGS.md`, summarized in "Spike 004 decisions" above):
- `Cue.Core/Agents/WindowsPromptDelivery.cs`: `static LaunchPlan Apply(ClaudeCLILaunchSpec spec, string tempDir)` returning `{ IReadOnlyList<string> Arguments, IReadOnlyDictionary<string,string> Env, string? StdinPayload, IReadOnlyList<string> TempFiles }`:
  - `--system-prompt X` → `--system-prompt-file <tempDir>\sys-<guid>.txt`; `--append-system-prompt X` → `--append-system-prompt-file <tempDir>\sys-<guid>.txt`. Write with `new UTF8Encoding(false)` (no BOM). The flag stays at the same position in the argument list.
  - `--settings <json>` → **unchanged** (stays on argv; FINDINGS "Go/no-go").
  - Trailing `-- <prompt>` (one-shot) → removed; insert `--input-format stream-json` directly after `-p` (the position upstream uses for persistent sessions) and set `StdinPayload` to `UserTurnLine(prompt)`. If the spec already contains `--input-format` (persistent), do not insert it again and leave `StdinPayload = null`; the persistent session (plan 018) writes turns itself.
  - Tool modes: in the comma-joined value of `--tools` and `--allowedTools`, insert `PowerShell` immediately after `Bash` when `Bash` is present. Never touch the tool-less `--tools ""` entry or `--disallowedTools`.
  - Every other argument, including the empty `""` entry after `--tools`, is copied unchanged and in order.
  - `Env` = `spec.EnvironmentOverrides` unchanged (`MAX_THINKING_TOKENS`, `ENABLE_CLAUDEAI_MCP_SERVERS`). The parent-environment scrub happens at launch time in plan 018, not here.
  - `TempFiles` lists every file written. The adapter only writes them; plan 018 deletes them (after the `system/init` event for persistent sessions, on exit for one-shots).
- `public static string UserTurnLine(string content)`: serializes `{"type":"user","message":{"role":"user","content":content}}` with `System.Text.Json` (`JavaScriptEncoder.UnsafeRelaxedJsonEscaping`, as proven in `windows/spikes/CliSpike/StreamJson.cs` `WriteUserTurn`) plus a single `\n`. Newlines inside `content` must be escaped so the payload is exactly one line. Plan 018's `ClaudePersistentSession` reuses this for every turn, so there is one serializer.
- Codex: `WindowsPromptDelivery.ApplyCodex(IReadOnlyList<string> args, string combinedPrompt)` replaces the trailing positional `combinedPrompt` with `-` and sets `StdinPayload = combinedPrompt` (no trailing newline required; UTF-8 without BOM is the launcher's job). Leave `--search` exactly as `BuildArguments` emitted it; see the open item in Step 4.
- No fallback to argv for any prompt-sized value. If a flag the adapter depends on turns out to be missing at runtime, that is a System Readiness failure in plan 018, not a reason to put text on argv.

Tests to port: `macos/Tests/CueCoreTests/LaunchSpecAndBackendsTests.swift` lines 8, 31, 47, 60 → `LaunchSpecAndBackendsTests.cs`. (192 `ManagedProcessRegistry` is plan 018; 232/266/315 were plan 008.) The Swift test at 60 asserts the exact argv from `buildLaunchSpec` — it must pass unchanged against the faithful port.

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

**In scope**: `windows/src/Cue.Core/Agents/{AgentBackend,CodexCLIBackend,WindowsPromptDelivery}.cs`, `windows/src/Cue.Core/Agents/Claude/{ClaudeCLILaunchSpec,ClaudeStreamParser,ClaudeToolCallTracker}.cs`, `windows/tests/Cue.Core.Tests/{LaunchSpecAndBackendsTests,WindowsPromptDeliveryTests}.cs`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: spawning processes, PATH resolution, persistent session (plan 018); upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/010-port-agent-launch-and-parsers origin/windows-port-plan`.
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
Implement `Apply`, `ApplyCodex` and `UserTurnLine` exactly as described in "Current state → Windows adapter". Port `CodexCLIBackend.BuildArguments` verbatim, including the `--search` branch: the Swift file is the spec. `--search` is **not listed** in `codex exec --help` for codex-cli 0.156.0 (FINDINGS "Flag inventory"), so do not invent a replacement flag. Add a line to `windows/UPSTREAM_SYNC.md` under `CodexCLIBackend.swift`: `OPEN: --search not in codex exec 0.156.0 help; web-search path unverified on Windows (spike 004)`.
**Verify**: new `WindowsPromptDeliveryTests` pass (see Test plan).

### Step 5: Ledger — mark files (`AgentBackend.swift` as `PARTIAL: models only`).

## Test plan

New `WindowsPromptDeliveryTests.cs`:
- No-tools spec with a 50,000-char system prompt → no argument longer than 1,024 chars; file exists with exact content and no BOM (first bytes are not `EF BB BF`); arguments contain `--system-prompt-file` and not `--system-prompt`.
- Tool-mode spec with a system prompt → arguments contain `--append-system-prompt-file` and not `--append-system-prompt`.
- One-shot spec → no `--` in arguments; `--input-format stream-json` appears exactly once, directly after `-p`; `StdinPayload` is a single line ending in `\n`, parses as JSON with `type == "user"`, `message.role == "user"` and the exact prompt as `message.content` (including `"Priya Nair — café"`, a quote `"` and a newline).
- Persistent spec → `--input-format` appears exactly once and `StdinPayload` is null.
- `--settings {"alwaysThinkingEnabled":false}` is still on argv, unchanged, immediately after `--settings`.
- Tool-less spec → `--tools` is followed by an empty-string element (`""`), not omitted and not `PowerShell`.
- Tool-mode specs (both MCP-preserving and `includeMCPServers: false`) → every `--tools`/`--allowedTools` value that contained `Bash` now contains `Bash,PowerShell`; `--disallowedTools` is unchanged.
- All security flags (`--tools`, `""`, `--strict-mcp-config`, `--permission-mode`, `plan`/`dontAsk`, `--allowedTools`, `--disallowedTools`, `--disable-slash-commands`, `--setting-sources`) are preserved in the same order.
- `Env` equals `spec.EnvironmentOverrides`.
- Every path in `TempFiles` is under `tempDir`.
- `ApplyCodex` → last argument is `-`, no argument contains the prompt text, `StdinPayload` equals the combined prompt (including the `<SYSTEM_INSTRUCTIONS>` wrapper when a system prompt is set).
- Codex parser: an `item.completed` event with `item.type == "error"` does not change `finalText` and does not throw.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] 4 ported + ≥12 new tests pass (one per Test plan bullet)
- [ ] `windows/UPSTREAM_SYNC.md` records the open `--search` item for `CodexCLIBackend.swift`
- [ ] `Select-String windows/src/Cue.Core -Pattern "Process.Start|ProcessStartInfo" -Recurse` → no matches (no process spawning in Core)

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- `windows/spikes/CliSpike/FINDINGS.md` does not exist or its "Go/no-go" no longer says GO with `--system-prompt-file`/`--append-system-prompt-file`/stdin delivery — stop; prompt delivery needs a new decision. (As of 2026-12-06 it says GO; this condition is not triggered.)
- The ported argv test at Swift line 60 fails and the fix would require changing expected arguments — report; never change expectations.
- Implementing the web-search path appears to need a replacement for `codex exec --search` — stop and report; the owner decides (FINDINGS "Go/no-go", open items).
- Any rule in the adapter would put prompt-sized text back on argv — stop; that reintroduces the error-206 failure.

## Maintenance notes

- Any new flag upstream adds to `buildLaunchSpec` that carries free text must get a file/stdin rule in `WindowsPromptDelivery`, with a test. Reviewers: grep the adapter for every flag that takes a prompt-sized value.
- The file flags are hidden (absent from `claude --help`); a CLI update could drop them silently. Plan 018's readiness probe (missing-file error text) is the guard, not a version check.
- If upstream adds a new built-in shell tool list or narrows `Bash`, revisit the `PowerShell` insertion rule.
- Consider upstreaming the file/stdin approach to `maccman/cue` — it removes a macOS `ARG_MAX` risk too.
