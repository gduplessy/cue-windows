# Security review (plan 025, 2026-12-07)

Machine: Windows 11 Pro build 26100, Claude Code 2.1.339, codex-cli 0.174.0. Reviewed on `windows-port-plan` after
plan 024. Verdicts: PASS, FAIL, FIXED, UNVERIFIED.

S1, the one high-rated finding, was fixed by plan 026 after this review. S2 and S3 were addressed by plan 027 (a prompt rule and a confirmation, not enforcement).

## Summary

| # | Item | Verdict |
|---|---|---|
| S1 | Tool access of the pre-call brief and research agents | FIXED (plan 026), with the residual risks listed below |
| S2 | Calendar text treated as data | FIXED (prompt rule; no injection tested): [plan 027](../../plans/027-untrusted-data-rules-and-windows-prompt-wording.md) |
| S3 | Sync Recap (write-capable agent) | FIXED (prompt rule and confirmation; no injection tested): plan 027 |
| S4 | Memory vault path guards | PASS |
| S5 | Link opening | PASS |
| S6 | Prompt and transcript text off argv | PASS |
| S7 | Live-call agents cannot use file-edit tools | PASS |
| S8 | LLM traces owner-only | PASS |
| S9 | System prompt temp files | FIXED |
| S10 | Google tokens and feed address | PASS against fakes; live sign-in UNVERIFIED |
| S11 | Log redaction | PASS with known limits |
| S12 | Updater | PASS (fails closed); signed path UNVERIFIED |
| S13 | Release workflow | PASS with hardening suggestions; never run on GitHub |
| S14 | Secrets in git history | PASS |
| S15 | Child processes after crash | PASS |

## S1. Research and brief agents (was FAIL, high; FIXED by plan 026)

As reviewed: both agents ran with shell, file reads under the user profile, `mcp__*` and `Skill` allowed without a
prompt, while reading text other people control (call speech, calendar invites).

Now, by default (`WindowsToolPolicy.cs`, applied after the ported launch spec):

- Claude: `--restricted` (user, project and local settings are ignored, so their allow rules cannot widen it),
  `Read,Grep,Glob` plus `WebSearch` when enabled, no shell, no `WebFetch`, no skills, no MCP servers. The working
  directory is an empty folder; only folders the owner lists are added with `--add-dir`.
- Codex: it cannot limit reads to a folder, so it gets no file access: shell and exec tools off,
  `--ignore-user-config` (no MCP servers), empty working directory. This also covers Codex's tool-less coach runs.
- Opt-ins in Settings, each with a warning: folders, named MCP servers (Claude), shell commands.

Checked against claude 2.1.339 and codex-cli 0.174.0 with harmless files (the "Restricted" tests in
`RealCliSmokeTests.cs`, category Device): the shell command did not run and the file outside the listed folder was not
read. Manual probes also showed an unlisted MCP tool denied and a junction out of a listed folder refused.

Residual risks:

- A listed folder plus web search lets an injected instruction put file contents into a search query. List only what
  you would accept that for, or turn web search off.
- A listed MCP server runs every one of its tools without a prompt. Unlisted servers still start.
- The shell opt-in restores the original exposure.
- The limits are CLI flags. A CLI update could change them (Codex feature names especially): rerun the Device tests
  after updating either CLI. A Claude version without `--restricted` fails to start the agent.
- Sync Recap keeps its tools; plan 027 adds a data-only rule and a confirmation (S3).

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
