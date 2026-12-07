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
| `Sources/CueCore/Agents/ContextStore.swift` | — | — | TODO |
| `Sources/CueCore/Agents/ManagedProcessRegistry.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Briefing.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Memory.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Pipeline.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator+PostCall.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Research.swift` | — | — | TODO |
| `Sources/CueCore/Agents/Orchestrator/CallOrchestrator.swift` | — | — | TODO |
| `Sources/CueCore/Agents/PromptTemplates.swift` | — | — | TODO |
| `Sources/CueCore/Agents/QuestionExtractor.swift` | `windows/src/Cue.Core/Agents/QuestionExtractor.cs` | 008 | PARTIAL: HeuristicSpeechTrigger only (plus `ExtractedIntent`, `QuestionExtractionResult`); `AppleFoundationQuestionExtractor` / `@Generable` types not ported (Tier 0, out of scope for v1) |
| `Sources/CueCore/Audio/AcousticEchoCanceller.swift` | — | — | TODO |
| `Sources/CueCore/Audio/AudioOutputRouteMonitor.swift` | `windows/src/Cue.Core/Audio/AudioOutputRouteMonitor.cs`, `windows/src/Cue.Platform.Windows/Audio/WindowsAudioOutputRouteMonitor.cs` | 015 | REPLACED (Windows impl; note: model + `IsLikelyHeadphones` ported 1:1 in Core, `DeviceId` is a string, adds `IsBluetoothHandsFree`; live monitor uses `PKEY_AudioEndpoint_FormFactor` first) |
| `Sources/CueCore/Audio/AudioPermissions.swift` | — | — | TODO |
| `Sources/CueCore/Audio/AudioProcessInspector.swift` | — | — | TODO |
| `Sources/CueCore/Audio/CallDetector.swift` | — | — | TODO |
| `Sources/CueCore/Audio/CallEndModels.swift` | — | — | TODO |
| `Sources/CueCore/Audio/CallEndMonitor.swift` | — | — | TODO |
| `Sources/CueCore/Audio/CallEndStateMachine.swift` | — | — | TODO |
| `Sources/CueCore/Audio/DualAudioCaptureManager.swift` | `windows/src/Cue.Core/Audio/AudioContracts.cs`, `windows/src/Cue.Platform.Windows/Audio/WindowsDualAudioCapture.cs` | 015 | REPLACED (Windows impl; note: `IDualAudioCapture` + `ChannelReader<AudioFrame>`; AEC wiring pending plan 016) |
| `Sources/CueCore/Audio/FarewellDetector.swift` | `windows/src/Cue.Core/Audio/FarewellDetector.cs` | 008 | DONE (note: `FarewellState` enum-with-payload is a `readonly record struct` with `Kind`/`Channel`/`DetectedAt`; test `CallEndDetectionTests.swift:98` is skipped until plan 009 ports `CallEndStateMachine`, interim test covers parts 1-2) |
| `Sources/CueCore/Audio/LockFreeRingBuffer.swift` | `windows/src/Cue.Core/Audio/LockFreeRingBuffer.cs` | 015 | DONE |
| `Sources/CueCore/Audio/MicrophoneCapture.swift` | `windows/src/Cue.Platform.Windows/Audio/WasapiMicCapture.cs` | 015 | REPLACED (Windows impl; NAudio `WasapiCapture`) |
| `Sources/CueCore/Audio/ProcessAudioTap.swift` | `windows/src/Cue.Platform.Windows/Audio/ProcessLoopbackCapture.cs` | 015 | REPLACED (Windows impl; WASAPI process loopback excluding own process tree, QPC gap zero-fill; silence warning = 5 s of zeros) |
| `Sources/CueCore/Calendar/CalendarEventProvider.swift` | — | — | TODO |
| `Sources/CueCore/Logging/CueLogger.swift` | `windows/src/Cue.Core/Logging/CueLogger.cs` | 008 | DONE (note: log dir `CuePaths.Logs()` = `%LOCALAPPDATA%\Cue\Logs`; os.Logger -> `Trace`; POSIX `0600` -> `CreateOwnerOnlyFile` hook, DACL implementation in plan 021; implements `ISettingsStoreLog`) |
| `Sources/CueCore/Memory/MarkdownMemoryStore.swift` | — | — | TODO |
| `Sources/CueCore/Memory/MemoryModels.swift` | `windows/src/Cue.Core/Memory/MemoryModels.cs` | 007 | DONE |
| `Sources/CueCore/Models/CallModels.swift` | `windows/src/Cue.Core/Models/CallModels.cs` | 007 | DONE |
| `Sources/CueCore/Models/SettingsStore.swift` | `windows/src/Cue.Core/Models/SettingsStore.cs` | 007 | DONE (note: CueLogger calls go through the `ISettingsStoreLog` seam, implemented by `CueLogger` since plan 008) |
| `Sources/CueCore/Models/VisualModels.swift` | `windows/src/Cue.Core/Models/VisualModels.cs` | 007 | DONE (note: test `PersistenceAndSecurityTests.swift:66` CardVisual decoding is skipped until plan 011 ports `PromptTemplates`; interim `LenientCardVisual` test covers it) |
| `Sources/CueCore/Persistence/CallExporter.swift` | — | — | TODO |
| `Sources/CueCore/Transcription/AppleSpeechEngine.swift` | — | — | TODO |
| `Sources/CueCore/Transcription/TranscriptCleaner.swift` | `windows/src/Cue.Core/Transcription/TranscriptCleaner.cs` | 008 | DONE (note: NFC + `ToLowerInvariant`, as Swift; Swift full case mapping vs .NET simple case mapping differs only for rare characters) |
| `Sources/CueCore/Transcription/TranscriptionEngine.swift` | `windows/src/Cue.Core/Transcription/TranscriptionEngine.cs` | 015 | REPLACED (Windows impl; note: `ITranscriptionEngine` contract over `ChannelReader<AudioFrame>`) |
| `Sources/CueCore/Updates/ReleaseUpdater.swift` | — | — | TODO |
