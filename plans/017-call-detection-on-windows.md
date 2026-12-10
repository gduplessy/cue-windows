# Plan 017: Port `CallDetector`/`CallEndMonitor` and feed them Windows signals

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueCore/Audio/CallDetector.swift macos/Sources/CueCore/Audio/CallEndMonitor.swift macos/Sources/CueCore/Audio/AudioProcessInspector.swift macos/Tests/CueCoreTests/AudioAndDetectorTests.swift macos/Tests/CueCoreTests/CallEndIntegrationTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: L
- **Risk**: HIGH
- **Depends on**: plans/006-spike-call-detection.md, plans/009-port-call-end-state-machine.md, plans/015-audio-contracts-and-windows-capture.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 015 (binding)

- NAudio 3.3.0 is the central version in `windows/Directory.Packages.props`, already referenced by `Cue.Platform.Windows`. Do not add `NAudio.Wasapi` 2.2.1. `IMMNotificationClient` is internal: use `MMDeviceEnumerator.CreateNotificationClient(false)` (see `WindowsDualAudioCapture.Session`).
- `ProcessLoopbackCapture.IsOtherRenderSessionActive` shows the render-session enumeration pattern (skip PID 0 and Cue's own PID, require `MasterPeakValue > 0.001`).
- NAudio 3.x marks `WasapiCapture`, `WasapiOut` and `MMDevice.AudioClient` obsolete (CS0618). Use `CreateAudioClient()`. Suppress CS0618 only where the obsolete type is spike-proven, with a comment.

## Why this matters

Auto-detect ("A Teams call started — start Cue?") and auto-end are what make Cue usable without
babysitting. The decision logic is pure and tested in Swift (`CallDetector`, `CallEndMonitor`); only the
signal source is macOS-specific. This plan ports the logic to `Cue.Core` behind the existing
`AudioProcessInspecting` seam, swaps macOS bundle IDs for a Windows app-family table, and implements the
Windows inspector, app-exit and power events using the plan-006 spike findings.

## Spike 006 decisions (binding; source `windows/spikes/DetectionSpike/FINDINGS.md`)

Measured on Windows 11 Pro 26100.9711, NAudio.Wasapi 2.2.1, 2026-12-07. Section names below refer to FINDINGS.

- **Signal = WASAPI audio sessions only.** Enumerate `IAudioSessionManager2::GetSessionEnumerator` on **every active render and every active capture endpoint** (the test machine had 7 render + 2 capture; calls can use a non-default mic). ("Go/no-go", observation 7)
- **Consent store is dead as a live signal.** Since KB5127690 (2026-10-14) Windows no longer writes `LastUsedTimeStart/Stop` under `HKCU\…\CapabilityAccessManager\ConsentStore`; mic use by Chrome/Edge/the spike produced no rows. Do **not** build mic or camera detection on it. (Observation 1)
- **Poll, not push.** Source of truth is a **2 s poll** of the session enumeration, matching `CallDetector`'s 2 s interval and 2-poll debounce, so the ported state machine is unchanged. Cost: **median 16 ms, p95 76 ms** per full enumeration over 9 endpoints. Push (`OnSessionCreated` / `OnStateChanged`, sub-second latency) is **optional** and only as a "poll now" nudge; its callbacks must be **enqueue-only** — the spike deadlocked when a callback blocked on a lock held by the poll thread inside `RefreshSessions()`. ("Go/no-go", observation 6)
- **Field mapping onto `AudioInspectionSnapshot`** ("Go/no-go"):
  - one `AudioProcessSnapshot` per PID owning ≥1 session; skip PID 0 / `IsSystemSoundsSession` and Cue's own PID;
  - `AppId` := **lower-cased exe file name** (`QueryFullProcessImageName` → file name; never the path — versioned folders like `app-1.0.x\Discord.exe` vary). If the exe is `msedgewebview2.exe`, use the nearest non-`msedgewebview2.exe` **ancestor's** exe name (unknown parent → leave `msedgewebview2.exe`, which matches no family and is ignored);
  - `IsRunningInput` := any **capture**-endpoint session of that PID with `State == Active`; `IsRunningOutput` := any **render**-endpoint session with `State == Active`. Use `State`, **not presence**: sessions linger as `Inactive` until the process exits (observation 2);
  - `Processes = null` when enumeration throws (device invalidated / `AUDCLNT_E_*`), mirroring the Swift transient-error path;
  - `CameraHot = null` always (no camera source on current Windows 11; `CallDetector` treats `null` as "last known", default false). Consequence: duplex apps qualify via input + output, dedicated apps via input alone.
- **Browsers are solved without special cases.** Chrome/Edge audio runs in a `--type=utility --utility-sub-type=audio.mojom.AudioService` child with the **same exe name**, so exe-name matching attributes it. Playback = render session only (not a call); web call = additional `Active` capture session on the same PID. Tabs cannot be told apart (one audio-service process per profile) — same limitation as macOS, accepted. (Observations 4, 5; scenarios 3, 4, 7)
- **Render `Active` ≠ someone talking.** Chrome keeps its render session `Active` (silent) for >10 s after pause and after hang-up until the browser closes. Harmless for the duplex rule (needs input too), but end-of-call for browsers is driven by the **capture** session going `Inactive` (0.1–0.5 s after tracks stop). (Observation 3)
- **Known background sessions** (must not matter): system sounds (PID 0), `TextInputHost.exe` and `steam.exe` holding permanent `Inactive` render+capture sessions, Cue's own capture session once plan 015 opens the mic. (Observation 8)
- **Window titles / meeting names** come from the family's **root** process (for browsers the same-exe ancestor of the audio PID — the audio PID has no windows), via `EnumWindows`/`GetWindowTextW`; fetch only after a call is detected; never log unredacted. ("Go/no-go", self-test notes)
- **Unverified (OPERATOR scenarios not yet run)**: Teams/WhatsApp session ownership by a WebView2 child (#1), Zoom opening the mic in the waiting room (#10), Discord holding the mic while idle (#6), camera via `MFCreateSensorActivityMonitor` (#2). See "Manual verification".

Reusable spike code (copy and harden; the spike project is not referenced by the solution):
- `windows/spikes/DetectionSpike/SessionMonitor.cs` — endpoint scan (`ScanEndpoints`), per-endpoint enumeration with per-endpoint error handling (`Poll`), state mapping (`Map`), enqueue-only push handler + `DrainPush`.
- `windows/spikes/DetectionSpike/ProcInfo.cs` — exe/parent/root resolution logic (uses WMI per new PID; replace with `QueryFullProcessImageName` + Toolhelp32 parent PID for production).
- `windows/spikes/DetectionSpike/WindowMonitor.cs` — `EnumWindows` title reader and title redaction.
- `windows/spikes/DetectionSpike/Program.cs` `--play-tone` / `--capture` — templates for the device tests in Step 4.

## Current state

### Repository facts (apply to every Windows-port plan)

- This repo is `gduplessy/cue-windows`, an unofficial Windows port of the MIT-licensed macOS app `maccman/cue`. The only git remote is `origin` = `https://github.com/gduplessy/cue-windows.git`. Never add `maccman/cue` as a remote you push to.
- The macOS app is Swift 6.2 (SwiftPM): `macos/Sources/CueCore` (logic), `macos/Sources/CueApp` (UI), `macos/Tests/CueCoreTests` (177 Swift Testing `@Test`s). These upstream files are the **behavioral spec** for the port. They must stay byte-for-byte untouched so upstream merges never conflict.
- All Windows code lives under `windows/` (C# / .NET 10, WPF). Layout:
  - `windows/Cue.sln`
  - `windows/src/Cue.Core/` — `net10.0`, pure logic ported 1:1 from `macos/Sources/CueCore`, no Windows APIs
  - `windows/src/Cue.Platform.Windows/` — `net10.0-windows`, Win32/WASAPI/process/OS integration
  - `windows/src/Cue.Speech/` — speech-to-text engine adapters
  - `windows/src/Cue.App/` — WPF app (tray, HUD, settings)
  - `windows/tests/Cue.Core.Tests/` — xUnit port of the Swift tests
  - `windows/tests/Cue.Platform.Tests/` — tests needing real devices; tagged `[Trait("Category","Device")]` and excluded from CI
  - `windows/spikes/` — throwaway Phase-0 console experiments (not in the main solution build)
- Background design doc: `docs/WINDOWS_PORT_PLAN.md` (sections cited as §N). This plan is authoritative for this task if they disagree.

### Porting conventions (Swift → C#)

- **Names stay 1:1** so future upstream diffs port mechanically: Swift type `CallEndStateMachine` → C# `CallEndStateMachine`; members become PascalCase (`selectBestMeeting` → `SelectBestMeeting`, `isFinal` → `IsFinal`). Enum cases → PascalCase enum members. Keep one C# file per Swift file, same base name, in a folder mirroring `macos/Sources/CueCore/<Folder>/`. Namespace `Cue.Core.<Folder>` (e.g. `Cue.Core.Audio`).
- Swift `struct` with value semantics → C# `record struct` or `sealed record` (use `record struct` for small hot-path values, `sealed record` otherwise). Swift `mutating func` on a value type → keep the type a `struct` and mutate in place, or return a new instance — match how the Swift caller uses it.
- Swift `actor` → `sealed class` that serializes access with a private `SemaphoreSlim(1,1)` (async methods) or `lock` (sync methods). Swift `async throws` → `Task<T>` + exceptions. `Sendable` closures → `Action<T>` / `Func<T>`.
- Swift `Codable` → `System.Text.Json` with `JsonSerializerDefaults.Web` (camelCase) so the JSON field names match the Swift ones exactly. Missing keys must decode to the same defaults the Swift `init(from:)` uses — read the Swift decoder for each type, not just the property defaults.
- `Date` → `DateTimeOffset`; `TimeInterval` → `double` seconds (keep units identical to Swift; do not switch to `TimeSpan` in ported logic). Inject time as a parameter wherever Swift does (`at now: Date`) — never call `DateTimeOffset.Now` inside logic Swift receives as a parameter.
- Regex: Swift `NSRegularExpression`/`Regex` → `System.Text.RegularExpressions.Regex` with `RegexOptions.CultureInvariant`; string comparisons use `StringComparison.Ordinal`/`OrdinalIgnoreCase` unless Swift uses locale-aware APIs.
- Every C# file ported from Swift starts with: `// Ported from macos/Sources/CueCore/<path>.swift @ upstream 3c93cab` — the sync process (§7 of the design doc) relies on this header.
- **Tests**: each Swift `@Suite` becomes one xUnit test class in `windows/tests/Cue.Core.Tests/<SameFileName>.cs`. Each `@Test("description") func name()` becomes `[Fact(DisplayName = "description")] public void Name()` (or `async Task`). Port assertions one-for-one (`#expect(a == b)` → `Assert.Equal(b, a)`); do not weaken, merge, or drop assertions. If a Swift test is impossible on Windows (macOS-only API), port it as `[Fact(Skip = "macOS-only: <reason>")]` and add a Windows-equivalent test next to it when the plan says so.

- `windows/spikes/DetectionSpike/FINDINGS.md` (plan 006) is summarised in "Spike 006 decisions" above; read its "Windows exe family table" and "Go/no-go" sections if anything below is unclear. Those decisions are binding.
- No `windows/src/` exists yet at planning time; plans 001/009/015 create it. Plan 015 pins **NAudio 3.3.0** (see `windows/spikes/AudioCaptureSpike/AudioCaptureSpike.csproj`), while the detection spike used `NAudio.Wasapi` 2.2.1 — use the version already referenced by `Cue.Platform.Windows`; some session/notification API names differ in 3.x (e.g. `MMDeviceEnumerator.CreateNotificationClient`).
- Swift family matching (`CallDetector.swift` `matchFamily`, ~line 765): an id matches a family if it **starts with** any of the family's `prefixes`; `aggregateFamilies` (~line 666) skips the own app, then skips ids containing any `ignoredUtilitySubstrings` (line 114: `whisper, wispr, spokenly, voiceink, dictat, speech, siri, audacity, garageband, logicpro, ableton, obsproject, screenstudio, cleanshot`), and sets `mainPID` only when `id == family.id`. Swift family keys: `us.zoom.xos`, `com.microsoft.teams`, `com.apple.FaceTime`, `com.cisco.webex`, `co.around.Around` (dedicated); `org.whispersystems.signal-desktop`, `net.whatsapp.WhatsApp`, `com.tinyspeck.slackmacgap`, `com.hnc.Discord`, `ru.keepcoder.Telegram`, `com.google.Chrome`, `company.thebrowser.Browser`, `com.apple.Safari`, `com.brave.Browser`, `org.mozilla.firefox`, `com.microsoft.edgemac`, `app.zen-browser.zen` (duplex). `helperBundleSubstrings` (line 133) marks helpers whose exit is not "app quit".
- Swift seam (`macos/Sources/CueCore/Audio/AudioProcessInspector.swift`):
  ```swift
  public struct AudioProcessSnapshot { pid: pid_t; bundleID: String; isRunningInput: Bool; isRunningOutput: Bool }
  public struct AudioInspectionSnapshot { processes: [AudioProcessSnapshot]?; cameraHot: Bool? }   // nil = transient error
  public protocol AudioProcessInspecting: Sendable { func captureSnapshot() async -> AudioInspectionSnapshot }
  ```
- `macos/Sources/CueCore/Audio/CallDetector.swift` (789): `init(inspector:pollIntervalSeconds: 2.0, nowProvider:)`; callbacks `onCallDetected`, `onCallEnded`, `onMonitoringSnapshot`, `onTrackedAppTerminated`, `onSystemWillSleep`, `onSystemDidWake`; `setMode`, `bindTrackedFamily`, `setCueSessionActive`, `dismissCurrentDetection`, `resetDebounceState`, `start`, `stop`, `pollOnce`; statics `familyInfo(forBundleID:)` (595), `evaluateActiveCall` (608), `evaluateMonitoringSnapshot` (618). It subscribes to `NSWorkspace` sleep/wake/terminate notifications internally — on Windows these come from an injected `ISystemEvents` (below).
- `macos/Sources/CueCore/Audio/CallEndMonitor.swift` (706): wraps `CallEndStateMachine` (plan 009) and records snapshots, route changes, sleep/wake, audio levels, volatile/final speech, calendar timing, user actions; `tick(at:)`.

Design:
- Core: port `AudioProcessInspector.swift` types (rename `bundleID` → `AppId`, documented as "macOS bundle id / Windows lower-cased exe file name, e.g. `zoom.exe`"); port `CallDetector` and `CallEndMonitor` 1:1, except the family table becomes data in `Cue.Core/Audio/AppFamilies.cs` with the Windows identifiers below (keep the same `familyKey` strings as Swift, e.g. `us.zoom.xos`, so `CallEndMonitor.defaultWakeOSAbsentCheck` and prompts keep working). Inject `ISystemEvents { event Action<DateTimeOffset> WillSleep; event Action<DateTimeOffset, double> DidWake; event Action<int /*pid*/> ProcessExited; void WatchProcess(int pid); }`.
- `AppFamilies.cs` rules (from FINDINGS "Windows exe family table"):
  - Each family keeps its Swift `familyKey`, `displayName`, `isDedicated`, its Swift macOS prefixes (harmless on Windows — no exe name starts with `us.zoom.` etc. — and they keep untranslatable fixtures working), and order (dedicated first, then messaging, then browsers). Add Windows `Prefixes` that are **full lower-cased exe file names including `.exe`** — the Swift `hasPrefix` algorithm then behaves as an exact match, which avoids false hits such as Sysinternals `zoomit.exe` on a bare `zoom` prefix.
  - Add a per-family `MainAppId` (the Windows main exe, e.g. `zoom.exe`, or `null` for macOS-only families) and set `isMainAppProcess = appId == family.Id.ToLowerInvariant() || appId == family.MainAppId`. Without it `mainPID` is never set on Windows (the exe name never equals the Swift family key) and primary-PID selection diverges from Swift. This is the only intended logic change to `aggregateFamilies`; mark it with a `// Windows:` comment.
  - Windows ids (dedicated): Zoom `zoom.exe` (main), `cpthost.exe`, `aomhost64.exe`, `airhost.exe`, `zoom_launcher.exe`; Teams `ms-teams.exe` (main, new Teams, package `MSTeams_8wekyb3d8bbwe`), `teams.exe` (classic, retired); Webex `ciscocollabhost.exe` (main), `webexmta.exe`, `atmgr.exe`, `ciscowebexstart.exe`; FaceTime and Around: no Windows ids (macOS-only, documented in the table).
  - Windows ids (duplex): Signal `signal.exe`; WhatsApp `whatsapp.root.exe` (main; package `5319275A.WhatsAppDesktop_cv1g1gvanyjgm` — **not** `whatsapp.exe` as plan 006 assumed), `whatsapp.exe` (legacy); Slack `slack.exe`; Discord `discord.exe`, `discordptb.exe`, `discordcanary.exe`; Telegram `telegram.exe`; Chrome `chrome.exe`; Arc `arc.exe`; Brave `brave.exe`; Firefox `firefox.exe`; Edge `msedge.exe`; Zen `zen.exe`; Safari: macOS-only. Opera (`opera.exe`) and Vivaldi (`vivaldi.exe`) have no Swift family — do not add families in this plan (would diverge from upstream); list them in the table's changelog comment as candidates.
  - Evidence levels: observed on the spike machine — `ms-teams.exe`, Zoom exes, `slack.exe`, `discord.exe`, `whatsapp.root.exe`, `chrome.exe`, `msedge.exe`; the rest are vendor-documented only. Record this per entry in a comment.
  - Denylist: keep every Swift `ignoredUtilitySubstrings` entry and add Windows substrings `textinputhost` (Win+H voice typing), `voiceaccess`, `soundrec`, `obs64`, `ffmpeg` (`speechuxwiz.exe`, `audacity.exe`, `wispr flow.exe` are already covered by `speech`, `audacity`, `wispr`). Meeting note-takers (`granola.exe`, `cluely.exe`, `poised.exe`) are FINDINGS *candidates* only — do not add them without owner approval.
  - Helpers (exit ≠ app quit): add `cpthost`, `aomhost64`, `airhost`, `zoom_launcher` to `helperBundleSubstrings`.
  - Own app: pass the Windows own id (`cue.exe`) where Swift uses `ownBundleID`; the inspector additionally drops its own PID.
- Platform `WindowsAudioProcessInspector : IAudioProcessInspecting`:
  - **Poll-based.** `CaptureSnapshot()` performs a full enumeration of all active render+capture endpoints on a dedicated MTA worker thread and returns the mapped snapshot (rules in "Spike 006 decisions"). No consent-store reads.
  - Endpoint set: (re)scan active endpoints on `IMMNotificationClient` device events, plus a fallback rescan at most every 5 s (as `SessionMonitor.Poll` does). If any endpoint throws during enumeration, return `Processes = null` for that poll and force an endpoint rescan before the next one.
  - Process identity: `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageName` → lower-cased file name, cached per PID (evict on session `Expired`/gone). For `msedgewebview2.exe`, walk parents via `CreateToolhelp32Snapshot` (`th32ParentProcessID`), skipping further `msedgewebview2.exe` ancestors; guard against PID reuse by requiring the parent's creation time (`GetProcessTimes`) to precede the child's. No WMI on the hot path (the spike's `ProcInfo` used WMI only for diagnostics).
  - Constructor takes `int? excludedPid` (default `Environment.ProcessId`) so device tests can see their own sessions.
  - Optional push nudge: allowed only as enqueue-only callbacks that signal the worker to poll early; never take locks or call session-manager APIs inside a callback. Not required for done.
- Platform `WindowsSystemEvents : ISystemEvents`: `RegisterSuspendResumeNotification` (or `SystemEvents.PowerModeChanged`) for sleep/wake; `Process.WaitForExitAsync` / `RegisterWaitForSingleObject` for watched PIDs. `WatchProcess(pid)` first resolves `pid` to its **root** (the topmost ancestor with the same exe name; for WebView2, the resolved host process) and watches that — the browser audio-service child can restart while the browser stays open and must not raise "tracked app terminated".
- Platform `WindowTitleReader`: `EnumWindows` + `GetWindowThreadProcessId` + `IsWindowVisible` + `GetWindowTextW` (reuse `WindowMonitor.cs`) over the **root** PID of the tracked family (not the audio PID), for `activeCallName`. Called only after a call is detected; titles are never logged unredacted.

Tests to port, with identifier substitution (replace each macOS bundle id in fixtures with the Windows id of the same family from `AppFamilies.cs` — main-app ids with the family's `MainAppId`, helper ids with a helper exe of that family — keeping everything else identical; fixtures using FaceTime/Around/Safari ids that have no Windows equivalent keep the macOS id and still pass, because Core matching is platform-agnostic):
- `AudioAndDetectorTests.swift`: 247, 291, 362, 441, 496, 548.
- `CallEndIntegrationTests.swift`: 86, 170, 612, 663 (the `CallOrchestrator` ones are plan 019).

## Commands you will need

| Purpose | Command (run from repo root) | Expected on success |
|---|---|---|
| SDK present | `dotnet --list-sdks` | a line starting `10.` |
| Build | `dotnet build windows/Cue.sln -c Debug` | `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` |
| Tests | `dotnet test windows/Cue.sln --filter "Category!=Device"` | `Passed!` with `Failed: 0` |
| One test class | `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~<ClassName>"` | `Failed: 0` |
| Format check | `dotnet format windows/Cue.sln --verify-no-changes` | exit code 0 |
| Upstream untouched | `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` | empty output |


## Scope

**In scope**: `windows/src/Cue.Core/Audio/{AudioProcessInspector,AppFamilies,CallDetector,CallEndMonitor,SystemEvents}.cs`, `windows/src/Cue.Platform.Windows/Detection/**`, matching tests in `Cue.Core.Tests` and `Cue.Platform.Tests`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: orchestrator wiring (plan 019), banners/UI (plan 022), upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/017-call-detection-on-windows origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Port inspector types + `AppFamilies` (Windows table per "Design" → `AppFamilies.cs` rules; add a test that every Swift family key still exists unless documented as macOS-only, e.g. FaceTime, Around, Safari)
`AppFamiliesTests` must also cover: `zoom.exe`/`cpthost.exe` → `us.zoom.xos` (dedicated); `ms-teams.exe` and `teams.exe` → `com.microsoft.teams`; `whatsapp.root.exe` → `net.whatsapp.WhatsApp`; `chrome.exe`/`msedge.exe` → browser families (duplex); `zoomit.exe` and `msedgewebview2.exe` → no family; `textinputhost.exe`, `voiceaccess.exe`, `soundrec.exe`, `wispr flow.exe` ignored by the denylist in `EvaluateActiveCall` even with input+output active; mixed-case input (`Zoom.exe`) matches.
**Verify**: build + `AppFamiliesTests` pass.
### Step 2: Port `CallDetector` with `ISystemEvents`
Keep `pollIntervalSeconds: 2.0` and the 2-consecutive-poll debounce exactly; spike 006 confirmed the 2 s poll is the Windows source of truth. Add a Core test: duplex family with input `Active` + output `Active` and `cameraHot: null` on every poll is detected (Windows always reports camera as unknown).
**Verify**: 6 ported detector tests + the camera-null test pass.
### Step 3: Port `CallEndMonitor`
**Verify**: 4 ported integration tests pass.
### Step 4: Windows inspector, system events, window titles
Implement per "Design" (poll-based inspector, no consent store, `CameraHot = null`). Add a pure, non-device unit test for the snapshot mapper (feed fake session rows → assert: PID 0 and excluded PID dropped; `Inactive` capture does not set `IsRunningInput`; render `Active` + capture `Active` on one PID merge into one snapshot; a `msedgewebview2.exe` row with resolved ancestor `ms-teams.exe` yields `AppId == "ms-teams.exe"`; an enumeration exception yields `Processes == null`). Keep the mapper a pure function over plain records so it runs in CI.
Device tests (`[Trait("Category","Device")]`, pattern from spike `Program.cs` `--play-tone` / `--capture`; construct the inspector with `excludedPid: null`):
- `DetectsActiveRenderSessionForCurrentProcess`: play a quiet tone from the test process → a snapshot lists the test exe with `IsRunningOutput == true`.
- `DetectsActiveCaptureSessionForCurrentProcess`: open the default mic for ~3 s → a snapshot lists the test exe with `IsRunningInput == true`; ≤ 2 s after closing, `IsRunningInput == false`. Skip with a message if no active capture endpoint exists.
- `EnumerationCostIsBounded`: 20 consecutive `CaptureSnapshot()` calls; log median/p95; assert median < 250 ms (spike: 16 ms median, p95 76 ms).
**Verify**: build; the three device tests pass locally; mapper tests pass in the non-Device run.
### Step 5: Ledger.
Update `windows/UPSTREAM_SYNC.md` with the `AppFamilies` divergence (Windows prefixes, `MainAppId`, extra denylist/helper substrings) and the "Manual verification" results, if any were run.

## Test plan

10 ported tests (identifier-substituted), AppFamilies coverage test, camera-null detector test, snapshot-mapper unit tests, 3 device tests.

### Manual verification (OPERATOR, unverified)

These come from FINDINGS "Scenarios"; none has been run with a real meeting app. They are **not** done criteria for the code, but record each result (PASS / FAIL / not run) in the PR description and in `windows/UPSTREAM_SYNC.md`. For each: run Cue (or the spike recorder `dotnet run --project windows/spikes/DetectionSpike -- --out timelines\<n>-<name> --redact-titles`) for ≥ 60 s including join and hang-up, and note wall-clock join/hang-up times.

| # | Scenario | Expected | Status | What to check |
|---|---|---|---|---|
| 1 | Teams (new) call, camera off | call | UNVERIFIED | Capture `Active` on `ms-teams.exe` or on `msedgewebview2.exe` whose resolved ancestor is `ms-teams.exe` → detected as Microsoft Teams; ends at hang-up. If the owner resolves to neither, Teams is missed → report. |
| 2 | Zoom call, camera on | call | UNVERIFIED | Capture session owned by `zoom.exe` (or `cpthost.exe`/`aomhost64.exe`) → Zoom detected on input alone. `CameraHot` stays `null`; note whether the camera light was on (input for a future camera source). |
| 3 | Google Meet in Chrome | call | UNVERIFIED (proxy PASS in spike) | Capture `Active` on the `chrome.exe` audio-service PID → Chrome (Web Call); ends ≤ 0.5 s + debounce after leaving with tab open; meeting name from the root-PID window title. |
| 4 | Google Meet in Edge | call | UNVERIFIED (proxy PASS in spike) | Same as #3 with `msedge.exe`. |
| 5 | Slack huddle | call | UNVERIFIED | Capture + render `Active` on `slack.exe` (main or Electron utility child); ends on leaving while Slack stays open. |
| 6 | Discord voice channel | call | UNVERIFIED | Capture on `discord.exe`. Record whether it goes `Inactive` on mute; holding the mic while idle in a channel counts as a call (same as macOS). |
| 7 | YouTube in Chrome, no mic | not a call | UNVERIFIED (proxy PASS in spike) | Render-only on `chrome.exe` → no detection. |
| 8 | Win+H dictation / Voice Access | not a call | UNVERIFIED | Capture on `textinputhost.exe`, then `voiceaccess.exe` → ignored by the denylist. |
| 9 | Sound Recorder recording | not a call | UNVERIFIED | Capture `Active` on `soundrec.exe`, no render → not a call (also denylisted). |
| 10 | Zoom waiting room → join → hang up | start at join, end at hang-up | UNVERIFIED | Needs a second host account. If Zoom opens the mic in the waiting room, detection starts early — accepted (same as macOS); end = capture `Inactive`/`Expired` at leave. |

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] Ported detector/monitor tests pass with unchanged timing constants
- [ ] `Select-String windows/src -Recurse -Pattern "ConsentStore|CapabilityAccessManager"` → no matches (consent store not used as a live signal)
- [ ] Device tests `DetectsActiveRenderSessionForCurrentProcess`, `DetectsActiveCaptureSessionForCurrentProcess`, `EnumerationCostIsBounded` pass locally (`dotnet test windows/tests/Cue.Platform.Tests --filter "Category=Device"`)
- [ ] "Manual verification" table results recorded (PASS / FAIL / not run) — running them is not required for done

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- A ported test cannot pass without changing debounce/timing constants — report; the Windows signal adapter must change instead.
- (Resolved by spike 006: browser calls *are* distinguishable from playback by the capture session; per-tab attribution is not possible, as on macOS — accepted, not a STOP.)
- The capture device test sees no capture session for the test process while the mic is open, or capture sessions never reach `Active` — report; spike 006's core assumption failed on this machine and there is no fallback (the consent store is dead).
- `EnumerationCostIsBounded` median ≥ 250 ms — report before adding caching or push; do not shorten or lengthen the 2 s poll.
- Implementing push notifications appears to require blocking, locking or calling session-manager APIs inside a WASAPI callback — stop; the spike deadlocked doing exactly that. Ship poll-only instead.
- A manual scenario that *was* run contradicts its expected classification (e.g. #1 Teams audio owned by a process that resolves to neither `ms-teams.exe` nor a known family, #7 playback detected as a call) — report with the redacted timeline; do not special-case it in `CallDetector`.
- Adding a camera source (e.g. `MFCreateSensorActivityMonitor`) or a meeting note-taker denylist entry — out of scope here; report as a follow-up rather than implementing.

## Maintenance notes

- App exe names drift (Teams classic → new Teams `ms-teams.exe`; WhatsApp `WhatsApp.exe` → `WhatsApp.Root.exe`). Keep `AppFamilies.cs` the single place to update, with a changelog comment and an "observed / documented" evidence note per entry.
- Camera state is `null` on Windows. Follow-up candidate (FINDINGS "Go/no-go"): `MFCreateSensorActivityMonitor` / `IMFSensorActivitiesReportCallback` (Windows 10 1809+, per-process camera streaming, push-based) behind the inspector, verified with manual scenario #2.
- The consent store may be re-enabled on a future Windows build. The spike recorder (`windows/spikes/DetectionSpike`, `ConsentMonitor.cs`) still logs `consent` rows, so re-check with it before reconsidering that signal.
- To diagnose a misdetection in the field, run the spike recorder with `--redact-titles` alongside Cue; never share unredacted timelines (they contain other apps' sessions and window titles).
