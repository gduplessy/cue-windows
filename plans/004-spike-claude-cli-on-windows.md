# Plan 004: Spike: run the Claude CLI on Windows the way Cue needs to

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueCore/Agents/Claude/ClaudePersistentSession.swift macos/Sources/CueCore/Agents/Claude/ClaudeCLILaunchSpec.swift macos/Sources/CueCore/Agents/CodexCLIBackend.swift macos/Sources/CueCore/Agents/AgentBackend.swift macos/Sources/CueCore/Agents/ManagedProcessRegistry.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: MED
- **Depends on**: plans/001-scaffold-windows-solution.md
- **Category**: direction
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

All of Cue's intelligence runs through the user's `claude` (or `codex`) CLI as child processes. Three things
that work on macOS are unproven or known-broken on Windows: (1) a long-lived `stream-json` session over stdin;
(2) passing large prompts — upstream puts system prompts and one-shot prompts on the command line, and Windows
caps a command line at 32,767 characters (8,191 through an npm `.cmd` shim); (3) guaranteed cleanup of the
whole process tree (the CLI spawns MCP-server grandchildren). This spike proves the replacements.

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

- Persistent session (`macos/Sources/CueCore/Agents/Claude/ClaudePersistentSession.swift:160-200, 458-476`): launches `claude` with args from `buildLaunchSpec(persistent: true, …)`, pipes stdin/stdout/stderr, and writes one JSON line per turn:
  ```swift
  let payload: [String: Any] = ["type": "user", "message": ["role": "user", "content": userMessage]]
  var jsonData = try JSONSerialization.data(withJSONObject: payload)
  jsonData.append(0x0A)
  try stdinHandle.write(contentsOf: jsonData)
  ```
- Launch args (`macos/Sources/CueCore/Agents/Claude/ClaudeCLILaunchSpec.swift:54-171`): persistent = `-p --input-format stream-json --output-format stream-json --verbose --no-session-persistence`; tool-less mode adds `--tools "" --strict-mcp-config --permission-mode plan --disable-slash-commands --setting-sources ""` and `--system-prompt <text>`; tool modes add `--append-system-prompt <text>`; one-shot appends `-- <prompt>`; thinking-off adds `--settings {"alwaysThinkingEnabled":false}` and env `MAX_THINKING_TOKENS=0`.
- Codex (`macos/Sources/CueCore/Agents/CodexCLIBackend.swift:21-50`): `codex exec --json --skip-git-repo-check --sandbox read-only|workspace-write [-m model] [--search] <combinedPrompt>` — the full prompt is also on argv.
- Cleanup (`macos/Sources/CueCore/Agents/ManagedProcessRegistry.swift:38-47`): `terminateAll()` calls `process.terminate()` (SIGTERM) on direct children only.
- PATH (`macos/Sources/CueCore/Agents/AgentBackend.swift:247-299`): adds `/opt/homebrew/bin`, `/usr/local/bin`, `~/.local/bin` and resolves by name.

## Commands you will need

| Purpose | Command | Expected |
|---|---|---|
| CLI present | `where.exe claude` | at least one path (operator installs Claude Code if missing) |
| CLI flags | `claude --help` | usage text |
| Build spike | `dotnet build windows/spikes/CliSpike` | `0 Error(s)` |

## Scope

**In scope**: `windows/spikes/CliSpike/**` (console, not in `Cue.sln`) and its `FINDINGS.md`; add `Microsoft.Windows.CsWin32` to `windows/Directory.Packages.props` if not present.
**Out of scope**: `windows/src/**`, upstream files. Do not change the user's Claude config or MCP settings.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/004-spike-claude-cli-on-windows`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: CLI resolution
Implement and log a resolver that checks, in order: explicit path argument; `%USERPROFILE%\.local\bin\claude.exe`; each `where.exe claude` result. If the hit is a `.cmd`/`.ps1` npm shim, resolve it to `node.exe` + the `cli.js` path inside `%APPDATA%\npm\node_modules\@anthropic-ai\claude-code\` and launch that directly. **Never launch through `cmd.exe`.** Same for `codex`.
**Verify**: `dotnet run --project windows/spikes/CliSpike -- resolve` → prints the resolved executable and (if shim) the script path.

### Step 2: Flag inventory
Run `claude --help` and record in `FINDINGS.md` whether these exist in the installed version: `--system-prompt-file`, `--append-system-prompt-file`, `--input-format stream-json`, `--settings <file-or-json>`, `--tools`, `--strict-mcp-config`, `--disable-slash-commands`, `--setting-sources`, `--no-session-persistence`. Run `codex exec --help` and record whether the prompt can come from stdin (`codex exec -` or no positional prompt with piped stdin). Record both CLI versions.
**Verify**: `FINDINGS.md` has a "Flag inventory" table with every flag marked `yes`/`no`.

### Step 3: Prompt-size proof
- A: one-shot with a 40,000-character prompt on argv via `ProcessStartInfo.ArgumentList` → expect failure; log the exception.
- B: same prompt via stdin using `--input-format stream-json` (one user message line, then close stdin) → expect success.
- C: a 40,000-character system prompt via `--append-system-prompt-file <tmp>` (if Step 2 found it) → expect success.
- D: `codex exec` with the prompt on stdin (if supported).
Write prompts and stdin as UTF-8 without BOM; set `StandardInputEncoding/StandardOutputEncoding = new UTF8Encoding(false)`. Include a non-ASCII string (`"Priya Nair — café"`) and confirm it round-trips in the response.
**Verify**: `FINDINGS.md` "Prompt size" table: A=FAIL (expected), B/C/D = PASS or `no flag`.

### Step 4: Persistent session
Start the persistent mode exactly as upstream (args above, `--tools ""` passed as a real empty argument via `ArgumentList`), send three turns 10 s apart using the JSON line format above, parse `stream-json` stdout lines, and record per-turn time-to-first-token and total latency. Then idle 5 minutes and send a fourth turn.
**Verify**: four `result` events logged; latencies recorded in `FINDINGS.md`.

### Step 5: Process-tree cleanup with Job Objects
Implement two variants and record which one guarantees zero survivors:
- V1: `Process.Start` then immediately `AssignProcessToJobObject` (job has `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`). Note the race: children spawned before assignment escape.
- V2: `CreateProcessW` via CsWin32 with `CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW`, `AssignProcessToJobObject`, then `ResumeThread`; stdio via anonymous pipes.
Test each with: (a) a fake tree — `cmd.exe /c "ping -t 127.0.0.1"` (use cmd here only as a disposable grandchild generator); (b) real `claude` with the user's MCP servers configured. Kill the spike with `taskkill /F /PID <spike>` and then list survivors: `Get-CimInstance Win32_Process | ? { $_.ParentProcessId -eq <childPid> }` and `Get-Process ping,node -ErrorAction SilentlyContinue`.
Do NOT put the Cue process itself into a kill-on-close job: anything it launches (a browser opened from a link chip) would die on quit.
**Verify**: `FINDINGS.md` "Cleanup" table shows V2 with 0 survivors in both cases.

### Step 6: Git Bash dependency
Record whether Claude Code's Bash tool works without Git for Windows installed, and the value/need of `CLAUDE_CODE_GIT_BASH_PATH`.

### Step 7: Go/no-go
Conclude: launch method (V1/V2), how prompts are passed for each role (persistent coach, one-shot workers, Codex), and the minimum CLI versions.

## Test plan

Spike evidence only, recorded in `FINDINGS.md`.

## Done criteria

- [ ] `dotnet build windows/spikes/CliSpike` → `0 Error(s)`
- [ ] `FINDINGS.md` contains sections: Flag inventory, Prompt size, Persistent session, Cleanup, Git Bash, Go/no-go — none empty
- [ ] `plans/README.md` status row updated

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- `claude` is not installed or not logged in — report; the operator must install/log in (never handle credentials yourself).
- Neither `--system-prompt-file` nor stdin can carry the system prompt — report; plan 010 needs a different design.

## Maintenance notes

- Plans 010 (launch-spec port) and 018 (process host) implement the chosen variant. The flag inventory pins a minimum CLI version that System Readiness (plan 021) must check.
- Upstream still passes prompts on argv; the fix is platform-neutral and worth offering upstream as a PR.
