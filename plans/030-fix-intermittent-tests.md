# Plan 030: Fix all three intermittent test failures

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/tests/Cue.Platform.Tests/Processes/JobObjectProcessLauncherTests.cs windows/tests/Cue.Platform.Tests/Updates/SignerVerificationTests.cs windows/tests/Cue.Platform.Tests/Detection/ProcessAndSystemEventsTests.cs windows/tests/Cue.Core.Tests/MemorySyncContentionTests.cs`
> If any in-scope file changed since this plan was written, compare the
> "Current state" excerpts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: S
- **Risk**: LOW
- **Depends on**: none
- **Category**: tests
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

Three tests fail intermittently under parallel xUnit runs (already recorded in `plans/README.md` and `plans/HANDOFF.md`): `CommandLineLimitThrows206`, `ConcurrentLaunchesReachEof`, and `MemorySyncContentionTests`. Fixing them first restores a deterministic single-command verification baseline before any security, handle, or runtime refactor lands on top of them.

## Current state

- `windows/tests/Cue.Platform.Tests/Processes/JobObjectProcessLauncherTests.cs` — tests `JobObjectProcessLauncher`:
  - `ConcurrentLaunchesReachEof` (lines 63–87) uses a 5-second timeout (`ReadAllAsync(echo.StandardOutput).WaitAsync(TimeSpan.FromSeconds(5))` at line 82) while every other test in the class uses 20 seconds (lines 21, 49, 51, 94, 155). Worse, `JobObjectProcessLauncher.CreatePipe` briefly marks pipe handles inheritable before calling `SetHandleInformation`, so a parallel test class spawning child processes via `Process.Start` without `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` (`SignerVerificationTests.cs` spawning `powershell.exe`, `ProcessAndSystemEventsTests.cs` spawning `cmd.exe`) can inherit `echo`'s write pipe and delay EOF past 5 s.
  - `CommandLineLimitThrows206` (lines 115–123) checks process-wide `testhost` descendants across the call:
    ```csharp
    // windows/tests/Cue.Platform.Tests/Processes/JobObjectProcessLauncherTests.cs:115-123
    [Fact]
    public void CommandLineLimitThrows206()
    {
        var before = Windows.Processes.ProcessTree.Descendants(Environment.ProcessId).Count;

        var error = Assert.Throws<Win32Exception>(() => _launcher.Start(Child("--echo", new string('x', 40_000))));

        Assert.Equal(206, error.NativeErrorCode);
        Assert.True(Windows.Processes.ProcessTree.Descendants(Environment.ProcessId).Count <= before);
    }
    ```
    Any sibling test class running in parallel inside the same `testhost` process that starts a child process between lines 117 and 122 breaks the assertion, even though `JobObjectProcessLauncher.Start` throws `Win32Exception(206)` inside `BuildCommandLine` before `CreateProcess` is ever called.
- `windows/tests/Cue.Core.Tests/MemorySyncContentionTests.cs` (lines 8–84) — spawns contending file-handle readers with `Task.Run(async () => ... await Task.Delay(...))` on the shared .NET ThreadPool while `MarkdownMemoryStore.WriteBytesAtomic` (`windows/src/Cue.Core/Memory/MarkdownMemoryStore.Persistence.cs:71-89`) blocks its thread with synchronous `Thread.Sleep` over a ~1.42 s total retry budget:
  ```csharp
  // windows/tests/Cue.Core.Tests/MemorySyncContentionTests.cs:10-24
  private readonly string _vault = Directory.CreateTempSubdirectory("cue-sync-").FullName;

  public void Dispose() => Directory.Delete(_vault, recursive: true);

  [Fact]
  public async Task AWriteWaitsOutAReaderThatHoldsTheFileForHalfASecond()
  {
      var path = Path.Combine(_vault, "note.md");
      await File.WriteAllTextAsync(path, "old");
      var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
      var release = Task.Run(async () =>
      {
          await Task.Delay(500);
          await handle.DisposeAsync();
      });
  ```
  Under parallel xUnit load in `Cue.Core.Tests`, ThreadPool starvation delays the `Task.Delay` continuation past 1.42 s and exhausts retries. Also, `Dispose()` deletes `_vault` even if a test throws before stopping the reader loop.
- **Repo conventions**:
  - Run all `dotnet` commands from inside `windows/` so `windows/global.json` (.NET 10 SDK) is honored.
  - `TreatWarningsAsErrors=true`, `Nullable=enable`, `AnalysisLevel=latest-recommended`.
  - xUnit 2.9.3 `[CollectionDefinition(..., DisableParallelization = true)]` and `[Collection(...)]` isolate classes that share process-wide state.

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Build | `dotnet build Cue.sln -c Release` | exit 0, 0 warnings, 0 errors |
| Targeted Platform tests | `dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~JobObjectProcessLauncherTests"` | all pass, `Failed: 0` |
| Targeted Core tests | `dotnet test tests/Cue.Core.Tests -c Release --no-build --filter "FullyQualifiedName~MemorySyncContentionTests"` | all pass, `Failed: 0` |
| Full CI test suite | `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Format check | `dotnet format Cue.sln --verify-no-changes` | exit 0 |

## Scope

**In scope** (the only files you should modify/create):
- `windows/tests/Cue.Platform.Tests/Processes/ProcessSpawningCollection.cs` (create)
- `windows/tests/Cue.Platform.Tests/Processes/JobObjectProcessLauncherTests.cs`
- `windows/tests/Cue.Platform.Tests/Updates/SignerVerificationTests.cs`
- `windows/tests/Cue.Platform.Tests/Detection/ProcessAndSystemEventsTests.cs`
- `windows/tests/Cue.Core.Tests/MemorySyncContentionTests.cs`
- `plans/README.md` (status row update only)

**Out of scope** (do NOT touch):
- Any file under `windows/src/` — production code is untouched by this plan.
- Any file under `macos/` or `windows/spikes/`.
- `MarkdownMemoryStore.WriteBytesAtomic` retry timings (plan 033 owns memory I/O changes).

## Git workflow

- Branch: `win/030-fix-intermittent-tests` from `main`
- Commit style: conventional commits matching history, e.g. `test(win): stabilize process-launcher and memory-contention tests (plan 030)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Isolate process-spawning tests in `Cue.Platform.Tests` and fix `JobObjectProcessLauncherTests`

1. Create `windows/tests/Cue.Platform.Tests/Processes/ProcessSpawningCollection.cs`:
   ```csharp
   namespace Cue.Platform.Tests.Processes;

   /// <summary>
   /// Serializes test classes that spawn OS child processes so <c>Process.Start</c> calls without
   /// <c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c> cannot inherit another test's transient pipes or skew
   /// <c>testhost</c> descendant counts.
   /// </summary>
   [CollectionDefinition(Name, DisableParallelization = true)]
   public sealed class ProcessSpawningCollection
   {
       public const string Name = "ProcessSpawning";
   }
   ```
2. Add `[Collection(ProcessSpawningCollection.Name)]` to:
   - `JobObjectProcessLauncherTests` in `windows/tests/Cue.Platform.Tests/Processes/JobObjectProcessLauncherTests.cs`
   - `SignerVerificationTests` in `windows/tests/Cue.Platform.Tests/Updates/SignerVerificationTests.cs` (only if it spawns `powershell.exe` / child processes; inspect first — also check any other `Process.Start` call in `windows/tests/Cue.Platform.Tests/` via `git grep "Process.Start" windows/tests/Cue.Platform.Tests/` and note if another class exists)
   - `ProcessAndSystemEventsTests` in `windows/tests/Cue.Platform.Tests/Detection/ProcessAndSystemEventsTests.cs`
3. In `windows/tests/Cue.Platform.Tests/Processes/JobObjectProcessLauncherTests.cs`:
   - In `ConcurrentLaunchesReachEof` (line 82), raise `TimeSpan.FromSeconds(5)` to `TimeSpan.FromSeconds(20)` to match the rest of the class.
   - In `CommandLineLimitThrows206` (lines 115–123), keep the `Assert.Throws<Win32Exception>` + `Assert.Equal(206, error.NativeErrorCode)` check and verify no `Cue.TestChildTree` descendant was created (or keep the descendant check now that the collection serializes process spawning — check `ProcessTree.Descendants` filtered or serialized so it is deterministic).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
for ($i = 1; $i -le 10; $i++) { dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "Category!=Device" --verbosity minimal; if ($LASTEXITCODE) { throw "Failed on run $i" } }
```
→ All 10 consecutive runs exit 0 with `Failed: 0`.

### Step 2: Move contending readers in `MemorySyncContentionTests` off the ThreadPool and harden cleanup

In `windows/tests/Cue.Core.Tests/MemorySyncContentionTests.cs`:
1. In `AWriteWaitsOutAReaderThatHoldsTheFileForHalfASecond`:
   - Replace `Task.Run(async () => { await Task.Delay(500); await handle.DisposeAsync(); })` with a dedicated `Thread` (`IsBackground = true`) that waits on a `ManualResetEventSlim` (or `Thread.Sleep(500)`) and disposes `handle` in a `finally` block, joined with `thread.Join(TimeSpan.FromSeconds(5))` inside a `try/finally` so the file handle is always released even if `WriteBytesAtomic` throws.
   - Signal readiness before calling `WriteBytesAtomic` so the 500 ms hold reliably overlaps the write without ThreadPool scheduling jitter.
2. In `TwentyUpdatesSurviveAReaderThatHoldsFiles`:
   - Run the reader loop on a dedicated `Thread` (`IsBackground = true`) using `stop.Token.WaitHandle.WaitOne(30)` / `WaitOne(5)` instead of `Task.Run` + `Task.Delay`.
   - Wrap the 20-update loop in `try { ... } finally { stop.Cancel(); readerThread.Join(TimeSpan.FromSeconds(5)); }` so the reader always stops before `Dispose()` runs.
3. In `Dispose()`:
   - Keep `Directory.Delete(_vault, recursive: true)` safe (if `Directory.Exists(_vault)`).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
for ($i = 1; $i -le 10; $i++) { dotnet test tests/Cue.Core.Tests -c Release --no-build --filter "Category!=Device" --verbosity minimal; if ($LASTEXITCODE) { throw "Failed on run $i" } }
```
→ All 10 consecutive runs exit 0 with `Failed: 0`.

### Step 3: Full verification and format check

Run from `windows/`:
```powershell
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
dotnet format Cue.sln --verify-no-changes
```
→ 0 warnings, 0 errors, `Failed: 0`, `dotnet format` exits 0.

## Test plan

- No new production behavior; this plan hardens existing regression tests:
  - `JobObjectProcessLauncherTests.CommandLineLimitThrows206`
  - `JobObjectProcessLauncherTests.ConcurrentLaunchesReachEof`
  - `MemorySyncContentionTests.AWriteWaitsOutAReaderThatHoldsTheFileForHalfASecond`
  - `MemorySyncContentionTests.TwentyUpdatesSurviveAReaderThatHoldsFiles`
- Verification: 10 consecutive full-assembly passes of `Cue.Platform.Tests` and `Cue.Core.Tests` (`Category!=Device`) with zero failures.

## Done criteria

- [ ] `dotnet build Cue.sln -c Release --no-incremental` (from `windows/`) exits 0 with 0 warnings
- [ ] `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` exits 0 with `Failed: 0`
- [ ] 10 consecutive runs of `Cue.Platform.Tests` and 10 consecutive runs of `Cue.Core.Tests` (`Category!=Device`) all exit 0
- [ ] `dotnet format Cue.sln --verify-no-changes` exits 0
- [ ] No files outside the in-scope list are modified (`git status`)
- [ ] `plans/README.md` status row for plan 030 updated

## STOP conditions

Stop and report back (do not improvise) if:
- `git grep "Process.Start" windows/tests/Cue.Platform.Tests/` reveals additional test classes outside the in-scope list that spawn child processes and would also need `[Collection(ProcessSpawningCollection.Name)]` — report the list so scope can be expanded explicitly.
- Any of the 10 consecutive runs still fails after Steps 1–2 — capture the exact failure output and stack trace and report rather than raising retry budgets or loosening assertions.
- The code at the cited lines in `JobObjectProcessLauncherTests.cs` or `MemorySyncContentionTests.cs` does not match the excerpts.

## Maintenance notes

- Any new test class in `Cue.Platform.Tests` that spawns OS child processes via `Process.Start` should join `[Collection(ProcessSpawningCollection.Name)]`.
- Plan 033 later adds read-side retry to `MarkdownMemoryStore` and extends `MemorySyncContentionTests`; keep the dedicated-thread reader helper clean so plan 033 can reuse it.
