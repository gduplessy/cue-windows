import Foundation

// MARK: - Workstream 1: Pre-Call Briefing & Live Vocabulary Refresh

extension CallOrchestrator {
    func launchPreCallBriefing(appName: String) {
        let currentSettings = settingsStore.settings
        let initialVocabulary = currentSettings.parsedVocabularyTerms()
        isBriefingLoading = true

        briefingTask = Task { [weak self] in
            guard let self else { return }
            defer { self.isBriefingLoading = false }

            var initialCalendarContext = ""
            var seededVocabulary = initialVocabulary
            var calendarVocabulary: [String] = []

            if currentSettings.useAppleCalendar {
                let result = await CalendarEventProvider.fetchCurrentMeetingWithDiagnostics(
                    now: Date(),
                    requestPermissionIfNeeded: true
                )
                guard self.state == .active, !Task.isCancelled else { return }

                if let meeting = result.meeting {
                    self.activeCalendarMeeting = meeting
                    self.callEndMonitor.setCalendarTiming(Self.calendarTiming(from: meeting))
                    CueLogger.shared.info(
                        "brief",
                        "Apple Calendar matched '\(meeting.title)' (\(meeting.externalAttendees.count) external attendees, calendar='\(meeting.calendarName)', candidates=\(result.candidateCount))"
                    )
                    let trimmedTitle = meeting.title.trimmingCharacters(in: .whitespacesAndNewlines)
                    if !trimmedTitle.isEmpty {
                        self.activeCallName = meeting.title
                    }
                    calendarVocabulary = meeting.vocabularyTerms
                    seededVocabulary = VocabularyHelper.normalize(initialVocabulary + calendarVocabulary)
                    await self.speechEngine.updateVocabulary(seededVocabulary)
                    guard self.state == .active, !Task.isCancelled else { return }
                    initialCalendarContext = meeting.formattedPromptBlock()
                } else if result.status == .authorized {
                    CueLogger.shared.info(
                        "brief",
                        "Apple Calendar authorized but no active/upcoming meeting matched in [-30m, +20m] (candidates=\(result.candidateCount)); falling back to CLI brief"
                    )
                } else {
                    CueLogger.shared.info(
                        "brief",
                        "Apple Calendar skipped (status=\(result.status.rawValue)); grant Calendar access in Cue Settings for instant meeting detection"
                    )
                }
            } else {
                CueLogger.shared.info(
                    "brief",
                    "Apple Calendar disabled in Settings; using CLI brief"
                )
            }

            let backend = self.makeBackend(for: .preCallBrief, settings: currentSettings)
            let req = AgentRunRequest(
                role: .preCallBrief,
                prompt: PromptTemplates.preCallBriefPrompt(
                    appName: appName,
                    initialContext: initialCalendarContext,
                    vocabularyTerms: seededVocabulary
                ),
                systemPrompt: PromptTemplates.preCallBriefSystem(settings: currentSettings),
                allowTools: true,
                readOnly: true,
                allowWebSearch: currentSettings.allowWebSearch,
                model: self.modelForRole(.preCallBrief, settings: currentSettings),
                effort: "low",
                workingDirectory: currentSettings.workingDirectory,
                timeoutSeconds: 45,
                maxTurns: 12,
                disableThinking: true,
                includeMCPServers: true,
                includeCloudMCPServers: false,
                includeUserSkills: true
            )

            do {
                let response = try await backend.run(req, onStatus: nil)
                guard self.state == .active, !Task.isCancelled else { return }
                guard let parsed = PromptTemplates.decodeJSON(DossierOutput.self, from: response.text) else {
                    return
                }

                let resolvedLinks = PromptTemplates.resolveLinks(payloads: parsed.links, fallbackSources: nil)
                let built = CallDossier(
                    meetingTitle: parsed.meetingTitle,
                    attendees: parsed.attendees ?? [],
                    summary: parsed.summary ?? "",
                    keyFacts: parsed.keyFacts ?? [],
                    openCommitments: parsed.openCommitments ?? [],
                    likelyTopics: parsed.likelyTopics ?? [],
                    links: resolvedLinks
                )

                // Guard against empty neutral dossiers returned when no calendar event matches
                let isEmptyNeutralDossier =
                    built.meetingTitle.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                    && built.attendees.allSatisfy { $0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
                    && built.keyFacts.allSatisfy { $0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
                    && built.summary.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                if isEmptyNeutralDossier {
                    CueLogger.shared.info("brief", "Pre-call brief returned empty neutral dossier; skipping HUD card")
                    return
                }

                await self.contextStore.setDossier(built)
                let dossierVocabulary = self.settingsStore.settings.mergedVocabularyTerms(dossier: built)
                let mergedVocabulary = calendarVocabulary.isEmpty
                    ? dossierVocabulary
                    : VocabularyHelper.normalize(dossierVocabulary + calendarVocabulary)
                await self.speechEngine.updateVocabulary(mergedVocabulary)
                guard self.state == .active, !Task.isCancelled else { return }

                self.dossier = built
                self.mergeReferencedLinks(resolvedLinks)
                if !built.meetingTitle.isEmpty {
                    self.activeCallName = built.meetingTitle
                }
                if !built.summary.isEmpty || !built.keyFacts.isEmpty || parsed.visual?.value != nil {
                    let bullets = ([built.summary] + built.keyFacts)
                        .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
                        .filter { !$0.isEmpty }
                        .prefix(3)
                    self.insertTip(TipCard(
                        kind: .dossier,
                        title: built.meetingTitle.isEmpty ? "Call Brief" : built.meetingTitle,
                        bullets: Array(bullets),
                        detail: built.openCommitments.isEmpty
                            ? nil
                            : "Open commitments:\n• " + built.openCommitments.joined(separator: "\n• "),
                        sources: ["Pre-Call Brief (\(backend.name))"],
                        links: resolvedLinks,
                        visual: parsed.visual?.value,
                        priority: .medium
                    ))
                }
            } catch {
                // Non-fatal if calendar/notes have no match
            }
        }
    }
}
