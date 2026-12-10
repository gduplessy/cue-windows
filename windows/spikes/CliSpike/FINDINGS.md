# Plan 004 spike findings: Claude / Codex CLI on Windows

Date: 2026-12-06. Machine: Windows 11 Pro 10.0.26100, .NET SDK 10.0.404.
Spike: `windows/spikes/CliSpike` (console, not in `Cue.sln`; CsWin32 0.3.371 pinned in the `.csproj` because plan 001 has not run).

**Auth note.** During the first runs the standalone `claude` CLI's login had expired: every model call returned
`result.is_error=true`, "Failed to authenticate: OAuth session expired and could not be refreshed". The login was
refreshed mid-spike, and all claude rows below were then rerun against the live model. The pre-login runs are kept as
evidence where they add something: the protocol and cleanup work without auth, and a live session picks up a refreshed
login (see Persistent session). Cue should detect this `result` text and surface "run `claude` and /login" in System Readiness.

## How to run

```
dotnet build windows/spikes/CliSpike
dotnet run --project windows/spikes/CliSpike -- resolve
windows/spikes/CliSpike/bin/Debug/net10.0-windows/CliSpike.exe prompt all          # A, B, C1, C2, D
windows/spikes/CliSpike/bin/Debug/net10.0-windows/CliSpike.exe persistent 300
pwsh windows/spikes/CliSpike/run-cleanup.ps1 -Variant v2 -Kind fake|claude          # also v1, v1-delayed
windows/spikes/CliSpike/bin/Debug/net10.0-windows/CliSpike.exe gitbash normal|nogit|badpath
windows/spikes/CliSpike/bin/Debug/net10.0-windows/CliSpike.exe quote-test
```

Set `CLISPIKE_CODEX_MODEL=<slug>` to pass `-m` to codex (the user's configured default model was not usable, see D).

## CLI resolution (step 1)

| CLI | Resolved | How |
|---|---|---|
| claude | `C:\Users\<user>\.local\bin\claude.exe` | native installer exe at `%USERPROFILE%\.local\bin` (2nd rule); no shim involved |
| codex | `C:\Program Files\nodejs\node.exe` + `%APPDATA%\npm\node_modules\@openai\codex\bin\codex.js` | `where.exe codex` → extensionless npm shim; unwrapped by parsing the sibling `codex.cmd` (`%dp0%\node_modules\…\*.js`), node from `%dp0%\node.exe` else `where.exe node` |

- `cmd.exe` is never used to launch a CLI. The resolver handles `.cmd`, `.ps1`, `.bat`, and extensionless shims. For `claude` it falls back to the known entry `node_modules\@anthropic-ai\claude-code\cli.js`.
- `codex.js` itself spawns `node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe`. Launching that exe directly would save one node process. This was not adopted: `codex.js` owns platform-package lookup, and the vendor path is an internal layout.
- With a native `claude.exe` the argv ceiling is CreateProcessW's 32,767 chars, not the 8,191 of a `.cmd` shim. It is still far below Cue's prompt sizes.

## Flag inventory

Versions: **Claude Code 2.1.299**, **codex-cli 0.156.0**.

| Flag (claude) | Present | Evidence |
|---|---|---|
| `--system-prompt-file` | **yes (hidden)** | Not in `--help` body; named in the `--bare` help text. `--system-prompt-file C:/nope/missing.txt` → `Error: System prompt file not found: C:\nope\missing.txt` (compare `--bogus-flag` → `error: unknown option`). An existing file passes parsing and reaches the auth step. |
| `--append-system-prompt-file` | **yes (hidden)** | Same evidence: `Error: Append system prompt file not found: …` |
| `--input-format stream-json` | yes | `--help`; used successfully in every run |
| `--settings <file-or-json>` | yes | `--help` (`Path to a settings JSON file or a JSON string`) |
| `--tools` | yes | `--help` (`Use "" to disable all tools`); `--tools ""` passed as a real empty argv entry → init `tools: []` |
| `--strict-mcp-config` | yes | `--help` |
| `--disable-slash-commands` | yes | `--help` |
| `--setting-sources` | yes | `--help`; `--setting-sources ""` accepted |
| `--no-session-persistence` | yes | `--help` |

| Codex | Result |
|---|---|
| Prompt from stdin | **yes**. `codex exec --help`: "If not provided as an argument (or if `-` is used), instructions are read from stdin. If stdin is piped and a prompt is also provided, stdin is appended as a `<stdin>` block". Proven in D. |
| `--json`, `--skip-git-repo-check`, `--sandbox read-only\|workspace-write`, `-m` | yes |
| `--search` (used by upstream `CodexCLIBackend`) | **not listed** in `codex exec --help` for 0.156.0. Plan 010/011 must check this before porting the web-search path. |

Also relevant: new `--bare`, `--safe-mode`, and `--restricted` modes. `--bare` would strip hooks, plugins, CLAUDE.md, and memory, but it drops OAuth (API key only), so it is not usable for Cue's subscription auth.

## Prompt size

40,038-character prompt (filler plus a final instruction to reply with `Priya Nair — café`). All stdio is UTF-8 without BOM.

| Case | Delivery | Result |
|---|---|---|
| A | claude one-shot, prompt on argv (`-- <prompt>`) via `ProcessStartInfo.ArgumentList` | **FAIL (expected)**: `Win32Exception` NativeErrorCode **206**, "The filename or extension is too long", thrown by `Process.Start` before any process exists |
| B | claude (haiku), prompt as one `{"type":"user",…}` line on stdin with `--input-format stream-json`, then stdin closed | **PASS**: 11.9 s, reply `Priya Nair — café` (non-ASCII round-trip **yes**) |
| C1 | claude (haiku), 40k **system** prompt via `--system-prompt-file <tmp>` (tool-less mode, replaces `--system-prompt`), user turn `Hello.` on stdin | **PASS**: 7.0 s, reply `Priya Nair — café` (round-trip **yes**) |
| C2 | claude (haiku), 40k via `--append-system-prompt-file <tmp>`, user turn on stdin | **PASS**: 6.2 s, reply `Priya Nair — café` (round-trip **yes**) |
| D | `codex exec --json --skip-git-repo-check --sandbox read-only -m gpt-6-luna -`, prompt on stdin | **PASS**: 23.5 s, `agent_message` = `Priya Nair — café` (non-ASCII round-trip **yes**) |

Notes:
- D first failed with the user's configured default model: `400 model_not_found: The 'gpt-6.1-sol' model is not supported when using Codex with a ChatGPT account`. That is a user-config issue unrelated to delivery; `-m gpt-6-luna` fixed it. Cue's Codex model setting must be able to override a broken `config.toml` default and surface this error text.
- Codex writes `item.completed` items of `type:"error"` for warnings (unknown config keys, skills budget) and MCP transport errors to stderr. These are non-fatal; only `turn.failed` / top-level `error` mean failure.

## Persistent session

Upstream persistent args, tool-less mode (`--tools ""` as a real empty argv entry), `--model haiku`, thinking off,
launched with **V2**. Turns use the upstream line format `{"type":"user","message":{"role":"user","content":…}}\n`,
sent 10 s apart; a 300 s idle precedes turn 4. TTFT is the time from writing the line to the first `assistant` event
(upstream does not pass `--include-partial-messages`, so this is first-message rather than first-token).

| Turn | Gap before | TTFT | Total to `result` | Reply |
|---|---|---|---|---|
| launch → `system/init` | | 3,761 ms | | (init arrives before the first user line is read) |
| 1 | 0 s | 5,567 ms | 5,668 ms | `Blue.` |
| 2 | 10 s | 1,309 ms | 1,333 ms | `Mars.` |
| 3 | 10 s | 1,481 ms | 1,502 ms | `The Pacific.` |
| 4 | **300 s idle** | 1,941 ms | 1,957 ms | `Priya Nair — café` |

- Four `result` events; the process stayed alive through the idle. Closing stdin ended it cleanly (exit code 0 within 10 s). `duration_api_ms` in `result` is cumulative per session, not per turn.
- Turn 1 includes cold start (model config, first request). Later turns run at about 1.3–2 s on haiku.
- An earlier run started while the CLI login had expired: turns 1–3 returned the auth-error `result` in under 1 s each, and turn 4 (after the user re-logged in during the idle) succeeded. **A live persistent session picks up a refreshed login without a restart**, and auth failures are per-turn `result` events, not process exits.
- The plain `FileStream` over anonymous pipes (blocking reads on a background thread) was enough; no overlapped I/O was needed.

## Cleanup

Kill method as the plan specifies: `taskkill /F /PID <spike>` (harness `run-cleanup.ps1`), then wait 3 s. A survivor is any PID from the
recorded descendant tree that is still alive with the same image name. Also checked: `Win32_Process` children of the child PID, and `ping` counts.

| Variant | (a) fake tree `cmd /c "ping -t 127.0.0.1"` | (b) real `claude` + user's MCP servers |
|---|---|---|
| V1: `Process.Start` then `AssignProcessToJobObject` | 0 survivors / 3 procs | 0 survivors / 9 procs |
| V1-delayed (1.5 s forced gap before assign, to show the race) | **2 survivors** (`PING.EXE`, `conhost.exe`); `cmd.exe` killed | not run |
| V2: `CreateProcessW(CREATE_SUSPENDED\|CREATE_UNICODE_ENVIRONMENT\|CREATE_NO_WINDOW\|EXTENDED_STARTUPINFO_PRESENT)` → assign → `ResumeThread` | **0 survivors / 3 procs** | **0 survivors / 9 procs** |

Real claude tree (7 MCP servers configured; init reported 3 `needs-auth`, the rest pending or connected):
`claude.exe` → `conhost.exe`, `cmd.exe` (→ `node.exe`, `conhost.exe`), `mcp-server-windows-x64.exe` (→ `conhost.exe`), `node.exe` (→ `conhost.exe`).
Claude itself launches MCP servers through `cmd.exe` (npm `.cmd` shims), so grandchildren come 2 levels deep.

- V1 leaked nothing in practice: `claude.exe` takes tens of ms before its first spawn. The race is still real, though. V1-delayed shows that anything spawned before assignment escapes the job, and a stalled thread or loaded machine can open that window. **V2 has no window.**
- V2 implementation details proven in `ProcessHost.StartV2`:
  - `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` restricts inheritance to the 3 child pipe ends. Without it, concurrent launches inherit each other's pipe handles and stdout never reaches EOF.
  - Parent pipe ends are marked non-inheritable.
  - The env block is sorted UTF-16 with a double-NUL terminator.
  - The command line uses `CommandLineToArgvW`-compatible quoting. `quote-test` round-trips `""`, embedded quotes, trailing backslashes, JSON and non-ASCII.
- One job per launched CLI. The Cue process itself is never placed in a kill-on-close job.
- An orderly shutdown path also works. Closing stdin ends a stream-json session (see Persistent session); `Job.Dispose()` (close handle) then kills whatever remains.

## Git Bash

Git for Windows is installed here (`C:\Program Files\Git`), and `CLAUDE_CODE_GIT_BASH_PATH` is unset in the user environment.
Probe: `--tools Bash`, `--permission-mode dontAsk`, ask the model to run a command (`gitbash <mode>`).

| Mode | Env | Bash tool result |
|---|---|---|
| normal | inherited | `cue-bash-ok` |
| nogit | every `\Git\` PATH entry removed, `CLAUDE_CODE_GIT_BASH_PATH` removed | `cue-bash-ok`; shell = `/usr/bin/bash`, `BASH_VERSION=5.2.37(1)-release`, `OSTYPE=msys` (Git's MSYS bash) |
| badpath | `CLAUDE_CODE_GIT_BASH_PATH=C:\does-not-exist\bash.exe` | same as nogit: works, the bad override is **silently ignored** |

- Claude Code 2.1.299 finds Git Bash without PATH. It probes the standard install location, so a PATH strip is not a true uninstall. **Behavior with Git genuinely absent is still unverified** and needs a clean VM.
- `CLAUDE_CODE_GIT_BASH_PATH` is only needed for non-standard Git installs. An invalid value does not break startup.
- 2.1.299 has a built-in **`PowerShell` tool** (`--tools "Bash,PowerShell"` → init `tools:["Bash","PowerShell"]`). Command execution has a Windows-native path that does not depend on Git.
- Note for porting tool modes: a `Bash(echo:*)`-style allow rule denies commands with `$VAR` expansion in `dontAsk` mode. Upstream's broad `Bash` allow is what tool modes need.
- Recommendation for Cue:
  - Tool-less roles (coach, pure reasoning: `--tools ""`) need no shell at all.
  - Tool modes should add `PowerShell` next to `Bash` in `--tools`/`--allowedTools`.
  - System Readiness (plan 021) should report Git for Windows as *recommended*, not required. Set `CLAUDE_CODE_GIT_BASH_PATH` only when the user points to a non-standard `bash.exe`.

## Environment hygiene (new finding)

When Cue is started from a process tree that contains a Claude Code session (desktop app, terminal), the child CLI inherits `CLAUDECODE`, `CLAUDE_CODE_*`, `CLAUDE_AGENT_SDK_*`, and `ANTHROPIC_BASE_URL`. These point it at the host's auth proxy and session plumbing. Upstream (`AgentBackend.swift`) does not scrub them. The port should remove these variables for every claude launch (`Commands.ScrubbedEnv`). The scrub did not change the expired-login error seen early in the spike, because that login had genuinely expired. It is still correct, since Cue started from a terminal would otherwise run inside another session's context. All passing claude runs above used the scrubbed environment.

## Go/no-go

**GO**, with prompt delivery moved off argv everywhere.

- **Launch method: V2.** `CreateProcessW` suspended → `AssignProcessToJobObject` (KILL_ON_JOB_CLOSE, one job per CLI) → `ResumeThread`, stdio over anonymous pipes with `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`. 0 survivors in both cases with no race. Plan 018 ports `ProcessHost.StartV2` and `JobObject`.
- **Prompt delivery per role:**
  - **Persistent coach:**
    - Upstream args, with `--tools ""` as a real empty argv entry.
    - System prompt via `--system-prompt-file <tmp>` (tool-less) or `--append-system-prompt-file <tmp>` (tool modes), written UTF-8 without BOM. Delete the temp file after the `system/init` event or on exit.
    - Turns as JSON lines on stdin.
  - **One-shot workers:**
    - Switch to `--input-format stream-json`: write one user line, then close stdin. Never use `-- <prompt>`.
    - System prompt via the same `-file` flags.
    - `--settings {"alwaysThinkingEnabled":false}` stays on argv (tiny).
  - **Codex:** `codex exec --json --skip-git-repo-check --sandbox … [-m model] -`, prompt on stdin. Proven at 40k with non-ASCII.
  - Never put user or transcript text on argv: argv fails at 32,767 chars (Win32 error 206).
- **Minimum CLI versions** (verified here; older versions unverified):
  - **Claude Code ≥ 2.1.299**, the lowest version shown to have the hidden `--system-prompt-file`/`--append-system-prompt-file`, stream-json input, `--tools ""`, and the `PowerShell` tool. Readiness should probe for the flags (the missing-file probe above costs no tokens) rather than trust a version string.
  - **codex-cli ≥ 0.156.0** (`exec -` stdin).
- **Open items:**
  - Confirm `codex exec --search` replacement.
  - Test Bash without Git on a clean VM.
- STOP condition "neither `--system-prompt-file` nor stdin can carry the system prompt" is **not** triggered: both work end to end at 40k characters.
