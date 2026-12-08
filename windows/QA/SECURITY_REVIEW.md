# Security review (plan 025, 2026-12-07)

Machine: Windows 11 Pro build 26100, Claude Code 2.1.339, codex-cli 0.174.0. Reviewed on `windows-port-plan` after
plan 024. Verdicts: PASS, FAIL, FIXED, UNVERIFIED.

**The release should not ship before S1 is decided.** It is a configuration the owner already has on the open list;
this review rates it high.

## Summary

| # | Item | Verdict |
|---|---|---|
| S1 | Tool access of the pre-call brief and research agents | **FAIL (high)**: [plan 026](../../plans/026-limit-live-agent-tool-access.md) |
| S2 | Calendar text treated as data | FIXED (prompt rule; no injection tested): [plan 027](../../plans/027-untrusted-data-rules-and-windows-prompt-wording.md) |
| S3 | Sync Recap (write-capable agent) | FIXED (prompt rule and confirmation; no injection tested): plan 027 |
| S4 | Memory vault path guards | PASS |
| S5 | Link opening | PASS |
| S6 | Prompt and transcript text off argv | PASS |
| S7 | Live-call agents cannot use file-edit tools | PASS (edit tools only; see S1) |
| S8 | LLM traces owner-only | PASS |
| S9 | System prompt temp files | FIXED |
| S10 | Google tokens and feed address | PASS against fakes; live sign-in UNVERIFIED |
| S11 | Log redaction | PASS with known limits |
| S12 | Updater | PASS (fails closed); signed path UNVERIFIED |
| S13 | Release workflow | PASS with hardening suggestions; never run on GitHub |
| S14 | Secrets in git history | PASS |
| S15 | Child processes after crash | PASS |

## S1. Research and brief agents (FAIL, high)

Evidence (`ClaudeCLILaunchSpec.cs`, `WindowsPromptDelivery.cs`, `CallOrchestrator.Briefing.cs`, `.Research.cs`):

- `--permission-mode dontAsk` with `Bash`, `PowerShell`, `Read`, `Grep`, `Glob`, `mcp__*`, `Skill` allowed, plus
  `WebSearch`/`WebFetch` when enabled. No prompt is ever shown. Working directory: the user profile by default.
- `Edit`, `Write`, `NotebookEdit` are disallowed, but shell and MCP tools can write, delete and send. "STRICT
  READ-ONLY MODE" is a sentence in the prompt.
- Inputs include untrusted text: the other party's speech, and calendar invite titles and notes (S2).
- Cloud MCP servers are off for these two agents. Codex uses `exec --sandbox read-only`.

Not demonstrated: no injection was attempted and no tools-on agent was run. The finding is by configuration.

Path: a participant, or anyone who sends an invite, writes text that steers the model into running a command or
reading a private file and sending it out through `WebFetch` or an MCP tool.

Recommendation (plan 026, option 1): no shell and no `mcp__*` by default; file reads limited to folders the owner
picks; shell and named MCP servers as explicit opt-ins. Removing only the shell leaves `Read` + `WebFetch` as an
exfiltration path, so the folder limit matters. **Nothing was changed.**

## S2. Calendar text (FIXED by plan 027)

Update: both guardrails now carry `PromptTemplates.UntrustedDataRule`. This is an instruction to the model, not an
enforcement. Still open: `FormattedPromptBlock` does not escape a `</CALENDAR_EVENT>` inside invite text, so an invite
can close the block early. The finding as reviewed follows.

`SafetyGuardrail(readOnly: true)` rule 1 covers `<LIVE_TRANSCRIPT>` only. `CalendarModels.FormattedPromptBlock` puts
the event title, location, link and up to 600 characters of notes inside `<CALENDAR_EVENT>` with no data-only rule,
and that block goes to the tools-on brief. Memory (`<CUE_MEMORY>`) does carry such a rule.

## S3. Sync Recap (FIXED by plan 027)

Update: the write guardrail carries the same rule, and the HUD asks for confirmation before the first sync of each call
report. The agent's tool access is unchanged. The finding as reviewed follows.

`CallOrchestrator.PostCall.cs`: user-clicked, `readOnly: false`, local and cloud MCP, user skills. The agent is told to
read the saved report, which quotes the call. Its guardrail has no rule that the report is data.
Post-call summary and memory consolidation run with tools off.

## S4. Memory vault (PASS)

- Plan 013 cases (`MemoryPathGuardTests`, junctions included) pass.
- New `MemoryHostileNamesTests`: 12 hostile names (traversal, drive, UNC, ADS, device name, shell text, bidi
  override, NUL byte, fullwidth) under four kinds, from reply JSON through `ApplyPatch`. Only
  `people|orgs|topics/<slug>.md` files appear; nothing outside the vault.
- The plan asked for harness utterances. The harness stub does not turn utterances into entity names, so the test
  attacks the model-output path directly, which is where names come from.

## S5. Links (PASS)

`LinkLauncher`: only http, https, mailto open; local files are revealed, never executed; UNC, device paths, alternate
streams, quotes and mail attachments are refused; executable downloads are copied. `LinkLauncherTests` pass.
Limit: a mapped network drive letter counts as local, so revealing it contacts that server.

## S6, S7. Command lines (PASS)

Real run (`Cue.Harness --real-cli`, tools off, haiku), inspecting only the harness's own descendants: 4 `claude.exe`
processes, longest command line 445 characters, no transcript line on any of them. Flags:
`--tools "" --strict-mcp-config --permission-mode plan --setting-sources "" --system-prompt-file <temp>`.
Tools-on flags are covered by `WindowsPromptDeliveryTests` and the ported launch-spec tests, not by a live process.

## S8. Traces (PASS)

New `LlmTraceAclTests`: both trace files written with the app's hook have a protected DACL with one entry, the current
user. Session logs (not traces) inherit the `%LOCALAPPDATA%` ACL. The harness does not install the hook.

## S9. Prompt files (FIXED)

`%TEMP%\Cue\prompts\sys-*.txt` can quote the user's profile and memory. Files of a killed process were never removed.
Now the first launch of each process deletes ones older than a minute
(`PromptFilesLeftByAKilledProcessAreRemovedOnFirstUse`). They stay until Cue next launches a CLI.

## S10, S11. Accounts and logs

- OAuth: loopback on `127.0.0.1` only, random `state` checked, PKCE, single use. Tokens and the ICS address are
  DPAPI-encrypted; records with secrets override `ToString`; sign-out revokes and deletes (fake server).
- DPAPI protects from other Windows users, not from other programs of the same user.
- `LogRedactor` runs on logs and traces. It is pattern-based: a private feed address without `.ics` or `/private-`
  would not match (the code never logs it). Names and meeting titles are logged.

## S12. Updater (PASS, fails closed)

- `SignerPin.Current` is null, so no update installs from inside the app.
- HTTPS to an allow-listed host, every redirect revalidated, `SHA256SUMS.txt` mandatory, size caps, safe asset name.
- Every program file needs a valid signature (pinned publisher or a listed dependency publisher); `Cue.App.dll` must
  carry the release's version.
- Accepted limit: non-program files (for example `Cue.App.runtimeconfig.json`, `deps.json`) are protected by the
  checksum only, so someone who can publish a release could alter runtime behavior without the signing key.
- Rollback is manual.

## S13. Release workflow

Inputs reach scripts through environment variables and the version is validated. Unsigned builds are never published
as releases (draft only). Suggestions, not applied: pin actions by commit SHA; split `id-token: write` and
`contents: write` into the job that needs them. The OAuth client secret ships inside the app by design (installed-app
client with PKCE).

## S14. History

`git log --all -p` searched for `GOCSPX-`, `ya29.`, private key headers, Anthropic, Google and GitHub key shapes.
Only matches: the search patterns quoted in two plan files. The checked-in `appsettings.oauth.json` is empty.

## S15. Crash cleanup (PASS)

Real CLI, `taskkill /F` on the harness while a research worker ran: 0 of 4 observed descendants survived. The app uses
the same one-job-per-CLI launcher. Quit from the tray with the real app is an operator check.
