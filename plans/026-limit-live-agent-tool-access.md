# Plan 026: Limit what the pre-call brief and research agents may do

> **DONE** (2026-12-07). The owner picked option 1. See "Result" at the end.

## Status

- **Priority**: P1 (release blocker recommended)
- **Effort**: M
- **Risk**: MED (research quality changes)
- **Depends on**: owner decision (option 1, made 2026-12-07)
- **Category**: security
- **Planned at**: plan 025, 2026-12-07

## Why this matters

Finding S1 in `windows/QA/SECURITY_REVIEW.md`. The pre-call brief and research agents read untrusted text (what the
other party says, and the title and notes of calendar invites anyone can send) while shell, file reads and local MCP
tools run without any prompt. "Read-only" is an instruction to the model, not a restriction. A successful prompt
injection runs commands as the user.

## Current state

- `windows/src/Cue.Core/Agents/Claude/ClaudeCLILaunchSpec.cs`: with MCP on, `--permission-mode dontAsk` allows
  `Bash,Read,Grep,Glob,ListMcpResourcesTool,ReadMcpResourceTool,mcp__*` (+`Skill`, `WebSearch`, `WebFetch`);
  `WindowsPromptDelivery` adds `PowerShell`. Only `Edit,Write,NotebookEdit` and orchestration tools are disallowed.
- Callers: `CallOrchestrator.Briefing.cs` and `CallOrchestrator.Research.cs` (`allowTools: true`, `includeMCPServers: true`).
- Working directory defaults to the user profile.

## Decision (owner)

1. **Recommended**: default to no shell and no `mcp__*`; `Read,Grep,Glob` limited to owner-chosen folders, plus
   web search if enabled. Shell and named MCP servers become explicit opt-in settings with a warning.
2. Keep tools, but disable `WebFetch`/`WebSearch` whenever shell or file access is on (narrows exfiltration, not execution).
3. Accept as is (upstream parity) and say so in Settings.

## Steps (option 1)

1. Add a Windows-only adapter step (beside `WindowsPromptDelivery`, keeping the ported launch spec byte-for-byte) that
   removes `Bash`, `PowerShell`, `mcp__*` and adds them to `--disallowedTools` unless the opt-in settings are on.
2. Restrict file reads to the chosen folders. Verify the flag combination against the installed CLI before relying on it.
3. Codex: confirm what `--sandbox read-only` allows on Windows, including network.
4. Settings UI, readiness row, tests of the exact argv.

**Verify**: a Device test asks the agent, in a scratch folder, to run a harmless command and to read a file outside
the chosen folders; both are refused.

## STOP conditions

- The CLI cannot enforce the folder limit: report, do not substitute a prompt instruction.

## Done criteria

- [x] Argv tests for default and opt-in; refusal Device test passes; `SECURITY_REVIEW.md` S1 updated.

## Result

- `windows/src/Cue.Core/Agents/WindowsToolPolicy.cs`; settings in `windows-settings.json` (`agentFolders`,
  `agentAllowShell`, `agentMcpServers`); Settings > General > Assistant; readiness row "Agent tool access".
- Claude enforces the folder limit (`--restricted`). Codex cannot (`--sandbox read-only` reads the whole disk), so
  instead of a folder limit it gets no file access unless the shell opt-in is on.
- `codex exec` rejects `--search` (open since plans 010 and 018): now sent as `-c web_search=live`.
- Sync Recap is unchanged (user-started; finding S3, plan 027).
- Not verified: a real call with the restricted agents, and how much research quality drops.
