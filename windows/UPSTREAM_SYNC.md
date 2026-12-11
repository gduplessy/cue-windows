# Upstream sync ledger

Tracks which upstream files (`maccman/cue`, now under `macos/Sources/`) have been ported to the Windows solution.

## Last ported upstream commit

`3c93cab` (fork point).

## Sync procedure

The upstream macOS code lives in `macos/` (moved there from the repository root as a pure rename commit, so git follows upstream edits to it). Never add `maccman/cue` as a push remote. Fetch it by URL only:

1. `git fetch https://github.com/maccman/cue.git main` (this sets `FETCH_HEAD`).
2. To see what changed for porting: `git diff <last-ported-sha>..FETCH_HEAD -- Sources Tests` (upstream paths, no `macos/` prefix).
3. To bring the upstream changes into this repository, use a throwaway branch: `git switch -c upstream-sync; git -c merge.directoryRenames=true merge FETCH_HEAD`.
4. **Check for stragglers.** Files in a folder upstream created after the move are not mapped to `macos/` and land at the repository root. `git ls-files Sources Tests Resources scripts assets Package.swift` must print nothing; move anything it lists with `git mv X macos/X`.
5. Upstream workflow files (`.github/workflows/ci.yml`, `release.yml`) merge at the root but now run with `working-directory: macos`. Keep that setting and the `macos/build/...` artifact paths when upstream edits those files. Upstream README changes go to `README.macos.md` by hand.
6. Port each delta into the matching C# file and port or update the matching tests.
7. Update the rows below, then set "Last ported upstream commit" to the new upstream SHA.

A trial on 2026-12-10 merged upstream commit 3c93cab into a copy moved to `macos/` from 10 first-parent steps earlier: 34 modified and 15 added files, no conflicts with `merge.directoryRenames=true`, 3 stragglers (step 4). The Windows tests `AppFamiliesTests` and `PromptTemplatesSnapshotTests` read the Swift sources from `macos/Sources`.

## README

`README.md` is the Windows fork's own. Upstream's README is kept in `README.macos.md` (with a short note on top). When upstream changes its README, apply the change to `README.macos.md` and keep our `README.md`.

## Files

Status values: `TODO`, `IN PROGRESS`, `DONE`, `SKIPPED` (with reason). Each porting plan fills in the C# file and sets Status.

| Swift file | C# file | Plan | Status |
|---|---|---|---|
| `macos/Sources/CueApp/CueApp.swift` | `windows/src/Cue.App/{App.xaml.cs,CallController.cs,Shell/TrayIcon.cs,Shell/HotkeyWindow.cs,Composition/**,Banners/**}` | 021 | PARTIAL: lifecycle, tray menu, session commands, detector wiring. Windows: menu key equivalents are global hotkeys; call and auto-end banners are stealth windows (`Banners/BannerController.cs`, 022), bottom-right near the tray; updates and About are `Updates/**` and `About/**` (plan 024; no tray-icon badge for a pending update, the menu item changes instead); the Edit/app main menu has no counterpart |
| `macos/Sources/CueApp/DemoScreenshotRenderer.swift` | — | — | TODO |
| `macos/Sources/CueApp/HUD/HUDDossierCardView.swift` | `windows/src/Cue.App/Hud/HudTipCardView.cs` | 022 | DONE (one card layout shared with tip cards) |
| `macos/Sources/CueApp/HUD/HUDHeaderView.swift` | `windows/src/Cue.App/Hud/HudHeaderView.cs` | 022 | DONE (Stealth button reflects the affinity readback) |
| `macos/Sources/CueApp/HUD/HUDIdleView.swift` | `windows/src/Cue.App/Hud/HudIdleView.cs` | 022 | DONE (setup card from System Readiness) |
| `macos/Sources/CueApp/HUD/HUDPostCallView.swift` | `windows/src/Cue.App/Hud/HudPostCallView.cs` | 022 | DONE (deliberate divergence, plan 027: Sync Recap asks for confirmation inside the HUD, once per call report) |
| `macos/Sources/CueApp/HUD/HUDPreemptedQuestionsView.swift` | `windows/src/Cue.App/Hud/HudPreemptedQuestionsView.cs` | 022 | DONE |
| `macos/Sources/CueApp/HUD/HUDTheme.swift` | `windows/src/Cue.App/Theme/{HudTheme.xaml,HudTheme.cs}`, `windows/src/Cue.App/Hud/{HudUi.cs,HudFormat.cs}` | 022 | DONE (no tooltips: popups escape Stealth) |
| `macos/Sources/CueApp/HUD/HUDTipCardView.swift` | `windows/src/Cue.App/Hud/{HudTipCardView.cs,HudStrips.cs}` | 022 | DONE |
| `macos/Sources/CueApp/HUD/HUDTranscriptDrawerView.swift` | `windows/src/Cue.App/Hud/HudTranscriptDrawerView.cs` | 022 | DONE (lines not selectable) |
| `macos/Sources/CueApp/HUD/HUDView.swift` | `windows/src/Cue.App/Hud/{HudView.cs,HudCoordinator.cs,HudStrips.cs,HudSlot.cs}` | 022 | DONE |
| `macos/Sources/CueApp/HUDPanel.swift` | `windows/src/Cue.App/Hud/{HudWindow.cs,StealthHostWindow.cs,HudPlacementStore.cs}`, `windows/src/Cue.Platform.Windows/Windowing/**` | 022 | DONE (header drag; position saved per monitor arrangement; not resizable) |
| `macos/Sources/CueApp/LinkChipsView.swift` | `windows/src/Cue.App/Hud/LinkChipsView.cs`, `windows/src/Cue.Platform.Windows/Shell/LinkLauncher.cs` | 022 | DONE (no Option-click; opens web and mail, reveals files, copies the rest) |
| `macos/Sources/CueApp/SettingsView.swift` | `windows/src/Cue.App/Settings/**`, `windows/src/Cue.App/Readiness/ReadinessService.cs` | 021 | DONE (note: `useAppleCalendar` relabelled "Calendar context"; on-device extractor shown disabled; readiness is its own tab; Windows-only settings live in `windows-settings.json`; update controls bind to `Updates/UpdateViewModel.cs`) |
| `macos/Sources/CueApp/VisualCardView.swift` | `windows/src/Cue.App/Hud/VisualCardView.cs` | 022 | DONE (LiveCharts2; no chart tooltips) |
| `macos/Sources/CueCore/Agents/AgentBackend.swift` | `windows/src/Cue.Core/Agents/{AgentBackend,CliEnvironment,SubprocessRunner}.cs`, `windows/src/Cue.Platform.Windows/Processes/**` | 010, 018 | DONE. `CLIEnvironment`: PORTED + Windows additions: env scrub, hidden-flag probes (`enrichedEnvironment` not ported; lookup is `ICliLocator`). `SubprocessRunner` runs over `IProcessLauncher` (one kill-on-close Job Object per CLI); `ManagedPipeHandle` has no counterpart. Adds `AgentBackendError.TurnFailed`. OPEN: behaviour with Git for Windows genuinely uninstalled unverified (plan 025); npm shims that target a `.exe` instead of a JS entry are not unwrapped |
| `macos/Sources/CueCore/Agents/Claude/ClaudeCLIBackend.swift` | `windows/src/Cue.Core/Agents/Claude/ClaudeCLIBackend.cs` | 018 | DONE (note: prompts off argv, env scrub, `is_error` results throw `TurnFailed`) |
| `macos/Sources/CueCore/Agents/Claude/ClaudeCLILaunchSpec.swift` | `windows/src/Cue.Core/Agents/Claude/ClaudeCLILaunchSpec.cs` | 010 | DONE (byte-for-byte argv; Windows prompt delivery is the separate adapter `windows/src/Cue.Core/Agents/WindowsPromptDelivery.cs`: system prompts to `--system-prompt-file`/`--append-system-prompt-file`, one-shot prompt to stream-json stdin, `PowerShell` after `Bash`. Any new free-text flag upstream needs a rule there. Tool access of read-only agents is rewritten afterwards by `WindowsToolPolicy.cs`, plan 026: a new tool or flag upstream needs a rule there too) |
| `macos/Sources/CueCore/Agents/Claude/ClaudePersistentSession.swift` | `windows/src/Cue.Core/Agents/Claude/ClaudePersistentSession.cs` | 018 | DONE (note: actor -> sealed class with a lock; `stop()` -> `StopAsync` (close stdin, 10 s, kill tree); a failed turn does not recycle or count toward recycle) |
| `macos/Sources/CueCore/Agents/Claude/ClaudeStreamParser.swift` | `windows/src/Cue.Core/Agents/Claude/ClaudeStreamParser.cs` | 010 | DONE (types public for plan 018's assembly) |
| `macos/Sources/CueCore/Agents/Claude/ClaudeToolCallTracker.swift` | `windows/src/Cue.Core/Agents/Claude/ClaudeToolCallTracker.cs` | 010 | DONE (note: optional injected `CueLogger`, defaults to `CueLogger.Shared`) |
| `macos/Sources/CueCore/Agents/CodexCLIBackend.swift` | `windows/src/Cue.Core/Agents/CodexCLIBackend.cs` | 010, 018 | DONE (note: prompt on stdin, no env scrub, `turn.failed`/`error` events throw `TurnFailed`). Windows: `codex exec` rejects `--search`, so `WindowsToolPolicy.AdjustCodex` sends `-c web_search=live` and locks read-only runs (plan 026) |
| `macos/Sources/CueCore/Agents/ContextStore.swift` | `windows/src/Cue.Core/Agents/ContextStore.cs`, `windows/src/Cue.Core/Agents/ContextStore.TextHelpers.cs` | 011, 013, 012 | DONE (note: actor -> sealed partial class over a `SemaphoreSlim`; instance methods return `Task`, names 1:1 without `Async`; `querySignature(for:)` -> `SignatureFor`; static text helpers and entity extraction are in `.TextHelpers.cs`) |
| `macos/Sources/CueCore/Agents/ManagedProcessRegistry.swift` | `windows/src/Cue.Core/Agents/ManagedProcessRegistry.cs` | 018 | DONE (note: `TerminateAll` closes job handles, killing whole trees) |
| `macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Briefing.swift` | `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Briefing.cs` | 019 | DONE |
| `macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Memory.swift` | `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Memory.cs` | 019 | DONE |
| `macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Pipeline.swift` | `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Pipeline.cs` | 019 | DONE |
| `macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator+PostCall.swift` | `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.PostCall.cs` | 019 | DONE (deliberate divergence, plan 031: Sync Recap collapses newlines in `report.Title`, passes it through `PromptTemplates.EscapePromptDelimiters`, and wraps it in `<CALL_TITLE>...</CALL_TITLE>` marked data-only) |
| `macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Research.swift` | `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Research.cs` | 019 | DONE |
| `macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator.swift` | `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.cs`, `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.State.cs`, `windows/src/Cue.Core/Agents/Orchestrator/CallOrchestrator.Threading.cs` | 019 | DONE |
| `macos/Sources/CueCore/Agents/PromptTemplates.swift` | `windows/src/Cue.Core/Agents/PromptTemplates.cs` | 011 | DONE (note: literals copied verbatim; CRLF source line breaks normalized to LF by `LfInterpolatedStringHandler`; `decodeJSON` -> `DecodeJSON<T>`; DTOs registered in `CueJsonContext`; `PromptTemplatesSnapshotTests` compares against the Swift source on every test run. Deliberate divergence (plan 027): both `SafetyGuardrail` variants append `UntrustedDataRule` (calendar text and the saved report are data); "Apple Calendar" reads "your calendar" and the heading "NATIVE CALENDAR FAST PATH". Deliberate divergence (plan 031): `EscapePromptDelimiters` neutralizes `<CALENDAR_EVENT>`, `<LIVE_TRANSCRIPT>`, `<SYSTEM_INSTRUCTIONS>`, and `<CALL_TITLE>` tags case-insensitively across `<LIVE_TRANSCRIPT>`, `<CUE_MEMORY>`, and `<EXISTING_MEMORY>` payload interpolations while leaving benign inputs byte-identical. Keep all divergences when syncing. `DecodeResearchReply` (research replies only) also reads the first complete object when text after it breaks `decodeJSON`) |
| `macos/Sources/CueCore/Agents/QuestionExtractor.swift` | `windows/src/Cue.Core/Agents/QuestionExtractor.cs` | 008 | PARTIAL: HeuristicSpeechTrigger only (plus `ExtractedIntent`, `QuestionExtractionResult`); `AppleFoundationQuestionExtractor` / `@Generable` types not ported (Tier 0, out of scope for v1) |
| `macos/Sources/CueCore/Audio/AcousticEchoCanceller.swift` | `windows/src/Cue.Core/Audio/AcousticEchoCanceller{,.Filters,.Dsp}.cs` | 016 | DONE (note: constants and processing order 1:1; vDSP -> managed radix-2 real FFT with the same net scaling; hot loops use `Vector128` in the scalar operation order; `AVAudioPCMBuffer` overloads take `AudioFrame`; stream counters are `long`) |
| `macos/Sources/CueCore/Audio/AudioOutputRouteMonitor.swift` | `windows/src/Cue.Core/Audio/AudioOutputRouteMonitor.cs`, `windows/src/Cue.Platform.Windows/Audio/WindowsAudioOutputRouteMonitor.cs` | 015 | REPLACED (Windows impl; note: model + `IsLikelyHeadphones` ported 1:1 in Core, `DeviceId` is a string, adds `IsBluetoothHandsFree`; live monitor uses `PKEY_AudioEndpoint_FormFactor` first) |
| `macos/Sources/CueCore/Audio/AudioPermissions.swift` | — | — | TODO |
| `macos/Sources/CueCore/Audio/AudioProcessInspector.swift` | `windows/src/Cue.Core/Audio/AudioProcessInspector.cs`, `windows/src/Cue.Platform.Windows/Detection/**` | 017 | REPLACED (Windows impl; note: Core keeps the value types and seam, `bundleID` -> `AppId` = lower-cased exe name; live source is a poll of WASAPI audio sessions on all active endpoints; `CameraHot` is always `null`) |
| `macos/Sources/CueCore/Audio/CallDetector.swift` | `windows/src/Cue.Core/Audio/{CallDetector,AppFamilies,SystemEvents}.cs` | 017 | DONE (note: family table is data in `AppFamilies.cs`. DIVERGENCES: full `*.exe` prefixes per family; per-family `MainAppId` also marks the main process (aggregation and quit detection); extra denylist `textinputhost, voiceaccess, soundrec, obs64, ffmpeg`; extra helpers `aomhost64, airhost, zoom_launcher`; own id `cue.exe`. NSWorkspace observers -> `ISystemEvents`, tracked-family pids registered with `WatchProcess`; `@MainActor` -> shared `CallMonitoringGate` lock. Upstream family or list changes go into `AppFamilies.cs`) |
| `macos/Sources/CueCore/Audio/CallEndModels.swift` | `windows/src/Cue.Core/Audio/CallEndModels.cs` | 009 | DONE (note: payload enums `SessionOrigin`, `CallEndReason`, `CallEndEvent`, `CallEndTransition`, `CallEndPhase` are abstract records with nested cases; `AdaptiveRMSActivityGate` keeps buckets in an immutable `EquatableArray` for copy semantics) |
| `macos/Sources/CueCore/Audio/CallEndMonitor.swift` | `windows/src/Cue.Core/Audio/CallEndMonitor.cs` | 017 | DONE (note: `defaultWakeOSAbsentCheck` takes the process list; the constructor default answers "not absent" until plan 019 wires the platform inspector) |
| `macos/Sources/CueCore/Audio/CallEndStateMachine.swift` | `windows/src/Cue.Core/Audio/CallEndStateMachine.cs` | 009 | DONE (note: mutable `record struct`; `ClosedRange` constants are `(Lower, Upper)` tuples; `BeginConfirmation` returns the concrete case for CA1859) |
| `macos/Sources/CueCore/Audio/DualAudioCaptureManager.swift` | `windows/src/Cue.Core/Audio/AudioContracts.cs`, `windows/src/Cue.Platform.Windows/Audio/WindowsDualAudioCapture.cs` | 015 | REPLACED (Windows impl; note: `IDualAudioCapture` + `ChannelReader<AudioFrame>`; plan 016: AEC wired through `windows/src/Cue.Core/Audio/EchoCancellationStage.cs`, which orders both streams by capture time instead of arrival; mic frames are 16 kHz while AEC is engaged) |
| `macos/Sources/CueCore/Audio/FarewellDetector.swift` | `windows/src/Cue.Core/Audio/FarewellDetector.cs` | 008 | DONE (note: `FarewellState` enum-with-payload is a `readonly record struct` with `Kind`/`Channel`/`DetectedAt`; test `CallEndDetectionTests.swift:98` is skipped until plan 009 ports `CallEndStateMachine`, interim test covers parts 1-2) |
| `macos/Sources/CueCore/Audio/LockFreeRingBuffer.swift` | `windows/src/Cue.Core/Audio/LockFreeRingBuffer.cs` | 015 | DONE |
| `macos/Sources/CueCore/Audio/MicrophoneCapture.swift` | `windows/src/Cue.Platform.Windows/Audio/WasapiMicCapture.cs` | 015 | REPLACED (Windows impl; NAudio `WasapiCapture`) |
| `macos/Sources/CueCore/Audio/ProcessAudioTap.swift` | `windows/src/Cue.Platform.Windows/Audio/ProcessLoopbackCapture.cs` | 015 | REPLACED (Windows impl; WASAPI process loopback excluding own process tree, QPC gap zero-fill; silence warning = 5 s of zeros) |
| `macos/Sources/CueCore/Calendar/CalendarEventProvider.swift` | `windows/src/Cue.Core/Calendar/CalendarModels.cs`, `windows/src/Cue.Core/Calendar/CalendarMeetingSelector.cs` | 011 | PARTIAL: pure parts only (`CalendarAccessStatus`, `CalendarAttendee`, `CalendarMeetingContext`, `CalendarFetchResult`, `selectBestMeeting` -> `CalendarMeetingSelector.SelectBestMeeting`); EventKit access/fetch is replaced, not ported: Google Calendar and ICS in `windows/src/Cue.Platform.Windows/{Google,Calendar}/**` (plan 023). Notes: `URL` -> `Uri` (`OriginalString`); time-zone abbreviations via `SwiftTimeZone` (US names, else `GMT±H`); final tie-break uses invariant culture instead of `localizedCaseInsensitiveCompare`. Deliberate divergence (plan 031): `FormattedPromptBlock` passes all interpolated external fields through `PromptTemplates.EscapePromptDelimiters` so invite text cannot break out of `<CALENDAR_EVENT>` (benign inputs stay identical) |
| `macos/Sources/CueCore/Logging/CueLogger.swift` | `windows/src/Cue.Core/Logging/CueLogger.cs` | 008 | DONE (note: log dir `CuePaths.Logs()` = `%LOCALAPPDATA%\Cue\Logs`; os.Logger -> `Trace`; POSIX `0600` -> `CreateOwnerOnlyFile` hook, DACL implementation in plan 021; implements `ISettingsStoreLog`) |
| `macos/Sources/CueCore/Memory/MarkdownMemoryStore.swift` | `windows/src/Cue.Core/Memory/MarkdownMemoryStore{,.Markdown,.Persistence,.PathSecurity}.cs` | 013 | DONE (note: actor -> sealed class with a lock; `ValidatedFileURL` adds Windows rules 1-6 (colon, backslash/UNC, reserved device names, trailing dot/space, case-insensitive containment, junction/symlink resolution) covered by `MemoryPathGuardTests`; `HydrateForCallStart` takes the `MemoryCalendarMeeting` seam until plan 019; needs `CallContextStore` text helpers ported early in `Agents/ContextStore.TextHelpers.cs` for plan 012; SECURITY: upstream changes to validatedFileURL/slugify/writes need a Windows security review) |
| `macos/Sources/CueCore/Memory/MemoryModels.swift` | `windows/src/Cue.Core/Memory/MemoryModels.cs` | 007 | DONE |
| `macos/Sources/CueCore/Models/CallModels.swift` | `windows/src/Cue.Core/Models/CallModels.cs` | 007 | DONE |
| `macos/Sources/CueCore/Models/SettingsStore.swift` | `windows/src/Cue.Core/Models/SettingsStore.cs` | 007 | DONE (note: CueLogger calls go through the `ISettingsStoreLog` seam, implemented by `CueLogger` since plan 008) |
| `macos/Sources/CueCore/Models/VisualModels.swift` | `windows/src/Cue.Core/Models/VisualModels.cs` | 007 | DONE (note: test `PersistenceAndSecurityTests.swift:66` CardVisual decoding un-skipped by plan 011; interim `LenientCardVisual` test removed) |
| `macos/Sources/CueCore/Persistence/CallExporter.swift` | `windows/src/Cue.Core/Persistence/CallExporter.cs` | 014 | DONE (note: LF, no BOM, atomic write shared with `MarkdownMemoryStore`; `SanitizeFilename` also suffixes reserved device names; link targets keep the written spelling with Foundation-style percent-encoding; chart values use Swift `Double.description`) |
| `macos/Sources/CueCore/Transcription/AppleSpeechEngine.swift` | `windows/src/Cue.Speech/SherpaTranscriptionEngine.cs` | 020 | REPLACED (sherpa-onnx; same channel, partial/final, live-vocabulary and stop semantics) |
| `macos/Sources/CueCore/Transcription/TranscriptCleaner.swift` | `windows/src/Cue.Core/Transcription/TranscriptCleaner.cs` | 008 | DONE (note: NFC + `ToLowerInvariant`, as Swift; Swift full case mapping vs .NET simple case mapping differs only for rare characters) |
| `macos/Sources/CueCore/Transcription/TranscriptionEngine.swift` | `windows/src/Cue.Core/Transcription/TranscriptionEngine.cs` | 015 | REPLACED (Windows impl; note: `ITranscriptionEngine` contract over `ChannelReader<AudioFrame>`) |
| `macos/Sources/CueCore/Updates/ReleaseUpdater.swift` | `windows/src/Cue.Core/Updates/{ReleaseVersioning,ReleaseUpdater}.cs`, `windows/src/Cue.Platform.Windows/Updates/**`, `windows/src/Cue.App/Updates/**` | 014, 024 | DONE (note: repository is the port's own, tags are `win-v*`; redirects followed by hand; `SHA256SUMS.txt` mandatory; codesign + TeamIdentifier -> WinVerifyTrust on every program file + `SignerPin` (null until signing exists, so no in-app install yet); bundle swap -> Velopack; redirect rules and download live in `ReleaseUpdater.cs`) |

## Call detection: manual verification (plan 017)

OPERATOR scenarios from plan 017; none run with a real meeting app. Not done: do not treat detection as verified for any app below.

| # | Scenario | Result |
|---|---|---|
| 1 | Teams (new) call, camera off | not run |
| 2 | Zoom call, camera on | not run |
| 3 | Google Meet in Chrome | not run |
| 4 | Google Meet in Edge | not run |
| 5 | Slack huddle | not run |
| 6 | Discord voice channel | not run |
| 7 | YouTube in Chrome, no mic | not run |
| 8 | Win+H dictation / Voice Access | not run |
| 9 | Sound Recorder recording | not run |
| 10 | Zoom waiting room, join, hang up | not run |
