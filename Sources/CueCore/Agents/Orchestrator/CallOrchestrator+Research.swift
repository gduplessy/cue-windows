import Foundation

// MARK: - Workstream 3: Parallel Deep Research Workers (Warm Primary + Atomic Parallel Overflow)

extension CallOrchestrator {
    func dispatchResearchWorker(
        query: String,
        reason: String,
        bypassDedupe: Bool = false,
        triggeredByUtteranceAt: Date = Date()
    ) {
        guard state == .active else { return }
        let currentSettings = settingsStore.settings
        guard activeResearchTasks.count < currentSettings.maxConcurrentWorkers else { return }

        // Reserve the concurrency slot SYNCHRONOUSLY before any await to prevent bursts exceeding cap or leaking on stop
        let workerID = UUID()
        let warmSessionRef = currentSettings.backendChoice == .claudeOnly ? self.warmResearchSession : nil
        let backend = self.makeBackend(for: .researchWorker, settings: currentSettings)

        let task = Task { [weak self] in
            guard let self else { return }
            defer {
                self.activeResearchTasks.removeValue(forKey: workerID)
                let store = self.contextStore
                Task {
                    await store.markQueryFinished(id: workerID)
                }
            }

            if !bypassDedupe {
                let isNew = await self.contextStore.registerResearchQueryIfNew(query)
                guard isNew else {
                    CueLogger.shared.info("research", "Skipped overlapping research query: \(query)")
                    return
                }
            }

            guard self.state == .active, !Task.isCancelled else { return }

            await self.contextStore.markQueryInFlight(id: workerID, query: query)
            let status = ResearchWorkerStatus(
                id: workerID,
                query: query,
                sourceHint: "Searching skills & files…",
                backendName: backend.name
            )
            self.workers.insert(status, at: 0)
            self.trimWorkersIfNeeded()

            let digest = await self.contextStore.renderWorkerContextDigest(forQuery: query)
            let currentDossier = await self.contextStore.currentDossier()
            let singleChannelRoomAudio = await self.contextStore.isSingleChannelMicOnly()
            guard self.state == .active, !Task.isCancelled else { return }

            let activeVocabulary = self.settingsStore.settings.mergedVocabularyTerms(dossier: currentDossier)
            let prompt = PromptTemplates.researchWorkerPrompt(
                query: query,
                reason: reason,
                contextDigest: digest,
                vocabularyTerms: activeVocabulary,
                singleChannelRoomAudio: singleChannelRoomAudio
            )
            let req = AgentRunRequest(
                role: .researchWorker,
                prompt: prompt,
                systemPrompt: PromptTemplates.researchWorkerSystem(
                    settings: currentSettings,
                    vocabularyTerms: activeVocabulary
                ),
                allowTools: true,
                readOnly: true,
                allowWebSearch: currentSettings.allowWebSearch,
                model: self.modelForRole(.researchWorker, settings: currentSettings),
                effort: "low",
                workingDirectory: currentSettings.workingDirectory,
                timeoutSeconds: 50,
                maxTurns: 10,
                disableThinking: true,
                includeMCPServers: true,
                includeCloudMCPServers: false,
                includeUserSkills: true
            )

            let started = Date()
            do {
                let rawResponseText: String
                let workerMode: String
                // Atomically try the warm persistent research worker; if nil (busy/warming), immediately overflow in parallel
                if let warm = warmSessionRef,
                   let warmText = try await warm.trySendTurnIfIdle(
                       prompt,
                       label: "research.warm",
                       timeoutSeconds: 50,
                       onStatus: { [weak self] toolStatus in
                           Task { @MainActor [weak self] in
                               self?.updateWorkerSourceHint(workerID: workerID, hint: toolStatus)
                           }
                       }
                   ) {
                    rawResponseText = warmText
                    workerMode = "tier2.warm"
                    let ms = Int(Date().timeIntervalSince(started) * 1000)
                    CueLogger.shared.info("research", "Warm worker completed in \(ms)ms: \(query)")
                } else {
                    workerMode = "tier2.parallel"
                    CueLogger.shared.info("research", "Running parallel overflow worker (\(backend.name)): \(query)")
                    let response = try await backend.run(req) { [weak self] toolStatus in
                        Task { @MainActor [weak self] in
                            self?.updateWorkerSourceHint(workerID: workerID, hint: toolStatus)
                        }
                    }
                    rawResponseText = response.text
                    CueLogger.shared.info(
                        "research",
                        "Parallel worker completed in \(response.durationMs)ms (tools=\(response.toolActivity.count)): \(query)"
                    )
                }

                let workerWallMs = Int(Date().timeIntervalSince(started) * 1000)
                guard self.state == .active, !Task.isCancelled else { return }

                if let parsed = PromptTemplates.decodeJSON(ResearchWorkerOutput.self, from: rawResponseText) {
                    self.finishWorker(
                        workerID: workerID,
                        state: .completed,
                        summary: parsed.found ? parsed.title : "No relevant match found"
                    )

                    if parsed.found {
                        let resolvedLinks = PromptTemplates.resolveLinks(payloads: parsed.links, fallbackSources: parsed.sources)
                        let e2eMs = Int(Date().timeIntervalSince(triggeredByUtteranceAt) * 1000)
                        CueLogger.shared.info(
                            "e2e",
                            "Research card '\(parsed.title)' shown in \(e2eMs)ms from utterance (worker=\(workerWallMs)ms, mode=\(workerMode), links=\(resolvedLinks.count))"
                        )
                        CueLogger.shared.recordMetric(
                            stage: workerMode,
                            durationMs: workerWallMs,
                            utteranceToCardMs: e2eMs,
                            fields: ["query": query, "found": "true", "title": parsed.title]
                        )
                        let finding = ResearchFinding(
                            query: query,
                            factSummary: parsed.contextFact,
                            sources: parsed.sources ?? []
                        )
                        await self.contextStore.addFinding(finding)
                        guard self.state == .active, !Task.isCancelled else { return }

                        let card = TipCard(
                            kind: .research,
                            title: parsed.title,
                            bullets: Array(parsed.bullets.prefix(3)),
                            detail: parsed.detail,
                            sources: parsed.sources ?? [backend.name],
                            links: resolvedLinks,
                            visual: parsed.visual?.value,
                            priority: bypassDedupe ? .high : .medium
                        )
                        self.insertTip(card)
                        self.mergeReferencedLinks(resolvedLinks)
                    } else {
                        CueLogger.shared.warn("research", "Worker returned found=false (allowing retry): \(query)")
                        await self.contextStore.unregisterResearchQuery(query)
                    }
                } else {
                    let preview = rawResponseText.replacingOccurrences(of: "\n", with: " ").prefix(180)
                    CueLogger.shared.warn("research", "Worker JSON decode failed (allowing retry): \(query) | preview=\(preview)")
                    await self.contextStore.unregisterResearchQuery(query)
                    self.finishWorker(
                        workerID: workerID,
                        state: .failed,
                        summary: "Could not parse research response"
                    )
                }
            } catch {
                CueLogger.shared.warn("research", "Worker failed (allowing retry): \(query) | \(error.localizedDescription)")
                await self.contextStore.unregisterResearchQuery(query)
                self.finishWorker(
                    workerID: workerID,
                    state: .failed,
                    summary: error.localizedDescription
                )
            }
        }
        self.activeResearchTasks[workerID] = task
    }

    private func updateWorkerSourceHint(workerID: UUID, hint: String) {
        if let idx = workers.firstIndex(where: { $0.id == workerID }) {
            workers[idx].sourceHint = hint
        }
    }

    private func finishWorker(workerID: UUID, state: WorkerState, summary: String) {
        if let idx = workers.firstIndex(where: { $0.id == workerID }) {
            workers[idx].state = state
            workers[idx].finishedAt = Date()
            workers[idx].summary = summary
        }
    }
}
