import Foundation

public struct ResearchFinding: Identifiable, Codable, Sendable, Equatable {
    public let id: UUID
    public let query: String
    public let factSummary: String
    public let sources: [String]
    public let timestamp: Date

    public init(
        id: UUID = UUID(),
        query: String,
        factSummary: String,
        sources: [String] = [],
        timestamp: Date = Date()
    ) {
        self.id = id
        self.query = query
        self.factSummary = factSummary
        self.sources = sources
        self.timestamp = timestamp
    }
}

/// Shared, thread-safe per-call knowledge store that compounds context over the duration of a call.
/// Tracks finalized transcripts, dossier, in-flight & completed research queries (semantically deduped),
/// research findings, and tip anti-spam cooldowns.
public actor CallContextStore {
    /// Upper bounds to guarantee bounded memory even on multi-hour calls (5,000 segments ≈ 4+ hours of speech).
    public static let maxStoredSegments = 5_000
    public static let maxStoredFindings = 200
    public static let maxDispatchedQueries = 300
    public static let maxReferencedLinks = 200
    public static let maxShownTipKeys = 500

    private static let stopwords: Set<String> = [
        "a", "an", "the", "and", "or", "but", "for", "of", "on", "in", "to", "from", "with",
        "up", "out", "into", "over", "by", "at", "as",
        "about", "what", "when", "where", "who", "how", "is", "are", "was", "were", "be",
        "been", "do", "does", "did", "have", "has", "had", "our", "my", "their", "your",
        "this", "that", "these", "those", "any", "plan", "notes", "info", "details", "check",
        "find", "lookup", "search", "recent", "call", "meeting", "question", "questions"
    ]

    private var finalizedSegments: [TranscriptSegment] = []
    private var droppedSegmentCount: Int = 0
    private var lastCoachedSegmentCount: Int = 0
    private var dossier: CallDossier?
    private var findings: [ResearchFinding] = []
    private var droppedFindingCount: Int = 0
    private var dispatchedQueries: [(raw: String, tokens: Set<String>)] = []
    private var inFlightQueries: [UUID: String] = [:]
    private var referencedLinks: [CardLink] = []
    private var referencedLinkKeys: Set<String> = []
    private var shownTipKeys: Set<String> = []
    private var shownTipKeyOrder: [String] = []
    private var lastCoachTipAt: Date?
    private var lastSentDossierTimestamp: Date?
    private var lastSentFindingCount: Int = 0
    private var lastSentLinkCount: Int = 0

    public init() {}

    public func reset() {
        finalizedSegments = []
        droppedSegmentCount = 0
        lastCoachedSegmentCount = 0
        dossier = nil
        findings = []
        droppedFindingCount = 0
        dispatchedQueries = []
        inFlightQueries = [:]
        referencedLinks = []
        referencedLinkKeys = []
        shownTipKeys = []
        shownTipKeyOrder = []
        lastCoachTipAt = nil
        lastSentDossierTimestamp = nil
        lastSentFindingCount = 0
        lastSentLinkCount = 0
    }

    public func appendFinalSegment(_ segment: TranscriptSegment) {
        finalizedSegments.append(segment)
        if finalizedSegments.count > Self.maxStoredSegments {
            let overflow = finalizedSegments.count - Self.maxStoredSegments
            finalizedSegments.removeFirst(overflow)
            droppedSegmentCount += overflow
            lastCoachedSegmentCount = max(0, lastCoachedSegmentCount - overflow)
        }
    }

    public func removeSegment(id: UUID) {
        if let idx = finalizedSegments.firstIndex(where: { $0.id == id }) {
            finalizedSegments.remove(at: idx)
            if idx < lastCoachedSegmentCount {
                lastCoachedSegmentCount = max(0, lastCoachedSegmentCount - 1)
            }
        }
    }

    public func allSegments() -> [TranscriptSegment] {
        finalizedSegments
    }

    public func setDossier(_ dossier: CallDossier) {
        self.dossier = dossier
    }

    public func currentDossier() -> CallDossier? {
        dossier
    }

    public func addFinding(_ finding: ResearchFinding) {
        findings.append(finding)
        if findings.count > Self.maxStoredFindings {
            let overflow = findings.count - Self.maxStoredFindings
            findings.removeFirst(overflow)
            droppedFindingCount += overflow
            lastSentFindingCount = max(0, lastSentFindingCount - overflow)
        }
    }

    public func allFindings() -> [ResearchFinding] {
        findings
    }

    public func markQueryInFlight(id: UUID, query: String) {
        inFlightQueries[id] = query
    }

    public func markQueryFinished(id: UUID) {
        inFlightQueries.removeValue(forKey: id)
    }

    @discardableResult
    public func registerLinks(_ links: [CardLink]) -> [CardLink] {
        var added: [CardLink] = []
        for link in links where link.safeURL != nil {
            guard referencedLinks.count < Self.maxReferencedLinks else { break }
            if referencedLinkKeys.insert(link.canonicalKey).inserted {
                referencedLinks.append(link)
                added.append(link)
            }
        }
        return added
    }

    public func allReferencedLinks() -> [CardLink] {
        referencedLinks
    }

    /// Returns new finalized segments since the last Coach turn (plus a short tail for continuity).
    public func consumeTranscriptDeltaForCoach() -> (delta: [TranscriptSegment], recentTail: [TranscriptSegment]) {
        guard finalizedSegments.count > lastCoachedSegmentCount else {
            return ([], [])
        }
        let delta = Array(finalizedSegments[lastCoachedSegmentCount...])
        let tailStart = max(0, lastCoachedSegmentCount - 4)
        let tail = Array(finalizedSegments[tailStart..<lastCoachedSegmentCount])
        lastCoachedSegmentCount = finalizedSegments.count
        return (delta, tail)
    }

    /// Prevents spawning duplicate or semantically overlapping research workers for the same topic.
    public func registerResearchQueryIfNew(_ query: String) -> Bool {
        let tokens = Self.semanticTokens(query)
        guard !tokens.isEmpty else { return false }

        for existing in dispatchedQueries {
            if Self.areQueriesOverlapping(tokens, existing.tokens) {
                return false
            }
        }
        dispatchedQueries.append((raw: query, tokens: tokens))
        if dispatchedQueries.count > Self.maxDispatchedQueries {
            dispatchedQueries.removeFirst(dispatchedQueries.count - Self.maxDispatchedQueries)
        }
        return true
    }

    /// Removes a previously registered research query (e.g., when a worker errored or returned `found: false`)
    /// so the user can retry or clarify the question without being permanently blocked by deduplication.
    public func unregisterResearchQuery(_ query: String) {
        let tokens = Self.semanticTokens(query)
        guard !tokens.isEmpty else { return }
        dispatchedQueries.removeAll { $0.raw == query || $0.tokens == tokens }
    }

    /// Anti-spam & deduplication check for Fast Coach tips.
    public func shouldAcceptTip(_ tip: TipCard, minimumCooldownSeconds: Double = 12) -> Bool {
        let key = Self.normalizeKey("\(tip.kind.rawValue):\(tip.title)")
        if shownTipKeys.contains(key) {
            return false
        }
        // High-priority answers & contradictions bypass cooldown; lower-priority nudges respect cooldown
        if tip.priority < .high,
           let last = lastCoachTipAt,
           Date().timeIntervalSince(last) < minimumCooldownSeconds {
            return false
        }
        shownTipKeys.insert(key)
        shownTipKeyOrder.append(key)
        if shownTipKeyOrder.count > Self.maxShownTipKeys {
            let evicted = shownTipKeyOrder.removeFirst()
            shownTipKeys.remove(evicted)
        }
        lastCoachTipAt = Date()
        return true
    }

    /// Renders a compact (<= 6 lines) entity cheat sheet for Tier 0 Apple FoundationModels (~4k context window):
    /// meeting title, attendees, top 3 key facts, and top 3 known doc labels.
    public func renderEntityCheatSheet() -> String {
        var lines: [String] = []

        if let dossier {
            let title = Self.compactLine(dossier.meetingTitle)
            if !title.isEmpty {
                lines.append("Meeting: \(title)")
            }
            let attendees = dossier.attendees.map { Self.compactLine($0) }.filter { !$0.isEmpty }
            if !attendees.isEmpty {
                lines.append("Attendees: \(attendees.prefix(6).joined(separator: ", "))")
            }
        }

        var topFacts: [String] = []
        if let dossier {
            topFacts.append(contentsOf: dossier.keyFacts.map { Self.compactLine($0) }.filter { !$0.isEmpty })
        }
        if topFacts.count < 3 {
            for finding in findings.suffix(3) {
                let fact = Self.compactLine(finding.factSummary)
                if !fact.isEmpty && topFacts.count < 3 {
                    topFacts.append(fact)
                }
            }
        }
        for fact in topFacts.prefix(3) {
            lines.append("Fact: \(fact)")
        }

        let docLabels = referencedLinks
            .prefix(3)
            .map { "[\($0.kind.badgeLabel)] \(Self.compactLine($0.label))" }
        if !docLabels.isEmpty {
            lines.append("Docs: \(docLabels.joined(separator: ", "))")
        }

        return lines.prefix(6).joined(separator: "\n")
    }

    /// Returns currently in-flight + recently dispatched raw query strings (up to 12)
    /// so Tier 0 avoids emitting duplicate research intents.
    public func allTrackedTopicQueries() -> [String] {
        var results: [String] = []
        var seen: Set<String> = []

        for query in inFlightQueries.values.sorted() {
            let trimmed = query.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty else { continue }
            if seen.insert(trimmed.lowercased()).inserted {
                results.append(trimmed)
                if results.count >= 12 { return results }
            }
        }

        for entry in dispatchedQueries.reversed() {
            let trimmed = entry.raw.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty else { continue }
            if seen.insert(trimmed.lowercased()).inserted {
                results.append(trimmed)
                if results.count >= 12 { return results }
            }
        }

        return results
    }

    public struct PersistentCoachCursorSnapshot: Sendable {
        public let dossierTimestamp: Date?
        public let findingCount: Int
        public let linkCount: Int
    }

    /// Peeks at newly added dossier, findings, and links WITHOUT advancing cursors until commit,
    /// so failed turns or restarted subprocesses never permanently drop context.
    public func peekDeltaContextForPersistentCoach() -> (text: String, snapshot: PersistentCoachCursorSnapshot) {
        var sections: [String] = []
        var nextDossierTs = lastSentDossierTimestamp

        if let dossier, lastSentDossierTimestamp != dossier.generatedAt {
            var lines = ["Meeting: \(dossier.meetingTitle)"]
            if !dossier.attendees.isEmpty {
                lines.append("Attendees: \(dossier.attendees.joined(separator: ", "))")
            }
            if !dossier.summary.isEmpty {
                lines.append("Background: \(dossier.summary)")
            }
            if !dossier.keyFacts.isEmpty {
                lines.append("Key facts: " + dossier.keyFacts.joined(separator: " | "))
            }
            if !dossier.openCommitments.isEmpty {
                lines.append("Open commitments: " + dossier.openCommitments.joined(separator: " | "))
            }
            sections.append("## Call Dossier\n" + lines.joined(separator: "\n"))
            nextDossierTs = dossier.generatedAt
        }

        if findings.count > lastSentFindingCount {
            let newFindings = findings[lastSentFindingCount...].map { finding in
                let src = finding.sources.isEmpty ? "" : " [sources: \(finding.sources.joined(separator: ", "))]"
                return "- \(finding.query): \(finding.factSummary)\(src)"
            }
            sections.append("## New Research Findings\n" + newFindings.joined(separator: "\n"))
        }

        if referencedLinks.count > lastSentLinkCount {
            let newLinks = referencedLinks[lastSentLinkCount...].map {
                "- [\($0.kind.badgeLabel)] \($0.label): \($0.urlString)"
            }
            sections.append("## New Known Docs & Links\n" + newLinks.joined(separator: "\n"))
        }

        let snapshot = PersistentCoachCursorSnapshot(
            dossierTimestamp: nextDossierTs,
            findingCount: droppedFindingCount + findings.count,
            linkCount: referencedLinks.count
        )
        return (sections.joined(separator: "\n\n"), snapshot)
    }

    public func commitPersistentCoachCursor(_ snapshot: PersistentCoachCursorSnapshot) {
        lastSentDossierTimestamp = snapshot.dossierTimestamp
        let relativeFindingCount = max(0, min(snapshot.findingCount - droppedFindingCount, findings.count))
        lastSentFindingCount = max(lastSentFindingCount, relativeFindingCount)
        lastSentLinkCount = max(lastSentLinkCount, min(snapshot.linkCount, referencedLinks.count))
    }

    public func resetPersistentCoachCursors() {
        lastSentDossierTimestamp = nil
        lastSentFindingCount = 0
        lastSentLinkCount = 0
    }

    /// Returns ONLY newly added dossier, newly completed research findings, and newly discovered links
    /// since the last persistent Coach turn, advancing cursors immediately.
    public func consumeDeltaContextForPersistentCoach() -> String {
        let (text, snapshot) = peekDeltaContextForPersistentCoach()
        commitPersistentCoachCursor(snapshot)
        return text
    }

    /// Rolls back the transcript cursor if a coach turn fails before delivery.
    public func rollbackTranscriptCursor(to previousCount: Int) {
        let relative = previousCount - droppedSegmentCount
        lastCoachedSegmentCount = max(0, min(relative, finalizedSegments.count))
    }

    public func currentCoachedSegmentCount() -> Int {
        droppedSegmentCount + lastCoachedSegmentCount
    }

    /// Renders a compact, token-efficient context digest injected into Fast Coach, Research, and Preemptor prompts.
    public func renderContextDigest(maxRecentLines: Int = 35) -> String {
        var sections: [String] = []

        if let dossier {
            var lines = ["Meeting: \(dossier.meetingTitle)"]
            if !dossier.attendees.isEmpty {
                lines.append("Attendees: \(dossier.attendees.joined(separator: ", "))")
            }
            if !dossier.summary.isEmpty {
                lines.append("Background: \(dossier.summary)")
            }
            if !dossier.keyFacts.isEmpty {
                lines.append("Key facts: " + dossier.keyFacts.joined(separator: " | "))
            }
            if !dossier.openCommitments.isEmpty {
                lines.append("Open commitments: " + dossier.openCommitments.joined(separator: " | "))
            }
            sections.append("## Call Dossier\n" + lines.joined(separator: "\n"))
        }

        if !inFlightQueries.isEmpty {
            let active = inFlightQueries.values.sorted().map { "- \($0)" }
            sections.append("## Research Currently Running (DO NOT re-request these)\n" + active.joined(separator: "\n"))
        }

        if !findings.isEmpty {
            let recentFindings = findings.suffix(12).map { finding in
                let src = finding.sources.isEmpty ? "" : " [sources: \(finding.sources.joined(separator: ", "))]"
                return "- \(finding.query): \(finding.factSummary)\(src)"
            }
            sections.append("## Accumulated Research Context (already researched)\n" + recentFindings.joined(separator: "\n"))
        }

        if !referencedLinks.isEmpty {
            let linkLines = referencedLinks.suffix(12).map { "- [\($0.kind.badgeLabel)] \($0.label): \($0.urlString)" }
            sections.append("## Known Docs & Links (attach to tips when relevant)\n" + linkLines.joined(separator: "\n"))
        }

        if !finalizedSegments.isEmpty {
            let recent = finalizedSegments.suffix(maxRecentLines).map(\.formattedLine)
            sections.append("## Recent Transcript\n" + recent.joined(separator: "\n"))
        }

        return sections.joined(separator: "\n\n")
    }

    public static func semanticTokens(_ text: String) -> Set<String> {
        let raw = text.lowercased()
            .components(separatedBy: CharacterSet.alphanumerics.inverted)
            .filter { $0.count >= 2 && !stopwords.contains($0) }
        return Set(raw)
    }

    public static func areQueriesOverlapping(_ a: Set<String>, _ b: Set<String>) -> Bool {
        if a == b { return true }
        let overlap = a.intersection(b).count
        guard overlap > 0 else { return false }
        let union = a.union(b).count
        let minSize = min(a.count, b.count)
        let jaccard = Double(overlap) / Double(union)
        let containment = Double(overlap) / Double(minSize)
        return jaccard >= 0.40 || (overlap >= 2 && containment >= 0.60)
    }

    public static func normalizeKey(_ text: String) -> String {
        text.lowercased()
            .components(separatedBy: CharacterSet.alphanumerics.inverted)
            .filter { !$0.isEmpty }
            .prefix(8)
            .joined(separator: " ")
    }

    private static func compactLine(_ text: String, maxChars: Int = 140) -> String {
        let collapsed = text
            .components(separatedBy: .whitespacesAndNewlines)
            .filter { !$0.isEmpty }
            .joined(separator: " ")
        guard maxChars > 1, collapsed.count > maxChars else { return collapsed }
        return String(collapsed.prefix(maxChars - 1)) + "…"
    }
}
