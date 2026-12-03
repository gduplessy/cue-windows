import Foundation
import Observation

public enum CallSessionState: Equatable, Sendable {
    case idle
    case starting
    case active
    case finishing
}

/// Central multi-stream orchestrator tying together dual-channel audio capture, on-device transcription,
/// the shared per-call ContextStore, and all 4 parallel agentic workstreams (Pre-Call Brief, Fast Coach,
/// Parallel Deep Research Workers, and Preemption Strategist).
@MainActor
@Observable
public final class CallOrchestrator {
    /// Memory bounds enforced on long-running sessions so SwiftUI rendering stays responsive over multi-hour calls.
    public static let maxRetainedTips = 80
    public static let maxLiveTranscriptSegments = 500
    public static let maxRetainedWorkers = 40
    /// Minimum substantive transcript segments required before automatic post-call memory consolidation runs.
    public static let minimumSubstantiveSegmentsForAutoMemory = 6

    public var state: CallSessionState = .idle {
        didSet {
            if state != oldValue {
                onSessionStateChanged?(state)
            }
        }
    }
    public var onSessionStateChanged: ((CallSessionState) -> Void)?
    public var activeCallName: String = "Live Call"
    public var startedAt: Date?
    public var errorMessage: String?
    public var remoteSilentWarning: Bool = false

    // Live audio meters (0...1)
    public var micLevel: Float = 0
    public var remoteLevel: Float = 0

    // Live transcript UI preview (bounded to maxLiveTranscriptSegments; full call kept in contextStore)
    public var transcript: [TranscriptSegment] = []
    public var volatileLocalText: String = ""
    public var volatileRemoteText: String = ""

    // Intelligence outputs
    public var dossier: CallDossier?
    public var tips: [TipCard] = []
    public var referencedLinks: [CardLink] = []
    public var preemptedQuestions: [PreemptedQuestion] = []
    public var workers: [ResearchWorkerStatus] = []
    public var isBriefingLoading: Bool = false
    public var isCoachingTurnActive: Bool = false
    public var isExtractingIntents: Bool = false
    public var isPreempting: Bool = false
    public var lastExtractorSummary: String?
    public var lastReport: PostCallReport?
    public var isSyncingPostCall: Bool = false
    public var isUpdatingMemory: Bool = false
    public var isCompactingMemory: Bool = false
    public var lastMemoryStatusMessage: String?

    // Internal collaborators & task handles shared across extension files
    @ObservationIgnored let settingsStore: SettingsStore
    @ObservationIgnored let audioManager = DualAudioCaptureManager()
    @ObservationIgnored let speechEngine: any TranscriptionEngine
    @ObservationIgnored let backendFactory: (@Sendable (AgentRole, AppSettings) -> any AgentBackend)?
    @ObservationIgnored let contextStore = CallContextStore()
    @ObservationIgnored let questionExtractor = AppleFoundationQuestionExtractor()

    @ObservationIgnored var persistentCoachSession: ClaudePersistentSession?
    @ObservationIgnored var warmResearchSession: ClaudePersistentSession?
    @ObservationIgnored var prewarmTask: Task<Void, Never>?
    @ObservationIgnored var debounceTask: Task<Void, Never>?
    @ObservationIgnored var coachLoopTask: Task<Void, Never>?
    @ObservationIgnored var preemptLoopTask: Task<Void, Never>?
    @ObservationIgnored var briefingTask: Task<Void, Never>?
    @ObservationIgnored var midCallMemoryHydrationTask: Task<Void, Never>?
    @ObservationIgnored var memoryConsolidationTask: Task<Void, Never>?
    @ObservationIgnored var activeMemoryConsolidationToken: UUID?
    @ObservationIgnored var sessionGeneration: UInt64 = 0
    @ObservationIgnored var activeResearchTasks: [UUID: Task<Void, Never>] = [:]
    @ObservationIgnored internal var inFlightTopicTasks: [String: Task<Void, Never>] = [:]
    @ObservationIgnored var lastPipelineRunAt: Date?
    @ObservationIgnored var isPipelineTurnActive: Bool = false
    @ObservationIgnored var pendingDebounceIsUrgent: Bool = false
    @ObservationIgnored var pendingRerunAfterCoach: Bool = false
    @ObservationIgnored var lastCoachProcessGeneration: UInt64 = 0
    @ObservationIgnored internal var lastPreemptorSegmentCount: Int = 0
    @ObservationIgnored internal var lastCoachNudgeAt: Date?
    @ObservationIgnored internal var preemptorCardUpdateState: [UUID: (lastUpdatedAt: Date, updateCount: Int)] = [:]

    // Session memory hydration & behavioral HUD feedback state
    @ObservationIgnored var sessionLearnedVocabulary: [String] = []
    @ObservationIgnored var scannedMidCallMemoryTexts: Set<String> = []
    @ObservationIgnored var pinnedTipKinds: [String] = []
    @ObservationIgnored var pinnedTipTitles: [String] = []
    @ObservationIgnored var dismissedTipKinds: [String] = []
    @ObservationIgnored var dismissedTipTitles: [String] = []
    @ObservationIgnored var manualAskQueries: [String] = []
    @ObservationIgnored var recordedPinnedTipIDs: Set<UUID> = []
    @ObservationIgnored var recordedDismissedTipIDs: Set<UUID> = []
    @ObservationIgnored var totalTipsShown: Int = 0
    @ObservationIgnored var lastCallMemoryPayload: LastCallMemoryPayload?

    public init(
        settingsStore: SettingsStore,
        speechEngine: any TranscriptionEngine = AppleSpeechEngine(),
        backendFactory: (@Sendable (AgentRole, AppSettings) -> any AgentBackend)? = nil
    ) {
        self.settingsStore = settingsStore
        self.speechEngine = speechEngine
        self.backendFactory = backendFactory
    }

    public var visibleTips: [TipCard] {
        tips.filter { !$0.isDismissed }
            .sorted { lhs, rhs in
                if lhs.isPinned != rhs.isPinned { return lhs.isPinned }
                if lhs.updatedAt != rhs.updatedAt { return lhs.updatedAt > rhs.updatedAt }
                return lhs.priority > rhs.priority
            }
    }

    public var runningWorkerCount: Int {
        workers.filter { $0.state == .running }.count
    }

    // MARK: - Session Lifecycle

    public func startSession(callLabel: String = "Live Call", enableAudioCapture: Bool = true) async {
        guard state == .idle else { return }
        CueLogger.shared.startSessionTrace(label: callLabel, backend: settingsStore.settings.backendChoice.rawValue)
        CueLogger.shared.info(
            "session",
            "Starting session '\(callLabel)' (audio=\(enableAudioCapture), backend=\(settingsStore.settings.backendChoice.rawValue), fast=\(settingsStore.settings.claudeFastModel), deep=\(settingsStore.settings.claudeDeepModel), tier0=\(settingsStore.settings.useOnDeviceExtractor && AppleFoundationQuestionExtractor.isAvailable))"
        )
        state = .starting
        sessionGeneration &+= 1
        let startGeneration = sessionGeneration
        errorMessage = nil
        remoteSilentWarning = false
        lastReport = nil
        lastMemoryStatusMessage = nil
        lastCallMemoryPayload = nil
        cancelActiveMemoryConsolidation()
        resetSessionMemoryState()
        activeCallName = callLabel
        startedAt = Date()
        transcript = []
        volatileLocalText = ""
        volatileRemoteText = ""
        dossier = nil
        tips = []
        referencedLinks = []
        preemptedQuestions = []
        workers = []
        await contextStore.reset()
        guard sessionGeneration == startGeneration, state == .starting else { return }

        let currentSettings = settingsStore.settings
        var initialVocabulary = currentSettings.parsedVocabularyTerms()
        if currentSettings.memoryEnabled {
            let hydration = await hydrateInitialMemoryOnCallStart(
                callLabel: callLabel,
                settings: currentSettings,
                expectedGeneration: startGeneration
            )
            guard sessionGeneration == startGeneration, state == .starting else { return }
            initialVocabulary = VocabularyHelper.normalize(
                initialVocabulary + hydration.learnedVocabulary,
                limit: VocabularyHelper.defaultLimit
            )
        }
        await speechEngine.updateVocabulary(initialVocabulary)
        guard sessionGeneration == startGeneration, state == .starting else { return }

        if enableAudioCapture {
            do {
                let streams = try await audioManager.start(
                    captureMic: true,
                    captureSystemAudio: true,
                    onMicLevel: { [weak self] level in
                        Task { @MainActor [weak self] in
                            self?.micLevel = level
                        }
                    },
                    onRemoteLevel: { [weak self] level in
                        Task { @MainActor [weak self] in
                            self?.remoteLevel = level
                        }
                    },
                    onRemoteSilentWarning: { [weak self] silent in
                        Task { @MainActor [weak self] in
                            self?.remoteSilentWarning = silent
                        }
                    }
                )

                if let micStream = streams.micStream {
                    try await speechEngine.startChannel(.localMic, audioStream: micStream) { [weak self] update in
                        Task { @MainActor [weak self] in
                            self?.handleTranscriptionUpdate(update)
                        }
                    }
                }
                if let remoteStream = streams.remoteStream {
                    try await speechEngine.startChannel(.remoteSystem, audioStream: remoteStream) { [weak self] update in
                        Task { @MainActor [weak self] in
                            self?.handleTranscriptionUpdate(update)
                        }
                    }
                }
            } catch {
                audioManager.stop()
                await speechEngine.stopAll()
                errorMessage = error.localizedDescription
                state = .idle
                return
            }
        }

        // Prepare & pre-warm Tier 0 (Apple Foundation Models), Tier 1 (Persistent Fast Coach),
        // and Tier 2 (Primary Warm Research Worker) in parallel so live suggestions arrive fast.
        if backendFactory == nil && currentSettings.backendChoice != .codexOnly {
            persistentCoachSession = ClaudePersistentSession(
                cliPathOverride: currentSettings.claudeCLIPath,
                systemPrompt: PromptTemplates.fastCoachSystem(settings: currentSettings),
                model: currentSettings.claudeFastModel.isEmpty ? "claude-haiku-4-5" : currentSettings.claudeFastModel,
                effort: "low",
                allowTools: false,
                readOnly: true,
                allowWebSearch: false,
                maxTurnsBeforeRecycle: 55,
                workingDirectory: currentSettings.workingDirectory,
                maxTurnsPerRequest: 1,
                disableThinking: true,
                includeMCPServers: false,
                includeCloudMCPServers: false,
                includeUserSkills: false
            )
        } else {
            persistentCoachSession = nil
        }

        if backendFactory == nil && currentSettings.backendChoice == .claudeOnly {
            warmResearchSession = ClaudePersistentSession(
                cliPathOverride: currentSettings.claudeCLIPath,
                systemPrompt: PromptTemplates.researchWorkerSystem(
                    settings: currentSettings,
                    vocabularyTerms: initialVocabulary
                ),
                model: currentSettings.claudeDeepModel.isEmpty ? "sonnet" : currentSettings.claudeDeepModel,
                effort: "low",
                allowTools: true,
                readOnly: true,
                allowWebSearch: currentSettings.allowWebSearch,
                maxTurnsBeforeRecycle: 6,
                workingDirectory: currentSettings.workingDirectory,
                maxTurnsPerRequest: 10,
                disableThinking: true,
                includeMCPServers: true,
                includeCloudMCPServers: false,
                includeUserSkills: true
            )
        } else {
            warmResearchSession = nil
        }

        lastExtractorSummary = nil
        lastPipelineRunAt = nil
        isPipelineTurnActive = false
        pendingDebounceIsUrgent = false
        pendingRerunAfterCoach = false
        lastCoachProcessGeneration = 0
        lastPreemptorSegmentCount = 0
        lastCoachNudgeAt = nil
        preemptorCardUpdateState.removeAll()
        state = .active

        let extractor = questionExtractor
        let coachSession = persistentCoachSession
        let researchSession = warmResearchSession
        let enableTier0 = currentSettings.useOnDeviceExtractor
        prewarmTask = Task {
            if enableTier0 {
                await extractor.prewarm()
            }
            async let warmCoach: Void = {
                if let coachSession {
                    await coachSession.prewarm()
                }
            }()
            async let warmResearch: Void = {
                if let researchSession {
                    await researchSession.prewarm()
                }
            }()
            _ = await (warmCoach, warmResearch)
        }

        launchPreCallBriefing(appName: callLabel)
        startCoachLoop()
        startPreemptLoop()
    }

    public func stopSessionAndExport() async {
        guard state == .active || state == .starting else { return }
        sessionGeneration &+= 1
        state = .finishing

        // Stop capture & background streams
        audioManager.stop()
        await speechEngine.stopAll()
        micLevel = 0
        remoteLevel = 0
        volatileLocalText = ""
        volatileRemoteText = ""

        prewarmTask?.cancel()
        prewarmTask = nil
        debounceTask?.cancel()
        debounceTask = nil
        coachLoopTask?.cancel()
        coachLoopTask = nil
        preemptLoopTask?.cancel()
        preemptLoopTask = nil
        briefingTask?.cancel()
        briefingTask = nil
        midCallMemoryHydrationTask?.cancel()
        midCallMemoryHydrationTask = nil
        for task in activeResearchTasks.values {
            task.cancel()
        }
        activeResearchTasks.removeAll()
        for task in inFlightTopicTasks.values {
            task.cancel()
        }
        inFlightTopicTasks.removeAll()
        lastCoachNudgeAt = nil
        preemptorCardUpdateState.removeAll()

        await questionExtractor.reset()

        if let session = persistentCoachSession {
            await session.stop()
            persistentCoachSession = nil
        }
        if let researchSession = warmResearchSession {
            await researchSession.stop()
            warmResearchSession = nil
        }

        let end = Date()
        let start = startedAt ?? end
        let shouldAutoConsolidate = await generatePostCallSummaryAndExport(startedAt: start, endedAt: end)

        CueLogger.shared.endSessionTrace()
        state = .idle

        if shouldAutoConsolidate {
            launchAutoMemoryConsolidationIfNeeded()
        }
    }

    /// Whether the HUD currently has cards, recaps, briefs, or transcript lines that can be cleared.
    public var hasClearableUIContent: Bool {
        !tips.isEmpty
            || !preemptedQuestions.isEmpty
            || !referencedLinks.isEmpty
            || dossier != nil
            || errorMessage != nil
            || (state == .idle && (lastReport != nil || !transcript.isEmpty || !workers.isEmpty))
    }

    /// Clears the HUD UI safely in any non-finishing state:
    /// - When `.idle`: performs a full `clearSession()` reset (recap, cards, brief, docs, transcript, context).
    /// - When `.active` / `.starting`: clears visible cards, brief, docs, and likely-next questions without
    ///   stopping audio capture or discarding the live transcript.
    public func clearUI() {
        switch state {
        case .idle:
            clearSession()
        case .starting, .active:
            errorMessage = nil
            dossier = nil
            let clearedIDs = tips.map(\.id)
            tips = []
            referencedLinks = []
            preemptedQuestions = []
            lastExtractorSummary = nil
            if !clearedIDs.isEmpty {
                Task { [contextStore] in
                    for id in clearedIDs {
                        await contextStore.removeActiveCard(id: id)
                    }
                }
            }
        case .finishing:
            break
        }
    }

    /// Clears idle session state (cards, transcript preview, dossier, and last post-call report).
    public func clearSession() {
        guard state == .idle else { return }
        sessionGeneration &+= 1
        cancelActiveMemoryConsolidation()
        for task in inFlightTopicTasks.values {
            task.cancel()
        }
        inFlightTopicTasks.removeAll()
        activeCallName = "Live Call"
        startedAt = nil
        errorMessage = nil
        remoteSilentWarning = false
        transcript = []
        volatileLocalText = ""
        volatileRemoteText = ""
        dossier = nil
        tips = []
        referencedLinks = []
        preemptedQuestions = []
        workers = []
        lastExtractorSummary = nil
        lastReport = nil
        lastMemoryStatusMessage = nil
        lastCallMemoryPayload = nil
        resetSessionMemoryState()
        lastPreemptorSegmentCount = 0
        lastCoachNudgeAt = nil
        preemptorCardUpdateState.removeAll()
        Task { [contextStore] in
            await contextStore.reset()
        }
    }

    // MARK: - Manual Controls & UI Actions

    /// Injects a manual transcript utterance (useful for testing the full agent pipeline without an active call).
    public func injectSimulatedUtterance(channel: AudioChannel, text: String) {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        handleTranscriptionUpdate(TranscriptionUpdate(channel: channel, text: trimmed, isFinal: true))
    }

    /// Manually dispatches a high-priority Deep Research Worker from the HUD "Ask Cue" bar.
    public func askManualQuestion(_ query: String) {
        let trimmed = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        recordManualAskQuery(trimmed)
        dispatchResearchWorker(query: trimmed, reason: "Directly asked by user during call", bypassDedupe: true)
    }

    public func togglePin(_ tipID: UUID) {
        if let idx = tips.firstIndex(where: { $0.id == tipID }) {
            tips[idx].isPinned.toggle()
            if tips[idx].isPinned {
                recordPinnedTip(tips[idx])
            }
        }
    }

    public func dismissTip(_ tipID: UUID) {
        if let idx = tips.firstIndex(where: { $0.id == tipID }) {
            let wasAlreadyDismissed = tips[idx].isDismissed
            tips[idx].isDismissed = true
            if !wasAlreadyDismissed {
                recordDismissedTip(tips[idx])
            }
        }
        Task { [contextStore] in
            await contextStore.removeActiveCard(id: tipID)
        }
    }

    public func toggleChecklistItem(cardID: UUID, itemID: UUID) {
        guard let cardIdx = tips.firstIndex(where: { $0.id == cardID }),
              case .checklist(var items) = tips[cardIdx].visual,
              let itemIdx = items.firstIndex(where: { $0.id == itemID }) else {
            return
        }
        items[itemIdx].isChecked.toggle()
        tips[cardIdx].visual = .checklist(items)
    }

    /// Populates sample rich visual cards and clickable Google Doc/Sheet chips for quick UI previewing.
    public func injectDemoRichCards() {
        let sheetLink = CardLink(
            label: "Q4 Financial Model",
            urlString: "https://docs.google.com/spreadsheets/d/1example-sheet-id/edit",
            kind: .googleSheet
        )
        let docLink = CardLink(
            label: "Q4 Launch Plan",
            urlString: "https://docs.google.com/document/d/1example-doc-id/edit",
            kind: .googleDoc
        )
        let slidesLink = CardLink(
            label: "Product Roadmap Deck",
            urlString: "https://docs.google.com/presentation/d/1example-slides-id/edit",
            kind: .googleSlides
        )

        let metricsCard = TipCard(
            kind: .research,
            title: "Q4 Growth & Pricing Snapshot",
            bullets: [
                "Enterprise tier accounts for 62% of net new ARR.",
                "Target gross margin remains above 74% across regions."
            ],
            detail: "Pulled from the latest quarterly forecast spreadsheet; assumes phased enterprise rollout across North America and EU.",
            links: [sheetLink, slidesLink],
            visual: .metrics([
                MetricItem(label: "ARR", value: "$2.4M", note: "+34% YoY", accent: "green"),
                MetricItem(label: "Runway", value: "24 mo", note: "Current burn", accent: "cyan"),
                MetricItem(label: "ACV", value: "$18k", note: "Enterprise", accent: "blue")
            ]),
            priority: .high
        )

        let chartCard = TipCard(
            kind: .research,
            title: "Planned Q4 Budget Split ($M)",
            bullets: ["Most budget is focused on core engineering and customer rollout."],
            links: [sheetLink],
            visual: .chart(ChartVisual(
                style: .horizontalBar,
                unit: "$M",
                points: [
                    ChartPoint(label: "Engineering", value: 2.1, accent: "cyan"),
                    ChartPoint(label: "Go-to-Market", value: 1.2, accent: "green"),
                    ChartPoint(label: "Support", value: 0.7, accent: "purple"),
                    ChartPoint(label: "Operations", value: 0.4, accent: "orange")
                ],
                caption: "Illustrative quarterly allocation"
            )),
            priority: .medium
        )

        let checklistCard = TipCard(
            kind: .nudge,
            title: "Hit These 3 Points Before Wrapping",
            bullets: [],
            links: [docLink],
            visual: .checklist([
                ChecklistItem(text: "Confirm next week's design review date"),
                ChecklistItem(text: "Align on Q4 milestone success criteria"),
                ChecklistItem(text: "Share link to updated onboarding doc")
            ]),
            priority: .medium
        )

        for card in [chartCard, checklistCard, metricsCard] {
            insertTip(card)
        }
        mergeReferencedLinks([sheetLink, docLink, slidesLink])
    }

    // MARK: - Shared Internal Helpers

    /// Inserts or updates a Living Topic Card in place:
    /// 1. Matches by `targetCardID`, else exact normalized `topicKey`, else exact normalized title match
    ///    against non-dismissed `.research` cards.
    /// 2. When matched, preserves `id` and `isPinned`, increments `revision`, refreshes `updatedAt`,
    ///    clears `isUpdating`, merges deduplicated `links` and `sources`, adopts or merges bullets/detail/visual,
    ///    and bubbles the card to the top of unpinned cards (right below any pinned cards).
    /// 3. When new, inserts at the top (below pinned cards) and enforces `maxRetainedTips`.
    @discardableResult
    public func upsertTipCard(
        targetCardID: UUID?,
        topicKey: String?,
        newTip: TipCard,
        preserveExistingContent: Bool = false
    ) -> TipCard {
        let normalizedRequestedKey = CallContextStore.normalizeTopicKey(topicKey ?? newTip.topicKey ?? "")

        var matchedIndex: Int?

        // 1. Explicit targetCardID match
        if let targetCardID {
            matchedIndex = tips.firstIndex(where: { $0.id == targetCardID && !$0.isDismissed })
        }

        // 2. Exact normalized topicKey match
        if matchedIndex == nil && !normalizedRequestedKey.isEmpty {
            matchedIndex = tips.firstIndex { existing in
                guard !existing.isDismissed else { return false }
                let existingKey = CallContextStore.normalizeTopicKey(existing.topicKey ?? "")
                return !existingKey.isEmpty && existingKey == normalizedRequestedKey
            }
        }

        // 3. Exact normalized title match against non-dismissed `.research` cards
        if matchedIndex == nil && newTip.kind != .dossier {
            let normalizedNewTitle = CallContextStore.normalizeTopicKey(newTip.title)
            if !normalizedNewTitle.isEmpty {
                matchedIndex = tips.firstIndex { existing in
                    guard !existing.isDismissed, existing.kind == .research else { return false }
                    let normalizedExistingTitle = CallContextStore.normalizeTopicKey(existing.title)
                    return !normalizedExistingTitle.isEmpty && normalizedExistingTitle == normalizedNewTitle
                }
            }
        }

        if let idx = matchedIndex {
            let existing = tips[idx]
            let isReactiveCollisionMerge = (targetCardID == nil) || preserveExistingContent

            let existingNormalizedKey = CallContextStore.normalizeTopicKey(existing.topicKey ?? "")
            let titleNormalizedKey = CallContextStore.normalizeTopicKey(newTip.title)
            let resolvedKey: String? = {
                if !normalizedRequestedKey.isEmpty { return normalizedRequestedKey }
                if !existingNormalizedKey.isEmpty { return existingNormalizedKey }
                if !titleNormalizedKey.isEmpty { return titleNormalizedKey }
                return nil
            }()

            // Merge & deduplicate links by canonical normalized URL
            var mergedLinks: [CardLink] = []
            var seenLinkKeys: Set<String> = []
            for link in existing.links + newTip.links {
                if seenLinkKeys.insert(link.canonicalKey).inserted {
                    mergedLinks.append(link)
                }
            }

            // Merge & deduplicate sources case-insensitively
            var mergedSources: [String] = []
            var seenSources: Set<String> = []
            for source in existing.sources + newTip.sources {
                let trimmed = source.trimmingCharacters(in: .whitespacesAndNewlines)
                guard !trimmed.isEmpty else { continue }
                if seenSources.insert(trimmed.lowercased()).inserted {
                    mergedSources.append(trimmed)
                }
            }

            let trimmedNewTitle = newTip.title.trimmingCharacters(in: .whitespacesAndNewlines)
            let resolvedTitle = trimmedNewTitle.isEmpty ? existing.title : newTip.title

            let resolvedBullets: [String]
            if isReactiveCollisionMerge {
                var mergedBullets: [String] = []
                var seenBullets: Set<String> = []
                for bullet in existing.bullets + newTip.bullets {
                    let trimmed = bullet.trimmingCharacters(in: .whitespacesAndNewlines)
                    guard !trimmed.isEmpty else { continue }
                    if seenBullets.insert(trimmed.lowercased()).inserted {
                        mergedBullets.append(trimmed)
                        if mergedBullets.count >= 5 { break }
                    }
                }
                resolvedBullets = mergedBullets
            } else {
                let cleanedNewBullets = newTip.bullets
                    .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
                    .filter { !$0.isEmpty }
                resolvedBullets = cleanedNewBullets.isEmpty ? existing.bullets : Array(cleanedNewBullets.prefix(5))
            }

            let existingDetail = existing.detail?.trimmingCharacters(in: .whitespacesAndNewlines)
            let newDetail = newTip.detail?.trimmingCharacters(in: .whitespacesAndNewlines)
            let resolvedDetail: String?
            if isReactiveCollisionMerge,
               let existingDetail, !existingDetail.isEmpty,
               let newDetail, !newDetail.isEmpty,
               existingDetail.lowercased() != newDetail.lowercased() {
                resolvedDetail = "\(existingDetail)\n\n\(newDetail)"
            } else if let newDetail, !newDetail.isEmpty {
                resolvedDetail = newDetail
            } else {
                resolvedDetail = existing.detail
            }

            let updated = TipCard(
                id: existing.id,
                kind: existing.kind,
                title: resolvedTitle,
                bullets: resolvedBullets,
                detail: resolvedDetail,
                sources: mergedSources,
                links: mergedLinks,
                visual: newTip.visual ?? existing.visual,
                priority: max(existing.priority, newTip.priority),
                createdAt: existing.createdAt,
                isPinned: existing.isPinned,
                isDismissed: false,
                topicKey: resolvedKey,
                revision: existing.revision + 1,
                updatedAt: Date(),
                isUpdating: false
            )

            tips.remove(at: idx)
            if updated.isPinned {
                tips.insert(updated, at: 0)
            } else {
                let insertIndex = tips.firstIndex(where: { !$0.isPinned }) ?? tips.count
                tips.insert(updated, at: insertIndex)
            }
            pruneTipsIfNeeded()
            return updated
        }

        // Insert new card at the top of unpinned cards (or top if pinned)
        let fallbackTitleKey = CallContextStore.normalizeTopicKey(newTip.title)
        let resolvedKey: String? = {
            if !normalizedRequestedKey.isEmpty { return normalizedRequestedKey }
            if !fallbackTitleKey.isEmpty { return fallbackTitleKey }
            return nil
        }()

        let inserted = TipCard(
            id: newTip.id,
            kind: newTip.kind,
            title: newTip.title,
            bullets: newTip.bullets,
            detail: newTip.detail,
            sources: newTip.sources,
            links: newTip.links,
            visual: newTip.visual,
            priority: newTip.priority,
            createdAt: newTip.createdAt,
            isPinned: newTip.isPinned,
            isDismissed: newTip.isDismissed,
            topicKey: resolvedKey,
            revision: newTip.revision,
            updatedAt: newTip.updatedAt,
            isUpdating: false
        )

        if inserted.isPinned {
            tips.insert(inserted, at: 0)
        } else {
            let insertIndex = tips.firstIndex(where: { !$0.isPinned }) ?? tips.count
            tips.insert(inserted, at: insertIndex)
        }
        totalTipsShown += 1
        pruneTipsIfNeeded()
        return inserted
    }

    internal func setCardUpdating(_ cardID: UUID, isUpdating: Bool) {
        guard let idx = tips.firstIndex(where: { $0.id == cardID }) else { return }
        tips[idx].isUpdating = isUpdating
    }

    /// Inserts a new tip card at the front and enforces `maxRetainedTips` by evicting
    /// oldest dismissed tips first, then oldest unpinned tips, preserving pinned & latest cards.
    func insertTip(_ card: TipCard) {
        tips.insert(card, at: 0)
        totalTipsShown += 1
        pruneTipsIfNeeded()
    }

    func pruneTipsIfNeeded() {
        guard tips.count > Self.maxRetainedTips else { return }

        while tips.count > Self.maxRetainedTips,
              let dismissedIdx = tips.lastIndex(where: { $0.isDismissed }) {
            tips.remove(at: dismissedIdx)
        }

        while tips.count > Self.maxRetainedTips,
              let unpinnedIdx = tips.lastIndex(where: { !$0.isPinned }) {
            tips.remove(at: unpinnedIdx)
        }

        if tips.count > Self.maxRetainedTips {
            tips.removeLast(tips.count - Self.maxRetainedTips)
        }
    }

    func trimWorkersIfNeeded() {
        guard workers.count > Self.maxRetainedWorkers else { return }

        while workers.count > Self.maxRetainedWorkers,
              let finishedIdx = workers.lastIndex(where: { $0.state != .running }) {
            workers.remove(at: finishedIdx)
        }

        if workers.count > Self.maxRetainedWorkers {
            workers.removeLast(workers.count - Self.maxRetainedWorkers)
        }
    }

    func mergeReferencedLinks(_ links: [CardLink]) {
        guard !links.isEmpty else { return }
        Task { [weak self] in
            guard let self else { return }
            let added = await self.contextStore.registerLinks(links)
            guard !added.isEmpty else { return }
            var seen = Set(self.referencedLinks.map(\.canonicalKey))
            for link in added where seen.insert(link.canonicalKey).inserted {
                guard self.referencedLinks.count < CallContextStore.maxReferencedLinks else { break }
                self.referencedLinks.append(link)
            }
        }
    }

    func makeBackend(for role: AgentRole, settings: AppSettings) -> any AgentBackend {
        if let backendFactory {
            return backendFactory(role, settings)
        }
        switch settings.backendChoice {
        case .claudeOnly:
            return ClaudeCLIBackend(cliPathOverride: settings.claudeCLIPath)
        case .codexOnly:
            return CodexCLIBackend(cliPathOverride: settings.codexCLIPath)
        case .hybridClaudeCodex:
            switch role {
            case .researchWorker, .postCallSync:
                return CodexCLIBackend(cliPathOverride: settings.codexCLIPath)
            case .preCallBrief, .fastCoach, .preemptor, .postCallSummary, .memoryConsolidation:
                return ClaudeCLIBackend(cliPathOverride: settings.claudeCLIPath)
            }
        }
    }

    func modelForRole(_ role: AgentRole, settings: AppSettings) -> String? {
        switch settings.backendChoice {
        case .claudeOnly:
            switch role {
            case .fastCoach, .preCallBrief, .preemptor:
                return settings.claudeFastModel.isEmpty ? "claude-haiku-4-5" : settings.claudeFastModel
            case .researchWorker, .postCallSummary, .postCallSync, .memoryConsolidation:
                return settings.claudeDeepModel.isEmpty ? nil : settings.claudeDeepModel
            }
        case .codexOnly:
            return settings.codexModel.isEmpty ? nil : settings.codexModel
        case .hybridClaudeCodex:
            switch role {
            case .researchWorker, .postCallSync:
                return settings.codexModel.isEmpty ? nil : settings.codexModel
            case .fastCoach, .preCallBrief, .preemptor:
                return settings.claudeFastModel.isEmpty ? "claude-haiku-4-5" : settings.claudeFastModel
            case .postCallSummary, .memoryConsolidation:
                return settings.claudeDeepModel.isEmpty ? nil : settings.claudeDeepModel
            }
        }
    }

    func parsePriority(_ value: String?) -> TipPriority {
        switch value?.lowercased() {
        case "high": return .high
        case "low": return .low
        default: return .medium
        }
    }
}
