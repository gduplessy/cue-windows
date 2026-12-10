# Plan 034: Update CLI readiness probes for plan 026 flags, preserve `CLAUDE_CODE_GIT_BASH_PATH`, and harden CLI locator

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/src/Cue.Platform.Windows/Processes/WindowsCliProbe.cs windows/src/Cue.Core/Agents/CliEnvironment.cs windows/src/Cue.Platform.Windows/Processes/WindowsCliLocator.cs`
> If any in-scope file changed since this plan was written, compare the
> "Current state" excerpts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: S
- **Risk**: LOW
- **Depends on**: plans/030-fix-intermittent-tests.md
- **Category**: bug
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

Three CLI startup/readiness issues can break real users silently:
1. Plan 026 unconditionally passes `--restricted` to Claude briefing/research runs and `--ignore-user-config` to Codex runs (`WindowsToolPolicy.cs:47-58,156`), yet `WindowsCliProbe` only checks `--system-prompt-file`/`--append-system-prompt-file` and `"read from stdin"` (`SECURITY_REVIEW.md:53` notes a Claude build without `--restricted` fails to start). System Readiness can therefore show green while live calls silently fail.
2. `CliEnvironment.ClaudeScrubOverrides` scrubs every `CLAUDE_CODE_*` variable — including `CLAUDE_CODE_GIT_BASH_PATH` — while `CliHost.GitBashPath` is never populated by `Cue.App` or `Cue.Harness`. Users with Git for Windows in a non-standard directory configured via `CLAUDE_CODE_GIT_BASH_PATH` see Git Bash reported Ready in System Readiness, then fail when Claude launches.
3. `WindowsCliLocator.WhereExe` calls `process.WaitForExit()` with no timeout (hanging indefinitely on unreachable UNC entries in `PATH`), `Candidates` calls `Path.GetFullPath` without catching malformed override characters, and `ShimTarget` only recognizes `%dp0%\node_modules\...` (missing `%~dp0` or forward slashes).

## Current state

- `windows/src/Cue.Platform.Windows/Processes/WindowsCliProbe.cs:12-47`:
  ```csharp
  private const string ClaudeRequirement = "Claude Code ≥ 2.1.299 required";
  private const string CodexRequirement = "codex-cli ≥ 0.156.0 required";
  ...
  var version = FirstLine(await RunAsync(claude, ["--version"], scrub, cancellationToken).ConfigureAwait(false));
  var system = await RunAsync(claude, ["--system-prompt-file", missing], scrub, cancellationToken).ConfigureAwait(false);
  var append = await RunAsync(claude, ["--append-system-prompt-file", missing], scrub, cancellationToken).ConfigureAwait(false);

  var supported = system.Contains("System prompt file not found", StringComparison.Ordinal)
      && append.Contains("Append system prompt file not found", StringComparison.Ordinal);
  ...
  var help = await RunAsync(codex, ["exec", "--help"], none, cancellationToken).ConfigureAwait(false);
  var supported = help.Contains("read from stdin", StringComparison.Ordinal);
  ```
- `windows/src/Cue.Core/Agents/CliEnvironment.cs:75-77, 129-142`:
  ```csharp
  private static readonly string[] ScrubbedNames = ["CLAUDECODE", "CLAUDE_PID", "CLAUDE_EFFORT", "ANTHROPIC_BASE_URL"];
  private static readonly string[] ScrubbedPrefixes = ["CLAUDE_CODE_", "CLAUDE_AGENT_SDK", "CLAUDE_PREVIEW"];
  ```
  `ClaudeScrubOverrides` removes every key starting with `CLAUDE_CODE_`, including `CLAUDE_CODE_GIT_BASH_PATH`.
- `windows/src/Cue.Platform.Windows/Processes/WindowsCliLocator.cs:64-81, 119-147`:
  - Line 74: `yield return Path.GetFullPath(expanded);` (throws `ArgumentException`/`NotSupportedException`/`PathTooLongException` on invalid path input from Settings).
  - Line 136: `process.WaitForExit();` (unbounded timeout).
  - Line 146: `[GeneratedRegex(@"%dp0%\\(node_modules\\[^""]+?\.(?:js|mjs|cjs))", ...)]`.
- Note: `WindowsCliProbe` currently has zero CI unit tests (only `Category=Device` tests in `RealCliSmokeTests.cs`).

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Build | `dotnet build Cue.sln -c Release` | exit 0, 0 warnings, 0 errors |
| Targeted tests | `dotnet test Cue.sln -c Release --no-build --filter "FullyQualifiedName~WindowsCliLocatorTests\|FullyQualifiedName~WindowsCliProbeTests\|FullyQualifiedName~CliProcessHostTests"` | all pass, `Failed: 0` |
| Full CI test suite | `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Format check | `dotnet format Cue.sln --verify-no-changes` | exit 0 |

## Scope

**In scope**:
- `windows/src/Cue.Platform.Windows/Processes/WindowsCliProbe.cs`
- `windows/src/Cue.Core/Agents/CliEnvironment.cs`
- `windows/src/Cue.Platform.Windows/Processes/WindowsCliLocator.cs`
- `windows/tests/Cue.Platform.Tests/Processes/WindowsCliProbeTests.cs` (create)
- `windows/tests/Cue.Platform.Tests/Processes/WindowsCliLocatorTests.cs`
- `windows/tests/Cue.Core.Tests/CliProcessHostTests.cs`
- `README.md` (only line 111–112 if minimum Claude/Codex CLI versions need updating after verifying `--restricted` / `--ignore-user-config`)
- `plans/README.md` (status row update only)

**Out of scope**:
- `WindowsToolPolicy.cs` flag choices (plan 026 settled them; plan 031 owns `EmptyWorkspace`).
- `ReadinessService.cs` / `SettingsViewModel.cs` probe cancellation/caching (plan 038).
- `macos/` and `windows/spikes/`.

## Git workflow

- Branch: `win/034-cli-readiness-probes-and-git-bash` from `main`
- Commit style: `fix(win): probe restricted CLI flags, preserve CLAUDE_CODE_GIT_BASH_PATH, bound where.exe (plan 034)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Preserve `CLAUDE_CODE_GIT_BASH_PATH` in `CliEnvironment.ClaudeScrubOverrides`

In `windows/src/Cue.Core/Agents/CliEnvironment.cs`:
1. Add `private const string GitBashPathVariable = "CLAUDE_CODE_GIT_BASH_PATH";` (or an explicit `PreservedNames` list containing `"CLAUDE_CODE_GIT_BASH_PATH"`).
2. In `ClaudeScrubOverrides`, skip `GitBashPathVariable` (`StringComparison.OrdinalIgnoreCase`) so it is never scrubbed to `null` (an explicit `CliHost.GitBashPath` in `ClaudeCLIBackend.PrepareLaunch` still overrides it when set).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Core.Tests -c Release --no-build --filter "FullyQualifiedName~CliProcessHostTests"
```
→ Exit 0, `Failed: 0`.

### Step 2: Extend `WindowsCliProbe` for plan 026 flags (`--restricted`, `--ignore-user-config`)

In `windows/src/Cue.Platform.Windows/Processes/WindowsCliProbe.cs`:
1. In `ProbeClaudeAsync`:
   - Combine the system-prompt-file probe with `--restricted`: pass `["--restricted", "--system-prompt-file", missing]` (keeping the existing probe count at 3 subprocesses rather than adding a 4th!).
   - Verify first: if `claude` is installed on the executor machine, check what `claude --restricted --system-prompt-file <missing>` prints on stdout/stderr (it must fail on `"System prompt file not found"` when `--restricted` is accepted, and fail with an unknown-option error without `"System prompt file not found"` on older versions). If `claude` is NOT installed on the executor machine, verify `WindowsToolPolicy.cs:156` and `RealCliSmokeTests.cs` for exact flag spelling (`--restricted`).
   - Update `supported` check and summary message (e.g., `"system prompt file and restricted mode flags available"` / updated requirement text).
2. In `ProbeCodexAsync`:
   - Check that `help` (from `codex exec --help`) contains both `"read from stdin"` AND `"--ignore-user-config"` (note: verify with `codex exec --help` if installed locally; if `--ignore-user-config` is on `codex --help` rather than `codex exec --help`, STOP and report before changing!).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~WindowsCliProbeTests"
```
→ Exit 0, `Failed: 0`.

### Step 3: Harden `WindowsCliLocator` (`WhereExe` timeout, invalid override guard, shim regex)

In `windows/src/Cue.Platform.Windows/Processes/WindowsCliLocator.cs`:
1. In `Candidates` (lines 66–75): wrap `Path.GetFullPath(expanded)` in `try/catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)` — skip the invalid override path cleanly and fall through to `.local\bin` and `where.exe`.
2. In `WhereExe` (lines 119–144):
   - Read both `StandardOutput.ReadToEndAsync()` and `StandardError.ReadToEndAsync()` concurrently, then call `process.WaitForExit(5_000)`.
   - If `WaitForExit(5_000)` returns `false`, call `try { process.Kill(entireProcessTree: true); } catch { }` and return `[]`.
   - Wait on the read tasks with a short bounded timeout (e.g., `Task.WhenAll(stdoutTask, stderrTask).Wait(TimeSpan.FromSeconds(1))`) before splitting output.
3. In `ShimTarget` (line 146): accept both `%dp0%` and `%~dp0` and both `\` and `/` separators:
   ```csharp
   [GeneratedRegex(@"%~?dp0%?[\\/](node_modules[\\/][^""]+?\.(?:js|mjs|cjs))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
   ```

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
dotnet format Cue.sln --verify-no-changes
```
→ 0 warnings, 0 errors, `Failed: 0`, `dotnet format` exits 0.

## Test plan

- In `windows/tests/Cue.Core.Tests/CliProcessHostTests.cs`:
  - Verify `CliEnvironment.ClaudeScrubOverrides` scrubs `CLAUDE_CODE_SSE_PORT` and `CLAUDECODE` while preserving `CLAUDE_CODE_GIT_BASH_PATH`.
- Create `windows/tests/Cue.Platform.Tests/Processes/WindowsCliProbeTests.cs` (using `FakeProcessLauncher` / `CliHost`, modeled after `CliProcessHostTests.cs` and `WindowsCliLocatorTests.cs`):
  - `ProbeClaudeAsync` passes when `--restricted --system-prompt-file` and `--append-system-prompt-file` return the expected file-not-found messages.
  - `ProbeClaudeAsync` returns `Supported == false` when `--restricted` returns `error: unknown option '--restricted'`.
  - `ProbeCodexAsync` passes when `exec --help` contains `"read from stdin"` and `"--ignore-user-config"`, and returns `Supported == false` when `--ignore-user-config` is missing.
  - `FindGitBash` prefers explicit path, then `CLAUDE_CODE_GIT_BASH_PATH` from parent env.
- In `windows/tests/Cue.Platform.Tests/Processes/WindowsCliLocatorTests.cs`:
  - Invalid override path containing illegal characters (e.g., `C:\bad"path\claude.exe` or null byte) does not throw and falls through to normal resolution.
  - `.cmd` shim using `%~dp0\node_modules\...` and forward slashes unwraps to `node.exe <script>`.

## Done criteria

- [ ] `dotnet build Cue.sln -c Release --no-incremental` (from `windows/`) exits 0 with 0 warnings
- [ ] `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` exits 0 with `Failed: 0`, including all new `WindowsCliProbeTests`, `WindowsCliLocatorTests`, and `CliProcessHostTests` cases
- [ ] `dotnet format Cue.sln --verify-no-changes` exits 0
- [ ] No files outside the in-scope list are modified (`git status`)
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- On a real local `claude` binary (if installed), `claude --restricted --system-prompt-file <missing>` fails before checking the file or produces a different message than `"System prompt file not found"`.
- On a real local `codex` binary (if installed), `--ignore-user-config` is documented under `codex --help` instead of `codex exec --help` (in which case `ProbeCodexAsync` needs a separate `--help` check rather than checking `exec --help`).
- Any cited code block in "Current state" does not match the live file.

## Maintenance notes

- Whenever `WindowsToolPolicy.cs` adds a mandatory Claude or Codex CLI flag, mirror that flag in `WindowsCliProbe` so System Readiness stays truthful.
- Remember to rerun `Category=Device` tests (`RealCliSmokeTests`) whenever upgrading Claude Code or Codex CLI locally.
