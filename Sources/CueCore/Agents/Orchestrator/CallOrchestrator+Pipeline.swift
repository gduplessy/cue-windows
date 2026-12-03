import Foundation

// MARK: - Speech Ingestion, Event-Driven Tier-0/Tier-1 Coach Pipeline & Preemptor Loop

extension CallOrchestrator {
    // MARK: - Transcription Handling

    func handleTranscriptionUpdate(_ update: TranscriptionUpdate) {
        let speaker: String
        switch update.channel {
        case .localMic:
            speaker = settingsStore.settings.userDisplayName
        case .remoteSystem:
            speaker = "Remote"
        }

        if update.isFinal {
            if update.channel == .localMic {
                volatileLocalText = ""
            } else {
                volatileRemoteText = ""
            }
            let seg = TranscriptSegment(
                channel: update.channel,
                speakerLabel: speaker,
                text: update.text,
                isFinal: true,
                timestamp: update.timestamp
            )
            switch TranscriptCleaner.evaluate(incoming: seg, recentHistory: transcript) {
            case .drop(let reason):
                CueLogger.shared.info("transcript", "Dropped \(seg.channel.rawValue) (\(reason)): \(seg.text.prefix(60))")
                CueLogger.shared.recordMetric(stage: "transcript.drop", fields: ["reason": reason, "channel": seg.channel.rawValue])
                return
            case .acceptAndRemoveEcho(let echoID):
                CueLogger.shared.info("transcript", "Replaced mic echo \(echoID) with clean remote: \(seg.text.prefix(60))")
                transcript.removeAll { $0.id == echoID }
                appendBoundedLiveTranscript(seg)
                maybeHydrateMemoryEntitiesMidCall(for: seg)
                Task { [weak self] in
                    guard let self else { return }
                    await self.contextStore.removeSegment(id: echoID)
                    await self.contextStore.appendFinalSegment(seg)
                    self.scheduleEventDrivenPipeline(for: seg)
                }
            case .acceptAndRemoveEchoes(let echoIDs):
                let echoIDSet = Set(echoIDs)
                CueLogger.shared.info("transcript", "Replaced \(echoIDs.count) mic echo segment(s) with clean remote: \(seg.text.prefix(60))")
                transcript.removeAll { echoIDSet.contains($0.id) }
                appendBoundedLiveTranscript(seg)
                maybeHydrateMemoryEntitiesMidCall(for: seg)
                Task { [weak self] in
                    guard let self else { return }
                    for echoID in echoIDs {
                        await self.contextStore.removeSegment(id: echoID)
                    }
                    await self.contextStore.appendFinalSegment(seg)
                    self.scheduleEventDrivenPipeline(for: seg)
                }
            case .accept:
                appendBoundedLiveTranscript(seg)
                maybeHydrateMemoryEntitiesMidCall(for: seg)
                Task { [weak self] in
                    guard let self else { return }
                    await self.contextStore.appendFinalSegment(seg)
                    self.scheduleEventDrivenPipeline(for: seg)
                }
            }
        } else {
            if update.channel == .localMic {
                volatileLocalText = update.text
            } else {
                volatileRemoteText = update.text
            }
        }
    }

    private func appendBoundedLiveTranscript(_ segment: TranscriptSegment) {
        transcript.append(segment)
        if transcript.count > Self.maxLiveTranscriptSegments {
            transcript.removeFirst(transcript.count - Self.maxLiveTranscriptSegments)
        }
    }

    // MARK: - Workstream 2: Event-Driven 3-Tier Extractor + Fast Reflex Coach

    /// Schedules an event-driven pipeline pass with adaptive debounce:
    /// - Fast trigger (~0.6–1.5s) when `Remote` speaks or a `?` question arrives.
    /// - Wider batch window (`max(5.0, coachIntervalSeconds)`) when only the local user is monologuing
    ///   without a `?`, so warm Haiku evaluates complete thoughts instead of 2-second fragments.
    func scheduleEventDrivenPipeline(for segment: TranscriptSegment) {
        guard state == .active else { return }

        let isRemote = segment.channel == .remoteSystem
        let hasQuestionMark = segment.text.contains("?")
        let isQuestion = HeuristicSpeechTrigger.containsLikelyQuestion([segment])
        let isResearchSignal = HeuristicSpeechTrigger.containsResearchSignal([segment])
        if !hasQuestionMark && !isResearchSignal && HeuristicSpeechTrigger.isBackchannelOnly(segment) {
            return
        }
        let isFastTriggerChannel = isRemote || hasQuestionMark
        let isUrgent = hasQuestionMark || (isRemote && (isQuestion || isResearchSignal))
        guard isUrgent || isQuestion || isResearchSignal || HeuristicSpeechTrigger.isSubstantive([segment]) else {
            return
        }

        if isPipelineTurnActive {
            pendingRerunAfterCoach = true
            return
        }

        // Never downgrade an already-pending urgent question/research timer with a slower normal timer
        if debounceTask != nil && pendingDebounceIsUrgent && !isUrgent {
            return
        }

        var delay: Double
        if isFastTriggerChannel {
            delay = (hasQuestionMark || isQuestion) ? 0.60 : (isResearchSignal ? 0.90 : 1.50)
            if !isUrgent, let lastRun = lastPipelineRunAt {
                let remainingCooldown = 1.50 - Date().timeIntervalSince(lastRun)
                if remainingCooldown > delay {
                    delay = remainingCooldown
                }
            }
        } else {
            let wideBatchWindow = max(5.0, settingsStore.settings.coachIntervalSeconds)
            delay = wideBatchWindow
            if let lastRun = lastPipelineRunAt {
                let remainingCooldown = wideBatchWindow - Date().timeIntervalSince(lastRun)
                if remainingCooldown > delay {
                    delay = remainingCooldown
                }
            }
        }

        debounceTask?.cancel()
        pendingDebounceIsUrgent = isUrgent
        debounceTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: UInt64(delay * 1_000_000_000))
            guard !Task.isCancelled else { return }
            self?.debounceTask = nil
            self?.pendingDebounceIsUrgent = false
            await self?.runCoachTurnIfNeeded()
        }
    }

    /// Low-frequency safety sweep (every 12s) in case continuous rapid speech kept resetting the debounce.
    func startCoachLoop() {
        coachLoopTask?.cancel()
        coachLoopTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 12_000_000_000)
                if Task.isCancelled { break }
                await self?.runCoachTurnIfNeeded()
            }
        }
    }

    func runCoachTurnIfNeeded() async {
        // Single synchronous re-entrancy guard BEFORE any await prevents concurrent debounce + sweep collisions
        guard state == .active, !isPipelineTurnActive else { return }
        isPipelineTurnActive = true
        defer {
            isPipelineTurnActive = false
            isExtractingIntents = false
            isCoachingTurnActive = false
            lastPipelineRunAt = Date()
            if state == .active && pendingRerunAfterCoach {
                pendingRerunAfterCoach = false
                Task { @MainActor [weak self] in
                    await self?.runCoachTurnIfNeeded()
                }
            }
        }

        let previousCursor = await contextStore.currentCoachedSegmentCount()
        let (delta, tail) = await contextStore.consumeTranscriptDeltaForCoach()
        guard state == .active, !Task.isCancelled, !delta.isEmpty else { return }

        // Drop pure filler ("yeah", "okay", "uh-huh") before touching any LLM
        guard HeuristicSpeechTrigger.isSubstantive(delta) else {
            CueLogger.shared.info("extractor", "Skipped filler-only delta (\(delta.count) segments)")
            return
        }

        let newestUtteranceTime = delta.last?.timestamp ?? Date()
        let currentSettings = settingsStore.settings
        var quickFocusForTier1: [String] = []

        // TIER 0: On-device Apple Foundation Models extracts questions AND research topics, splitting multi-topic turns
        if currentSettings.useOnDeviceExtractor && AppleFoundationQuestionExtractor.isAvailable {
            isExtractingIntents = true
            let compactHeader = await contextStore.renderCompactCallHeader()
            let currentDossier = await contextStore.currentDossier()
            let activeVocabulary = VocabularyHelper.normalize(
                currentSettings.mergedVocabularyTerms(dossier: currentDossier) + sessionLearnedVocabulary,
                limit: VocabularyHelper.defaultLimit
            )
            let extraction = await questionExtractor.extract(
                recentTail: tail,
                newDelta: delta,
                entityCheatSheet: compactHeader,
                existingTopics: [],
                vocabularyTerms: activeVocabulary,
                userDisplayName: currentSettings.userDisplayName
            )
            isExtractingIntents = false

            // Re-check session state after async extraction so shutdown never leaks workers or cold turns
            guard state == .active, !Task.isCancelled else { return }

            if let extraction {
                let researchIntents = extraction.intents.filter(\.needsResearch)
                let quickIntents = extraction.intents.filter { !$0.needsResearch }
                lastExtractorSummary = "Tier 0: \(extraction.intents.count) topics (\(extraction.durationMs)ms)"

                // Fan out all atomic research intents IMMEDIATELY in parallel!
                for intent in researchIntents {
                    dispatchResearchWorker(
                        query: intent.query,
                        reason: intent.reason.isEmpty ? "Extracted from live speech" : intent.reason,
                        triggeredByUtteranceAt: newestUtteranceTime
                    )
                }

                // Only pass non-research quick intents to Tier 1 so Tier 1 won't redundantly re-dispatch research
                quickFocusForTier1 = quickIntents.map(\.query)

                // Skip Tier 1 when filler OR when background research alone covers the turn
                if !extraction.shouldTriggerCoach && quickIntents.isEmpty {
                    return
                }
            }
        }

        guard state == .active, !Task.isCancelled else { return }

        // TIER 1: Warm Persistent Fast Coach / Answerer (~0.9-1.5s on claude-haiku-4-5)
        isCoachingTurnActive = true
        let turnStart = Date()
        do {
            let singleChannelRoomAudio = await contextStore.isSingleChannelMicOnly()
            let activeCardsIndex = await contextStore.renderActiveCardsIndex()
            let rawText: String
            if let persistent = persistentCoachSession, currentSettings.backendChoice != .codexOnly {
                let genBefore = await persistent.currentGeneration()
                let needsFresh = await persistent.needsFreshContext()
                    || (genBefore != lastCoachProcessGeneration && lastCoachProcessGeneration != 0)
                if needsFresh {
                    // Persistent subprocess is freshly recycled or restarted -> re-seed full context cleanly
                    await contextStore.resetPersistentCoachCursors()
                    if lastCoachProcessGeneration != 0 {
                        CueLogger.shared.info("coach", "Seeding fresh context into persistent coach session (genBefore=\(genBefore))")
                    }
                }
                let (deltaContext, cursorSnapshot) = await contextStore.peekDeltaContextForPersistentCoach()
                var newContextUpdates = deltaContext
                if needsFresh && !tail.isEmpty {
                    let tailText = tail.map(\.formattedLine).joined(separator: "\n")
                    let tailSection = "## Recent Transcript\n\(tailText)"
                    newContextUpdates = newContextUpdates.isEmpty
                        ? tailSection
                        : "\(newContextUpdates)\n\n\(tailSection)"
                }
                let prompt = PromptTemplates.fastCoachDeltaTurnPrompt(
                    newContextUpdates: newContextUpdates,
                    newDelta: delta,
                    extractedFocus: quickFocusForTier1,
                    singleChannelRoomAudio: singleChannelRoomAudio,
                    activeCardsIndex: activeCardsIndex
                )
                rawText = try await persistent.sendTurn(prompt, timeoutSeconds: 25)
                let genAfter = await persistent.currentGeneration()
                lastCoachProcessGeneration = genAfter
                // Commit context delta cursor when this turn delivered context to the active process generation
                if needsFresh || genAfter == genBefore || genBefore == 0 {
                    await contextStore.commitPersistentCoachCursor(cursorSnapshot)
                } else {
                    await contextStore.resetPersistentCoachCursors()
                }
            } else {
                let digest = await contextStore.renderContextDigest(maxRecentLines: 20)
                let prompt = PromptTemplates.fastCoachTurnPrompt(
                    contextDigest: digest,
                    recentTail: tail,
                    newDelta: delta,
                    singleChannelRoomAudio: singleChannelRoomAudio,
                    activeCardsIndex: activeCardsIndex
                )
                let backend = makeBackend(for: .fastCoach, settings: currentSettings)
                let req = AgentRunRequest(
                    role: .fastCoach,
                    prompt: prompt,
                    systemPrompt: PromptTemplates.fastCoachSystem(settings: currentSettings),
                    allowTools: false,
                    readOnly: true,
                    allowWebSearch: false,
                    model: modelForRole(.fastCoach, settings: currentSettings),
                    effort: "low",
                    workingDirectory: currentSettings.workingDirectory,
                    timeoutSeconds: 25,
                    maxTurns: 1,
                    disableThinking: true,
                    includeMCPServers: false,
                    includeCloudMCPServers: false,
                    includeUserSkills: false
                )
                rawText = try await backend.run(req, onStatus: nil).text
            }

            guard state == .active, !Task.isCancelled else { return }

            let elapsedMs = Int(Date().timeIntervalSince(turnStart) * 1000)
            guard let parsed = PromptTemplates.decodeJSON(CoachTurnOutput.self, from: rawText) else {
                CueLogger.shared.warn("coach", "Failed to decode coach JSON response (\(elapsedMs)ms)")
                return
            }
            CueLogger.shared.info(
                "coach",
                "Turn complete in \(elapsedMs)ms: should_speak=\(parsed.shouldSpeak), research_requests=\(parsed.researchRequests?.count ?? 0)"
            )
            let e2eMs = parsed.shouldSpeak ? Int(Date().timeIntervalSince(newestUtteranceTime) * 1000) : nil
            CueLogger.shared.recordMetric(
                stage: "tier1.coach",
                durationMs: elapsedMs,
                utteranceToCardMs: e2eMs,
                fields: ["should_speak": parsed.shouldSpeak ? "true" : "false"]
            )

            if parsed.shouldSpeak, let payload = parsed.tip {
                let resolvedLinks = PromptTemplates.resolveLinks(payloads: payload.links, fallbackSources: payload.sources)
                let normalizedKey = CallContextStore.normalizeTopicKey(payload.title)
                let card = TipCard(
                    kind: TipKind(rawValue: payload.kind) ?? .nudge,
                    title: payload.title,
                    bullets: Array(payload.bullets.prefix(3)),
                    detail: payload.detail,
                    sources: payload.sources ?? [],
                    links: resolvedLinks,
                    visual: payload.visual?.value,
                    priority: parsePriority(payload.priority),
                    topicKey: normalizedKey.isEmpty ? nil : normalizedKey
                )
                let isNudgeThrottled: Bool
                if card.kind == .nudge,
                   let last = lastCoachNudgeAt,
                   Date().timeIntervalSince(last) < 45 {
                    let remaining = Int(ceil(45 - Date().timeIntervalSince(last)))
                    CueLogger.shared.info("coach", "Throttled rapid coach nudge '\(card.title)' (\(remaining)s cooldown remaining)")
                    isNudgeThrottled = true
                } else {
                    isNudgeThrottled = false
                }

                if !isNudgeThrottled, await contextStore.shouldAcceptTip(card) {
                    if card.kind == .nudge {
                        lastCoachNudgeAt = Date()
                    }
                    insertTip(card)
                    await contextStore.registerOrUpdateActiveCard(card)
                    mergeReferencedLinks(resolvedLinks)
                    if let e2eMs {
                        CueLogger.shared.info("e2e", "Coach card '\(card.title)' shown in \(e2eMs)ms from utterance")
                    }
                }
            }

            for req in (parsed.researchRequests ?? []).prefix(2) {
                dispatchResearchWorker(
                    query: req.query,
                    reason: req.reason ?? "Mentioned in conversation",
                    targetCardID: req.targetCardID,
                    topicKey: req.topicKey,
                    triggeredByUtteranceAt: newestUtteranceTime
                )
            }
        } catch {
            // Roll back transcript cursor on transient error so speech isn't silently lost
            if state == .active {
                await contextStore.rollbackTranscriptCursor(to: previousCursor)
            }
            CueLogger.shared.warn("coach", "Turn error: \(error.localizedDescription)")
        }
    }

    // MARK: - Workstream 4: Preemption Strategist

    func startPreemptLoop() {
        preemptLoopTask?.cancel()
        preemptLoopTask = Task { [weak self] in
            // First preemption pass runs quickly at T+20s so anticipated questions appear early
            try? await Task.sleep(nanoseconds: 20_000_000_000)
            while !Task.isCancelled {
                await self?.runPreemptorTurn()
                let interval = self?.settingsStore.settings.preemptIntervalSeconds ?? 45
                try? await Task.sleep(nanoseconds: UInt64(max(20, interval) * 1_000_000_000))
            }
        }
    }

    func runPreemptorTurn() async {
        guard state == .active, !isPreempting else { return }
        let segCount = await contextStore.substantiveSegmentCount()
        guard state == .active else { return }
        let isFirstRunEligible = preemptedQuestions.isEmpty && segCount >= 1 && segCount > lastPreemptorSegmentCount
        guard isFirstRunEligible || (segCount - lastPreemptorSegmentCount >= 3) else {
            return
        }

        isPreempting = true
        defer { isPreempting = false }
        lastPreemptorSegmentCount = segCount

        let currentSettings = settingsStore.settings
        let digest = await contextStore.renderPreemptorContextDigest()
        let singleChannelRoomAudio = await contextStore.isSingleChannelMicOnly()
        let activeCardsIndex = await contextStore.renderActiveCardsIndex()
        let currentDossier = await contextStore.currentDossier()
        let activeVocabulary = VocabularyHelper.normalize(
            currentSettings.mergedVocabularyTerms(dossier: currentDossier) + sessionLearnedVocabulary,
            limit: VocabularyHelper.defaultLimit
        )
        let backend = makeBackend(for: .preemptor, settings: currentSettings)

        let req = AgentRunRequest(
            role: .preemptor,
            prompt: PromptTemplates.preemptorPrompt(
                contextDigest: digest,
                singleChannelRoomAudio: singleChannelRoomAudio,
                activeCardsIndex: activeCardsIndex,
                vocabularyTerms: activeVocabulary
            ),
            systemPrompt: PromptTemplates.preemptorSystem(settings: currentSettings),
            allowTools: false,
            readOnly: true,
            allowWebSearch: false,
            model: modelForRole(.preemptor, settings: currentSettings),
            effort: "low",
            workingDirectory: currentSettings.workingDirectory,
            timeoutSeconds: 30,
            maxTurns: 1,
            disableThinking: true,
            includeMCPServers: false,
            includeCloudMCPServers: false,
            includeUserSkills: false
        )

        do {
            let response = try await backend.run(req, onStatus: nil)
            guard state == .active, !Task.isCancelled else { return }
            guard let parsed = PromptTemplates.decodeJSON(PreemptorOutput.self, from: response.text) else {
                return
            }

            let mapped = parsed.questions.map {
                PreemptedQuestion(
                    question: $0.question,
                    preparedAnswer: $0.preparedAnswer,
                    supportingFacts: $0.supportingFacts ?? []
                )
            }
            let answered = Array(PreemptedQuestionFilter.filterAnswered(mapped).prefix(2))
            if !answered.isEmpty {
                preemptedQuestions = answered
            }

            for prefetch in (parsed.prefetchQueries ?? []).prefix(1) {
                dispatchResearchWorker(
                    query: prefetch.query,
                    reason: "Pre-fetching for anticipated question: \(prefetch.reason ?? "")",
                    targetCardID: prefetch.targetCardID,
                    topicKey: prefetch.topicKey,
                    fromPreemptor: true
                )
            }
        } catch {
            // Non-fatal
        }
    }
}
