# Plan 016: Port the acoustic echo canceller with golden-audio tests

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Audio/AcousticEchoCanceller.swift Tests/CueCoreTests/AudioAndDetectorTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P2
- **Effort**: L
- **Risk**: MED
- **Depends on**: plans/015-audio-contracts-and-windows-capture.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 015 (binding)

- `WindowsDualAudioCapture` (`windows/src/Cue.Platform.Windows/Audio/`) captures and meters only; it has **no AEC stage**. Wire the ported canceller between the raw mic/remote frames and the returned `DualAudioStreams` readers, as Swift's `DualAudioCaptureManager` does (remote frames feed the reference, then pass through).
- Mic level is currently computed on raw mic frames. Swift computes it post-AEC when both channels run; move `onMicLevel` after the canceller.
- The session already owns a `WindowsAudioOutputRouteMonitor` (`Session.RouteMonitor`, started in `StartNotifications`) that only logs. Use it for the AEC bypass decision (`ShouldEnableAEC`) and reset the canceller on route change.
- Remote frames are 48 kHz, zero-filled across gaps, stamped from the packet QPC position. Mic frames run at the device rate (16 kHz BT HFP, 44.1/48 kHz otherwise; it can change after a re-open), stamped with callback-time QPC minus the buffer duration (approximate). If alignment is too loose, switch the mic to a CsWin32 `IAudioCaptureClient` loop that reads QPC.

## Why this matters

When the user is on loudspeakers, the mic hears the remote party too, and the transcript attributes their
words to "You". Upstream solves this with a hand-written frequency-domain echo canceller (shadow + main
adaptive filters, delay estimator, double-talk detector, Wiener post-filter) built on Apple's Accelerate. It
auto-engages only on loudspeakers. The port must be numerically faithful; its five Swift tests define the
acceptance bar in dB of echo reduction (ERLE).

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

- `Sources/CueCore/Audio/AcousticEchoCanceller.swift` (1498) — `AECStats`, `public final class AcousticEchoCanceller`, private `RealFFT`, `HighPassFilter80Hz`, `StreamingLinearResampler`. Public API:
  ```swift
  public init(micAlignmentDelaySamples: Int = AcousticEchoCanceller.defaultMicAlignmentDelaySamples) // 212
  public func feedReference(_ samples: [Float], sampleRate: Double)       // 308
  public func feedReference(_ buffer: AVAudioPCMBuffer)                   // 316
  public func processMicrophone(_ samples: [Float], sampleRate: Double) -> [Float] // 325
  public func processMicrophone(_ buffer: AVAudioPCMBuffer) -> AVAudioPCMBuffer?  // 334
  public func snapshotStats() -> AECStats                                 // 347
  public func reset()                                                     // 374
  ```
  The `AVAudioPCMBuffer` overloads become `AudioFrame` overloads (type from plan 015, `Cue.Core.Audio.AudioFrame`).
- Accelerate/vDSP calls → `System.Numerics.Vector<float>` / `System.Runtime.Intrinsics` or plain loops first (correctness before speed), and a real FFT: port `RealFFT` with a radix-2 complex FFT of size N/2 + post-processing, matching vDSP's **scaling convention** (vDSP's forward real FFT output is scaled by 2 relative to the mathematical DFT — read how the Swift code compensates and reproduce the same net scaling).
- Swift tests (`Tests/CueCoreTests/AudioAndDetectorTests.swift`): 752 (48 kHz 60 ms delayed echo, > 12 dB ERLE), 819 (double-talk preserves near-end), 901 (buffer round-trip, stats reset), 951 (−15 ms late reference, > 20 dB), 1026 (nonlinear distortion + reverb, > 25 dB). They synthesize signals in code — port the generators exactly (same seeds/formulas).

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

**In scope**: `windows/src/Cue.Core/Audio/AcousticEchoCanceller.cs` (+ `partial` files for `RealFFT` etc. if large), `windows/tests/Cue.Core.Tests/AudioAndDetectorTests.cs`, `windows/tests/Cue.Core.Tests/AecBenchmarks.cs` (optional), `windows/UPSTREAM_SYNC.md`.
**Out of scope**: OS echo cancellation (`IAcousticEchoCancellationControl`) — a possible later option, not this plan; wiring into the capture pipeline (plan 019 orchestrator / plan 021 composition root).

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/016-port-acoustic-echo-canceller origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Port `RealFFT` + an FFT unit test (impulse, DC, single tone round-trip; forward→inverse error < 1e-5)
**Verify**: FFT test passes.
### Step 2: Port high-pass filter and resampler (unit tests against the Swift implementation's formulas on short known inputs)
**Verify**: tests pass.
### Step 3: Port the canceller body, keeping every constant and the processing order
**Verify**: build → `0 Error(s)`.
### Step 4: Port the 5 Swift tests (901 adapted to `AudioFrame`)
**Verify**: `dotnet test … --filter "FullyQualifiedName~AcousticEchoCanceller"` → 5 passed.
### Step 5: Performance check
Add a test asserting that processing 60 s of 48 kHz audio takes < 3 s in Release on CI hardware (`[Trait("Category","Perf")]`, excluded from default CI filter if flaky).
**Verify**: `dotnet test -c Release --filter "Category=Perf"` → passes locally.

## Test plan

5 ported ERLE/behavior tests + FFT/filter/resampler unit tests + 1 perf test.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] 5 ported AEC tests pass with the **same thresholds** as Swift

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- ERLE thresholds are missed by > 3 dB after verifying FFT scaling — report measured values; do not lower thresholds.

## Maintenance notes

- Golden thresholds are the contract. If upstream retunes the AEC, port constants and thresholds together.
- Later option: compare against the Windows 11 OS AEC with a loopback reference; keep this port as default until data says otherwise.
