# Plan 037: Fix speech-pipeline bounds/disposal, Win32 callback safety, power-thread offload, and multi-exe call ancestry

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/src/Cue.Speech/ChannelPipeline.cs windows/src/Cue.Speech/SherpaTranscriptionEngine.cs windows/src/Cue.Speech/Models/ModelManager.cs windows/src/Cue.Platform.Windows/Detection/WindowsSystemEvents.cs windows/src/Cue.Core/Audio/CallDetector.cs windows/src/Cue.Platform.Windows/Detection/WindowTitleReader.cs windows/src/Cue.Platform.Windows/Windowing/ScreenPlacement.cs windows/src/Cue.Platform.Windows/Detection/ProcessTree.cs windows/src/Cue.Platform.Windows/Audio/WindowsAudioOutputRouteMonitor.cs`
> If any in-scope file changed since this plan was written, compare the
> "Current state" excerpts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P2
- **Effort**: M
- **Risk**: LOW
- **Depends on**: plans/032-handle-leaks-and-wasapi-lifecycle.md
- **Category**: bug
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

Several platform and speech-layer defects pose crash, memory-leak, or detection-failure risks under real Windows workloads:
1. `ChannelPipeline._chunks` is unbounded (flagged in `PARITY_REPORT.md:236`: grows ~3.8 MB/min if decoding lags real time on a CPU-throttled laptop). `SherpaTranscriptionEngine.DisposeAsync` uses an unsynchronized `bool _disposed` set *after* `StopAllAsync()`, allowing concurrent `DisposeAsync` or `StartChannelAsync` calls to leak native ONNX recognizers or throw `ObjectDisposedException`, and partial init leaks `vad`/`online` on exceptions. `ModelManager.Dispose` disposes `_gates` `SemaphoreSlim`s while active downloads may still hold them.
2. `WindowsSystemEvents.OnPowerNotification` invokes `WillSleep`/`DidWake` synchronously on the OS suspend/resume callback thread — which enters global `CallMonitoringGate.Instance` and blocks on COM MTA WASAPI enumeration (`CaptureSnapshot().GetAwaiter().GetResult()`), risking power-broadcast timeouts or deadlocks. Meanwhile `CallDetector.WatchTrackedProcesses` calls `WatchProcess` (Toolhelp32 snapshot + `OpenProcess`) while holding `CallMonitoringGate.Instance`.
3. `[UnmanagedCallersOnly]` Win32 callbacks in `WindowTitleReader.OnWindow` and `ScreenPlacement.Collect` have no `try/catch` (any managed exception triggers immediate CLR FailFast).
4. `Detection/ProcessTree` allocates `new char[32768]` (64 KB) on every PID lookup, and `ProcessAncestry.FindRoot` stops climbing as soon as `parent.ExeName != node.ExeName` — so Zoom/Webex audio sessions running in helpers (`aomhost64.exe`, `cpthost.exe`, `airhost.exe`) never climb up to `zoom.exe`, breaking meeting window title lookup and instant quit detection. Also `WindowsAudioOutputRouteMonitor` refreshes on every property change of every audio endpoint.

## Current state

- `windows/src/Cue.Speech/ChannelPipeline.cs:39-40`:
  ```csharp
  private readonly Channel<float[]> _chunks = Channel.CreateUnbounded<float[]>(
      new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
  ```
- `windows/src/Cue.Speech/SherpaTranscriptionEngine.cs:182-211, 245-261`:
  - `DisposeAsync()` checks `if (_disposed) return;`, awaits `StopAllAsync()`, awaits `_loadGate`, sets `_disposed = true`, then disposes `_loadGate` and `_channelGate`.
  - `CreateProcessor` (lines 246–247): if `new StreamingProcessor(...)` throws, native `vad` is leaked.
  - `Load` (lines 259–261): if `File.ReadAllLines(...)` throws, native `online` is leaked.
- `windows/src/Cue.Speech/Models/ModelManager.cs:161-172` — `Dispose()` calls `gate.Dispose()` on every entry in `_gates.Values` without waiting for active downloads.
- `windows/src/Cue.Platform.Windows/Detection/WindowsSystemEvents.cs:133-183` — `OnPowerNotification` calls `HandlePowerBroadcast` -> `WillSleep?.Invoke` / `DidWake?.Invoke` directly on the OS power callback thread.
- `windows/src/Cue.Core/Audio/CallDetector.cs:735-751` — `WatchTrackedProcesses` calls `_systemEvents.WatchProcess(pid)` while holding `CallMonitoringGate.Instance`.
- `windows/src/Cue.Platform.Windows/Detection/WindowTitleReader.cs:36-63` & `windows/src/Cue.Platform.Windows/Windowing/ScreenPlacement.cs:143-149` — `[UnmanagedCallersOnly]` methods with no `try/catch`.
- `windows/src/Cue.Platform.Windows/Detection/ProcessTree.cs:52-72, 116-126` — `FindRoot` stops when `parent.Node.ExeName != node.ExeName`; `Query` allocates `new char[32768]`.
- `windows/src/Cue.Platform.Windows/Audio/WindowsAudioOutputRouteMonitor.cs:68,98-125` — `PropertyValueChanged` triggers `RequestRefresh()` unconditionally for every endpoint and property key.

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Build | `dotnet build Cue.sln -c Release` | exit 0, 0 warnings, 0 errors |
| Speech & Detection tests | `dotnet test Cue.sln -c Release --no-build --filter "FullyQualifiedName~SpeechPipelineTests\|FullyQualifiedName~ModelManagerTests\|FullyQualifiedName~ProcessAndSystemEventsTests\|FullyQualifiedName~CallDetectorWindowsTests\|FullyQualifiedName~ScreenPlacementTests"` | all pass, `Failed: 0` |
| Full CI test suite | `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Format check | `dotnet format Cue.sln --verify-no-changes` | exit 0 |

## Scope

**In scope**:
- `windows/src/Cue.Speech/ChannelPipeline.cs`
- `windows/src/Cue.Speech/SherpaTranscriptionEngine.cs`
- `windows/src/Cue.Speech/Models/ModelManager.cs`
- `windows/src/Cue.Platform.Windows/Detection/WindowsSystemEvents.cs`
- `windows/src/Cue.Core/Audio/CallDetector.cs`
- `windows/src/Cue.Platform.Windows/Detection/WindowTitleReader.cs`
- `windows/src/Cue.Platform.Windows/Windowing/ScreenPlacement.cs`
- `windows/src/Cue.Platform.Windows/Detection/ProcessTree.cs`
- `windows/src/Cue.Platform.Windows/Audio/WindowsAudioOutputRouteMonitor.cs`
- `windows/tests/Cue.Platform.Tests/Speech/SpeechPipelineTests.cs`
- `windows/tests/Cue.Platform.Tests/Speech/ModelManagerTests.cs`
- `windows/tests/Cue.Platform.Tests/Detection/ProcessAndSystemEventsTests.cs`
- `plans/README.md` (status row update only)

**Out of scope**:
- `SherpaIdleSoakTests.cs` / model manifest URLs (unchanged).
- `WindowsSystemEvents.Watch.Release` handle unregister (handled in plan 032).
- `macos/` and `windows/spikes/`.

## Git workflow

- Branch: `win/037-speech-detection-and-win32-callback-reliability` from `main`
- Commit style: `fix(win): bound speech queue, harden disposal/Win32 callbacks, climb same-family ancestry (plan 037)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Bound `ChannelPipeline._chunks` and harden `SherpaTranscriptionEngine` & `ModelManager` disposal

1. In `windows/src/Cue.Speech/ChannelPipeline.cs`:
   - Replace `Channel.CreateUnbounded<float[]>` with `Channel.CreateBounded<float[]>(new BoundedChannelOptions(300) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest })` (300 chunks = 30 seconds of audio).
   - Provide an optional `Action<int>? onDropped` callback or count drops (detectable when `TryWrite` or bounded capacity evicts, or use `Channel.CreateBounded<float[]>(..., itemDropped: _ => ...)` available in .NET 10 `Channel.CreateBounded`!) and log throttled warnings from `SherpaTranscriptionEngine` if chunks are ever dropped.
2. In `windows/src/Cue.Speech/SherpaTranscriptionEngine.cs`:
   - Replace `bool _disposed` with `private int _disposed;` checked via `Volatile.Read(ref _disposed) != 0` and claimed atomically at the top of `DisposeAsync()` via `if (Interlocked.Exchange(ref _disposed, 1) != 0) return;`.
   - Re-check `Volatile.Read(ref _disposed) != 0` *after* acquiring `_loadGate` and `_channelGate` in `LoadAsync` and `StartChannelAsync` (throwing `ObjectDisposedException` without loading native recognizers).
   - In `DisposeAsync()`: acquire both `_channelGate` and `_loadGate` cleanly while tearing down active channels and native `_online`/`_offline`, and avoid disposing `SemaphoreSlim`s while another waiter could still be in `finally { gate.Release(); }` (or keep them until GC — `SemaphoreSlim` without `.AvailableWaitHandle` holds zero OS kernel handles!).
   - In `CreateProcessor` (lines 246–248) and `Load` (lines 259–261): wrap construction in `try/catch` to `vad?.Dispose()` / `online.Dispose()` on any exception.
3. In `windows/src/Cue.Speech/Models/ModelManager.cs` (`Dispose`, lines 161–172):
   - Remove the `foreach (var gate in _gates.Values) gate.Dispose();` loop (since `ModelManager` never accesses `gate.AvailableWaitHandle`, `SemaphoreSlim` allocates no OS kernel handle, and disposing it while `DownloadAsync` is in flight throws `ObjectDisposedException` on `gate.Release()`). Keep `_http.Dispose()` when `_ownsHttp` is true.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~SpeechPipelineTests|FullyQualifiedName~ModelManagerTests"
```
→ Exit 0, `Failed: 0`.

### Step 2: Offload Win32 power callbacks and Toolhelp32 watch lookups off locks; guard `[UnmanagedCallersOnly]`

1. In `windows/src/Cue.Platform.Windows/Detection/WindowsSystemEvents.cs`:
   - Add a serialized single-reader `Channel<Action>` (or `Task` queue) drained on the thread pool so `HandlePowerBroadcast` records `_suspendedAt` under `_gate` and enqueues `() => WillSleep?.Invoke(now)` / `() => DidWake?.Invoke(now, elapsed)` — returning immediately on the OS power callback thread while strictly preserving Sleep-before-Wake ordering. Complete/stop the queue in `Dispose()`.
   - Make sure existing synchronous unit tests in `ProcessAndSystemEventsTests.cs` that call `HandlePowerBroadcast` wait cleanly or provide a test seam / drain method if tests assert synchronously right after `HandlePowerBroadcast`. (Read `ProcessAndSystemEventsTests.cs` before editing!)
2. In `windows/src/Cue.Core/Audio/CallDetector.cs` (`WatchTrackedProcesses`, lines 735–751):
   - Collect the list of PIDs to watch under `CallMonitoringGate.Instance`, release the lock, and call `_systemEvents.WatchProcess(pid)` outside the lock (or inspect callers of `WatchTrackedProcesses` to ensure invoking `WatchProcess` after releasing the gate preserves state invariants).
3. In `windows/src/Cue.Platform.Windows/Detection/WindowTitleReader.cs` (`OnWindow`, lines 36–63) and `windows/src/Cue.Platform.Windows/Windowing/ScreenPlacement.cs` (`Collect`, lines 143–149):
   - Wrap the entire `[UnmanagedCallersOnly]` body in `try { ... } catch { return 0; }` so no managed exception can ever cross the native boundary and trigger CLR FailFast. In `OnWindow`, also guard `length <= 0 || length > 32_768`.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~ProcessAndSystemEventsTests|FullyQualifiedName~ScreenPlacementTests"
```
→ Exit 0, `Failed: 0`.

### Step 3: Climb same-family ancestors in `Detection/ProcessTree`, remove 64 KB per-PID allocation, and filter route-monitor property events

1. In `windows/src/Cue.Platform.Windows/Detection/ProcessTree.cs`:
   - In `ProcessAncestry.FindRoot` (lines 52–72): continue climbing while `parent.Node.ExeName == node.ExeName` **OR** `(AppFamilies.Match(node.ExeName) is { } fam && AppFamilies.Match(parent.Node.ExeName)?.Id == fam.Id)` so Zoom/Webex audio helpers (`aomhost64.exe`, `cpthost.exe`, `airhost.exe`) resolve up to `zoom.exe` / `ciscoCollabHost.exe`.
   - In `ProcessTree.Query` (lines 116–126): try `stackalloc char[512]` first; only rent from `ArrayPool<char>.Shared` on `ERROR_INSUFFICIENT_BUFFER` (122), returning the rented buffer in `finally`.
2. In `windows/src/Cue.Platform.Windows/Audio/WindowsAudioOutputRouteMonitor.cs`:
   - Store the current default render endpoint ID (`_currentDeviceId`), and in `PropertyValueChanged` ignore notifications unless `e.DeviceId` matches `_currentDeviceId` (or `_currentDeviceId` is null) AND the property key matches `PKEY_AudioEndpoint_FormFactor` or `PKEY_Device_FriendlyName` (compare `PropertyKey` formatId + propertyId).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
dotnet format Cue.sln --verify-no-changes
```
→ 0 warnings, 0 errors, `Failed: 0`, `dotnet format` exits 0.

## Test plan

- `SpeechPipelineTests.cs`:
  - Feeding >300 chunks into `ChannelPipeline` with a blocked/slow `IChannelProcessor` bounds queue depth without OOM and invokes drop tracking.
  - Calling `SherpaTranscriptionEngine.DisposeAsync()` concurrently twice succeeds without throwing `ObjectDisposedException`.
- `ModelManagerTests.cs`:
  - Calling `ModelManager.Dispose()` while a download is active (cancelled) does not throw `ObjectDisposedException` from `SemaphoreSlim.Release()`.
- `ProcessAndSystemEventsTests.cs`:
  - `ProcessAncestry.FindRoot` climbs `aomhost64.exe` -> `zoom.exe` and `cpthost.exe` -> `zoom.exe` (same `AppFamily`), while still stopping at unrelated parents (`explorer.exe` -> `zoom.exe` stops at `zoom.exe`).
  - `HandlePowerBroadcast` dispatches `WillSleep` then `DidWake` asynchronously in order (not on the calling thread).

## Done criteria

- [ ] `dotnet build Cue.sln -c Release --no-incremental` (from `windows/`) exits 0 with 0 warnings
- [ ] `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` exits 0 with `Failed: 0`, including all new speech/detection tests
- [ ] `git grep -n "CreateUnbounded" windows/src/Cue.Speech/` returns no matches
- [ ] `dotnet format Cue.sln --verify-no-changes` exits 0
- [ ] No files outside the in-scope list are modified (`git status`)
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- `CallDetector.WatchTrackedProcesses` cannot safely release `CallMonitoringGate.Instance` because a caller holds the lock across multiple operations — report the exact call chain so the lock boundary can be redesigned cleanly.
- `ProcessAncestry.FindRoot` climbing same-family ancestors breaks an existing `ProcessAndSystemEventsTests` case — inspect the case and report.
- Any cited code block in "Current state" does not match the live file.

## Maintenance notes

- Every future `[UnmanagedCallersOnly]` callback in `Cue.Platform.Windows` must have a top-level `try/catch` to prevent CLR FailFast.
- If `AppFamilies.cs` adds new multi-process meeting apps, `ProcessAncestry.FindRoot` will automatically resolve their helpers to the main executable as long as both match the same `AppFamily.Id`.
