# Plan 036: Fix `ClaudePersistentSession`, `CallOrchestrator`, and `CueLogger` lifecycle and concurrency bugs

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/src/Cue.Core/Agents/Claude/ClaudePersistentSession.cs windows/src/Cue.Core/Agents/Claude/ClaudeCLIBackend.cs windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.cs windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Research.cs windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Pipeline.cs windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Briefing.cs windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.PostCall.cs windows/src/Cue.Core/Logging/CueLogger.cs`
> If any in-scope file changed since this plan was written, compare the
> "Current state" excerpts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P2
- **Effort**: M
- **Risk**: MED
- **Depends on**: plans/031-agent-isolation-and-prompt-boundaries.md, plans/032-handle-leaks-and-wasapi-lifecycle.md
- **Category**: bug
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

Four core-pipeline concurrency/teardown bugs affect long-running reliability and session transitions:
1. `ClaudePersistentSession` has no `_stopped` flag, so a turn waiting on prewarm or claiming `_isBusy` right as `StopAsync` runs can spawn a fresh `claude` subprocess after `StopAsync` returns; `_lock` is held across CLI resolution, temp-file I/O, process launch, and trace logging (stalling `TrySendTurnIfIdleAsync` instead of letting research workers overflow immediately); and `FailedTurnText` returns `null` when `is_error: true` has an empty `result` string (causing empty/errored turns to be accepted as valid and counted as warmed).
2. `CallOrchestrator.StopSessionAndExportAsync` prunes segments in `_contextStore` *before* `GeneratePostCallSummaryAndExportAsync` awaits `Task.WhenAll(_trailingCommits)`, allowing trailing flushed segments to land after pruning.
3. Catch blocks in `CallOrchestrator.Research.cs`, `Pipeline.cs`, and `Briefing.cs` catch `OperationCanceledException` when stopping a call and mark cancelled workers as `WorkerState.Failed`; `CallOrchestrator.Dispose()` never stops `_speechEngine` and passes no cancellation token to post-call `backend.RunAsync`; and `MergeReferencedLinks` lacks a `_sessionGeneration` guard.
4. `CueLogger.ConsumeQueueAsync` catches only `IOException` and `UnauthorizedAccessException` — any other exception kills the background consumer permanently, leaking all future logs in the unbounded channel and deadlocking the next `Flush()` call forever.

## Current state

- `windows/src/Cue.Core/Agents/Claude/ClaudePersistentSession.cs`:
  - Lines 218–275, 329–364: `StartIfNeededLocked()`, `DeleteTempFiles`, and `RecordTurnLocked` execute while holding `_lock`.
  - Lines 474–551: `SendTurnAsync` / `TrySendTurnIfIdleAsync` / `ExecuteTurnAsync` check `_isBusy` and `_inFlightPrewarm` but never check a `_stopped` flag.
  - Lines 610–659: `StopAsync` / `DisposeAsync` stop the active child but do not prevent concurrent `ExecuteTurnAsync` from spawning a new one; `_lastShutdown` overwrites any prior in-flight recycle shutdown task.
  - `ClaudeCLIBackend.cs:246-256` (`FailedTurnText`): returns `null` when `is_error == true` and `result` is empty (ignoring `"errors": [...]` or generic failure).
- `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.cs`:
  - Lines 351–365: `await _contextStore.PruneSegments(clampedEnd)` runs before `GeneratePostCallSummaryAndExportAsync`, which awaits `Task.WhenAll(_trailingCommits)` at `CallOrchestrator.PostCall.cs:20`.
  - Lines 1242–1274: `MergeReferencedLinks` has no `_sessionGeneration` parameter/check.
  - Lines 1353–1375: `Dispose()` stops `_audioCapture` but never calls `_speechEngine.StopAllAsync()` (or cancels post-call `backend.RunAsync` at `CallOrchestrator.PostCall.cs:63,172`).
- `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Research.cs:367-374`, `CallOrchestrator.Pipeline.cs:583-592`, `CallOrchestrator.Briefing.cs:304-308` — `catch (Exception error)` runs on `OperationCanceledException` (unlike `CallOrchestrator.Briefing.cs:57` which filters `when (error is not OperationCanceledException)`).
- `windows/src/Cue.Core/Logging/CueLogger.cs:445-461`:
  ```csharp
  private async Task ConsumeQueueAsync()
  {
      await foreach (var work in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
      {
          try { work(); }
          catch (IOException) { }
          catch (UnauthorizedAccessException) { }
      }
  }
  ```

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Build | `dotnet build Cue.sln -c Release` | exit 0, 0 warnings, 0 errors |
| Targeted Core tests | `dotnet test tests/Cue.Core.Tests -c Release --no-build --filter "FullyQualifiedName~CliProcessHostTests\|FullyQualifiedName~CallOrchestratorWindowsTests\|FullyQualifiedName~OrchestratorAndPromptsTests\|FullyQualifiedName~CallEndIntegrationTests"` | all pass, `Failed: 0` |
| Full CI test suite | `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Format check | `dotnet format Cue.sln --verify-no-changes` | exit 0 |

## Scope

**In scope**:
- `windows/src/Cue.Core/Agents/Claude/ClaudePersistentSession.cs`
- `windows/src/Cue.Core/Agents/Claude/ClaudeCLIBackend.cs`
- `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.cs`
- `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Research.cs`
- `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Pipeline.cs`
- `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Briefing.cs`
- `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.PostCall.cs`
- `windows/src/Cue.Core/Logging/CueLogger.cs`
- `windows/tests/Cue.Core.Tests/CliProcessHostTests.cs`
- `windows/tests/Cue.Core.Tests/CallOrchestratorWindowsTests.cs`
- `windows/tests/Cue.Core.Tests/CallEndIntegrationTests.cs`
- `plans/README.md` (status row update only)

**Out of scope**:
- `CallContextStore` / `MarkdownMemoryStore` / `PromptTemplates` (already covered in plans 031 and 033).
- `macos/` and `windows/spikes/`.

## Git workflow

- Branch: `win/036-orchestrator-persistent-session-and-logger-lifecycle` from `main`
- Commit style: `fix(win-core): harden persistent session, orchestrator teardown, and logger queue (plan 036)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Harden `ClaudePersistentSession` and `FailedTurnText`

1. In `windows/src/Cue.Core/Agents/Claude/ClaudeCLIBackend.cs` (`FailedTurnText`):
   - Whenever `is_error` is `true` and subtype is not `"error_max_turns"`: return trimmed `result` if non-empty, else join any non-empty `"errors"` array entries if present in the stream event, else `"CLI turn returned is_error with no detail"`. Never return `null` when `is_error` is `true` (except `error_max_turns`).
2. In `windows/src/Cue.Core/Agents/Claude/ClaudePersistentSession.cs`:
   - Add `private bool _stopped;` checked under `_lock`:
     - `StopAsync` / `DisposeAsync` set `_stopped = true` under `_lock` and track all in-flight graceful shutdown tasks (e.g., `List<Task> _shutdowns` drained in `StopAsync` rather than overwriting a single `_lastShutdown` field).
     - `PrewarmAsync`, `SendTurnAsync`, `TrySendTurnIfIdleAsync`, and `ExecuteTurnAsync` immediately throw `OperationCanceledException` (or return `null` for `TrySendTurnIfIdleAsync`) if `_stopped` is `true`.
   - Move expensive I/O out of `_lock`:
     - In `ExecuteTurnAsync`, prepare/launch the child process *outside* `_lock` (since `_isBusy == true` already serializes launches for this session!), then re-acquire `_lock` to install `_child`; if `_stopped` flipped to `true` while launching, immediately terminate/dispose the newly launched child and clean up its temp files/workspace outside `_lock` and throw `OperationCanceledException`.
     - Move `DeleteTempFiles` and `RecordTurnLocked` (copying needed turn fields under `_lock`) outside `_lock` so `TrySendTurnIfIdleAsync` returns `null` in microseconds instead of blocking on disk/process I/O.
   - Reject empty `final` text in persistent turns: if `result` completes with whitespace-only output and no fallback text, fail the turn with `new AgentBackendError.EmptyOutput()` (do not set `_isWarmed = true` or increment `_turnsInCurrentProcess`).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Core.Tests -c Release --no-build --filter "FullyQualifiedName~CliProcessHostTests|FullyQualifiedName~LaunchSpecAndBackendsTests"
```
→ Exit 0, `Failed: 0`.

### Step 2: Fix `CallOrchestrator` teardown ordering, cancellation, disposal, and link-generation guard

1. In `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.cs`:
   - Add `private readonly CancellationTokenSource _disposalCts = new();` (cancelled and disposed in `Dispose()`).
   - In `StopSessionAndExportAsync` (lines 343–366): await all pending `_trailingCommits` (`await DrainTrailingCommitsAsync()` — refactor the `Task.WhenAll(_trailingCommits)` wait from `CallOrchestrator.PostCall.cs:20` into a shared helper) **before** filtering `Transcript` and calling `await _contextStore.PruneSegments(clampedEnd)`.
   - In `MergeReferencedLinks` (lines 1242–1274): add `int? expectedGeneration = null` (or pass `generation` from all async callers) and return early if `expectedGeneration is { } g && g != _sessionGeneration`.
   - In `Dispose()` (lines 1353–1375): cancel `_disposalCts`, stop `_audioCapture`, and trigger best-effort `_ = _speechEngine.StopAllAsync()` (or synchronous bounded wait if safe — avoid deadlocking UI thread; check how `App.xaml.cs` calls `Dispose()` so it does not deadlock a WPF SynchronizationContext!).
2. In `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.PostCall.cs`:
   - Pass `_disposalCts.Token` into `backend.RunAsync(request, null, _disposalCts.Token)` at both summary (line 63) and Sync Recap (line 172), and handle `OperationCanceledException` cleanly without setting a spurious error message.
3. In `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Research.cs:367-374`, `CallOrchestrator.Pipeline.cs:583-592`, and `CallOrchestrator.Briefing.cs:304-308`:
   - Add `when (error is not OperationCanceledException)` (or handle `OperationCanceledException` cleanly by exiting without marking `WorkerState.Failed` or logging a failure warning).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Core.Tests -c Release --no-build --filter "FullyQualifiedName~CallOrchestratorWindowsTests|FullyQualifiedName~OrchestratorAndPromptsTests|FullyQualifiedName~CallEndIntegrationTests"
```
→ Exit 0, `Failed: 0`.

### Step 3: Guard `CueLogger.ConsumeQueueAsync` against unexpected exceptions and `Flush()` deadlock

In `windows/src/Cue.Core/Logging/CueLogger.cs`:
1. In `ConsumeQueueAsync` (lines 445–461): catch `Exception ex` (with `#pragma warning disable CA1031` and a clear comment explaining why the logging consumer must never die), emit a fallback line via `Trace.WriteLine($"[CueLogger] queue item failed: {ex.GetType().Name}: {ex.Message}")`, and continue processing the channel.
2. In `Flush()` (lines 176–181): retain `drained.Wait()` with a safety guard (e.g., if `_consumerTask.IsCompleted`, return immediately instead of waiting forever; keep `_consumerTask` stored on the instance).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
dotnet format Cue.sln --verify-no-changes
```
→ 0 warnings, 0 errors, `Failed: 0`, `dotnet format` exits 0.

## Test plan

- `CliProcessHostTests.cs`:
  - `StopAsync` called while a turn is waiting on prewarm or starting does not leave a running child process; subsequent `SendTurnAsync` throws `OperationCanceledException` and `TrySendTurnIfIdleAsync` returns `null`.
  - `TrySendTurnIfIdleAsync` returns `null` immediately without blocking while `PrewarmAsync` is executing a slow process launch.
  - `is_error: true` with empty `result` throws `AgentBackendError.TurnFailed` (not returning `""`); empty non-error persistent result throws `AgentBackendError.EmptyOutput`.
- `CallOrchestratorWindowsTests.cs` / `CallEndIntegrationTests.cs`:
  - Trailing final segment committed right as auto-end clamps is pruned when its timestamp exceeds `clampedEnd`.
  - Stopping a session while a research worker is in flight does not leave a `WorkerState.Failed` entry.
  - Stale `MergeReferencedLinks` from a prior `_sessionGeneration` does not pollute a newly started session.
  - `CueLogger` survives an exception thrown by an `CreateOwnerOnlyFile` hook without killing subsequent log writes or deadlocking `Flush()`.

## Done criteria

- [ ] `dotnet build Cue.sln -c Release --no-incremental` (from `windows/`) exits 0 with 0 warnings
- [ ] `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` exits 0 with `Failed: 0`, including all new lifecycle/concurrency tests
- [ ] `dotnet format Cue.sln --verify-no-changes` exits 0
- [ ] No files outside the in-scope list are modified (`git status`)
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- Any ported Swift test in `OrchestratorAndPromptsTests` or `LaunchSpecAndBackendsTests` intentionally expects `""` on an empty persistent turn or expects `WorkerState.Failed` on cancellation — inspect the upstream Swift test in `macos/Tests/` and report before changing expectations.
- Calling `_speechEngine.StopAllAsync()` from `CallOrchestrator.Dispose()` risks deadlocking on a single-threaded WPF dispatcher — verify `SherpaTranscriptionEngine.StopAllAsync` uses `ConfigureAwait(false)` throughout before waiting synchronously, or invoke fire-and-forget + document in `App.xaml.cs` shutdown.
- Any cited code block in "Current state" does not match the live file.

## Maintenance notes

- Keep `_lock` in `ClaudePersistentSession` strictly for in-memory state transitions; never do process launch, filesystem I/O, or logging while holding it.
- Any new async callback in `CallOrchestrator` that writes to session UI state (`Tips`, `Workers`, `ReferencedLinks`, `Dossier`) must capture and check `_sessionGeneration`.
