# Plan 032: Fix kernel handle leaks, wait-handle teardown races, and WASAPI capture lifecycle

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/src/Cue.Platform.Windows/Processes/JobObjectProcessLauncher.cs windows/src/Cue.Platform.Windows/Detection/WindowsSystemEvents.cs windows/src/Cue.Platform.Windows/Startup/SingleInstance.cs windows/src/Cue.Platform.Windows/Audio/ProcessLoopbackCapture.cs windows/src/Cue.Platform.Windows/Audio/WasapiMicCapture.cs windows/src/Cue.Platform.Windows/Audio/WindowsDualAudioCapture.cs`
> If any in-scope file changed since this plan was written, compare the
> "Current state" excerpts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: LOW
- **Depends on**: plans/030-fix-intermittent-tests.md
- **Category**: bug
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

Two clusters of native-handle lifecycle bugs undermine multi-hour stability and clean audio teardown:
1. Every CLI subprocess launch allocates a `ManualResetEvent(false)` (creating an OS kernel Event handle) and immediately overwrites its `SafeWaitHandle` with the process handle without disposing the original Event handle — leaking one OS Event handle per launch until GC finalization (directly contributing to the Event handle noise seen in plan 029 soaks). In addition, `JobProcess`, `WindowsSystemEvents.Watch`, and `SingleInstance` all call `RegisteredWaitHandle.Unregister(null)` (asynchronous) immediately before disposing the watched `WaitHandle`, racing running callbacks and the thread-pool wait thread on closed handles.
2. In `ProcessLoopbackCapture`, a `COMException` or `WatchdogException` skips `client.Stop()` and disposes the WASAPI event handle `evt` *before* `finally` releases `IAudioClient`, while `Activate` leaks `IActivateAudioInterfaceAsyncOperation` (and late timeout interfaces) and `IsOtherRenderSessionActive` leaks `AudioSessionControl` wrappers. In `WasapiMicCapture`, `_capture` is assigned before `StartRecording()` succeeds and retry backoff uses uninterruptible `Thread.Sleep` (up to 7.5 s stall on `Dispose()`). In `WindowsDualAudioCapture`, `StartAsync` can publish an active session after a concurrent `Stop()`/`Dispose()`.

## Current state

- `windows/src/Cue.Platform.Windows/Processes/JobObjectProcessLauncher.cs:244-290`:
  ```csharp
  _processSignal = new ManualResetEvent(false) { SafeWaitHandle = process };
  _registration = ThreadPool.RegisterWaitForSingleObject(
      _processSignal,
      (_, _) =>
      {
          uint code = 0;
          PInvoke.GetExitCodeProcess((HANDLE)process.DangerousGetHandle(), &code);
          _exited.TrySetResult(unchecked((int)code));
      },
      null,
      Timeout.Infinite,
      executeOnlyOnce: true);
  ...
  await Task.WhenAny(_exited.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
  _registration.Unregister(null);
  _processSignal.Dispose();
  ```
- Exemplar `WaitHandle` wrapper without leaking a kernel Event — `windows/src/Cue.Platform.Windows/Detection/WindowsSystemEvents.cs:230-238` (`ProcessWaitHandle : WaitHandle`).
- `windows/src/Cue.Platform.Windows/Detection/WindowsSystemEvents.cs:223-227`:
  ```csharp
  public void Release()
  {
      Registration?.Unregister(null);
      Handle.Dispose();
  }
  ```
- `windows/src/Cue.Platform.Windows/Startup/SingleInstance.cs:46,55-61`:
  ```csharp
  _wait?.Unregister(null);
  ...
  _wait?.Unregister(null);
  _wait = null;
  _showRequest.Dispose();
  ```
- `windows/src/Cue.Platform.Windows/Audio/ProcessLoopbackCapture.cs:137-202` — `using var evt = new AutoResetEvent(false);` is inside `try`, while `Marshal.ReleaseComObject(capture)` / `Marshal.ReleaseComObject(client)` run in `finally` (lines 190–201) and `client.Stop()` (line 162) is skipped on exception. `IsOtherRenderSessionActive` (lines 324–343) does not dispose `sessions[i]`. `Activate` (lines 372–395) never releases `op` and drops any late `handler.Interface` on timeout.
- `windows/src/Cue.Platform.Windows/Audio/WasapiMicCapture.cs:151,176-196` — `device` is not disposed if `new WasapiCapture(...)` throws; `_capture = capture` (line 189) runs before `capture.StartRecording()` (line 192); retry uses `Thread.Sleep(500 * attempt)`.
- `windows/src/Cue.Platform.Windows/Audio/WindowsDualAudioCapture.cs:55-66,162-189` — `StartAsync` assigns `_session = session` after awaiting `Mic.StartAsync()` and `Remote.StartAsync()`, with no `_disposed` or generation check against concurrent `Stop()`/`Dispose()` or overlapping `StartAsync()`.

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Build | `dotnet build Cue.sln -c Release` | exit 0, 0 warnings, 0 errors |
| Platform unit tests | `dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Full CI test suite | `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Device audio tests (optional, on dev box with audio) | `dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~WindowsDualAudioCaptureDeviceTests"` | all pass, `Failed: 0` |
| Format check | `dotnet format Cue.sln --verify-no-changes` | exit 0 |

## Scope

**In scope**:
- `windows/src/Cue.Platform.Windows/Processes/JobObjectProcessLauncher.cs`
- `windows/src/Cue.Platform.Windows/Detection/WindowsSystemEvents.cs`
- `windows/src/Cue.Platform.Windows/Startup/SingleInstance.cs`
- `windows/src/Cue.Platform.Windows/Audio/ProcessLoopbackCapture.cs`
- `windows/src/Cue.Platform.Windows/Audio/WasapiMicCapture.cs`
- `windows/src/Cue.Platform.Windows/Audio/WindowsDualAudioCapture.cs`
- `windows/tests/Cue.Platform.Tests/Processes/JobObjectProcessLauncherTests.cs`
- `windows/tests/Cue.Platform.Tests/Startup/StartupTests.cs`
- `windows/tests/Cue.Platform.Tests/Audio/` (new unit test file if needed for lifecycle/disposal races)
- `plans/README.md` (status row update only)

**Out of scope**:
- `WindowsSystemEvents.OnPowerNotification` threading offload (plan 037).
- `EchoCancellationStage` / `AcousticEchoCanceller` (already verified in plan 028).
- `macos/` and `windows/spikes/`.

## Git workflow

- Branch: `win/032-handle-leaks-and-wasapi-lifecycle` from `main`
- Commit style: `fix(win-platform): fix wait-handle leaks/races and WASAPI teardown lifecycle (plan 032)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Eliminate Event handle leak and `Unregister(null)` races in `JobObjectProcessLauncher`, `WindowsSystemEvents`, and `SingleInstance`

1. In `windows/src/Cue.Platform.Windows/Processes/JobObjectProcessLauncher.cs`:
   - Add a private `sealed class ProcessWaitHandle : WaitHandle` that directly sets `SafeWaitHandle = process;` in its constructor (zero `CreateEvent` allocation). Replace `new ManualResetEvent(false) { SafeWaitHandle = process }` with `new ProcessWaitHandle(process)`.
   - Inside the `RegisterWaitForSingleObject` callback, bracket `PInvoke.GetExitCodeProcess` with `process.DangerousAddRef(ref added)` / `finally { if (added) process.DangerousRelease(); }` (catching `ObjectDisposedException` safely).
   - In `DisposeAsync()`:
     - Use a `using var timeoutCts = new CancellationTokenSource();` passed to `Task.Delay(TimeSpan.FromSeconds(5), timeoutCts.Token)` and cancel `timeoutCts` once `Task.WhenAny` completes so no 5 s timer lingers.
     - Unregister synchronously before disposing `_processSignal`:
       ```csharp
       using var unregistered = new ManualResetEvent(false);
       if (_registration.Unregister(unregistered))
       {
           unregistered.WaitOne(TimeSpan.FromSeconds(2));
       }
       _processSignal.Dispose();
       ```
2. In `windows/src/Cue.Platform.Windows/Detection/WindowsSystemEvents.cs` (`Watch.Release`):
   - Note that `Release()` can be called either from `Dispose()` or from inside `OnExited` (the wait callback itself!). Calling `Unregister(evt)` + `evt.WaitOne()` from *inside* the wait callback deadlocks because the callback hasn't returned yet.
   - Distinguish the two paths: pass `bool fromCallback` (or use `Registration?.Unregister(null)` only when `fromCallback == true` and dispose `Handle` safely after the callback returns — or better, track `Registration` and when `fromCallback` is `false` wait on `using var done = new ManualResetEvent(false); if (reg.Unregister(done)) done.WaitOne(TimeSpan.FromSeconds(2));` before `Handle.Dispose()`). Ensure `Release()` is idempotent via `Interlocked.Exchange`.
3. In `windows/src/Cue.Platform.Windows/Startup/SingleInstance.cs`:
   - In `Listen` and `Dispose`, unregister `_wait` synchronously with a `ManualResetEvent` (`if (wait.Unregister(done)) done.WaitOne(TimeSpan.FromSeconds(2));`) before calling `_showRequest.Dispose()`. Make `Dispose()` idempotent.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~JobObjectProcessLauncherTests|FullyQualifiedName~ProcessAndSystemEventsTests|FullyQualifiedName~StartupTests"
```
→ Exit 0, `Failed: 0`.

### Step 2: Fix `ProcessLoopbackCapture` event-handle ordering and COM cleanup

In `windows/src/Cue.Platform.Windows/Audio/ProcessLoopbackCapture.cs`:
1. In `RunLoop` (lines 137–202):
   - Declare `AutoResetEvent? evt = null;` *outside* the `try` block (alongside `client` and `capture`), and track `var started = false;` set right after `client.Start()`.
   - In `finally`, execute cleanup strictly in reverse acquisition order:
     1. If `started && client is not null`, call `try { client.Stop(); } catch (COMException) { }` (best effort).
     2. Release `capture` via `Marshal.ReleaseComObject(capture)`.
     3. Release `client` via `Marshal.ReleaseComObject(client)`.
     4. Only *after* `client` is stopped and released, call `evt?.Dispose()`.
2. In `Activate` (lines 372–395):
   - Always `Marshal.ReleaseComObject(op)` in a `finally` block once `ActivateAudioInterfaceAsync` has returned a non-null `op`.
   - In `ActivationHandler`, guard against timeout: mark the handler timed-out/abandoned under a lock when `Done.Wait(5s)` returns `false`; if `ActivateCompleted` fires later on an abandoned handler and receives a non-null `iface`, immediately call `Marshal.ReleaseComObject(iface)` instead of storing it leaked.
3. In `IsOtherRenderSessionActive` (lines 324–343):
   - Wrap each `sessions[i]` in `using var session = sessions[i];` (matching `WindowsAudioProcessInspector.cs:130`).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~RemoteGapFillerTests|FullyQualifiedName~RemoteSilenceMonitorTests"
```
→ Exit 0, `Failed: 0`.

### Step 3: Fix `WasapiMicCapture` open-failure leak/stall and `WindowsDualAudioCapture` `StartAsync`/`Stop` race

1. In `windows/src/Cue.Platform.Windows/Audio/WasapiMicCapture.cs`:
   - In `TryOpenOnce` (lines 176–196): dispose `device` on failure before `new WasapiCapture(...)` takes ownership (note: `WasapiCapture` disposes the passed `MMDevice` when `capture.Dispose()` runs; verify this in NAudio or dispose `device` only if `new WasapiCapture` throws).
   - Start recording (`capture.StartRecording()`) *before* publishing `_capture = capture` (or inside a `try/catch` that detaches handlers, disposes `capture`, and clears `_capture = null` if `StartRecording()` throws, also checking `_disposed` under `_gate` right after `StartRecording()` and stopping/disposing if `Dispose()` raced in).
   - Add a `ManualResetEventSlim _stopSignal = new(false);` signaled in `Dispose()`, and replace `Thread.Sleep(500 * attempt)` in the retry loop with `_stopSignal.Wait(500 * attempt)` so `Dispose()` wakes immediately instead of stalling up to 7.5 s. Dispose `_stopSignal` after `_openGate` completes.
2. In `windows/src/Cue.Platform.Windows/Audio/WindowsDualAudioCapture.cs`:
   - Track `private bool _disposed;` and `private int _generation;` under `_lock`.
   - At the start of `StartAsync`: capture `var gen = ++_generation;` under `_lock` (throwing `ObjectDisposedException` if `_disposed`) and detach any previous `_session` to dispose outside `_lock`.
   - After `session.StartNotifications()`, re-acquire `_lock`: if `_disposed || _generation != gen`, release `_lock`, call `session.Dispose()`, and throw `OperationCanceledException` (or `ObjectDisposedException` if disposed). Otherwise assign `_session = session`.
   - In `Stop()` and `Dispose()`: increment `_generation` (and set `_disposed = true` in `Dispose()`) under `_lock` while taking `_session` so any in-flight `StartAsync` sees the generation mismatch and disposes its session immediately instead of leaking it.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
dotnet format Cue.sln --verify-no-changes
```
→ 0 warnings, 0 errors, `Failed: 0`, `dotnet format` exits 0.

## Test plan

- In `windows/tests/Cue.Platform.Tests/Processes/JobObjectProcessLauncherTests.cs`:
  - Add a test launching and disposing 50 short-lived child processes (`--echo hi`) and asserting no unhandled exceptions and bounded Event/process cleanup.
  - Add a test disposing an active `JobProcess` immediately while the child is still running (exercising `Unregister(evt)` + `DangerousAddRef` teardown).
- In `windows/tests/Cue.Platform.Tests/Startup/StartupTests.cs`:
  - Add a test calling `SingleInstance.Listen(...)` twice and `Dispose()` twice (idempotency & clean `Unregister`).
- In `windows/tests/Cue.Platform.Tests/Audio/WindowsDualAudioCaptureDeviceTests.cs` (only if `Category=Device` tests are runnable on the executor's machine, verify they still pass; otherwise add a non-device unit test for `WindowsDualAudioCapture` `Dispose()` followed by `StartAsync` throwing `ObjectDisposedException` in `windows/tests/Cue.Platform.Tests/Audio/`).

## Done criteria

- [ ] `dotnet build Cue.sln -c Release --no-incremental` (from `windows/`) exits 0 with 0 warnings
- [ ] `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` exits 0 with `Failed: 0`
- [ ] `git grep -n "new ManualResetEvent(false) { SafeWaitHandle" windows/src/` returns no matches
- [ ] `git grep -n "Unregister(null)" windows/src/` returns no unsafe dispose-immediately-after sites (only callback-self-unregister in `WindowsSystemEvents` if used)
- [ ] `dotnet format Cue.sln --verify-no-changes` exits 0
- [ ] No files outside the in-scope list are modified (`git status`)
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- `WindowsSystemEvents.Watch.Release` deadlocks in `ProcessAndSystemEventsTests` because `Unregister(done)` was waited on from inside the `RegisterWaitForSingleObject` callback thread — fix the `fromCallback` distinction before proceeding; if unclear, stop and report.
- `WasapiCapture` in NAudio 3.3.0 has unexpected `MMDevice` ownership semantics (double-dispose exception) — check NAudio's disposal behavior via `WindowsDualAudioCaptureDeviceTests` or inspect before altering `device` disposal.
- Any cited code block in "Current state" does not match the live file.

## Maintenance notes

- After this plan lands, re-running the plan 029 real-CLI soak (`pwsh windows/QA/soak.ps1 -RealCli -HandleTypes -Minutes 120`) should show tighter Event handle floors because `JobProcess` no longer leaks an OS Event per CLI invocation.
- Keep `ProcessLoopbackCapture`'s `finally` order (`Stop` -> `ReleaseComObject(capture)` -> `ReleaseComObject(client)` -> `evt.Dispose()`) intact in any future WASAPI refactor.
