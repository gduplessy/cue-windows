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

- Read `windows/spikes/AudioCaptureSpike/FINDINGS.md` first (plan 002 output). Its Go/no-go, chosen format, and re-activation strategy are binding for this plan.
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
public readonly record struct AudioFrame(ReadOnlyMemory<float> Samples, int SampleRate, DateTimeOffset CapturedAt); // mono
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
- `WasapiMicCapture` (NAudio `WasapiCapture`, shared mode), downmix to mono float.
- `ProcessLoopbackCapture` (CsWin32 interop from the spike; exclude own process tree; explicit format).
- `WindowsDualAudioCapture : IDualAudioCapture` — both captures, level callbacks (RMS per 100 ms), remote-silence warning (all-zero for ≥ 5 s while a call is active → `true`; recovers → `false`), and `IMMNotificationClient` → re-activate per FINDINGS + `onAudioRouteOrConfigChanged`.
- `WindowsAudioOutputRouteMonitor : IAudioOutputRouteMonitor` — headphone decision from `PKEY_AudioEndpoint_FormFactor` (`Headphones`, `Headset` → headphones; `Speakers`, `LineLevel`, … → loudspeakers); if unknown, fall back to the ported Swift `isLikelyHeadphones` name heuristic. Flag Bluetooth Hands-Free endpoints (`PKEY_AudioEndpoint_FormFactor == Headset` with BTHHFENUM in the device instance path) as `IsBluetoothHandsFree`.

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

**In scope**: `windows/src/Cue.Core/Audio/{AudioContracts,LockFreeRingBuffer,AudioOutputRouteMonitor}.cs` (the last: model + static heuristic only), `windows/src/Cue.Core/Transcription/TranscriptionEngine.cs`, `windows/src/Cue.Platform.Windows/Audio/**`, `windows/src/Cue.Platform.Windows/NativeMethods.txt`, `windows/tests/Cue.Core.Tests/AudioAndDetectorTests.cs`, `windows/tests/Cue.Platform.Tests/Audio/**`, `windows/Directory.Packages.props`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: AEC (plan 016), call detection (plan 017), speech engine (plan 020), upstream files.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/015-audio-contracts-and-windows-capture`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Core contracts + ring buffer port (`Volatile.Read/Write` for head/tail indices; capacity rounded up to a power of two exactly as Swift does)
**Verify**: ported ring-buffer tests pass.

### Step 2: Route model + headphone heuristic port
**Verify**: ported test 587 passes.

### Step 3: Windows mic + loopback captures (from the spike, cleaned up, `IDisposable`, no static state)
**Verify**: build → `0 Error(s)`.

### Step 4: `WindowsDualAudioCapture` and `WindowsAudioOutputRouteMonitor`
**Verify**: build → `0 Error(s)`.

### Step 5: Device tests (`[Trait("Category","Device")]`, run locally only)
`CapturesBothChannelsForFiveSeconds` (frames arrive on both readers, sample rate as configured), `ExcludesOwnProcessAudio` (play a 440 Hz tone from the test process; remote channel energy at 440 Hz < −40 dB relative to a control run), `StopReleasesDevice` (start/stop 20 times, handle count stable ±10).
**Verify**: `dotnet test windows/tests/Cue.Platform.Tests --filter "Category=Device"` → 0 failed (run on a machine with audio devices).

### Step 6: Ledger — mark `LockFreeRingBuffer.swift` DONE, others `REPLACED (Windows impl)`.

## Test plan

3 ported unit tests; 3 device tests; plus a unit test for the silence-warning state machine with synthetic frames (`RemoteSilenceWarningTogglesAfterFiveSecondsOfZeros`).

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `Select-String windows/src/Cue.Core -Recurse -Pattern "NAudio|Windows.Win32"` → no matches
- [ ] Device tests pass on a real machine (record the machine/OS build in the PR description)

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- `windows/spikes/AudioCaptureSpike/FINDINGS.md` is missing or its Go/no-go is "no-go".
- Re-activation after a default-device change needs anything other than what FINDINGS describes.

## Maintenance notes

- The AEC (plan 016) needs remote frames as its reference signal with the same timestamps — keep `CapturedAt` from the device clock, not `DateTimeOffset.Now` at dequeue time.
- Bluetooth Hands-Free detection feeds a HUD hint in plan 022.
