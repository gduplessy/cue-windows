# Plan 015: Define Core audio contracts and build the Windows dual-channel capture layer

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Audio/DualAudioCaptureManager.swift Sources/CueCore/Audio/MicrophoneCapture.swift Sources/CueCore/Audio/ProcessAudioTap.swift Sources/CueCore/Audio/LockFreeRingBuffer.swift Sources/CueCore/Audio/AudioOutputRouteMonitor.swift Sources/CueCore/Transcription/TranscriptionEngine.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: L
- **Risk**: HIGH
- **Depends on**: plans/002-spike-audio-capture.md, plans/008-port-logger-and-text-heuristics.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

The orchestrator, transcription engine, echo canceller, and call-end monitor all consume audio. On macOS
they exchange `AVAudioPCMBuffer` streams; Windows has no such type. This plan defines small platform-neutral
audio contracts in `Cue.Core` (so the orchestrator stays testable without hardware) and implements them on
Windows with WASAPI mic capture and process loopback, applying what the plan-002 spike proved.

## Spike 002 decisions (binding; evidence in `windows/spikes/AudioCaptureSpike/FINDINGS.md`)

Spike verdict: **GO** for WASAPI process loopback in `EXCLUDE_TARGET_PROCESS_TREE` mode on Cue's own PID as the
remote channel (FINDINGS "Go/no-go"). Measured on Windows 11 Pro 26100 x64, .NET SDK 10.0.404, BT WH-1000XM3
(A2DP render 44.1 kHz + HFP mic 16 kHz). Everything below is already decided; do not re-open it.

- **Remote API** (FINDINGS "Observations", "Step 2 verification"): `ActivateAudioInterfaceAsync("VAD\\Process_Loopback", IID_IAudioClient, PROPVARIANT{VT_BLOB → AUDIOCLIENT_ACTIVATION_PARAMS{PROCESS_LOOPBACK, {TargetProcessId = Environment.ProcessId, PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE}}})`, called from a dedicated **MTA** thread; completion handler implements `IActivateAudioInterfaceCompletionHandler` **and** `IAgileObject`. Activation takes ~50–80 ms. Use the hand-rolled CsWin32 path from the spike (`windows/spikes/AudioCaptureSpike/ProcessLoopbackCapture.cs`: `Activate()`, `ActivationHandler`, `Run()`, `Loop()`), not NAudio 3.3's `WithProcessLoopback` wrapper: the spike proved the CsWin32 path and it exposes the per-packet QPC position needed for gap fill (below).
- **Remote format**: do **not** call `GetMixFormat` (unsupported on process-loopback clients). `Initialize(SHARED, LOOPBACK | EVENTCALLBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY (= 0x88060000), hnsBufferDuration = 1_000_000 (100 ms), 0, WAVEFORMATEX{IEEE_FLOAT, 2 ch, 48000 Hz, 32-bit})`. Result: `bufferFrames=480` (10 ms packets). `AUTOCONVERTPCM` resamples the 44.1 kHz render mix to 48 kHz in the engine; the remote format is fixed at 48 kHz regardless of endpoint. Downmix stereo → mono in the loop (`0.5f * (L + R)`); treat `AUDCLNT_BUFFERFLAGS_SILENT` packets as zeros.
- **Remote stream is not continuous** (FINDINGS row 6, "Observations"): when the source app pauses (or nothing renders), process loopback delivers **no packets** — not silent packets — and sets **no** `DATA_DISCONTINUITY` flag. In 180 s the spike lost ~0.8 s this way at a Chrome stream change. Production must timestamp every packet with the QPC position from `IAudioCaptureClient::GetBuffer` (`pu64QPCPosition`, 100 ns units) and zero-fill gaps so the remote channel stays time-aligned with the mic (see Step 3). The spike passes null for these out-params; this is new code.
- **Mic API/format**: NAudio `WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 100)` on `GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)`, shared-mode mix format (whatever the device gives), downmixed to mono float32. Reuse `Downmix` from `windows/spikes/AudioCaptureSpike/MicRecorder.cs` (handles IEEE float, Extensible-float, 32/24/16-bit PCM). The native rate varies by device (16 kHz BT HFP vs 44.1/48 kHz wired/USB) and can change across a re-open.
- **Sample rates / resampling**: this plan does **not** resample. Each `AudioFrame` carries its own `SampleRate` (remote always 48000; mic = device rate, may change after a re-open). Consumers resample once at their boundary: STT to 16 kHz (plan 020), AEC aligns mic/reference itself (plan 016). Rationale: FINDINGS "Format to standardize on" (16 kHz pipeline avoids upsampling BT HFP audio).
- **Device notifications**: NAudio 3.x made `IMMNotificationClient` internal; use `MMDeviceEnumerator.CreateNotificationClient(false)` and its events (pattern in `windows/spikes/AudioCaptureSpike/DeviceWatcher.cs`). **Never do audio work on the notification thread** (it holds an audio-service lock); hop to the thread pool.
- **Re-activation strategy** (FINDINGS "Re-activation strategy for rows 3–5"):
  - Remote: any `COMException` from `GetNextPacketSize`/`GetBuffer`/`ReleaseBuffer` is fatal for that client → stop, release both COM objects, re-activate a new process-loopback client. Backoff: 200 ms, then 250 ms × attempt, max 5 attempts, then surface an error state. Watchdog: no capture event for > 2 s **while another render session is active** (enumerate sessions as `DeviceWatcher.LogSessions` does) → re-activate. Do **not** tear down on `OnDefaultDeviceChanged(Render)`; only log it (process loopback is a virtual device not bound to an endpoint). Still fire `onAudioRouteOrConfigChanged`.
  - Mic: re-open on `OnDefaultDeviceChanged(Capture, Console)` (debounced ~300 ms, off the notification thread) and on `RecordingStopped` with a non-null exception. Re-resolve the default endpoint every time. Retry 5 attempts with linear backoff (spike: 500 ms × attempt); no capture endpoint → "no microphone" state, retry on `OnDeviceAdded`.
  - Spike gotcha (`MicRecorder.Open`): stop/dispose the old `WasapiCapture` **outside** your lock — NAudio's `Dispose` joins the capture thread, which may be blocked in `DataAvailable` waiting on the same lock. Do not `Thread.Sleep` while holding the lock in production.
- **Self-exclusion evidence** (FINDINGS "Step 2 verification", row 1): 440 Hz self-tone played by the capturing process measured −0.3 dB and +1.6 dB (bin vs ±20/40/60/80 Hz neighbors) in `remote.wav` = absent; the same detector measured +33.0 dB and +46.8 dB for a tone from a separate process = present. Absence ≈ 0 dB (±3); a pure tone ≈ +30 to +47 dB; `PRESENT` threshold +20 dB. Exclusion covers the whole process tree: **any child process of Cue (e.g. a tone player launched by a test) is also excluded**.
- **Measured numbers** (row 6, 180 s): remote 99.3 % of expected frames, 0 discontinuities, 0 errors, 0 re-activations; mic 16 kHz full rate, 0 errors; working set 30.1 → 47.5 MB, plateau after warm-up (managed heap 3–7 MB).
- **Bluetooth**: opening a BT headset's HFP mic forces the headset into hands-free mode (16 kHz mono mic, degraded playback). Inherent to BT Classic; matches macOS. Both channels still ran at full rate with no device notifications (row 4 partial evidence).
- **HRESULTs to map** (FINDINGS "HRESULTs production must handle"; name table in `ProcessLoopbackCapture.HResultName`):

  | HRESULT | Name | Handling |
  |---|---|---|
  | `0x88890004` | `AUDCLNT_E_DEVICE_INVALIDATED` | re-open mic / re-activate remote |
  | `0x88890026` | `AUDCLNT_E_RESOURCES_INVALIDATED` | re-open / re-activate |
  | `0x88890010` | `AUDCLNT_E_SERVICE_NOT_RUNNING` | readiness error "Windows Audio service not running", retry later |
  | `0x80070005` | `E_ACCESSDENIED` | mic privacy off (expected, unverified) → readiness hint "Settings > Privacy > Microphone" |
  | `0x88890008` | `AUDCLNT_E_UNSUPPORTED_FORMAT` | only if `AUTOCONVERTPCM` is dropped — keep it; fallback 44.1 kHz |
  | `0x80004001` / `0x80070057` | `E_NOTIMPL` / `E_INVALIDARG` | activation on pre-19041 or non-MTA thread — require build ≥ 19041, activate from MTA |
  | `0x80070490` | `E_NOTFOUND` | no capture endpoint → "no microphone" state, retry on `OnDeviceAdded` |

- **Mic privacy pre-flight**: the consent registry (`HKCU\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone` + `\NonPackaged` for desktop apps; see `LogMicPrivacy` in `windows/spikes/AudioCaptureSpike/Program.cs`) can be read as a readiness hint without opening the device. Loopback is not covered by mic consent.
- **Packages**: NAudio **3.3.0** (solution-wide choice; plan 017 must use the same, replacing spike 006's `NAudio.Wasapi` 2.2.1) and `Microsoft.Windows.CsWin32` **0.3.371**. NAudio 3.x marks `WasapiCapture` `[Obsolete]` (CS0618) in favor of `WasapiRecorderBuilder`; with `TreatWarningsAsErrors=true` (plan 001), suppress CS0618 with a scoped `#pragma warning disable CS0618` + comment in the one mic file only — `WasapiCapture` is the proven path, `WasapiRecorder` was not exercised by the spike.

## Current state

### Repository facts (apply to every Windows-port plan)

- This repo is `gduplessy/cue-windows`, an unofficial Windows port of the MIT-licensed macOS app `maccman/cue`. The only git remote is `origin` = `https://github.com/gduplessy/cue-windows.git`. Never add `maccman/cue` as a remote you push to.
- The macOS app is Swift 6.2 (SwiftPM): `Sources/CueCore` (logic), `Sources/CueApp` (UI), `Tests/CueCoreTests` (177 Swift Testing `@Test`s). These upstream files are the **behavioral spec** for the port. They must stay byte-for-byte untouched so upstream merges never conflict.
- All Windows code lives under `windows/` (C# / .NET 10, WPF). Layout:
  - `windows/Cue.sln`
  - `windows/src/Cue.Core/` — `net10.0`, pure logic ported 1:1 from `Sources/CueCore`, no Windows APIs
  - `windows/src/Cue.Platform.Windows/` — `net10.0-windows`, Win32/WASAPI/process/OS integration
  - `windows/src/Cue.Speech/` — speech-to-text engine adapters
  - `windows/src/Cue.App/` — WPF app (tray, HUD, settings)
  - `windows/tests/Cue.Core.Tests/` — xUnit port of the Swift tests
  - `windows/tests/Cue.Platform.Tests/` — tests needing real devices; tagged `[Trait("Category","Device")]` and excluded from CI
  - `windows/spikes/` — throwaway Phase-0 console experiments (not in the main solution build)
- Background design doc: `docs/WINDOWS_PORT_PLAN.md` (sections cited as §N). This plan is authoritative for this task if they disagree.

### Porting conventions (Swift → C#)

- **Names stay 1:1** so future upstream diffs port mechanically: Swift type `CallEndStateMachine` → C# `CallEndStateMachine`; members become PascalCase (`selectBestMeeting` → `SelectBestMeeting`, `isFinal` → `IsFinal`). Enum cases → PascalCase enum members. Keep one C# file per Swift file, same base name, in a folder mirroring `Sources/CueCore/<Folder>/`. Namespace `Cue.Core.<Folder>` (e.g. `Cue.Core.Audio`).
- Swift `struct` with value semantics → C# `record struct` or `sealed record` (use `record struct` for small hot-path values, `sealed record` otherwise). Swift `mutating func` on a value type → keep the type a `struct` and mutate in place, or return a new instance — match how the Swift caller uses it.
- Swift `actor` → `sealed class` that serializes access with a private `SemaphoreSlim(1,1)` (async methods) or `lock` (sync methods). Swift `async throws` → `Task<T>` + exceptions. `Sendable` closures → `Action<T>` / `Func<T>`.
- Swift `Codable` → `System.Text.Json` with `JsonSerializerDefaults.Web` (camelCase) so the JSON field names match the Swift ones exactly. Missing keys must decode to the same defaults the Swift `init(from:)` uses — read the Swift decoder for each type, not just the property defaults.
- `Date` → `DateTimeOffset`; `TimeInterval` → `double` seconds (keep units identical to Swift; do not switch to `TimeSpan` in ported logic). Inject time as a parameter wherever Swift does (`at now: Date`) — never call `DateTimeOffset.Now` inside logic Swift receives as a parameter.
- Regex: Swift `NSRegularExpression`/`Regex` → `System.Text.RegularExpressions.Regex` with `RegexOptions.CultureInvariant`; string comparisons use `StringComparison.Ordinal`/`OrdinalIgnoreCase` unless Swift uses locale-aware APIs.
- Every C# file ported from Swift starts with: `// Ported from Sources/CueCore/<path>.swift @ upstream 3c93cab` — the sync process (§7 of the design doc) relies on this header.
- **Tests**: each Swift `@Suite` becomes one xUnit test class in `windows/tests/Cue.Core.Tests/<SameFileName>.cs`. Each `@Test("description") func name()` becomes `[Fact(DisplayName = "description")] public void Name()` (or `async Task`). Port assertions one-for-one (`#expect(a == b)` → `Assert.Equal(b, a)`); do not weaken, merge, or drop assertions. If a Swift test is impossible on Windows (macOS-only API), port it as `[Fact(Skip = "macOS-only: <reason>")]` and add a Windows-equivalent test next to it when the plan says so.

- Plan 002's output is `windows/spikes/AudioCaptureSpike/FINDINGS.md` (Go/no-go: **GO**). Its decisions are summarized in "Spike 002 decisions" above and are binding; read the FINDINGS sections cited there when you need the raw evidence. The spike code (`windows/spikes/AudioCaptureSpike/*.cs`, ~900 lines) is the starting point for Step 3 — copy and clean up, do not reference the spike project.
- Swift reference:
  - `DualAudioCaptureManager.swift:40-48`:
    ```swift
    public func start(captureMic: Bool = true, captureSystemAudio: Bool = true,
        onMicLevel: (@Sendable (Float) -> Void)? = nil, onRemoteLevel: (@Sendable (Float) -> Void)? = nil,
        onRemoteSilentWarning: (@Sendable (Bool) -> Void)? = nil,
        onAudioRouteOrConfigChanged: (@Sendable () -> Void)? = nil) async throws -> DualAudioStreams
    public func stop()
    ```
    `DualAudioStreams` = `micStream`, `remoteStream` (`AsyncStream<AVAudioPCMBuffer>?`).
  - `LockFreeRingBuffer.swift` (107) — `LockFreeAudioRingBuffer(minimumCapacity:)`, `write(_:count:) -> Int`, `read(into:maxCount:) -> Int`, `clear()`, `reset()`; single-producer/single-consumer.
  - `AudioOutputRouteMonitor.swift` — `AudioOutputRouteInfo`, `isLikelyHeadphones(…)` name/transport heuristic (line 147), `start(onChange:)`, `queryCurrentDefaultOutputRoute()`.
  - `ProcessAudioTap.swift` — remote-silence warning: if the tap delivers only zeros for a while, `onRemoteSilentWarning(true)`.
  - `TranscriptionEngine.swift` — `startChannel(_:audioStream:onUpdate:)`, `updateVocabulary(_:)`, `stopAll()`.

Contracts to create in `Cue.Core/Audio/AudioContracts.cs`:
```csharp
public readonly record struct AudioFrame(ReadOnlyMemory<float> Samples, int SampleRate, DateTimeOffset CapturedAt); // mono; SampleRate may change between frames of the same stream (mic re-open)
public sealed record DualAudioStreams(ChannelReader<AudioFrame>? Mic, ChannelReader<AudioFrame>? Remote);
public interface IDualAudioCapture {
    Task<DualAudioStreams> StartAsync(bool captureMic = true, bool captureSystemAudio = true,
        Action<float>? onMicLevel = null, Action<float>? onRemoteLevel = null,
        Action<bool>? onRemoteSilentWarning = null, Action? onAudioRouteOrConfigChanged = null,
        CancellationToken ct = default);
    void Stop();
}
public interface IAudioOutputRouteMonitor { AudioOutputRouteInfo Current { get; } void Start(Action<AudioOutputRouteInfo>? onChange); void Stop(); }
```
And `Cue.Core/Transcription/TranscriptionEngine.cs`: `TranscriptionUpdate` record + `ITranscriptionEngine { string Name; Task StartChannelAsync(AudioChannel, ChannelReader<AudioFrame>, Action<TranscriptionUpdate>, CancellationToken); Task UpdateVocabularyAsync(IReadOnlyList<string>); Task StopAllAsync(); }`.
Channels are bounded (`BoundedChannelOptions(capacity: 200) { FullMode = DropOldest, SingleWriter = true, SingleReader = true }`) — mirrors the bounded Swift streams.

Windows implementation (`Cue.Platform.Windows/Audio/`):
- `WasapiMicCapture` (NAudio `WasapiCapture`, shared mode, event sync, 100 ms buffer; from spike `MicRecorder.cs`), downmix to mono float at the device rate. Owns its own re-open logic (default-capture change, `RecordingStopped` error) per "Spike 002 decisions".
- `ProcessLoopbackCapture` (CsWin32 interop from spike `ProcessLoopbackCapture.cs`; `EXCLUDE_TARGET_PROCESS_TREE` on `Environment.ProcessId`; explicit 48 kHz float32 stereo + `AUTOCONVERTPCM | SRC_DEFAULT_QUALITY`; dedicated MTA thread; re-activation with backoff + 2 s watchdog; QPC timestamps + gap zero-fill). Takes the `PROCESS_LOOPBACK_MODE` as an `internal` constructor parameter (default exclude) so the device test can run an include-mode control.
- `RemoteGapFiller` (pure, no COM; unit-testable): given each packet's QPC position (100 ns) and frame count at 48 kHz, emits zeros for any gap > 10 ms (one packet) between the expected and actual position before the packet; also emits zeros when the capture wait times out (no packets for ≥ 100 ms) so the remote reader keeps flowing in wall-clock time while nothing renders. Cap a single fill at 5 s; after a re-activation, reset the expected position (fill the re-activation gap once, from the last emitted position to the first new packet).
- Timestamps: one session anchor (`DateTimeOffset.UtcNow` + `Stopwatch.GetTimestamp()` captured together at `StartAsync`) converts QPC to `CapturedAt`. Remote: packet QPC from `GetBuffer`. Mic: NAudio exposes no device position — use `Stopwatch.GetTimestamp()` at `DataAvailable` minus the buffer's duration (approximation; document it in a code comment).
- `WindowsDualAudioCapture : IDualAudioCapture` — both captures, level callbacks (RMS per 100 ms; reuse `ChannelMeter.cs`), remote-silence warning (all-zero — including zero-filled gaps — for ≥ 5 s while a call is active → `true`; recovers → `false`), and device notifications via `MMDeviceEnumerator.CreateNotificationClient(false)` → mic re-open / log-only for render default change + `onAudioRouteOrConfigChanged`. Note: because loopback delivers no packets while nothing renders, the silence warning fires whenever no other app is playing audio; this matches the macOS tap (which delivers zeros in that case).
- `WindowsAudioOutputRouteMonitor : IAudioOutputRouteMonitor` — headphone decision from `PKEY_AudioEndpoint_FormFactor` (`Headphones`, `Headset` → headphones; `Speakers`, `LineLevel`, … → loudspeakers); if unknown, fall back to the ported Swift `isLikelyHeadphones` name heuristic. Flag Bluetooth Hands-Free endpoints (`PKEY_AudioEndpoint_FormFactor == Headset` with BTHHFENUM in the device instance path) as `IsBluetoothHandsFree`. (Not exercised by the spike. Spike-observed endpoint names for one BT headset: render `Headphones (WH-1000XM3)` = A2DP, capture `Headset (WH-1000XM3)` = HFP; use these to sanity-check the property values on a BT device.)
- Readiness: map the HRESULT table in "Spike 002 decisions" to a small `AudioCaptureReadiness` result (`Ready`, `MicPrivacyDenied`, `NoMicrophone`, `AudioServiceNotRunning`, `UnsupportedOs`) carried by an `AudioCaptureException` thrown from `StartAsync` when a requested channel cannot start (mirrors Swift `start` throwing). Errors after start (re-activation gave up) are logged and reported through `onAudioRouteOrConfigChanged`; the reader simply stops receiving frames.

Tests to port: `Tests/CueCoreTests/AudioAndDetectorTests.swift` lines 10 and 38 (ring buffer), 587 (`isLikelyHeadphones`) → `AudioAndDetectorTests.cs`.

## Commands you will need

| Purpose | Command (run from repo root) | Expected on success |
|---|---|---|
| SDK present | `dotnet --list-sdks` | a line starting `10.` |
| Build | `dotnet build windows/Cue.sln -c Debug` | `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` |
| Tests | `dotnet test windows/Cue.sln --filter "Category!=Device"` | `Passed!` with `Failed: 0` |
| One test class | `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~<ClassName>"` | `Failed: 0` |
| Format check | `dotnet format windows/Cue.sln --verify-no-changes` | exit code 0 |
| Upstream untouched | `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` | empty output |


## Scope

**In scope**: `windows/src/Cue.Core/Audio/{AudioContracts,LockFreeRingBuffer,AudioOutputRouteMonitor}.cs` (the last: model + static heuristic only), `windows/src/Cue.Core/Transcription/TranscriptionEngine.cs`, `windows/src/Cue.Platform.Windows/Audio/**`, `windows/src/Cue.Platform.Windows/NativeMethods.txt`, `windows/src/Cue.Platform.Windows/Cue.Platform.Windows.csproj` (only: `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` — the CsWin32 loop uses pointers — and the NAudio/CsWin32 `PackageReference`s without `Version=`), `windows/tests/Cue.Core.Tests/AudioAndDetectorTests.cs`, `windows/tests/Cue.Platform.Tests/Audio/**`, `windows/Directory.Packages.props` (add `NAudio` 3.3.0, `Microsoft.Windows.CsWin32` 0.3.371), `windows/UPSTREAM_SYNC.md`.
**Read-only reference**: `windows/spikes/AudioCaptureSpike/**` (copy code from it; do not edit or reference the project).
**Out of scope**: AEC (plan 016), call detection (plan 017), speech engine (plan 020), upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/015-audio-contracts-and-windows-capture origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Core contracts + ring buffer port (`Volatile.Read/Write` for head/tail indices; capacity rounded up to a power of two exactly as Swift does)
**Verify**: ported ring-buffer tests pass.

### Step 2: Route model + headphone heuristic port
**Verify**: ported test 587 passes.

### Step 3: Windows mic + loopback captures (from the spike, cleaned up, `IDisposable`, no static state)
- Add `NAudio` 3.3.0 and `Microsoft.Windows.CsWin32` 0.3.371 to `windows/Directory.Packages.props`; reference both from `Cue.Platform.Windows.csproj` (CsWin32 with `PrivateAssets=all`, as in the spike csproj) and set `AllowUnsafeBlocks`. If restore fails with "no package sources", the machine lacks a global NuGet source (the spike needed its own `nuget.config`) — that is an environment problem, report it; do not add a `nuget.config` in this plan.
- `NativeMethods.txt`: copy the spike's list (`windows/spikes/AudioCaptureSpike/NativeMethods.txt`). Drop `IMMDeviceEnumerator`/`IMMNotificationClient` (NAudio covers them; the spike generated them unused).
- `ProcessLoopbackCapture`: port `Activate()`, `ActivationHandler`, `Run()`, `Loop()`. Changes vs the spike: write to a `ChannelWriter<AudioFrame>` instead of a WAV; use the `GetBuffer` overload with `pu64DevicePosition`/`pu64QPCPosition` and feed `RemoteGapFiller`; capture wait timeout 100 ms (fill zeros) with the 2 s watchdog tracked separately and acting (re-activate when another render session is active), not only logging; backoff 200 ms then 250 ms × attempt, max 5, then error state; use `Environment.ProcessId`; no `DateTime.UtcNow` in the hot path (use `Stopwatch`); pool/reuse the mono buffer instead of allocating per packet where practical.
- `WasapiMicCapture`: port `MicRecorder.Open`/`Reopen`/`OnData`/`OnStopped`/`Downmix` (WAV writer removed; scoped `#pragma warning disable CS0618`). Re-open work runs on the thread pool, never on the NAudio or notification thread.
- `RemoteGapFiller` + its unit test (see Test plan) land in this step.
**Verify**: build → `0 Warning(s)`, `0 Error(s)`; `dotnet test windows/tests/Cue.Platform.Tests --filter "FullyQualifiedName~RemoteGapFiller"` → `Failed: 0`.

### Step 4: `WindowsDualAudioCapture` and `WindowsAudioOutputRouteMonitor`
Device notifications via `MMDeviceEnumerator.CreateNotificationClient(false)` (spike `DeviceWatcher.cs`): `OnDefaultDeviceChanged(Capture, Console)` → debounced (~300 ms) mic re-open on the thread pool + `onAudioRouteOrConfigChanged`; `OnDefaultDeviceChanged(Render, *)` → log + `onAudioRouteOrConfigChanged` + route monitor refresh, **no** remote re-activation; `OnDeviceAdded` → retry mic if in "no microphone" state.
**Verify**: build → `0 Error(s)`.

### Step 5: Device tests (`[Trait("Category","Device")]`, run locally only)
- `CapturesBothChannelsForFiveSeconds`: frames arrive on both readers; remote `SampleRate == 48000`; mic `SampleRate` equals the default capture endpoint's mix rate (e.g. 16000 on a BT HFP headset); remote total samples ≥ 95 % of 5 s × 48000 (spike measured 98.9–99.3 % without gap fill; with gap fill expect ~100 %).
- `ExcludesOwnProcessAudio`: play a 440 Hz sine (gain 0.1, NAudio `WasapiOut` shared, as `PlayTone` in spike `Program.cs`) **from the test process itself** for 5 s while capturing. Measure with the spike's detector (port `windows/spikes/AudioCaptureSpike/Analysis.cs`: Hann-windowed Goertzel on 1 s blocks, median bin power minus mean power at ±20/40/60/80 Hz). Pass: self-tone ratio < +10 dB (spike: −0.3 / +1.6 dB). Control run in the same test: re-run with the internal `PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE` on the same PID → ratio ≥ +20 dB (spike other-process tone: +33 / +47 dB). Do **not** implement the control by launching a tone-player child process — children are in Cue's process tree and are excluded too. (The include-mode control is not spike-proven; if it fails while the exclude run passes, STOP and report rather than loosening thresholds.)
- `StopReleasesDevice`: start/stop 20 times, handle count stable ±10.
**Verify**: `dotnet test windows/tests/Cue.Platform.Tests --filter "Category=Device"` → 0 failed (run on a machine with audio devices). Then perform the manual hardware checks in "Done criteria" that you can and record results in the PR description.

### Step 6: Ledger — mark `LockFreeRingBuffer.swift` DONE, others `REPLACED (Windows impl)`.

## Test plan

3 ported unit tests; 3 device tests; plus a unit test for the silence-warning state machine with synthetic frames (`RemoteSilenceWarningTogglesAfterFiveSecondsOfZeros`); plus non-device unit tests in `windows/tests/Cue.Platform.Tests/Audio/RemoteGapFillerTests.cs` (run in CI): `NoFillForContiguousPackets` (480-frame packets at exact 10 ms QPC steps → zero inserted samples), `FillsQpcGapWithZeros` (a 0.8 s QPC jump before a packet → 38,400 zeros, matching the spike's row-6 shortfall), `FillsOnWaitTimeout` (no packets for 100 ms → 4,800 zeros), `CapsSingleFillAtFiveSeconds`, `ResetsAfterReactivation`. Plus manual hardware checks (Done criteria) carried over from the spike's OPERATOR rows.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `Select-String windows/src/Cue.Core -Recurse -Pattern "NAudio|Windows.Win32"` → no matches
- [ ] Device tests pass on a real machine (record the machine/OS build in the PR description)
- [ ] `Select-String windows/src/Cue.Platform.Windows -Recurse -Pattern "GetMixFormat"` → no matches in the loopback path (unsupported on process-loopback clients)

### Manual hardware checks (from spike 002 OPERATOR rows; need a human)

These were **not verified** by the spike (FINDINGS "Scenario matrix"). Run them against the production capture via a temporary local harness or the device tests with a longer duration; record PASS/FAIL + log lines in the PR description. Rows 3 and 4 gate the Go verdict (see STOP conditions); the others are informational if they cannot be run, but must be listed as "not run" in the PR.

- [ ] **Row 3 — default output change mid-run** (UNVERIFIED): media playing in a browser; capture 90 s; switch Settings > Sound > Output to another endpoint at ~20 s and back at ~50 s. Pass: remote keeps ~48,000 samples/s with RMS > −60 dBFS after each switch, or a logged `COMException` followed by re-activation and resumed samples; own-process 440 Hz stays < +20 dB.
- [ ] **Row 4 — BT A2DP → HFP mid-run** (partially verified: both channels ran at full rate with HFP mic + A2DP render open simultaneously; mid-run switch by another app not exercised): BT headset connected, default capture = a non-BT mic so the run starts in A2DP; capture 120 s with media playing; start a Teams/Discord call on the headset mic at ~30 s, end at ~80 s. Pass: no gap > 1 s in either channel (remote gaps are now zero-filled — check the logged gap-fill sizes instead), and log any device-state/default-change notifications.
- [ ] **Row 5 — unplug default mic mid-run** (UNVERIFIED): USB/BT mic as default capture; capture 60 s; unplug (or power off) at ~20 s. Pass: mic error logged with HRESULT (expected `0x88890004`), re-open on the new default, mic frames resume (sample rate may change; frames carry the new `SampleRate`).
- [ ] **Row 6 — 30-minute run** (verified 3 min only): capture 30 min with media playing. Pass: working set at end within ~10 MB of the t=120 s value; 0 errors; no remote shortfall outside source pauses.
- [ ] **Row 7 — mic privacy off** (UNVERIFIED): Settings > Privacy & security > Microphone > "Let desktop apps access your microphone" off; start capture; turn it back on. Record the HRESULT (expected `0x80070005`; some builds deliver silent buffers instead → mic RMS ≈ −200 dBFS) and confirm the readiness result is `MicPrivacyDenied` (or document the silent-buffer behavior) and that the remote channel is unaffected.
- [ ] **Row 2 — speech + loudspeaker echo** (UNVERIFIED; informational, feeds plan 016): default output = loudspeakers, tone from a separate (non-child) process; speak for 10 s. Pass: mic RMS rises ≥ 15 dB during speech; record the echo ratio at the tone frequency in the mic channel.
- [ ] **BT Hands-Free flag** (not covered by the spike): with a BT headset's HFP endpoint as default, `WindowsAudioOutputRouteMonitor.Current.IsBluetoothHandsFree == true`; with A2DP only, `false`.

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- `windows/spikes/AudioCaptureSpike/FINDINGS.md` is missing or its Go/no-go is "no-go" (as of this revision it is GO).
- Re-activation after a default-device change needs anything other than what "Spike 002 decisions" describes. One pre-approved exception (plan 002 maintenance note): if manual row 3 shows the remote channel stalls after a default **output** change without a `COMException`, and a re-activation recovers it, add a debounced (~300 ms) remote re-activation on `OnDefaultDeviceChanged(Render, Console)` and note it in the PR. If no re-activation recovers row 3 or row 4 (fails outright), STOP — FINDINGS requires revisiting the design.
- The 440 Hz self-tone is present (ratio ≥ +20 dB) in the remote channel in exclude mode — exclusion is broken; report immediately.
- `ActivateAudioInterfaceAsync` returns `E_NOTIMPL`/`E_INVALIDARG` on a 19041+ build after confirming the calling thread is MTA and the handler implements `IAgileObject` — report the HRESULT and OS build.

## Maintenance notes

- The AEC (plan 016) needs remote frames as its reference signal with the same timestamps — keep `CapturedAt` from the device clock, not `DateTimeOffset.Now` at dequeue time. Remote uses the `GetBuffer` QPC position; mic uses callback-time QPC minus buffer duration (approximate — if plan 016 needs tighter mic alignment, switch the mic to a CsWin32 `IAudioCaptureClient` loop that also reads QPC).
- Remote gaps are zero-filled, so a remote frame stream is continuous in time; consumers must not treat zero-filled stretches as a capture failure (the silence warning covers that).
- Bluetooth Hands-Free detection feeds a HUD hint in plan 022. Opening a BT mic degrades the user's playback (HFP); plan 021 settings should offer "prefer a non-Bluetooth microphone" (FINDINGS "Observations").
- NAudio 3.3 also offers `WithEchoCancellationReferenceEndpoint(...)` (Windows system AEC) — an option for plan 016 to evaluate against the ported AEC.
- Plan 017 must use NAudio 3.3.0 (this plan's central version), not spike 006's `NAudio.Wasapi` 2.2.1; `IMMNotificationClient` is internal in 3.x.
