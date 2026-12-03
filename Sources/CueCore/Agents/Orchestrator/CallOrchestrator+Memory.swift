import Foundation

// MARK: - Cross-Call Markdown Memory Hydration, Feedback Signals, Consolidation & Maintenance

struct LastCallMemoryPayload: Sendable {
    let callTitle: String
    let callDate: Date
    let dossierSummary: String
    let callSummary: String
    let keyDecisions: [String]
    let actionItems: [String]
    let researchFindings: [String]
    let referencedLinks: [String]
    let segments: [TranscriptSegment]
    let singleChannelRoomAudio: Bool
    let feedbackSignals: MemoryFeedbackSignals
    let markdownReportFilename: String
    let loadedMemoryEntityKeys: [String]
}

extension CallOrchestrator {
    // MARK: - Public Memory Controls

    /// Reverts the most recent post-call memory update using the vault's 1-click undo snapshot.
    public func undoLastMemoryUpdate() async {
        let store = makeMemoryStore(settings: settingsStore.settings)
        do {
            _ = try await store.undoLastUpdate()
            if var report = lastReport {
                report.memoryUndone = true
                report.canUndoMemory = false
                report.memoryUpdated = false
                report.memoryChanges = []
                lastReport = report
            }
            lastMemoryStatusMessage = "Reverted last memory update"
        } catch {
            errorMessage = "Failed to undo memory update: \(error.localizedDescription)"
        }
    }

    /// Runs deterministic compaction across the Markdown memory vault (pruning resolved/stale
    /// commitments, deduplicating facts/links, and enforcing char budgets while preserving `## Your Notes`).
    @discardableResult
    public func compactMemoryNow() async -> MemoryCompactionResult? {
        guard !isCompactingMemory else { return nil }
        isCompactingMemory = true
        defer { isCompactingMemory = false }

        let store = makeMemoryStore(settings: settingsStore.settings)
        do {
            let result = try await store.compactDeterministic()
            if result.filesCompacted == 0 && result.staleCommitmentsPruned == 0 && result.duplicateFactsRemoved == 0 {
                lastMemoryStatusMessage = "Memory vault is already compact"
            } else {
                var summaryParts: [String] = []
                if result.filesCompacted > 0 {
                    summaryParts.append("\(result.filesCompacted) file\(result.filesCompacted == 1 ? "" : "s")")
                }
                if result.staleCommitmentsPruned > 0 {
                    summaryParts.append("\(result.staleCommitmentsPruned) stale commitment\(result.staleCommitmentsPruned == 1 ? "" : "s") pruned")
                }
                if result.duplicateFactsRemoved > 0 {
                    summaryParts.append("\(result.duplicateFactsRemoved) duplicate\(result.duplicateFactsRemoved == 1 ? "" : "s") removed")
                }
                if result.bytesSaved > 0 {
                    summaryParts.append("\(result.bytesSaved) B saved")
                }
                lastMemoryStatusMessage = "Compacted memory: " + summaryParts.joined(separator: ", ")
            }
            return result
        } catch {
            errorMessage = "Memory compaction failed: \(error.localizedDescription)"
            return nil
        }
    }

    /// Loads current statistics for the configured Markdown memory vault.
    public func loadMemoryVaultStats() async -> MemoryVaultStats {
        let store = makeMemoryStore(settings: settingsStore.settings)
        return await store.vaultStats()
    }

    /// Manually runs post-call memory consolidation for the most recently ended call
    /// (useful when `autoUpdateMemory == false` or when a short call skipped auto-consolidation).
    public func updateMemoryNow() async {
        guard state == .idle else { return }
        let currentSettings = settingsStore.settings
        guard currentSettings.memoryEnabled else {
            lastMemoryStatusMessage = "Memory is disabled in Settings"
            return
        }
        guard let payload = lastCallMemoryPayload else {
            lastMemoryStatusMessage = "No recent call available to update memory"
            return
        }
        await consolidateMemory(from: payload, settings: currentSettings)
    }

    // MARK: - Store Construction & Session Reset

    func makeMemoryStore(settings: AppSettings) -> MarkdownMemoryStore {
        MarkdownMemoryStore(directoryPath: settings.memoryDirectory)
    }

    func resetSessionMemoryState() {
        midCallMemoryHydrationTask?.cancel()
        midCallMemoryHydrationTask = nil
        sessionLearnedVocabulary = []
        scannedMidCallMemoryTexts.removeAll()
        pinnedTipKinds = []
        pinnedTipTitles = []
        dismissedTipKinds = []
        dismissedTipTitles = []
        manualAskQueries = []
        recordedPinnedTipIDs.removeAll()
        recordedDismissedTipIDs.removeAll()
        totalTipsShown = 0
    }

    // MARK: - T=0 & Mid-Call Read-Only Memory Hydration

    /// Loads hot memory (`MEMORY.md`), learned vocabulary (`vocabulary.md`), and any call-label-matched
    /// entity files at T=0 before live audio/briefing begins. Strictly read-only.
    func hydrateInitialMemoryOnCallStart(
        callLabel: String,
        settings: AppSettings
    ) async -> MemoryHydrationResult {
        guard settings.memoryEnabled else { return .empty }
        let store = makeMemoryStore(settings: settings)
        let hydration = await store.hydrateForCallStart(
            calendarMeeting: nil,
            callLabel: callLabel
        )
        let entityBlocks = hydration.matchedEntities.map { (key: $0.key, block: $0.content) }
        await contextStore.setMemoryContext(
            hotMemory: hydration.hotMemory,
            matchedEntities: entityBlocks
        )
        let matchedVocab = hydration.matchedEntities.flatMap(\.vocabularyTerms)
        let combinedVocab = VocabularyHelper.normalize(
            hydration.learnedVocabulary + matchedVocab,
            limit: VocabularyHelper.defaultLimit
        )
        sessionLearnedVocabulary = combinedVocab
        return MemoryHydrationResult(
            hotMemory: hydration.hotMemory,
            matchedEntities: hydration.matchedEntities,
            learnedVocabulary: combinedVocab,
            renderedDigest: hydration.renderedDigest
        )
    }

    /// Non-blocking mid-call phonetic lazy entity hydration triggered on accepted finalized utterances.
    /// Never writes to disk and never blocks speech ingestion or UI rendering.
    func maybeHydrateMemoryEntitiesMidCall(for segment: TranscriptSegment) {
        guard state == .active else { return }
        let currentSettings = settingsStore.settings
        guard currentSettings.memoryEnabled else { return }

        let text = segment.text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return }

        // Lightweight filter so tiny 1–2 word filler utterances never touch the filesystem
        let entityCandidates = CallContextStore.extractEntityKeys(text)
        guard !entityCandidates.isEmpty || text.count >= 12 else { return }

        let scanKey = text.lowercased()
        guard scannedMidCallMemoryTexts.insert(scanKey).inserted else { return }
        if scannedMidCallMemoryTexts.count > 200 {
            scannedMidCallMemoryTexts.removeAll(keepingCapacity: true)
            scannedMidCallMemoryTexts.insert(scanKey)
        }

        let previousTask = midCallMemoryHydrationTask
        let store = makeMemoryStore(settings: currentSettings)
        let contextStore = self.contextStore

        midCallMemoryHydrationTask = Task { [weak self] in
            await previousTask?.value
            guard let self, self.state == .active, !Task.isCancelled else { return }

            let loadedKeys = await contextStore.loadedMemoryEntityKeys()
            guard loadedKeys.count < CallContextStore.maxMemoryEntityBlocks else { return }

            let matches = await store.matchEntitiesInText(text, excludingKeys: loadedKeys)
            guard self.state == .active, !Task.isCancelled, !matches.isEmpty else { return }

            var addedKeys: [String] = []
            for entity in matches {
                if await contextStore.appendMemoryEntityIfNew(key: entity.key, block: entity.content) {
                    addedKeys.append(entity.key)
                }
            }
            if !addedKeys.isEmpty {
                CueLogger.shared.info(
                    "memory",
                    "Mid-call hydrated \(addedKeys.count) memory entity file(s): \(addedKeys.joined(separator: ", "))"
                )
            }
        }
    }

    // MARK: - Live HUD Behavioral Feedback Signal Tracking

    func recordPinnedTip(_ tip: TipCard) {
        guard recordedPinnedTipIDs.insert(tip.id).inserted else { return }
        pinnedTipKinds.append(tip.kind.rawValue)
        let title = tip.title.trimmingCharacters(in: .whitespacesAndNewlines)
        if !title.isEmpty {
            pinnedTipTitles.append(title)
        }
    }

    func recordDismissedTip(_ tip: TipCard) {
        guard recordedDismissedTipIDs.insert(tip.id).inserted else { return }
        dismissedTipKinds.append(tip.kind.rawValue)
        let title = tip.title.trimmingCharacters(in: .whitespacesAndNewlines)
        if !title.isEmpty {
            dismissedTipTitles.append(title)
        }
    }

    func recordManualAskQuery(_ query: String) {
        let trimmed = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, manualAskQueries.count < 50 else { return }
        manualAskQueries.append(trimmed)
    }

    /// Assembles behavioral feedback signals strictly from explicit UI gestures (never spoken transcript).
    func currentFeedbackSignals() -> MemoryFeedbackSignals {
        MemoryFeedbackSignals(
            pinnedKinds: pinnedTipKinds,
            dismissedKinds: dismissedTipKinds,
            pinnedTitles: pinnedTipTitles,
            dismissedTitles: dismissedTipTitles,
            manualQuestions: manualAskQueries,
            totalTipsShown: totalTipsShown
        )
    }

    // MARK: - Post-Call Consolidation Payload & Execution

    func makeLastCallMemoryPayload(
        callTitle: String,
        callDate: Date,
        dossier: CallDossier?,
        summary: String,
        decisions: [String],
        actionItems: [String],
        findings: [ResearchFinding],
        links: [CardLink],
        segments: [TranscriptSegment],
        singleChannelRoomAudio: Bool,
        feedbackSignals: MemoryFeedbackSignals,
        markdownPath: String?,
        loadedMemoryEntityKeys: [String]
    ) -> LastCallMemoryPayload {
        var dossierParts: [String] = []
        if let dossier {
            let title = dossier.meetingTitle.trimmingCharacters(in: .whitespacesAndNewlines)
            if !title.isEmpty {
                dossierParts.append("Meeting: \(title)")
            }
            if !dossier.attendees.isEmpty {
                dossierParts.append("Attendees: \(dossier.attendees.joined(separator: ", "))")
            }
            let summaryText = dossier.summary.trimmingCharacters(in: .whitespacesAndNewlines)
            if !summaryText.isEmpty {
                dossierParts.append("Summary: \(summaryText)")
            }
            if !dossier.keyFacts.isEmpty {
                dossierParts.append("Key facts: \(dossier.keyFacts.joined(separator: " | "))")
            }
            if !dossier.openCommitments.isEmpty {
                dossierParts.append("Open commitments: \(dossier.openCommitments.joined(separator: " | "))")
            }
        }

        let formattedFindings = findings.map { finding -> String in
            let src = finding.sources.isEmpty ? "" : " [sources: \(finding.sources.joined(separator: ", "))]"
            return "\(finding.query): \(finding.factSummary)\(src)"
        }

        let formattedLinks = links.map { "\($0.label): \($0.urlString)" }
        let reportFilename = markdownPath.map { URL(fileURLWithPath: $0).lastPathComponent } ?? ""

        return LastCallMemoryPayload(
            callTitle: callTitle,
            callDate: callDate,
            dossierSummary: dossierParts.joined(separator: "\n"),
            callSummary: summary,
            keyDecisions: decisions,
            actionItems: actionItems,
            researchFindings: formattedFindings,
            referencedLinks: formattedLinks,
            segments: segments,
            singleChannelRoomAudio: singleChannelRoomAudio,
            feedbackSignals: feedbackSignals,
            markdownReportFilename: reportFilename,
            loadedMemoryEntityKeys: loadedMemoryEntityKeys
        )
    }

    /// Runs pure-reasoning post-call memory consolidation (`allowTools: false`, `readOnly: true`),
    /// applies the resulting `MemoryPatch` + UI `MemoryFeedbackSignals` atomically to the vault,
    /// updates `lastReport`, and triggers automatic deterministic compaction when due.
    func consolidateMemory(
        from payload: LastCallMemoryPayload,
        settings currentSettings: AppSettings
    ) async {
        guard currentSettings.memoryEnabled, !isUpdatingMemory else { return }
        isUpdatingMemory = true
        defer { isUpdatingMemory = false }

        let store = makeMemoryStore(settings: currentSettings)
        let existingIndex = await store.renderExistingMemoryIndexForConsolidation(
            matchedEntityKeys: payload.loadedMemoryEntityKeys
        )
        let fullTranscript = payload.segments.map(\.formattedLine).joined(separator: "\n")

        let backend = makeBackend(for: .memoryConsolidation, settings: currentSettings)
        let req = AgentRunRequest(
            role: .memoryConsolidation,
            prompt: PromptTemplates.memoryConsolidationPrompt(
                callTitle: payload.callTitle,
                existingMemoryDigest: existingIndex,
                dossierSummary: payload.dossierSummary,
                callSummary: payload.callSummary,
                keyDecisions: payload.keyDecisions,
                actionItems: payload.actionItems,
                researchFindings: payload.researchFindings,
                referencedLinks: payload.referencedLinks,
                fullTranscript: fullTranscript,
                singleChannelRoomAudio: payload.singleChannelRoomAudio
            ),
            systemPrompt: PromptTemplates.memoryConsolidationSystem(settings: currentSettings),
            allowTools: false,
            readOnly: true,
            allowWebSearch: false,
            model: modelForRole(.memoryConsolidation, settings: currentSettings),
            effort: "low",
            workingDirectory: currentSettings.workingDirectory,
            timeoutSeconds: 45,
            maxTurns: 1,
            disableThinking: true,
            includeMCPServers: false,
            includeCloudMCPServers: false,
            includeUserSkills: false
        )

        var decodedPatch: MemoryPatch?
        do {
            let response = try await backend.run(req, onStatus: nil)
            decodedPatch = PromptTemplates.decodeJSON(MemoryPatch.self, from: response.text)
            if decodedPatch == nil {
                CueLogger.shared.warn("memory", "Memory consolidation returned non-JSON or undecodable output")
            }
        } catch {
            CueLogger.shared.warn("memory", "Memory consolidation agent failed: \(error.localizedDescription)")
        }

        let hasGestureFeedback = !payload.feedbackSignals.pinnedKinds.isEmpty
            || !payload.feedbackSignals.dismissedKinds.isEmpty
            || !payload.feedbackSignals.manualQuestions.isEmpty

        let patchToApply: MemoryPatch
        if let decodedPatch {
            patchToApply = decodedPatch
        } else if hasGestureFeedback {
            patchToApply = MemoryPatch()
        } else {
            lastMemoryStatusMessage = "No new durable memory changes"
            return
        }

        guard !patchToApply.isEmpty || payload.feedbackSignals.hasSignals else {
            lastMemoryStatusMessage = "No new durable memory changes"
            return
        }

        do {
            let result = try await store.applyPatch(
                patchToApply,
                callTitle: payload.callTitle,
                callDate: payload.callDate,
                feedback: payload.feedbackSignals.hasSignals ? payload.feedbackSignals : nil,
                userDisplayName: currentSettings.userDisplayName,
                userContext: currentSettings.userContext,
                compactionIntervalCalls: currentSettings.memoryCompactionIntervalCalls
            )

            if var report = lastReport {
                report.memoryUpdated = !result.changedFiles.isEmpty
                report.memoryChanges = result.summaryItems
                report.canUndoMemory = result.didCreateUndoSnapshot
                report.memoryUndone = false
                lastReport = report
            }

            if !result.summaryItems.isEmpty {
                lastMemoryStatusMessage = result.summaryItems.joined(separator: " • ")
            } else if !result.changedFiles.isEmpty {
                lastMemoryStatusMessage = "Updated \(result.changedFiles.count) memory file\(result.changedFiles.count == 1 ? "" : "s")"
            } else {
                lastMemoryStatusMessage = "No new durable memory changes"
            }

            if result.shouldRunCompaction {
                if let compaction = try? await store.compactDeterministic(), compaction.filesCompacted > 0 {
                    CueLogger.shared.info(
                        "memory",
                        "Auto-compacted memory vault (\(compaction.filesCompacted) files, \(compaction.staleCommitmentsPruned) stale commitments pruned)"
                    )
                }
            }
        } catch {
            CueLogger.shared.warn("memory", "Failed to apply memory patch: \(error.localizedDescription)")
            lastMemoryStatusMessage = "Memory update failed: \(error.localizedDescription)"
        }
    }
}
