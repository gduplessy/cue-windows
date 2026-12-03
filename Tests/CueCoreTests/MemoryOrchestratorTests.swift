@preconcurrency import AVFoundation
import Foundation
import Testing
@testable import CueCore

@Suite("CallOrchestrator Markdown Memory Integration")
struct MemoryOrchestratorTests {

    // MARK: - Test Doubles

    private actor MockTranscriptionEngine: TranscriptionEngine {
        nonisolated let name = "Mock STT"
        private var vocabularyUpdates: [[String]] = []
        private var stopAllCount = 0

        func startChannel(
            _ channel: AudioChannel,
            audioStream: sending AsyncStream<AVAudioPCMBuffer>,
            onUpdate: @escaping @Sendable (TranscriptionUpdate) -> Void
        ) async throws {}

        func updateVocabulary(_ terms: [String]) async {
            vocabularyUpdates.append(terms)
        }

        func stopAll() async {
            stopAllCount += 1
        }

        func recordedUpdates() -> [[String]] {
            vocabularyUpdates
        }
    }

    private actor RecordingMockBackend: AgentBackend {
        nonisolated let name = "MockBackend"
        private var requests: [AgentRunRequest] = []
        private let handler: @Sendable (AgentRunRequest) throws -> String

        init(handler: @escaping @Sendable (AgentRunRequest) throws -> String) {
            self.handler = handler
        }

        func run(
            _ request: AgentRunRequest,
            onStatus: (@Sendable (String) -> Void)?
        ) async throws -> AgentRunResponse {
            requests.append(request)
            let text = try handler(request)
            return AgentRunResponse(text: text, backendName: name)
        }

        func recordedRequests() -> [AgentRunRequest] {
            requests
        }

        func requests(for role: AgentRole) -> [AgentRunRequest] {
            requests.filter { $0.role == role }
        }
    }

    // MARK: - Helpers

    private struct TestHarness {
        let suiteName: String
        let defaults: UserDefaults
        let exportDir: String
        let memoryDir: String
        let settingsStore: SettingsStore

        @MainActor
        init(configure: (inout AppSettings) -> Void = { _ in }) {
            let id = UUID().uuidString
            let suiteName = "com.cueapp.tests.memory-orch.\(id)"
            let defaults = UserDefaults(suiteName: suiteName)!
            let exportDir = NSTemporaryDirectory() + "cue-mem-orch-export-\(id)"
            let memoryDir = NSTemporaryDirectory() + "cue-mem-orch-vault-\(id)"

            let store = SettingsStore(userDefaults: defaults)
            var settings = AppSettings.default
            settings.backendChoice = .claudeOnly
            settings.useAppleCalendar = false
            settings.useOnDeviceExtractor = false
            settings.allowWebSearch = false
            settings.exportDirectory = exportDir
            settings.memoryDirectory = memoryDir
            settings.memoryEnabled = true
            settings.autoUpdateMemory = true
            settings.userDisplayName = "Alex"
            settings.userContext = "Founder at Northwind Health building B2B clinical analytics."
            configure(&settings)
            store.settings = settings

            self.suiteName = suiteName
            self.defaults = defaults
            self.exportDir = exportDir
            self.memoryDir = memoryDir
            self.settingsStore = store
        }

        func cleanup() {
            defaults.removePersistentDomain(forName: suiteName)
            try? FileManager.default.removeItem(atPath: exportDir)
            try? FileManager.default.removeItem(atPath: memoryDir)
        }
    }

    private func writeFile(_ content: String, atRelativePath relPath: String, inRoot root: String) throws {
        let url = URL(fileURLWithPath: root, isDirectory: true).appendingPathComponent(relPath)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data(content.utf8).write(to: url, options: .atomic)
    }

    private func readFile(atRelativePath relPath: String, inRoot root: String) -> String? {
        let url = URL(fileURLWithPath: root, isDirectory: true).appendingPathComponent(relPath)
        return try? String(contentsOf: url, encoding: .utf8)
    }

    @MainActor
    private func waitForSegmentCount(_ orchestrator: CallOrchestrator, expected: Int) async {
        for _ in 0..<100 {
            if await orchestrator.contextStore.allSegments().count >= expected {
                return
            }
            try? await Task.sleep(nanoseconds: 5_000_000)
        }
    }

    // MARK: - Tests

    @Test("T=0 startSession hydrates learned vocabulary and hot memory, injects <CUE_MEMORY> into briefing, and matches dossier entities")
    @MainActor
    func t0HydrationBriefingAndDossierMatching() async throws {
        let harness = TestHarness { settings in
            settings.customVocabulary = "CustomTerm, SOC 2"
        }
        defer { harness.cleanup() }

        try writeFile(
            """
            # Cue Memory — Alex

            ## User & Company Snapshot
            - Northwind Health sells clinical analytics to regional health systems.

            ## Coaching Preferences
            - Keep answers under 2 bullets.

            ## Your Notes
            Private reminder: ask about HIPAA BAA timeline.
            """,
            atRelativePath: "MEMORY.md",
            inRoot: harness.memoryDir
        )
        try writeFile(
            """
            # Learned Vocabulary

            - Northwind Health
            - SOC 2
            - Priya Nair
            """,
            atRelativePath: "vocabulary.md",
            inRoot: harness.memoryDir
        )
        try writeFile(
            """
            ---
            name: Acme Corp
            domains:
              - acmecorp.com
            aliases:
              - Acme
            last_call: 2026-04-01
            call_count: 2
            ---

            # Acme Corp

            ## Snapshot
            - Regional hospital operator evaluating enterprise analytics.

            ## Key Facts
            - [2026-04-01] Annual budget cycle closes in June.

            ## Open Commitments
            - [ ] [2026-04-01] Alex: Send enterprise security deck.

            ## Your Notes
            """,
            atRelativePath: "orgs/acme-corp.md",
            inRoot: harness.memoryDir
        )

        let mockSpeech = MockTranscriptionEngine()
        let mockBackend = RecordingMockBackend { req in
            switch req.role {
            case .preCallBrief:
                return """
                {
                  "meeting_title": "Acme Corp Enterprise Review",
                  "attendees": ["Jordan Lee (VP IT, Acme Corp)"],
                  "summary": "Reviewing enterprise rollout and security milestones.",
                  "key_facts": ["Evaluating Q2 pilot"],
                  "open_commitments": ["Send enterprise security deck"],
                  "likely_topics": ["SOC 2 compliance"],
                  "links": []
                }
                """
            default:
                return "{}"
            }
        }

        let orchestrator = CallOrchestrator(
            settingsStore: harness.settingsStore,
            speechEngine: mockSpeech,
            backendFactory: { _, _ in mockBackend }
        )

        await orchestrator.startSession(callLabel: "General Sync", enableAudioCapture: false)

        // 1. T=0 vocabulary merges user custom terms first, followed by learned vocabulary without duplicates
        let initialUpdates = await mockSpeech.recordedUpdates()
        #expect(initialUpdates.first == ["CustomTerm", "SOC 2", "Northwind Health", "Priya Nair"])

        // 2. T=0 hot memory is already seeded in CallContextStore even before briefing finishes
        let hotDigest = await orchestrator.contextStore.renderedMemoryContext()
        #expect(hotDigest.contains("Northwind Health sells clinical analytics"))

        // 3. Await pre-call briefing completion
        await orchestrator.briefingTask?.value

        // Pre-call brief prompt received <CUE_MEMORY>
        let briefRequests = await mockBackend.requests(for: .preCallBrief)
        #expect(briefRequests.count == 1)
        #expect(briefRequests[0].prompt.contains("<CUE_MEMORY>"))
        #expect(briefRequests[0].prompt.contains("Northwind Health sells clinical analytics"))

        // 4. Dossier entity matching lazily loaded orgs/acme-corp into CallContextStore and updated vocabulary
        let loadedKeys = await orchestrator.contextStore.loadedMemoryEntityKeys()
        #expect(loadedKeys.contains("orgs/acme-corp"))
        let updatedDigest = await orchestrator.contextStore.renderedMemoryContext()
        #expect(updatedDigest.contains("Annual budget cycle closes in June"))

        let finalUpdates = await mockSpeech.recordedUpdates()
        #expect(finalUpdates.last?.contains("Acme Corp") == true)
        #expect(finalUpdates.last?.contains("Northwind Health") == true)
        #expect(finalUpdates.last?.first == "CustomTerm")

        await orchestrator.stopSessionAndExport()
        #expect(orchestrator.state == .idle)
    }

    @Test("Mid-call phonetic lazy hydration loads misspelled entity Prya -> people/priya-nair without duplicating")
    @MainActor
    func midCallPhoneticLazyHydration() async throws {
        let harness = TestHarness()
        defer { harness.cleanup() }

        try writeFile(
            """
            ---
            name: Priya Nair
            org: Acme Health
            emails:
              - priya@acmehealth.io
            aliases:
              - Priya
            last_call: 2026-04-02
            call_count: 3
            ---

            # Priya Nair

            ## Snapshot
            - VP Product at Acme Health.

            ## Key Facts
            - [2026-04-02] Prefers concise metric tables over prose.

            ## Your Notes
            """,
            atRelativePath: "people/priya-nair.md",
            inRoot: harness.memoryDir
        )

        let mockSpeech = MockTranscriptionEngine()
        let mockBackend = RecordingMockBackend { _ in "{}" }
        let orchestrator = CallOrchestrator(
            settingsStore: harness.settingsStore,
            speechEngine: mockSpeech,
            backendFactory: { _, _ in mockBackend }
        )

        await orchestrator.startSession(callLabel: "Weekly Check-in", enableAudioCapture: false)
        await orchestrator.briefingTask?.value

        // Not matched by generic call label
        #expect(await orchestrator.contextStore.loadedMemoryEntityKeys().isEmpty)

        // Tiny filler utterance is skipped without loading entities
        orchestrator.injectSimulatedUtterance(channel: .remoteSystem, text: "Yeah")
        await orchestrator.midCallMemoryHydrationTask?.value
        #expect(await orchestrator.contextStore.loadedMemoryEntityKeys().isEmpty)

        // Consume initial coach delta cursor (empty memory so far)
        let beforeDelta = await orchestrator.contextStore.consumeDeltaContextForPersistentCoach()
        #expect(!beforeDelta.contains("Priya Nair"))

        // Misspelled proper noun ("Prya") triggers phonetic lazy hydration
        orchestrator.injectSimulatedUtterance(
            channel: .remoteSystem,
            text: "Did Prya send the updated SOC 2 packet yesterday?"
        )
        await orchestrator.midCallMemoryHydrationTask?.value

        let keysAfterFirst = await orchestrator.contextStore.loadedMemoryEntityKeys()
        #expect(keysAfterFirst == ["people/priya-nair"])

        // Persistent coach delta cursor immediately exposes the newly hydrated entity block
        let deltaAfterMatch = await orchestrator.contextStore.consumeDeltaContextForPersistentCoach()
        #expect(deltaAfterMatch.contains("<CUE_MEMORY>"))
        #expect(deltaAfterMatch.contains("Priya Nair"))
        #expect(deltaAfterMatch.contains("Prefers concise metric tables"))

        // Second mention does NOT duplicate or re-bump revision
        orchestrator.injectSimulatedUtterance(
            channel: .localMic,
            text: "Let me double check what Prya wrote in her email."
        )
        await orchestrator.midCallMemoryHydrationTask?.value

        let keysAfterSecond = await orchestrator.contextStore.loadedMemoryEntityKeys()
        #expect(keysAfterSecond == ["people/priya-nair"])
        let deltaAfterSecond = await orchestrator.contextStore.consumeDeltaContextForPersistentCoach()
        #expect(deltaAfterSecond.isEmpty)

        await orchestrator.stopSessionAndExport()
    }

    @Test("HUD feedback gestures build accurate MemoryFeedbackSignals and update Coaching Preferences after call")
    @MainActor
    func hudFeedbackSignalsUpdateCoachingPreferences() async throws {
        let harness = TestHarness()
        defer { harness.cleanup() }

        let mockSpeech = MockTranscriptionEngine()
        let mockBackend = RecordingMockBackend { req in
            switch req.role {
            case .postCallSummary:
                return """
                {
                  "title": "Q2 Pipeline Review",
                  "summary": "Reviewed enterprise deals and renewal timing.",
                  "key_decisions": ["Prioritize Acme renewal"],
                  "action_items": ["Alex: send pricing sheet"]
                }
                """
            case .memoryConsolidation:
                // Empty patch — Coaching Preferences should still update deterministically from HUD gestures!
                return "{}"
            case .researchWorker:
                return #"{"found": false}"#
            default:
                return "{}"
            }
        }

        let orchestrator = CallOrchestrator(
            settingsStore: harness.settingsStore,
            speechEngine: mockSpeech,
            backendFactory: { _, _ in mockBackend }
        )

        await orchestrator.startSession(callLabel: "Q2 Pipeline Review", enableAudioCapture: false)
        await orchestrator.briefingTask?.value

        let research1 = TipCard(kind: .research, title: "Acme ARR Benchmark", bullets: ["$180k ACV"])
        let research2 = TipCard(kind: .research, title: "SOC 2 Renewal Window", bullets: ["Expires Aug 15"])
        let nudge1 = TipCard(kind: .nudge, title: "Ask about timeline", bullets: ["Confirm Q2 deadline"])
        let nudge2 = TipCard(kind: .nudge, title: "Mention case study", bullets: ["Reference Mercy Health"])

        orchestrator.insertTip(research1)
        orchestrator.insertTip(research2)
        orchestrator.insertTip(nudge1)
        orchestrator.insertTip(nudge2)

        // Pin both research cards (toggle unpin + repin on research1 to verify no double-counting)
        orchestrator.togglePin(research1.id)
        orchestrator.togglePin(research1.id)
        orchestrator.togglePin(research1.id)
        orchestrator.togglePin(research2.id)

        // Dismiss both nudges (calling dismiss twice on nudge1 should not double-count)
        orchestrator.dismissTip(nudge1.id)
        orchestrator.dismissTip(nudge1.id)
        orchestrator.dismissTip(nudge2.id)

        // Two manual Ask Cue queries
        orchestrator.askManualQuestion("What is Acme's current ACV?")
        orchestrator.askManualQuestion("Check Q2 security audit status")

        let signals = orchestrator.currentFeedbackSignals()
        #expect(signals.pinnedKinds == ["research", "research"])
        #expect(signals.pinnedTitles == ["Acme ARR Benchmark", "SOC 2 Renewal Window"])
        #expect(signals.dismissedKinds == ["nudge", "nudge"])
        #expect(signals.dismissedTitles == ["Ask about timeline", "Mention case study"])
        #expect(signals.manualQuestions == ["What is Acme's current ACV?", "Check Q2 security audit status"])
        #expect(signals.totalTipsShown == 4)

        // Inject >= 6 substantive segments so auto-memory runs on call end
        let lines: [(AudioChannel, String)] = [
            (.remoteSystem, "Can we review the Q2 enterprise pipeline and renewal dates?"),
            (.localMic, "Yes, Acme Corp is up for renewal in June at 180k ACV."),
            (.remoteSystem, "What about the security review and SOC 2 compliance status?"),
            (.localMic, "Our SOC 2 Type II audit report is ready to share today."),
            (.remoteSystem, "Great, please send over the updated pricing sheet after this call."),
            (.localMic, "Will do, I will send both the pricing sheet and security deck this afternoon.")
        ]
        for (channel, text) in lines {
            orchestrator.injectSimulatedUtterance(channel: channel, text: text)
        }
        await waitForSegmentCount(orchestrator, expected: 6)

        await orchestrator.stopSessionAndExport()

        #expect(orchestrator.lastReport?.memoryUpdated == true)
        #expect(orchestrator.lastReport?.canUndoMemory == true)

        let memoryMarkdown = readFile(atRelativePath: "MEMORY.md", inRoot: harness.memoryDir) ?? ""
        #expect(memoryMarkdown.contains("## Coaching Preferences"))
        #expect(memoryMarkdown.contains("Values Research (`research`) cards"))
        #expect(memoryMarkdown.contains("Frequently dismisses Tip (`nudge`) cards"))
        #expect(memoryMarkdown.contains("Frequently triggers manual look-ups"))
        // Verify raw tip titles never leak into Coaching Preferences
        #expect(!memoryMarkdown.contains("Acme ARR Benchmark"))
    }

    @Test("Post-call auto-memory skips short calls, enforces readOnly/no-tools on substantive calls, preserves Your Notes, and supports 1-click Undo")
    @MainActor
    func postCallAutoMemoryThresholdGuardrailsAndUndo() async throws {
        let harness = TestHarness()
        defer { harness.cleanup() }

        let initialMemory = """
        # Cue Memory — Alex

        ## User & Company Snapshot
        - [2026-03-01] Northwind Health has 12 active enterprise customers.

        ## Your Notes
        DO NOT TOUCH: Keep board memo details confidential until Q3.
        - Custom checklist item [x]
        """
        try writeFile(initialMemory, atRelativePath: "MEMORY.md", inRoot: harness.memoryDir)

        let mockSpeech = MockTranscriptionEngine()
        let mockBackend = RecordingMockBackend { req in
            switch req.role {
            case .postCallSummary:
                return """
                {
                  "title": "Elena Vance Series A Chat",
                  "summary": "Discussed Series A traction and enterprise customer growth.",
                  "key_decisions": ["Share Q2 metrics deck by Friday"],
                  "action_items": ["Alex: email metrics deck to Elena Vance"]
                }
                """
            case .memoryConsolidation:
                return """
                {
                  "user_snapshot_updates": [
                    {
                      "fact": "Northwind Health reached 18 active enterprise customers.",
                      "supersedes": "12 active enterprise customers",
                      "source_speaker": "you"
                    },
                    {
                      "fact": "Northwind Health is pivoting to consumer fitness.",
                      "supersedes": null,
                      "source_speaker": "remote"
                    }
                  ],
                  "entities": [
                    {
                      "kind": "person",
                      "name": "Elena Vance",
                      "org": "Vance Capital",
                      "emails": ["elena@vancecap.com"],
                      "aliases": ["Elena"],
                      "call_dynamic": "Collaborative Series A diligence",
                      "snapshot": ["General Partner at Vance Capital"],
                      "facts": [
                        {
                          "fact": "Leads $8M-$15M healthcare SaaS Series A rounds.",
                          "supersedes": null,
                          "source_speaker": "remote"
                        }
                      ],
                      "commitments": [
                        {
                          "owner": "Alex",
                          "text": "Email Q2 metrics deck by Friday",
                          "status": "open"
                        }
                      ]
                    }
                  ],
                  "new_vocabulary": ["Elena Vance", "Vance Capital"]
                }
                """
            default:
                return "{}"
            }
        }

        let orchestrator = CallOrchestrator(
            settingsStore: harness.settingsStore,
            speechEngine: mockSpeech,
            backendFactory: { _, _ in mockBackend }
        )

        // --- Part A: Short call (< 6 segments) skips automatic memory consolidation ---
        await orchestrator.startSession(callLabel: "Quick Ping", enableAudioCapture: false)
        await orchestrator.briefingTask?.value
        orchestrator.injectSimulatedUtterance(channel: .remoteSystem, text: "Hey Alex, quick audio check before our meeting.")
        orchestrator.injectSimulatedUtterance(channel: .localMic, text: "Loud and clear, talk in five minutes.")
        await waitForSegmentCount(orchestrator, expected: 2)
        await orchestrator.stopSessionAndExport()

        #expect(await mockBackend.requests(for: .memoryConsolidation).isEmpty)
        #expect(orchestrator.lastReport?.memoryUpdated == false)
        #expect(orchestrator.lastReport?.canUndoMemory == false)

        // --- Part B: Substantive call (>= 6 segments) runs read-only pure-reasoning consolidation ---
        await orchestrator.startSession(callLabel: "Elena Vance Chat", enableAudioCapture: false)
        await orchestrator.briefingTask?.value

        let substantiveLines: [(AudioChannel, String)] = [
            (.remoteSystem, "Thanks for taking the time Alex, I am Elena Vance from Vance Capital."),
            (.localMic, "Great to meet you Elena. We now have 18 active enterprise customers at Northwind Health."),
            (.remoteSystem, "We typically lead 8 to 15 million dollar Series A rounds in healthcare SaaS."),
            (.localMic, "That aligns well with our Q3 fundraising timeline and current expansion."),
            (.remoteSystem, "Could you send over your Q2 metrics deck before Friday?"),
            (.localMic, "Absolutely, I will email the Q2 metrics deck to elena@vancecap.com tomorrow.")
        ]
        for (channel, text) in substantiveLines {
            orchestrator.injectSimulatedUtterance(channel: channel, text: text)
        }
        await waitForSegmentCount(orchestrator, expected: 6)

        // Live read-only safety: no entity files created while call is active
        #expect(readFile(atRelativePath: "people/elena-vance.md", inRoot: harness.memoryDir) == nil)

        await orchestrator.stopSessionAndExport()

        // Verify strict pure-reasoning guardrails on .memoryConsolidation request
        let consolidationReqs = await mockBackend.requests(for: .memoryConsolidation)
        #expect(consolidationReqs.count == 1)
        let req = consolidationReqs[0]
        #expect(req.readOnly == true)
        #expect(req.allowTools == false)
        #expect(req.allowWebSearch == false)
        #expect(req.maxTurns == 1)
        #expect(req.disableThinking == true)
        #expect(req.includeMCPServers == false)
        #expect(req.includeCloudMCPServers == false)
        #expect(req.includeUserSkills == false)

        // Verify PostCallReport metadata
        #expect(orchestrator.isUpdatingMemory == false)
        #expect(orchestrator.lastReport?.memoryUpdated == true)
        #expect(orchestrator.lastReport?.canUndoMemory == true)
        #expect(orchestrator.lastReport?.memoryUndone == false)
        #expect(!(orchestrator.lastReport?.memoryChanges.isEmpty ?? true))

        // Verify vault writes: trusted fact applied, remote snapshot claim blocked, Your Notes preserved verbatim
        let updatedMemory = readFile(atRelativePath: "MEMORY.md", inRoot: harness.memoryDir) ?? ""
        #expect(updatedMemory.contains("18 active enterprise customers"))
        #expect(!updatedMemory.contains("12 active enterprise customers"))
        #expect(!updatedMemory.contains("pivoting to consumer fitness"))
        #expect(updatedMemory.contains("DO NOT TOUCH: Keep board memo details confidential until Q3."))
        #expect(updatedMemory.contains("- Custom checklist item [x]"))

        let elenaFile = readFile(atRelativePath: "people/elena-vance.md", inRoot: harness.memoryDir) ?? ""
        #expect(elenaFile.contains("Elena Vance"))
        #expect(elenaFile.contains("Vance Capital"))
        #expect(elenaFile.contains("Email Q2 metrics deck by Friday"))

        let vocabFile = readFile(atRelativePath: "vocabulary.md", inRoot: harness.memoryDir) ?? ""
        #expect(vocabFile.contains("Vance Capital"))

        let statsBeforeUndo = await orchestrator.loadMemoryVaultStats()
        #expect(statsBeforeUndo.peopleCount == 1)
        #expect(statsBeforeUndo.totalCallsRecorded == 1)
        #expect(statsBeforeUndo.canUndoLastUpdate == true)

        // --- Part C: 1-click Undo restores exact prior state and updates PostCallReport ---
        await orchestrator.undoLastMemoryUpdate()

        #expect(orchestrator.lastReport?.memoryUndone == true)
        #expect(orchestrator.lastReport?.canUndoMemory == false)
        #expect(orchestrator.lastReport?.memoryUpdated == false)
        #expect(orchestrator.lastReport?.memoryChanges.isEmpty == true)
        #expect(orchestrator.lastMemoryStatusMessage == "Reverted last memory update")
        #expect(orchestrator.errorMessage == nil)

        // Newly created entity file deleted and MEMORY.md restored verbatim
        #expect(readFile(atRelativePath: "people/elena-vance.md", inRoot: harness.memoryDir) == nil)
        #expect(readFile(atRelativePath: "MEMORY.md", inRoot: harness.memoryDir) == initialMemory)

        let statsAfterUndo = await orchestrator.loadMemoryVaultStats()
        #expect(statsAfterUndo.peopleCount == 0)
        #expect(statsAfterUndo.canUndoLastUpdate == false)
    }

    @Test("Manual updateMemoryNow works when autoUpdateMemory is false, and compactMemoryNow prunes stale commitments")
    @MainActor
    func manualUpdateMemoryAndCompactNow() async throws {
        let harness = TestHarness { settings in
            settings.autoUpdateMemory = false
        }
        defer { harness.cleanup() }

        let mockSpeech = MockTranscriptionEngine()
        let mockBackend = RecordingMockBackend { req in
            switch req.role {
            case .postCallSummary:
                return """
                {
                  "title": "Partner Kickoff",
                  "summary": "Aligned on pilot launch with Harbor Labs.",
                  "key_decisions": ["Launch pilot May 1"],
                  "action_items": ["Alex: share API keys doc"]
                }
                """
            case .memoryConsolidation:
                return """
                {
                  "entities": [
                    {
                      "kind": "org",
                      "name": "Harbor Labs",
                      "domains": ["harborlabs.io"],
                      "snapshot": ["Diagnostic lab partner for May pilot"],
                      "facts": [
                        {"fact": "Pilot starts May 1 across 3 clinics.", "supersedes": null, "source_speaker": "you"}
                      ]
                    }
                  ],
                  "new_vocabulary": ["Harbor Labs"]
                }
                """
            default:
                return "{}"
            }
        }

        let orchestrator = CallOrchestrator(
            settingsStore: harness.settingsStore,
            speechEngine: mockSpeech,
            backendFactory: { _, _ in mockBackend }
        )

        await orchestrator.startSession(callLabel: "Partner Kickoff", enableAudioCapture: false)
        await orchestrator.briefingTask?.value

        // Even a short 2-segment call can be manually consolidated via updateMemoryNow()
        orchestrator.injectSimulatedUtterance(channel: .remoteSystem, text: "We are ready to launch the Harbor Labs pilot on May 1 across three clinics.")
        orchestrator.injectSimulatedUtterance(channel: .localMic, text: "Great, I will share our integration onboarding doc today.")
        await waitForSegmentCount(orchestrator, expected: 2)

        await orchestrator.stopSessionAndExport()

        // autoUpdateMemory == false -> consolidation did not run automatically
        #expect(await mockBackend.requests(for: .memoryConsolidation).isEmpty)
        #expect(orchestrator.lastReport?.memoryUpdated == false)

        // Manual consolidation succeeds from captured LastCallMemoryPayload
        await orchestrator.updateMemoryNow()
        #expect(await mockBackend.requests(for: .memoryConsolidation).count == 1)
        #expect(orchestrator.lastReport?.memoryUpdated == true)
        #expect(orchestrator.lastReport?.canUndoMemory == true)
        #expect(readFile(atRelativePath: "orgs/harbor-labs.md", inRoot: harness.memoryDir)?.contains("Pilot starts May 1") == true)

        // Seed stale & resolved commitments + duplicate facts into an entity file, then compactMemoryNow()
        let oldDate = MarkdownMemoryStore.formatISODate(Date().addingTimeInterval(-70 * 86_400))
        let freshDate = MarkdownMemoryStore.formatISODate(Date().addingTimeInterval(-3 * 86_400))
        try writeFile(
            """
            ---
            name: Harbor Labs
            domains:
              - harborlabs.io
            last_call: \(freshDate)
            call_count: 4
            ---

            # Harbor Labs

            ## Key Facts
            - [\(oldDate)] Pilot starts May 1 across 3 clinics.
            - [\(freshDate)] Pilot starts May 1 across 3 clinics.

            ## Open Commitments
            - [x] [\(freshDate)] Alex: Send NDA
            - [ ] [\(oldDate)] Alex: Very stale commitment from 70 days ago
            - [ ] [\(freshDate)] Alex: Active fresh commitment

            ## Your Notes
            Keep Harbor Labs notes intact during compaction.
            """,
            atRelativePath: "orgs/harbor-labs.md",
            inRoot: harness.memoryDir
        )

        let compaction = await orchestrator.compactMemoryNow()
        #expect(orchestrator.isCompactingMemory == false)
        #expect(compaction != nil)
        #expect((compaction?.staleCommitmentsPruned ?? 0) >= 2)
        #expect((compaction?.duplicateFactsRemoved ?? 0) >= 1)
        #expect(orchestrator.lastMemoryStatusMessage?.contains("Compacted memory:") == true)

        let compactedFile = readFile(atRelativePath: "orgs/harbor-labs.md", inRoot: harness.memoryDir) ?? ""
        #expect(!compactedFile.contains("Send NDA"))
        #expect(!compactedFile.contains("Very stale commitment from 70 days ago"))
        #expect(compactedFile.contains("Active fresh commitment"))
        #expect(compactedFile.contains("Keep Harbor Labs notes intact during compaction."))

        // clearSession clears lastMemoryStatusMessage and lastCallMemoryPayload
        orchestrator.clearSession()
        #expect(orchestrator.lastMemoryStatusMessage == nil)
        await orchestrator.updateMemoryNow()
        #expect(await mockBackend.requests(for: .memoryConsolidation).count == 1)
    }

    @Test("memoryEnabled == false completely disables T=0 reads, mid-call hydration, and post-call writes")
    @MainActor
    func memoryDisabledCompletelyTurnsOffAllMemoryIO() async throws {
        let harness = TestHarness { settings in
            settings.memoryEnabled = false
            settings.autoUpdateMemory = true
            settings.customVocabulary = "OnlyCustom"
        }
        defer { harness.cleanup() }

        let existingHot = """
        # Cue Memory — Alex

        ## User & Company Snapshot
        - Secret context that must not be read when disabled.

        ## Your Notes
        """
        try writeFile(existingHot, atRelativePath: "MEMORY.md", inRoot: harness.memoryDir)
        try writeFile("# Learned Vocabulary\n\n- LearnedShouldNotLoad\n", atRelativePath: "vocabulary.md", inRoot: harness.memoryDir)
        try writeFile(
            """
            ---
            name: Priya Nair
            aliases:
              - Priya
            ---

            # Priya Nair

            ## Snapshot
            - VP Product at Acme Health.

            ## Your Notes
            """,
            atRelativePath: "people/priya-nair.md",
            inRoot: harness.memoryDir
        )

        let mockSpeech = MockTranscriptionEngine()
        let mockBackend = RecordingMockBackend { req in
            switch req.role {
            case .preCallBrief:
                return """
                {
                  "meeting_title": "Priya Nair Catchup",
                  "attendees": ["Priya Nair"],
                  "summary": "Catchup call",
                  "key_facts": [],
                  "open_commitments": [],
                  "likely_topics": []
                }
                """
            case .postCallSummary:
                return """
                {
                  "title": "Priya Nair Catchup",
                  "summary": "Quick catchup.",
                  "key_decisions": [],
                  "action_items": []
                }
                """
            case .memoryConsolidation:
                return """
                {
                  "new_vocabulary": ["ShouldNeverBeWritten"]
                }
                """
            default:
                return "{}"
            }
        }

        let orchestrator = CallOrchestrator(
            settingsStore: harness.settingsStore,
            speechEngine: mockSpeech,
            backendFactory: { _, _ in mockBackend }
        )

        await orchestrator.startSession(callLabel: "Priya Nair Catchup", enableAudioCapture: false)

        // 1. T=0 vocabulary omits learned terms & contextStore has no hot memory
        let initialVocab = await mockSpeech.recordedUpdates().first
        #expect(initialVocab == ["OnlyCustom"])
        #expect(await orchestrator.contextStore.renderedMemoryContext().isEmpty)

        // 2. Pre-call briefing omits <CUE_MEMORY> and skips dossier entity hydration
        await orchestrator.briefingTask?.value
        let briefReqs = await mockBackend.requests(for: .preCallBrief)
        #expect(briefReqs.count == 1)
        #expect(!briefReqs[0].prompt.contains("<CUE_MEMORY>"))
        #expect(await orchestrator.contextStore.loadedMemoryEntityKeys().isEmpty)

        // 3. Mid-call utterances never hydrate memory entities
        let lines = [
            "Did Prya send the updated security packet yesterday?",
            "Yes, let's check Priya Nair's email thread.",
            "Can we confirm the Q2 enterprise pricing tier?",
            "Our enterprise plan starts at 150k per year.",
            "Let's follow up on Thursday with the full team.",
            "Sounds good, I will send calendar invites today."
        ]
        for (idx, line) in lines.enumerated() {
            orchestrator.injectSimulatedUtterance(
                channel: idx.isMultiple(of: 2) ? .remoteSystem : .localMic,
                text: line
            )
        }
        await orchestrator.midCallMemoryHydrationTask?.value
        await waitForSegmentCount(orchestrator, expected: 6)
        #expect(await orchestrator.contextStore.loadedMemoryEntityKeys().isEmpty)
        #expect(await orchestrator.contextStore.renderedMemoryContext().isEmpty)

        // 4. Post-call auto-memory and manual updateMemoryNow never run or mutate vault
        await orchestrator.stopSessionAndExport()
        #expect(await mockBackend.requests(for: .memoryConsolidation).isEmpty)
        #expect(orchestrator.lastReport?.memoryUpdated == false)
        #expect(readFile(atRelativePath: "MEMORY.md", inRoot: harness.memoryDir) == existingHot)
        #expect(readFile(atRelativePath: ".cue-last-undo.json", inRoot: harness.memoryDir) == nil)
        #expect(readFile(atRelativePath: ".cue-memory-meta.json", inRoot: harness.memoryDir) == nil)

        await orchestrator.updateMemoryNow()
        #expect(await mockBackend.requests(for: .memoryConsolidation).isEmpty)
        #expect(orchestrator.lastMemoryStatusMessage == "Memory is disabled in Settings")
    }

    @Test("Memory consolidation failure never breaks post-call export, and auto-compaction triggers at compaction interval")
    @MainActor
    func consolidationResilienceAndAutoCompaction() async throws {
        let harness = TestHarness { settings in
            settings.memoryCompactionIntervalCalls = 3
        }
        defer { harness.cleanup() }

        // 1. Consolidation failure leaves lastReport intact and errorMessage nil
        let failingBackend = RecordingMockBackend { req in
            switch req.role {
            case .postCallSummary:
                return """
                {
                  "title": "Resilience Check",
                  "summary": "Verified export survives memory backend failure.",
                  "key_decisions": [],
                  "action_items": []
                }
                """
            case .memoryConsolidation:
                throw AgentBackendError.timedOut(45)
            default:
                return "{}"
            }
        }

        let orchestrator = CallOrchestrator(
            settingsStore: harness.settingsStore,
            speechEngine: MockTranscriptionEngine(),
            backendFactory: { _, _ in failingBackend }
        )

        await orchestrator.startSession(callLabel: "Resilience Check", enableAudioCapture: false)
        await orchestrator.briefingTask?.value
        let resilienceLines: [(AudioChannel, String)] = [
            (.remoteSystem, "Can we review the Q3 hospital onboarding roadmap today?"),
            (.localMic, "Yes, our implementation engineers are ready for the first two sites."),
            (.remoteSystem, "How long does the EHR integration typically take from kickoff?"),
            (.localMic, "Usually about four weeks once IT approves the sandbox credentials."),
            (.remoteSystem, "Let's confirm the security questionnaire before next Tuesday."),
            (.localMic, "I will send the signed questionnaire and architecture diagram tonight.")
        ]
        for (channel, text) in resilienceLines {
            orchestrator.injectSimulatedUtterance(channel: channel, text: text)
        }
        await waitForSegmentCount(orchestrator, expected: 6)
        await orchestrator.stopSessionAndExport()

        #expect(await failingBackend.requests(for: .memoryConsolidation).count == 1)
        #expect(orchestrator.lastReport?.title == "Resilience Check")
        #expect(orchestrator.errorMessage == nil)
        #expect(orchestrator.lastReport?.memoryUpdated == false)

        // 2. Seed vault with 2 prior calls and a stale commitment so the 3rd call triggers auto-compaction
        let store = MarkdownMemoryStore(directoryPath: harness.memoryDir)
        let staleDate = Date().addingTimeInterval(-60 * 86_400)
        try await store.applyPatch(
            MemoryPatch(entities: [
                MemoryEntityUpdate(
                    kind: .topic,
                    name: "SOC 2 Audit",
                    commitments: [MemoryCommitmentUpdate(owner: "Alex", text: "Old stale task", status: "open")]
                )
            ]),
            callTitle: "Prior Call 1",
            callDate: staleDate,
            compactionIntervalCalls: 3
        )
        try await store.applyPatch(
            MemoryPatch(newVocabulary: ["SOC 2"]),
            callTitle: "Prior Call 2",
            callDate: Date(),
            compactionIntervalCalls: 3
        )
        let statsBefore = await orchestrator.loadMemoryVaultStats()
        #expect(statsBefore.callsSinceCompaction == 2)

        let compactingBackend = RecordingMockBackend { req in
            switch req.role {
            case .postCallSummary:
                return #"{"title":"Third Call","summary":"Triggered compaction.","key_decisions":[],"action_items":[]}"#
            case .memoryConsolidation:
                return #"{"new_vocabulary":["AutoCompactedTerm"]}"#
            default:
                return "{}"
            }
        }
        let orchestrator2 = CallOrchestrator(
            settingsStore: harness.settingsStore,
            speechEngine: MockTranscriptionEngine(),
            backendFactory: { _, _ in compactingBackend }
        )
        await orchestrator2.startSession(callLabel: "Third Call", enableAudioCapture: false)
        await orchestrator2.briefingTask?.value
        let thirdCallLines: [(AudioChannel, String)] = [
            (.remoteSystem, "Walk me through the auditor timeline for our Type II certification."),
            (.localMic, "The observation window closes on May 15 with zero open exceptions."),
            (.remoteSystem, "Do we need any additional penetration test evidence before sign-off?"),
            (.localMic, "No, the annual pen test report was already accepted last Thursday."),
            (.remoteSystem, "Awesome, then we can publish the updated trust portal right away."),
            (.localMic, "Agreed, I will notify legal and enterprise sales once the PDF lands.")
        ]
        for (channel, text) in thirdCallLines {
            orchestrator2.injectSimulatedUtterance(channel: channel, text: text)
        }
        await waitForSegmentCount(orchestrator2, expected: 6)
        await orchestrator2.stopSessionAndExport()

        #expect(await compactingBackend.requests(for: .memoryConsolidation).count == 1)
        let statsAfter = await orchestrator2.loadMemoryVaultStats()
        #expect(statsAfter.callsSinceCompaction == 0)
        let topicContent = readFile(atRelativePath: "topics/soc-2-audit.md", inRoot: harness.memoryDir) ?? ""
        #expect(!topicContent.contains("Old stale task"))
    }
}
