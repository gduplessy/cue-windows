# Plan 021: Build the WPF app shell: composition root, tray menu, global hotkeys, Settings and System Readiness

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueApp/CueApp.swift Sources/CueApp/SettingsView.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: L
- **Risk**: MED
- **Depends on**: plans/018-cli-process-host-and-backends.md, plans/019-port-call-orchestrator.md, plans/020-speech-engine-sherpa-onnx.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 008 (binding)

- Pass `CueLogger.Shared` to the primary `SettingsStore` (`new SettingsStore(FileSettingsStorage.CreateDefault(), CueLogger.Shared)`); it implements `ISettingsStoreLog`. Do not pass it to secondary stores (Swift toggles LLM tracing only for `UserDefaults.standard`).
- Set `CueLogger.Shared.CreateOwnerOnlyFile = OwnerOnlyFile.Create` at startup, before settings load (settings can enable LLM tracing). The hook must create or truncate the file and return a writable stream.

## Why this matters

This is the first time a user can run Cue on Windows: a tray app that starts with Windows, lets them start
and stop a live session, configure everything upstream's Settings window offers, and see at a glance whether
the machine is ready (CLI found and logged in, mic allowed, speech model downloaded). It also wires every
ported and platform component together in one composition root.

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

- `Sources/CueApp/CueApp.swift` (608) — accessory app (no Dock icon). Menu items (lines 210–257): "Show / Focus Cue HUD" (⌘⇧H), "Start Live Call Assist" (⌘⇧L), "End Call & Export Markdown", "Clear HUD" (⌘K), "Open Saved Call Notes Folder", "Open Memory Folder", "Open Diagnostic Log (cue.log)", "Open Logs & Traces Folder", "Settings…", "Check for Updates…", "Quit Cue". Also wires `CallDetector` → banner → `startSession`, and `applicationWillTerminate` → `ManagedProcessRegistry.shared.terminateAll()`.
- `Sources/CueApp/SettingsView.swift` (1049) — tabs "General" and "Prompts"; General sections: Assistant (backend, models, CLI paths), During Calls, Notes & Identity, Memory, Vocabulary, Updates. Read the file for every control, its binding to `AppSettings`, and help text — port all of them.
- Packages to add: `CommunityToolkit.Mvvm`, `H.NotifyIcon.Wpf`, `Microsoft.Extensions.DependencyInjection` (composition root), `WPF-UI` *or* the built-in .NET 9+ Fluent theme (`ThemeMode="System"`) — use the built-in Fluent theme unless it lacks a needed control.
- Windows hotkeys (global, `RegisterHotKey` on a hidden message-only window; configurable in Settings, defaults): Ctrl+Shift+H show/focus HUD, Ctrl+Shift+L start live session, Ctrl+Shift+K clear HUD, Ctrl+Shift+E end call & export. On `ERROR_HOTKEY_ALREADY_REGISTERED`, show the conflict in Settings instead of failing.
- Single instance: named mutex `Local\Cue.Windows.SingleInstance`; second launch signals the first (named event) to show the HUD.
- Start with Windows: `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` value `Cue` (toggle in Settings, default on after first-run consent).
- Owner-only files: implement `OwnerOnlyFile.Create(path)` in `Cue.Platform.Windows/Security/` (create with a DACL granting only the current user SID full control, protected from inheritance) and assign it to the `CueLogger` hook introduced in plan 008.
- System Readiness panel (in Settings, also shown on first run), each row with status + fix action: Claude CLI found/version ≥ FINDINGS minimum (plan 004) and logged in (run `claude --version`; never read credentials); Codex CLI (optional); Git for Windows (for Claude's Bash tool); microphone privacy allowed (`ConsentStore\microphone` value `Value` = `Allow` for user and `NonPackaged`); speech model status (plan 020, with Download button and progress); calendar/account (placeholder until plan 023).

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

**In scope**: `windows/src/Cue.App/**` (except HUD/banner views, plan 022), `windows/src/Cue.Platform.Windows/{Hotkeys,Security,Startup}/**`, `windows/Directory.Packages.props`, Platform/App tests, `windows/UPSTREAM_SYNC.md` (`CueApp.swift`, `SettingsView.swift`).
**Out of scope**: HUD, banners, visual cards (plan 022); Google sign-in (plan 023); installer/updates (plan 024); upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/021-app-shell-tray-hotkeys-settings origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Composition root (`App.xaml.cs`): DI container registering every service from plans 007–020; `ShutdownMode=OnExplicitShutdown`; on exit and on `AppDomain.UnhandledException` call `ManagedProcessRegistry.TerminateAll()` then flush the logger
**Verify**: `dotnet run --project windows/src/Cue.App` → tray icon appears, no window; Quit exits with code 0.
### Step 2: Tray menu with the items listed above (open-folder actions use `explorer.exe` with the folder path as a single argument)
**Verify**: manual: every item works; "End Call" disabled when idle.
### Step 3: Global hotkeys service + tests for the parser/formatter of hotkey strings (`"Ctrl+Shift+H"` ↔ modifiers/VK)
**Verify**: unit tests pass; manual: Ctrl+Shift+L starts a session while another app has focus.
### Step 4: Settings window (all upstream controls + Windows: hotkeys, start with Windows, model selection) bound to `SettingsStore`
**Verify**: change every setting, restart the app, values persist (`%APPDATA%\Cue\settings.json`).
### Step 5: System Readiness panel
**Verify**: with Claude CLI renamed/missing, the row shows "Not found" with a fix hint; restoring it flips to OK after "Re-check".
### Step 6: Call-detection banner hook: until plan 022 lands, show a Windows toast/notification "Call detected in <app> — Start Cue?" with a Start action
**Verify**: manual with a Teams/Zoom call.

## Test plan

Unit: hotkey parsing, readiness checks with fakes, owner-only DACL test (create file, read ACL, assert single ACE for current SID). Manual checklist for the tray and Settings recorded in the PR.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `OwnerOnlyFileHasSingleUserAce` test passes
- [ ] App starts, runs a live session end-to-end with real audio and the real CLI, and exports Markdown (operator-verified)

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- A Settings control maps to a macOS-only capability (e.g. Apple Calendar specifics) — keep the setting, relabel per the field's Windows doc comment from plan 007, and list it in the report; do not delete settings.

## Maintenance notes

- New upstream settings must be added here and in plan 007's converters together.
- Keep the composition root the only place that knows concrete Windows types.

## Carry-over from plan 018 (binding)

- System Readiness: `new CliEnvironment(host.Locator).CheckReadinessAsync(settings, new WindowsCliProbe(host), gitBashPath)` returns paths, probe results (`Supported` + requirement text) and the Git bash path. Show Git as recommended, never as a blocker.
- Auth failure: catch `AgentBackendError.TurnFailed` and, when `CliEnvironment.IsAuthFailure(error.ResultText)`, show "run `claude` and /login".
- Seam: `AppSettings` has no Git bash path. If the app offers one, store it and set `CliHost.GitBashPath` (re-added after the env scrub). Leave it `null` otherwise.
- Quit handler: `ManagedProcessRegistry.Shared.TerminateAll()`.

## Carry-over from plan 020 (binding)

- Add `<activeCodePage>UTF-8</activeCodePage>` (namespace `http://schemas.microsoft.com/SMI/2019/WindowsSettings`)
  to the `Cue.App` application manifest. Without it, models under a non-ASCII path (any user profile such as
  `José`) fail to load; with it, Latin and Cyrillic paths were verified to load.
- Composition root: create one `SherpaTranscriptionEngine(SpeechOptions, ModelManager, CueLogger)` and call
  `LoadAsync()` at start-up. Call it again after the high-accuracy download finishes (no restart needed).
- No settings fields exist yet for the models root or the transcription mode. Add them to Settings and map them to
  `SpeechOptions.ModelsRoot` and `SpeechOptions.Mode` (shipped default: `SpeechOptions.DefaultMode`). Build the
  `ModelManager` from the same root.
- Download UI and System Readiness: `ModelManager.GetStatus(id)` / `DownloadAsync(id, progress, ct)`. Default =
  `ModelManifest.ZipformerId`; high accuracy = `ParakeetId` plus `SileroVadId`. A failed verification throws
  `ModelIntegrityException`; an interrupted download resumes on the next call. Show the attributions from
  `THIRD_PARTY_NOTICES.md` (Parakeet is CC-BY-4.0).

## Carry-over from plan 019 (binding)

- Construct one orchestrator on the UI thread:
  `new CallOrchestrator(settingsStore, speechEngine, audioCapture, SynchronizationContext.Current!, callEndMonitor, backendFactory: null, agentRuntime: new CliAgentRuntime(cliHost), logger: log)`.
  Without `agentRuntime` every model call fails with `CliNotFound`. Bind to its `INotifyPropertyChanged`; collections are replaced, never mutated.
- Call the orchestrator only on that context. `Dispose()` it on quit, before `ManagedProcessRegistry.Shared.TerminateAll()`.
- Detection wiring (from plan 017) is not done in Core:
  - `new CallDetector(new WindowsAudioProcessInspector(log), systemEvents: new WindowsSystemEvents(log), log: log)`; call `Start()`; dispose all three.
  - Monitor wake check: `(key, dedicated) => CallEndMonitor.DefaultWakeOSAbsentCheck(inspector.CaptureSnapshot().Processes, key, dedicated)`.
  - Forward `OnMonitoringSnapshot`, `OnTrackedAppTerminated`, `OnSystemWillSleep`, `OnSystemDidWake` to the `Handle*` methods by **posting** to the UI context
    (they arrive on thread-pool threads under `CallMonitoringGate`). `HandleSystemDidWake(sleepDuration, date)` takes the arguments in the opposite order to the event.
  - `orchestrator.OnTrackedFamilyChanged` → `detector.BindTrackedFamily`.
  - Meeting name: `WindowTitleReader.ReadTitles(pid)` only after detection; never log titles unredacted.
- `ICalendarProvider` defaults to `NullCalendarProvider` (real provider: plan 023). `UseAppleCalendar` gates it; relabel the setting.
- `IQuestionExtractor` has no Windows implementation; pass `null`. Hide or disable the on-device extractor setting.
- Show `ErrorMessage`, `LastMemoryStatusMessage` and worker state; a lookup that finds nothing is removed from `Workers`.
- Transcripts from the default speech mode are UPPERCASE without punctuation. Recasing for the HUD and prompts is an open decision.
- `Cue.Harness` (`windows/tools/Cue.Harness`) is the reference composition for settings, backends and shutdown.
