# Upstream sync ledger

Tracks which upstream files (`maccman/cue`, `Sources/`) have been ported to the Windows solution.

## Last ported upstream commit

`3c93cab` (fork point).

## Sync procedure

Never add `maccman/cue` as a push remote. Fetch it by URL only, for the diff:

1. `git fetch https://github.com/maccman/cue.git main`
2. `git diff <last-ported-sha>..FETCH_HEAD -- Sources Tests`
3. Port each delta into the matching C# file and port or update the matching tests.
4. Update the rows below, then set "Last ported upstream commit" to the new upstream SHA.

## Files

Status values: `TODO`, `IN PROGRESS`, `DONE`, `SKIPPED` (with reason). Each porting plan fills in the C# file and sets Status.

| Swift file | C# file | Plan | Status |
|---|---|---|---|
| `Sources/CueApp/CueApp.swift` | — | — | TODO |
| `Sources/CueApp/DemoScreenshotRenderer.swift` | — | — | TODO |
| `Sources/CueApp/HUD/HUDDossierCardView.swift` | — | — | TODO |
| `Sources/CueApp/HUD/HUDHeaderView.swift` | — | — | TODO |
| `Sources/CueApp/HUD/HUDIdleView.swift` | — | — | TODO |
| `Sources/CueApp/HUD/HUDPostCallView.swift` | — | — | TODO |
| `Sources/CueApp/HUD/HUDPreemptedQuestionsView.swift` | — | — | TODO |
| `Sources/CueApp/HUD/HUDTheme.swift` | — | — | TODO |
| `Sources/CueApp/HUD/HUDTipCardView.swift` | — | — | TODO |
| `Sources/CueApp/HUD/HUDTranscriptDrawerView.swift` | — | — | TODO |
| `Sources/CueApp/HUD/HUDView.swift` | — | — | TODO |
| `Sources/CueApp/HUDPanel.swift` | — | — | TODO |
| `Sources/CueApp/LinkChipsView.swift` | — | — | TODO |
| `Sources/CueApp/SettingsView.swift` | — | — | TODO |
| `Sources/CueApp/VisualCardView.swift` | — | — | TODO |
| `Sources/CueCore/Agents/AgentBackend.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Claude/ClaudeCLIBackend.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Claude/ClaudeCLILaunchSpec.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Claude/ClaudePersistentSession.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Claude/ClaudeStreamParser.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Claude/ClaudeToolCallTracker.swift` | — | — | TODO |
| `Sources/CueCore/Agents/CodexCLIBackend.swift` | — | — | TODO |
| `Sources/CueCore/Agents/ContextStore.swift` | `windows/src/Cue.Core/Agents/ContextStore.cs` | 011 (seam), 012 | PARTIAL: only the nested `CallContextStore.ActiveCardSummary` value type (plan 011 seam for `PromptTemplates.ResearchWorkerPrompt`); the store itself is plan 012 |
| `Sources/CueCore/Agents/ManagedProcessRegistry.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Briefing.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Memory.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Pipeline.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator+PostCall.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Research.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator.swift` | — | — | TODO |
| `Sources/CueCore/Agents/PromptTemplates.swift` | `windows/src/Cue.Core/Agents/PromptTemplates.cs` | 011 | DONE (note: literals copied verbatim; CRLF source line breaks normalized to LF by `LfInterpolatedStringHandler`; `decodeJSON` -> `DecodeJSON<T>`; DTOs registered in `CueJsonContext`; `PromptTemplatesSnapshotTests` compares against the Swift source on every test run. Wording follow-up: prompts still say "Apple Calendar" / "NATIVE APPLE CALENDAR FAST PATH", kept for parity, to revisit with plan 023) |
| `Sources/CueCore/Agents/QuestionExtractor.swift` | `windows/src/Cue.Core/Agents/QuestionExtractor.cs` | 008 | PARTIAL: HeuristicSpeechTrigger only (plus `ExtractedIntent`, `QuestionExtractionResult`); `AppleFoundationQuestionExtractor` / `@Generable` types not ported (Tier 0, out of scope for v1) |
| `Sources/CueCore/Audio/AcousticEchoCanceller.swift` | — | — | TODO |
| `Sources/CueCore/Audio/AudioOutputRouteMonitor.swift` | — | — | TODO |
| `Sources/CueCore/Audio/AudioPermissions.swift` | — | — | TODO |
| `Sources/CueCore/Audio/AudioProcessInspector.swift` | — | — | TODO |
| `Sources/CueCore/Audio/CallDetector.swift` | — | — | TODO |
| `Sources/CueCore/Audio/CallEndModels.swift` | — | — | TODO |
| `Sources/CueCore/Audio/CallEndMonitor.swift` | — | — | TODO |
| `Sources/CueCore/Audio/CallEndStateMachine.swift` | — | — | TODO |
| `Sources/CueCore/Audio/DualAudioCaptureManager.swift` | — | — | TODO |
| `Sources/CueCore/Audio/FarewellDetector.swift` | `windows/src/Cue.Core/Audio/FarewellDetector.cs` | 008 | DONE (note: `FarewellState` enum-with-payload is a `readonly record struct` with `Kind`/`Channel`/`DetectedAt`; test `CallEndDetectionTests.swift:98` is skipped until plan 009 ports `CallEndStateMachine`, interim test covers parts 1-2) |
| `Sources/CueCore/Audio/LockFreeRingBuffer.swift` | — | — | TODO |
| `Sources/CueCore/Audio/MicrophoneCapture.swift` | — | — | TODO |
| `Sources/CueCore/Audio/ProcessAudioTap.swift` | — | — | TODO |
| `Sources/CueCore/Calendar/CalendarEventProvider.swift` | `windows/src/Cue.Core/Calendar/CalendarModels.cs`, `windows/src/Cue.Core/Calendar/CalendarMeetingSelector.cs` | 011 | PARTIAL: pure parts only (`CalendarAccessStatus`, `CalendarAttendee`, `CalendarMeetingContext`, `CalendarFetchResult`, `selectBestMeeting` -> `CalendarMeetingSelector.SelectBestMeeting`); EventKit access/fetch not ported (plan 023 supplies Google Calendar). Notes: `URL` -> `Uri` (`OriginalString`); time-zone abbreviations via `SwiftTimeZone` (US names, else `GMT±H`); final tie-break uses invariant culture instead of `localizedCaseInsensitiveCompare` |
| `Sources/CueCore/Logging/CueLogger.swift` | `windows/src/Cue.Core/Logging/CueLogger.cs` | 008 | DONE (note: log dir `CuePaths.Logs()` = `%LOCALAPPDATA%\Cue\Logs`; os.Logger -> `Trace`; POSIX `0600` -> `CreateOwnerOnlyFile` hook, DACL implementation in plan 021; implements `ISettingsStoreLog`) |
| `Sources/CueCore/Memory/MarkdownMemoryStore.swift` | — | — | TODO |
| `Sources/CueCore/Memory/MemoryModels.swift` | `windows/src/Cue.Core/Memory/MemoryModels.cs` | 007 | DONE |
| `Sources/CueCore/Models/CallModels.swift` | `windows/src/Cue.Core/Models/CallModels.cs` | 007 | DONE |
| `Sources/CueCore/Models/SettingsStore.swift` | `windows/src/Cue.Core/Models/SettingsStore.cs` | 007 | DONE (note: CueLogger calls go through the `ISettingsStoreLog` seam, implemented by `CueLogger` since plan 008) |
| `Sources/CueCore/Models/VisualModels.swift` | `windows/src/Cue.Core/Models/VisualModels.cs` | 007 | DONE (note: test `PersistenceAndSecurityTests.swift:66` CardVisual decoding un-skipped by plan 011; interim `LenientCardVisual` test removed) |
| `Sources/CueCore/Persistence/CallExporter.swift` | — | — | TODO |
| `Sources/CueCore/Transcription/AppleSpeechEngine.swift` | — | — | TODO |
| `Sources/CueCore/Transcription/TranscriptCleaner.swift` | `windows/src/Cue.Core/Transcription/TranscriptCleaner.cs` | 008 | DONE (note: NFC + `ToLowerInvariant`, as Swift; Swift full case mapping vs .NET simple case mapping differs only for rare characters) |
| `Sources/CueCore/Transcription/TranscriptionEngine.swift` | — | — | TODO |
| `Sources/CueCore/Updates/ReleaseUpdater.swift` | — | — | TODO |
