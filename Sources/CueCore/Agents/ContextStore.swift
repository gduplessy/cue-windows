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
    public static let maxActiveCards = 40
    public static let maxMemoryEntityBlocks = 8

    public struct ActiveCardSummary: Sendable, Equatable {
        public let shortID: String
        public let cardID: UUID
        public var topicKey: String
        public var title: String
        public var bullets: [String]
        public var detail: String?
        public var sources: [String]
        public var links: [CardLink]
        public var visual: CardVisual?
        public var revision: Int

        public init(
            shortID: String,
            cardID: UUID,
            topicKey: String,
            title: String,
            bullets: [String],
            detail: String? = nil,
            sources: [String] = [],
            links: [CardLink] = [],
            visual: CardVisual? = nil,
            revision: Int = 1
        ) {
            self.shortID = shortID
            self.cardID = cardID
            self.topicKey = topicKey
            self.title = title
            self.bullets = bullets
            self.detail = detail
            self.sources = sources
            self.links = links
            self.visual = visual
            self.revision = revision
        }
    }

    private static let leadingTopicStopPrefixes: [String] = [
        "what-is-",
        "who-is-",
        "the-",
        "a-",
        "an-"
    ]

    private static let stopwords: Set<String> = [
        "a", "an", "the", "and", "or", "but", "for", "of", "on", "in", "to", "from", "with",
        "up", "out", "into", "over", "by", "at", "as",
        "about", "what", "when", "where", "who", "how", "is", "are", "was", "were", "be",
        "been", "do", "does", "did", "have", "has", "had", "our", "my", "their", "your",
        "this", "that", "these", "those", "any", "plan", "notes", "info", "details", "check",
        "find", "lookup", "search", "recent", "call", "meeting", "question", "questions"
    ]

    /// Generic bio/profile/lookup modifiers that do NOT represent a distinct specific metric or subtopic
    /// when attached to a named entity (e.g. "Jordan Miller background" vs "Jordan Millar prior emails").
    private static let genericEntityLookupTokens: Set<String> = [
        "background", "bio", "biography", "profile", "overview", "summary", "brief", "briefing",
        "history", "context", "relationship", "connection", "intro", "introduction", "contact",
        "role", "title", "position", "company", "firm", "fund", "organization", "org",
        "person", "founder", "partner", "ceo", "executive", "investor", "advisor", "portfolio",
        "crm", "email", "emails", "thread", "threads", "message", "messages",
        "note", "notes", "past", "prior", "previous", "last", "latest", "current", "status", "update",
        "mention", "mentioned", "discussion", "discussed", "talk", "talked", "said"
    ]

    /// Generic organization suffixes that join an adjacent proper noun to form an org phrase
    /// (e.g. "Vance Capital", "Northwind Health") without acting as standalone matching keys.
    private static let genericOrgSuffixes: Set<String> = [
        "capital", "ventures", "venture", "partners", "partner", "corp", "corporation",
        "inc", "incorporated", "llc", "ltd", "limited", "group", "labs", "lab",
        "holdings", "company", "co", "technologies", "technology", "tech", "solutions",
        "systems", "health", "healthcare", "bio", "med", "medical", "care", "cloud",
        "data", "software", "digital", "media", "studio", "studios", "global",
        "international", "financial", "bank", "insurance", "advisors", "consulting",
        "analytics", "security", "networks", "network", "fund", "funds", "ai"
    ]

    /// Generic uppercase business/tech/calendar acronyms that should not be treated as proper-noun entities.
    private static let genericAcronyms: Set<String> = [
        "arr", "mrr", "nrr", "grr", "cac", "ltv", "ebitda", "roi", "kpi", "okr",
        "sla", "api", "sdk", "crm", "erp", "pr", "mr", "ui", "ux", "qa", "hr", "it",
        "ai", "ml", "llm", "ceo", "cto", "cfo", "coo", "cmo", "cpo", "vp", "svp", "evp",
        "gm", "pm", "em", "ic", "nda", "msa", "sow", "loi", "mou", "ipo", "pe", "vc",
        "lp", "gp", "faq", "pdf", "csv", "json", "sql", "url", "us", "usa", "uk", "eu",
        "q1", "q2", "q3", "q4", "fy", "yoy", "mom", "qoq", "ytd", "mtd",
        "tbd", "tba", "asap", "fyi", "eod", "eow", "eta", "ooo", "pto", "b2b", "b2c", "d2c", "smb"
    ]

    /// Common non-entity words that frequently appear capitalized at the start of a query.
    private static let commonNonEntityWords: Set<String> = [
        "enterprise", "tier", "pricing", "price", "revenue", "margin", "budget", "runway",
        "burn", "churn", "valuation", "raise", "funding", "series", "round", "seed",
        "investors", "customer", "customers", "client", "clients", "user", "users",
        "count", "growth", "forecast", "metric", "metrics", "benchmark", "benchmarks",
        "contract", "contracts", "proposal", "agreement", "renewal", "renewals",
        "invoice", "invoices", "deal", "deals", "pipeline", "roadmap", "milestone", "milestones",
        "launch", "timeline", "deadline", "schedule", "calendar", "invite",
        "quarterly", "annual", "monthly", "weekly", "daily", "next", "new", "open",
        "active", "total", "average", "top", "best", "key", "main", "primary",
        "compare", "comparison", "vs", "versus", "product", "products", "feature", "features",
        "vendor", "vendors", "competitor", "competitors", "market", "sales", "marketing",
        "engineering", "design", "legal", "finance", "operations", "clinical", "medical",
        "compliance", "security", "audit", "review", "board", "team", "headcount",
        "hiring", "candidate", "equity", "option", "options", "stock", "shares",
        "cap", "table", "term", "terms", "sheet", "deck", "slides", "memo",
        "doc", "docs", "document", "documents", "report", "spec", "architecture",
        "database", "repo", "commit", "ticket", "issue", "response", "guarantees", "saas",
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday",
        "january", "february", "march", "april", "may", "june", "july", "august",
        "september", "october", "november", "december",
        "why", "can", "could", "would", "should", "will", "tell", "show", "get",
        "list", "give", "explain", "define", "yes", "no"
    ]

    private struct QueryEntity: Equatable, Sendable {
        let phrase: String
        let allTokens: [String]
        let coreTokens: [String]
    }

    private struct QuerySignature: Sendable {
        let raw: String
        let tokens: Set<String>
        let entities: [QueryEntity]
        let specificTopics: Set<String>
    }

    private var finalizedSegments: [TranscriptSegment] = []
    private var localMicSegmentCount: Int = 0
    private var remoteSystemSegmentCount: Int = 0
    private var droppedSegmentCount: Int = 0
    private var totalSegmentsAppended: Int = 0
    private var lastCoachedSegmentCount: Int = 0
    private var dossier: CallDossier?
    private var findings: [ResearchFinding] = []
    private var droppedFindingCount: Int = 0
    private var dispatchedQueries: [QuerySignature] = []
    private var inFlightQueries: [UUID: String] = [:]
    private var referencedLinks: [CardLink] = []
    private var referencedLinkKeys: Set<String> = []
    private var shownTipKeys: Set<String> = []
    private var shownTipKeyOrder: [String] = []
    private var lastCoachTipAt: Date?
    private var lastSentDossierTimestamp: Date?
    private var lastSentFindingCount: Int = 0
    private var lastSentLinkCount: Int = 0
    private var memoryHotContext: String = ""
    private var memoryEntityBlocks: [(key: String, block: String)] = []
    private var memoryRevision: Int = 0
    private var lastSentMemoryRevision: Int = 0
    private var activeCards: [ActiveCardSummary] = []
    private var nextCardNumber: Int = 1

    public init() {}

    public func reset() {
        finalizedSegments = []
        localMicSegmentCount = 0
        remoteSystemSegmentCount = 0
        droppedSegmentCount = 0
        totalSegmentsAppended = 0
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
        memoryHotContext = ""
        memoryEntityBlocks = []
        memoryRevision = 0
        lastSentMemoryRevision = 0
        activeCards = []
        nextCardNumber = 1
    }

    public func appendFinalSegment(_ segment: TranscriptSegment) {
        finalizedSegments.append(segment)
        totalSegmentsAppended += 1
        switch segment.channel {
        case .localMic:
            localMicSegmentCount += 1
        case .remoteSystem:
            remoteSystemSegmentCount += 1
        }
        if finalizedSegments.count > Self.maxStoredSegments {
            let overflow = finalizedSegments.count - Self.maxStoredSegments
            finalizedSegments.removeFirst(overflow)
            droppedSegmentCount += overflow
            lastCoachedSegmentCount = max(0, lastCoachedSegmentCount - overflow)
        }
    }

    public func removeSegment(id: UUID) {
        if let idx = finalizedSegments.firstIndex(where: { $0.id == id }) {
            let removed = finalizedSegments.remove(at: idx)
            switch removed.channel {
            case .localMic:
                localMicSegmentCount = max(0, localMicSegmentCount - 1)
            case .remoteSystem:
                remoteSystemSegmentCount = max(0, remoteSystemSegmentCount - 1)
            }
            if idx < lastCoachedSegmentCount {
                lastCoachedSegmentCount = max(0, lastCoachedSegmentCount - 1)
            }
        }
    }

    /// Removes any finalized segments timestamped strictly after `cutoff` (used when auto-end
    /// clamps `effectiveEndedAt` so post-hangup audio committed during debounce is never exported
    /// or summarized).
    @discardableResult
    public func pruneSegments(after cutoff: Date) -> Int {
        var kept: [TranscriptSegment] = []
        kept.reserveCapacity(finalizedSegments.count)
        var removedCount = 0
        var removedBeforeCoachCursor = 0

        for (index, segment) in finalizedSegments.enumerated() {
            if segment.timestamp > cutoff {
                removedCount += 1
                if index < lastCoachedSegmentCount {
                    removedBeforeCoachCursor += 1
                }
                switch segment.channel {
                case .localMic:
                    localMicSegmentCount = max(0, localMicSegmentCount - 1)
                case .remoteSystem:
                    remoteSystemSegmentCount = max(0, remoteSystemSegmentCount - 1)
                }
            } else {
                kept.append(segment)
            }
        }

        if removedCount > 0 {
            finalizedSegments = kept
            lastCoachedSegmentCount = max(0, min(finalizedSegments.count, lastCoachedSegmentCount - removedBeforeCoachCursor))
        }
        return removedCount
    }

    public func allSegments() -> [TranscriptSegment] {
        finalizedSegments
    }

    /// Returns the monotonic count of finalized transcript segments appended in this session.
    public func substantiveSegmentCount() -> Int {
        totalSegmentsAppended
    }

    /// Returns `true` when at least `minimumLocalSegments` `.localMic` segments have been recorded
    /// and zero `.remoteSystem` segments exist — indicating an in-person or speakerphone room call
    /// where multiple speakers share the microphone channel.
    public func isSingleChannelMicOnly(minimumLocalSegments: Int = 6) -> Bool {
        let threshold = max(1, minimumLocalSegments)
        return localMicSegmentCount >= threshold && remoteSystemSegmentCount == 0
    }

    public func setDossier(_ dossier: CallDossier) {
        self.dossier = dossier
    }

    public func currentDossier() -> CallDossier? {
        dossier
    }

    // MARK: - Cross-Call Memory Hydration

    /// Hydrates cross-call hot memory and initial matched entity blocks into this call session.
    /// Deduplicates entity blocks by normalized key, caps at `maxMemoryEntityBlocks`, and increments
    /// `memoryRevision` only when the stored memory content actually changes.
    public func setMemoryContext(
        hotMemory: String,
        matchedEntities: [(key: String, block: String)] = []
    ) {
        let trimmedHot = hotMemory.trimmingCharacters(in: .whitespacesAndNewlines)
        var dedupedEntities: [(key: String, block: String)] = []
        var seenKeys: Set<String> = []
        dedupedEntities.reserveCapacity(min(matchedEntities.count, Self.maxMemoryEntityBlocks))

        for entry in matchedEntities {
            let normalizedKey = Self.normalizeMemoryEntityKey(entry.key)
            let trimmedBlock = entry.block.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !normalizedKey.isEmpty, !trimmedBlock.isEmpty else { continue }
            guard seenKeys.insert(normalizedKey).inserted else { continue }
            dedupedEntities.append((key: normalizedKey, block: trimmedBlock))
            if dedupedEntities.count >= Self.maxMemoryEntityBlocks {
                break
            }
        }

        let hotChanged = trimmedHot != memoryHotContext
        let entitiesChanged = dedupedEntities.count != memoryEntityBlocks.count ||
            zip(dedupedEntities, memoryEntityBlocks).contains { lhs, rhs in
                lhs.key != rhs.key || lhs.block != rhs.block
            }

        guard hotChanged || entitiesChanged else { return }
        memoryHotContext = trimmedHot
        memoryEntityBlocks = dedupedEntities
        memoryRevision += 1
    }

    /// Lazily appends a mid-call matched entity block if `key` is not already loaded and under `maxMemoryEntityBlocks`.
    /// Increments `memoryRevision` and returns `true` when added.
    @discardableResult
    public func appendMemoryEntityIfNew(key: String, block: String) -> Bool {
        let normalizedKey = Self.normalizeMemoryEntityKey(key)
        let trimmedBlock = block.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !normalizedKey.isEmpty, !trimmedBlock.isEmpty else { return false }
        guard memoryEntityBlocks.count < Self.maxMemoryEntityBlocks else { return false }
        guard !memoryEntityBlocks.contains(where: { $0.key == normalizedKey }) else { return false }

        memoryEntityBlocks.append((key: normalizedKey, block: trimmedBlock))
        memoryRevision += 1
        return true
    }

    /// Returns the set of normalized memory entity keys currently hydrated in this call session.
    public func loadedMemoryEntityKeys() -> Set<String> {
        Set(memoryEntityBlocks.map(\.key))
    }

    /// Renders hot memory plus hydrated entity blocks bounded cleanly to `maxChars` (preserving newlines).
    public func renderedMemoryContext(maxChars: Int = 3_600) -> String {
        guard maxChars > 0 else { return "" }
        guard !memoryHotContext.isEmpty || !memoryEntityBlocks.isEmpty else { return "" }

        var fullParts: [String] = []
        if !memoryHotContext.isEmpty {
            fullParts.append(memoryHotContext)
        }
        fullParts.append(contentsOf: memoryEntityBlocks.map(\.block))
        let combined = fullParts.joined(separator: "\n\n")
        if combined.count <= maxChars {
            return combined
        }

        if memoryHotContext.isEmpty || memoryEntityBlocks.isEmpty {
            return Self.truncatePreservingNewlines(combined, maxChars: maxChars)
        }

        // Balance budget between hot memory and entity blocks so an oversized hot summary never crowds out matched entities.
        let entityBlocksText = memoryEntityBlocks.map(\.block).joined(separator: "\n\n")
        let separatorCost = 2
        let minEntityBudget = min(entityBlocksText.count, max(0, (maxChars * 2) / 5))
        let hotBudget = max(0, min(memoryHotContext.count, maxChars - separatorCost - minEntityBudget))
        let boundedHot = Self.truncatePreservingNewlines(memoryHotContext, maxChars: hotBudget)
        let remainingForEntities = max(0, maxChars - boundedHot.count - separatorCost)

        guard remainingForEntities > 0 else {
            return Self.truncatePreservingNewlines(boundedHot, maxChars: maxChars)
        }

        var selectedEntities: [String] = []
        var usedEntityChars = 0
        for entry in memoryEntityBlocks {
            let prefixCost = selectedEntities.isEmpty ? 0 : separatorCost
            let available = remainingForEntities - usedEntityChars - prefixCost
            guard available > 16 else { break }
            let boundedBlock = Self.truncatePreservingNewlines(entry.block, maxChars: available)
            selectedEntities.append(boundedBlock)
            usedEntityChars += prefixCost + boundedBlock.count
        }

        var parts = [boundedHot]
        parts.append(contentsOf: selectedEntities)
        return Self.truncatePreservingNewlines(parts.joined(separator: "\n\n"), maxChars: maxChars)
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

    /// Returns the worker ID of any currently in-flight research query overlapping `query`,
    /// so callers can wait for the in-flight worker to settle before deciding whether to dedupe
    /// (preventing a failing `found: false` worker from killing a better follow-up query).
    public func overlappingInFlightQueryID(for query: String) -> UUID? {
        let candidate = Self.querySignature(for: query)
        guard !candidate.tokens.isEmpty else { return nil }
        for (id, activeRaw) in inFlightQueries {
            let activeSig = Self.querySignature(for: activeRaw)
            if !activeSig.tokens.isEmpty, Self.areSignaturesOverlapping(candidate, activeSig) {
                return id
            }
        }
        return nil
    }

    /// Returns `true` when `query` semantically or entity-wise overlaps any already-dispatched
    /// or currently in-flight research query in this call.
    public func hasOverlappingResearchQuery(_ query: String) -> Bool {
        let candidate = Self.querySignature(for: query)
        guard !candidate.tokens.isEmpty else { return false }
        return hasOverlappingSignature(candidate)
    }

    /// Prevents spawning duplicate or semantically/entity-overlapping research workers for the same topic.
    public func registerResearchQueryIfNew(_ query: String) -> Bool {
        let candidate = Self.querySignature(for: query)
        guard !candidate.tokens.isEmpty else { return false }

        if hasOverlappingSignature(candidate) {
            return false
        }
        dispatchedQueries.append(candidate)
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

    private func hasOverlappingSignature(_ candidate: QuerySignature) -> Bool {
        for existing in dispatchedQueries {
            if Self.areSignaturesOverlapping(candidate, existing) {
                return true
            }
        }
        for activeRaw in inFlightQueries.values {
            let activeSig = Self.querySignature(for: activeRaw)
            if !activeSig.tokens.isEmpty, Self.areSignaturesOverlapping(candidate, activeSig) {
                return true
            }
        }
        return false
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

    // MARK: - Living Topic Card Registry

    /// Normalizes a topic label into a clean kebab-case slug (lowercase, hyphen-separated alphanumerics,
    /// leading generic stop prefixes stripped, capped at 48 chars).
    public static func normalizeTopicKey(_ raw: String) -> String {
        let lowered = raw.lowercased()
        var slug = ""
        slug.reserveCapacity(min(lowered.count, 64))
        var lastWasDash = true

        for scalar in lowered.unicodeScalars {
            if CharacterSet.alphanumerics.contains(scalar) {
                slug.unicodeScalars.append(scalar)
                lastWasDash = false
            } else if !lastWasDash {
                slug.append("-")
                lastWasDash = true
            }
        }

        while slug.hasSuffix("-") {
            slug.removeLast()
        }

        var stripped = true
        while stripped {
            stripped = false
            for prefix in leadingTopicStopPrefixes where slug.hasPrefix(prefix) {
                slug.removeFirst(prefix.count)
                stripped = true
                break
            }
        }

        if slug.count > 48 {
            slug = String(slug.prefix(48))
            while slug.hasSuffix("-") {
                slug.removeLast()
            }
        }

        return slug
    }

    /// Registers a new living topic card or updates an existing entry in place (matching by `card.id` first,
    /// then by normalized `card.topicKey` when non-empty). Assigns sequential short IDs (`"C1"`, `"C2"`, ...),
    /// caps the registry at `maxActiveCards`, and returns the card's stable `shortID`.
    @discardableResult
    public func registerOrUpdateActiveCard(_ card: TipCard) -> String {
        let normalizedExplicitKey = card.topicKey.map(Self.normalizeTopicKey) ?? ""

        let existingIndex: Int?
        if let idIdx = activeCards.firstIndex(where: { $0.cardID == card.id }) {
            existingIndex = idIdx
        } else if !normalizedExplicitKey.isEmpty,
                  let topicIdx = activeCards.firstIndex(where: { !$0.topicKey.isEmpty && $0.topicKey == normalizedExplicitKey }) {
            existingIndex = topicIdx
        } else {
            existingIndex = nil
        }

        if let idx = existingIndex {
            let existing = activeCards.remove(at: idx)
            let resolvedTopicKey: String
            if !normalizedExplicitKey.isEmpty {
                resolvedTopicKey = normalizedExplicitKey
            } else if !existing.topicKey.isEmpty {
                resolvedTopicKey = existing.topicKey
            } else {
                resolvedTopicKey = Self.normalizeTopicKey(card.title)
            }
            let updated = ActiveCardSummary(
                shortID: existing.shortID,
                cardID: card.id,
                topicKey: resolvedTopicKey,
                title: card.title,
                bullets: card.bullets,
                detail: card.detail,
                sources: card.sources,
                links: card.links,
                visual: card.visual,
                revision: card.revision
            )
            activeCards.append(updated)
            return updated.shortID
        }

        let shortID = "C\(nextCardNumber)"
        nextCardNumber += 1
        let resolvedTopicKey = normalizedExplicitKey.isEmpty
            ? Self.normalizeTopicKey(card.title)
            : normalizedExplicitKey
        let entry = ActiveCardSummary(
            shortID: shortID,
            cardID: card.id,
            topicKey: resolvedTopicKey,
            title: card.title,
            bullets: card.bullets,
            detail: card.detail,
            sources: card.sources,
            links: card.links,
            visual: card.visual,
            revision: card.revision
        )
        activeCards.append(entry)

        if activeCards.count > Self.maxActiveCards {
            activeCards.removeFirst(activeCards.count - Self.maxActiveCards)
        }
        return shortID
    }

    /// Removes a dismissed or retired card from the living topic registry.
    public func removeActiveCard(id: UUID) {
        activeCards.removeAll { $0.cardID == id }
    }

    /// Resolves an existing active card using strictly deterministic exact matching (never fuzzy
    /// bag-of-words overlap, so Swift never overrides the LLM's explicit `"target_card_id": null`
    /// decision by colliding distinct entities sharing generic words):
    /// 1. Exact `shortID` match (case-insensitive, e.g. `"C2"` or `"c2"`).
    /// 2. Exact normalized `topicKey` match (when non-empty).
    /// 3. Exact normalized `title` match (when `query` normalized via `normalizeTopicKey` equals
    ///    `normalizeTopicKey(card.title)`).
    public func activeCard(matchingShortID shortID: String?, topicKey: String?, query: String?) -> ActiveCardSummary? {
        guard !activeCards.isEmpty else { return nil }

        // 1. Exact shortID match (case-insensitive)
        if let rawShortID = shortID {
            let cleaned = rawShortID
                .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: "[]")))
            if !cleaned.isEmpty,
               cleaned.lowercased() != "null",
               cleaned.lowercased() != "none",
               let match = activeCards.last(where: { $0.shortID.caseInsensitiveCompare(cleaned) == .orderedSame }) {
                return match
            }
        }

        // 2. Exact normalized topicKey match
        let normalizedTopic = topicKey.map(Self.normalizeTopicKey) ?? ""
        if !normalizedTopic.isEmpty,
           let match = activeCards.last(where: { !$0.topicKey.isEmpty && $0.topicKey == normalizedTopic }) {
            return match
        }

        // 3. Exact normalized title match (catches literal title duplicates without entity collisions)
        let normalizedQuery = query.map(Self.normalizeTopicKey) ?? ""
        if !normalizedQuery.isEmpty,
           let match = activeCards.last(where: {
               let normalizedTitle = Self.normalizeTopicKey($0.title)
               return !normalizedTitle.isEmpty && normalizedTitle == normalizedQuery
           }) {
            return match
        }

        return nil
    }

    /// Renders a compact, token-efficient index of active topic cards for the warm fast router and preemptor.
    /// Includes card revision (`vN`) and up to 3 bullets (95 chars each) so callers see key facts already
    /// surfaced on each card. Returns an empty string when no active cards exist.
    public func renderActiveCardsIndex(maxCards: Int = 18) -> String {
        guard !activeCards.isEmpty, maxCards > 0 else { return "" }

        var lines: [String] = [
            "ACTIVE_CARDS (pass target_card_id to expand an existing card instead of creating a duplicate):"
        ]
        for card in activeCards.suffix(maxCards) {
            let topic = card.topicKey.isEmpty ? Self.normalizeTopicKey(card.title) : card.topicKey
            let title = Self.compactLine(card.title, maxChars: 60)
            let bulletPreview = card.bullets
                .prefix(3)
                .map { Self.compactLine($0, maxChars: 95) }
                .filter { !$0.isEmpty }
                .joined(separator: "; ")
            if bulletPreview.isEmpty {
                lines.append("[\(card.shortID) v\(card.revision)] topic=\"\(topic)\" | \"\(title)\"")
            } else {
                lines.append("[\(card.shortID) v\(card.revision)] topic=\"\(topic)\" | \"\(title)\" | \(bulletPreview)")
            }
        }
        return lines.joined(separator: "\n")
    }

    /// Renders a compact (~50-token) card directory for research workers when `existingCard == nil`,
    /// enabling the worker to opt into updating an existing card via `"update_card_id"` only when
    /// its findings belong to that exact entity/topic. Returns an empty string when no active cards exist.
    public func renderCompactCardDirectory(maxCards: Int = 12) -> String {
        guard !activeCards.isEmpty, maxCards > 0 else { return "" }

        var lines: [String] = [
            "EXISTING_CARDS (set \"update_card_id\" ONLY if your findings are about the exact same entity/topic as one of these cards; distinct companies or topics MUST leave \"update_card_id\": null):"
        ]
        for card in activeCards.suffix(maxCards) {
            let topic = card.topicKey.isEmpty ? Self.normalizeTopicKey(card.title) : card.topicKey
            let title = Self.compactLine(card.title, maxChars: 60)
            lines.append("[\(card.shortID)] \"\(title)\" (topic=\"\(topic)\")")
        }
        return lines.joined(separator: "\n")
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

    /// Renders a crisp 1–2 line header (`Meeting: ...` + `Attendees: ...`, capped ~220 chars) for Tier-0 extraction.
    /// Returns an empty string when no dossier is loaded.
    public func renderCompactCallHeader() -> String {
        guard let dossier else { return "" }

        var lines: [String] = []
        let title = Self.compactLine(dossier.meetingTitle, maxChars: 90)
        if !title.isEmpty {
            lines.append("Meeting: \(title)")
        }
        let attendees = dossier.attendees
            .map { Self.compactLine($0, maxChars: 45) }
            .filter { !$0.isEmpty }
        if !attendees.isEmpty {
            lines.append("Attendees: \(attendees.prefix(5).joined(separator: ", "))")
        }

        let header = lines.joined(separator: "\n")
        return Self.truncatePreservingNewlines(header, maxChars: 220)
    }

    /// Renders a compact, query-scoped context digest (~1.5–2.5 KB) for deep research workers:
    /// 3-line Call Header (`Meeting`, `Attendees`, 1-line `Summary`), up to `maxFindings` findings
    /// prioritized by token/entity overlap with `query` then recency (each <= 180 chars),
    /// and the last `maxRecentLines` transcript lines.
    public func renderWorkerContextDigest(
        forQuery query: String,
        maxRecentLines: Int = 8,
        maxFindings: Int = 4
    ) -> String {
        var sections: [String] = []

        if let dossier {
            var headerLines: [String] = []
            let title = Self.compactLine(dossier.meetingTitle, maxChars: 100)
            if !title.isEmpty {
                headerLines.append("Meeting: \(title)")
            }
            let attendees = dossier.attendees
                .map { Self.compactLine($0, maxChars: 45) }
                .filter { !$0.isEmpty }
            if !attendees.isEmpty {
                headerLines.append("Attendees: \(Self.compactLine(attendees.prefix(6).joined(separator: ", "), maxChars: 160))")
            }
            let summary = Self.compactLine(dossier.summary, maxChars: 180)
            if !summary.isEmpty {
                headerLines.append("Summary: \(summary)")
            }
            if !headerLines.isEmpty {
                sections.append("## Call Header\n" + headerLines.joined(separator: "\n"))
            }
        }

        if !findings.isEmpty && maxFindings > 0 {
            let querySig = Self.querySignature(for: query)
            let ranked = findings.enumerated().sorted { lhs, rhs in
                let lhsScore = Self.findingRelevanceScore(lhs.element, against: querySig)
                let rhsScore = Self.findingRelevanceScore(rhs.element, against: querySig)
                if lhsScore != rhsScore {
                    return lhsScore > rhsScore
                }
                return lhs.offset > rhs.offset
            }
            let selected = ranked.prefix(maxFindings).map { _, finding -> String in
                "- " + Self.compactLine("\(finding.query): \(finding.factSummary)", maxChars: 178)
            }
            if !selected.isEmpty {
                sections.append("## Relevant Prior Findings\n" + selected.joined(separator: "\n"))
            }
        }

        let workerMemory = renderWorkerMemoryContext(forQuery: query, maxChars: 1_150)
        if !workerMemory.isEmpty,
           let wrappedMemory = PromptTemplates.cueMemoryBlock(from: workerMemory, maxChars: 1_400) {
            sections.append("## Cross-Call Memory\n" + wrappedMemory)
        }

        if !finalizedSegments.isEmpty && maxRecentLines > 0 {
            let recent = finalizedSegments
                .suffix(maxRecentLines)
                .map { Self.compactLine($0.formattedLine, maxChars: 220) }
            sections.append("## Recent Transcript\n" + recent.joined(separator: "\n"))
        }

        return sections.joined(separator: "\n\n")
    }

    /// Renders a strictly bounded context digest (~4.2 KB default) for the Preemptor:
    /// compact Call Header + top 3 dossier key facts + bounded cross-call memory (when present)
    /// + up to `maxFindings` most recent 1-line findings + last `maxRecentLines` transcript lines,
    /// strictly bounded to `maxTotalChars`.
    public func renderPreemptorContextDigest(
        maxRecentLines: Int = 18,
        maxFindings: Int = 8,
        maxTotalChars: Int = 4_200
    ) -> String {
        guard maxTotalChars > 0 else { return "" }

        var headerSection = ""
        if let dossier {
            var headerLines: [String] = []
            let title = Self.compactLine(dossier.meetingTitle, maxChars: 100)
            if !title.isEmpty {
                headerLines.append("Meeting: \(title)")
            }
            let attendees = dossier.attendees
                .map { Self.compactLine($0, maxChars: 45) }
                .filter { !$0.isEmpty }
            if !attendees.isEmpty {
                headerLines.append("Attendees: \(Self.compactLine(attendees.prefix(6).joined(separator: ", "), maxChars: 160))")
            }
            let summary = Self.compactLine(dossier.summary, maxChars: 160)
            if !summary.isEmpty {
                headerLines.append("Summary: \(summary)")
            }
            let topFacts = dossier.keyFacts
                .map { Self.compactLine($0, maxChars: 130) }
                .filter { !$0.isEmpty }
                .prefix(3)
            if !topFacts.isEmpty {
                headerLines.append("Key facts: " + topFacts.joined(separator: " | "))
            }
            if !headerLines.isEmpty {
                headerSection = "## Call Header\n" + headerLines.joined(separator: "\n")
            }
        }

        let memoryRaw = renderedMemoryContext(maxChars: 950)
        var activeMemory = ""
        if !memoryRaw.isEmpty,
           let wrappedMemory = PromptTemplates.cueMemoryBlock(from: memoryRaw, maxChars: 1_200) {
            activeMemory = "## Cross-Call Memory\n" + wrappedMemory
        }

        let findingLines: [String] = maxFindings > 0
            ? findings.suffix(maxFindings).map { finding in
                "- " + Self.compactLine("\(finding.query): \(finding.factSummary)", maxChars: 158)
            }
            : []

        let transcriptLines: [String] = maxRecentLines > 0
            ? finalizedSegments.suffix(maxRecentLines).map {
                Self.compactLine($0.formattedLine, maxChars: 200)
            }
            : []

        func assemble(header: String, memory: String, findings: [String], transcript: [String]) -> String {
            var parts: [String] = []
            if !header.isEmpty {
                parts.append(header)
            }
            if !memory.isEmpty {
                parts.append(memory)
            }
            if !findings.isEmpty {
                parts.append("## Recent Findings\n" + findings.joined(separator: "\n"))
            }
            if !transcript.isEmpty {
                parts.append("## Recent Transcript\n" + transcript.joined(separator: "\n"))
            }
            return parts.joined(separator: "\n\n")
        }

        var activeHeader = headerSection
        var activeFindings = findingLines
        var activeTranscript = transcriptLines

        var result = assemble(header: activeHeader, memory: activeMemory, findings: activeFindings, transcript: activeTranscript)
        if result.count <= maxTotalChars {
            return result
        }

        // First shed oldest findings while keeping memory & recent transcript lines intact
        while result.count > maxTotalChars && !activeFindings.isEmpty {
            activeFindings.removeFirst()
            result = assemble(header: activeHeader, memory: activeMemory, findings: activeFindings, transcript: activeTranscript)
        }

        // Next compact or shed cross-call memory BEFORE shedding recent transcript lines
        if result.count > maxTotalChars && !activeMemory.isEmpty {
            let compactMem = renderedMemoryContext(maxChars: 350)
            if !compactMem.isEmpty,
               let wrappedCompact = PromptTemplates.cueMemoryBlock(from: compactMem, maxChars: 600) {
                activeMemory = "## Cross-Call Memory\n" + wrappedCompact
                result = assemble(header: activeHeader, memory: activeMemory, findings: activeFindings, transcript: activeTranscript)
            }
            if result.count > maxTotalChars {
                activeMemory = ""
                result = assemble(header: activeHeader, memory: activeMemory, findings: activeFindings, transcript: activeTranscript)
            }
        }

        // Next shed oldest transcript lines so the newest conversation window stays intact
        while result.count > maxTotalChars && activeTranscript.count > 1 {
            activeTranscript.removeFirst()
            result = assemble(header: activeHeader, memory: activeMemory, findings: activeFindings, transcript: activeTranscript)
        }

        // Finally, if still over a tight budget, compact the header and hard-truncate
        if result.count > maxTotalChars {
            activeHeader = Self.truncatePreservingNewlines(activeHeader, maxChars: max(0, maxTotalChars / 3))
            result = assemble(header: activeHeader, memory: activeMemory, findings: activeFindings, transcript: activeTranscript)
        }

        return Self.truncatePreservingNewlines(result, maxChars: maxTotalChars)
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
        public let memoryRevision: Int

        public init(
            dossierTimestamp: Date?,
            findingCount: Int,
            linkCount: Int,
            memoryRevision: Int = 0
        ) {
            self.dossierTimestamp = dossierTimestamp
            self.findingCount = findingCount
            self.linkCount = linkCount
            self.memoryRevision = memoryRevision
        }
    }

    /// Peeks at newly added memory, dossier, findings, and links WITHOUT advancing cursors until commit,
    /// so failed turns or restarted subprocesses never permanently drop context.
    public func peekDeltaContextForPersistentCoach() -> (text: String, snapshot: PersistentCoachCursorSnapshot) {
        var sections: [String] = []
        var nextDossierTs = lastSentDossierTimestamp

        if memoryRevision != lastSentMemoryRevision {
            let renderedMemory = renderedMemoryContext()
            if !renderedMemory.isEmpty,
               let wrappedMemory = PromptTemplates.cueMemoryBlock(from: renderedMemory) {
                sections.append("## Prior Memory Context\n" + wrappedMemory)
            }
        }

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
            linkCount: referencedLinks.count,
            memoryRevision: memoryRevision
        )
        return (sections.joined(separator: "\n\n"), snapshot)
    }

    public func commitPersistentCoachCursor(_ snapshot: PersistentCoachCursorSnapshot) {
        lastSentDossierTimestamp = snapshot.dossierTimestamp
        let relativeFindingCount = max(0, min(snapshot.findingCount - droppedFindingCount, findings.count))
        lastSentFindingCount = max(lastSentFindingCount, relativeFindingCount)
        lastSentLinkCount = max(lastSentLinkCount, min(snapshot.linkCount, referencedLinks.count))
        lastSentMemoryRevision = max(lastSentMemoryRevision, min(snapshot.memoryRevision, memoryRevision))
    }

    public func resetPersistentCoachCursors() {
        lastSentDossierTimestamp = nil
        lastSentFindingCount = 0
        lastSentLinkCount = 0
        lastSentMemoryRevision = 0
    }

    /// Returns ONLY newly added memory, dossier, newly completed research findings, and newly discovered links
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

        let memoryRaw = renderedMemoryContext(maxChars: 1_550)
        if !memoryRaw.isEmpty,
           let wrappedMemory = PromptTemplates.cueMemoryBlock(from: memoryRaw, maxChars: 1_800) {
            sections.append("## Cross-Call Memory\n" + wrappedMemory)
        }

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

    /// Full query-level overlap check combining semantic token Jaccard/containment with
    /// normalized entity extraction and fuzzy/phonetic matching for ASR proper-noun variants.
    public static func areQueriesOverlapping(_ queryA: String, _ queryB: String) -> Bool {
        let sigA = querySignature(for: queryA)
        let sigB = querySignature(for: queryB)
        guard !sigA.tokens.isEmpty, !sigB.tokens.isEmpty else { return false }
        return areSignaturesOverlapping(sigA, sigB)
    }

    /// Extracts normalized proper-noun entity phrases from a research query (e.g. `"jordan miller"`, `"vance capital"`).
    public static func extractEntityKeys(_ text: String) -> [String] {
        extractEntities(from: text).map(\.phrase)
    }

    /// Computes Levenshtein edit distance between two strings (over Unicode scalars).
    public static func levenshteinDistance(_ a: String, _ b: String) -> Int {
        if a == b { return 0 }
        let aChars = Array(a.unicodeScalars)
        let bChars = Array(b.unicodeScalars)
        if aChars.isEmpty { return bChars.count }
        if bChars.isEmpty { return aChars.count }

        var previous = Array(0...bChars.count)
        var current = Array(repeating: 0, count: bChars.count + 1)

        for i in 1...aChars.count {
            current[0] = i
            let aScalar = aChars[i - 1]
            for j in 1...bChars.count {
                let cost = aScalar == bChars[j - 1] ? 0 : 1
                current[j] = min(
                    previous[j] + 1,
                    current[j - 1] + 1,
                    previous[j - 1] + cost
                )
            }
            swap(&previous, &current)
        }

        return previous[bChars.count]
    }

    /// Returns `true` when two normalized proper-noun tokens represent the same entity,
    /// allowing Levenshtein edit-distance <= 1 (and phonetic ASR spelling variants)
    /// for purely alphabetic tokens of length >= 5.
    public static func areEntityTokensMatching(_ a: String, _ b: String) -> Bool {
        if a == b { return true }
        guard a.count >= 5, b.count >= 5 else { return false }
        guard abs(a.count - b.count) <= 2 else { return false }
        guard isASCIIAlpha(a), isASCIIAlpha(b) else { return false }

        if levenshteinDistance(a, b) <= 1 {
            return true
        }

        let normA = phoneticEntityKey(a)
        let normB = phoneticEntityKey(b)
        guard normA.count >= 4, normB.count >= 4, normA.first == normB.first else {
            return false
        }
        return levenshteinDistance(normA, normB) <= 1
    }

    public static func normalizeKey(_ text: String) -> String {
        text.lowercased()
            .components(separatedBy: CharacterSet.alphanumerics.inverted)
            .filter { !$0.isEmpty }
            .prefix(8)
            .joined(separator: " ")
    }

    // MARK: - Entity-Level Deduplication Helpers

    private static func querySignature(for query: String) -> QuerySignature {
        let tokens = semanticTokens(query)
        let entities = extractEntities(from: query)
        var entityTokenSet: Set<String> = []
        for entity in entities {
            for token in entity.allTokens {
                entityTokenSet.insert(token)
            }
        }
        let specificTopics = tokens.filter { token in
            !entityTokenSet.contains(token) && !genericEntityLookupTokens.contains(token)
        }
        return QuerySignature(
            raw: query,
            tokens: tokens,
            entities: entities,
            specificTopics: specificTopics
        )
    }

    private static func areSignaturesOverlapping(_ a: QuerySignature, _ b: QuerySignature) -> Bool {
        // When both queries contain proper-noun entities and one introduces a brand-new unmatched
        // entity (e.g. "Northwind founder Jordan Smith" vs "Jordan Smith background"), treat it as
        // disambiguating new context rather than a duplicate — even if generic tokens overlap.
        if !a.entities.isEmpty && !b.entities.isEmpty {
            let matchedCount = countMatchedEntities(a.entities, b.entities)
            let maxEntityCount = max(a.entities.count, b.entities.count)
            if matchedCount < maxEntityCount && matchedCount < 2 {
                return false
            }
        }

        if areQueriesOverlapping(a.tokens, b.tokens) {
            return true
        }

        // Case 1: Both queries have extracted proper-noun entities
        if !a.entities.isEmpty && !b.entities.isEmpty {
            let matchedCount = countMatchedEntities(a.entities, b.entities)
            guard matchedCount > 0 else { return false }

            // 2+ matching entities target the same pair/group -> always collapse
            if matchedCount >= 2 {
                return true
            }

            // 1 primary entity matches: collapse unless there is a distinct specific metric/subtopic
            if a.specificTopics.isEmpty && b.specificTopics.isEmpty {
                return true
            }
            if !a.specificTopics.isEmpty && !b.specificTopics.isEmpty {
                return !a.specificTopics.isDisjoint(with: b.specificTopics)
            }
            return false
        }

        // Case 2: Mixed capitalization — one query has capitalized entities, the other is all-lowercase
        if !a.entities.isEmpty && b.entities.isEmpty {
            return matchesEntitiesAgainstLowercase(entities: a.entities, entityTopics: a.specificTopics, lowercaseTokens: b.tokens)
        }
        if a.entities.isEmpty && !b.entities.isEmpty {
            return matchesEntitiesAgainstLowercase(entities: b.entities, entityTopics: b.specificTopics, lowercaseTokens: a.tokens)
        }

        return false
    }

    private static func matchesEntitiesAgainstLowercase(
        entities: [QueryEntity],
        entityTopics: Set<String>,
        lowercaseTokens: Set<String>
    ) -> Bool {
        var matchedEntities = 0
        var consumedLowercaseTokens: Set<String> = []

        for entity in entities {
            var matchedCore = 0
            var entityConsumed: Set<String> = []
            for core in entity.coreTokens {
                if let match = lowercaseTokens.first(where: { !genericEntityLookupTokens.contains($0) && areEntityTokensMatching(core, $0) }) {
                    matchedCore += 1
                    entityConsumed.insert(match)
                }
            }
            let isFullMatch = matchedCore == entity.coreTokens.count && matchedCore > 0
            let isUnambiguousPartialMatch: Bool = {
                guard matchedCore >= 1, entity.coreTokens.count >= 2 else { return false }
                let otherNonGeneric = lowercaseTokens.filter { token in
                    !entityConsumed.contains(token) &&
                    !genericEntityLookupTokens.contains(token) &&
                    !genericOrgSuffixes.contains(token)
                }
                return otherNonGeneric.isEmpty
            }()
            if isFullMatch || isUnambiguousPartialMatch {
                matchedEntities += 1
                consumedLowercaseTokens.formUnion(entityConsumed)
                for tok in entity.allTokens where lowercaseTokens.contains(tok) {
                    consumedLowercaseTokens.insert(tok)
                }
            }
        }

        guard matchedEntities > 0 else { return false }
        if matchedEntities >= 2 {
            return true
        }

        let remainingLowercaseTopics = lowercaseTokens.filter { token in
            !consumedLowercaseTokens.contains(token) &&
            !genericEntityLookupTokens.contains(token) &&
            !genericOrgSuffixes.contains(token)
        }

        if entityTopics.isEmpty && remainingLowercaseTopics.isEmpty {
            return true
        }
        if !entityTopics.isEmpty && !remainingLowercaseTopics.isEmpty {
            return !entityTopics.isDisjoint(with: remainingLowercaseTopics)
        }
        return false
    }

    private static func countMatchedEntities(_ listA: [QueryEntity], _ listB: [QueryEntity]) -> Int {
        // Standard 1-to-1 entity matching
        var usedB: Set<Int> = []
        var matched = 0

        for entityA in listA {
            for (idxB, entityB) in listB.enumerated() where !usedB.contains(idxB) {
                if entitiesMatch(entityA, entityB) {
                    usedB.insert(idxB)
                    matched += 1
                    break
                }
            }
        }

        // If one query separated two entities (e.g. "Acme and Northwind") while the other wrote them
        // adjacently ("Acme Northwind"), count distinct matched core tokens across the separated list.
        if matched == 1 && max(listA.count, listB.count) >= 2 {
            let separated = listA.count >= listB.count ? listA : listB
            let combinedCoreTokens = (listA.count >= listB.count ? listB : listA).flatMap(\.coreTokens)
            var usedCoreIndices: Set<Int> = []
            var separatedMatched = 0
            for entity in separated {
                var matchedAll = !entity.coreTokens.isEmpty
                var candidateIndices: [Int] = []
                for core in entity.coreTokens {
                    if let idx = combinedCoreTokens.indices.first(where: { !usedCoreIndices.contains($0) && areEntityTokensMatching(core, combinedCoreTokens[$0]) }) {
                        candidateIndices.append(idx)
                    } else {
                        matchedAll = false
                        break
                    }
                }
                if matchedAll {
                    for idx in candidateIndices { usedCoreIndices.insert(idx) }
                    separatedMatched += 1
                }
            }
            matched = max(matched, separatedMatched)
        }

        return matched
    }

    private static func entitiesMatch(_ e1: QueryEntity, _ e2: QueryEntity) -> Bool {
        if e1.phrase == e2.phrase { return true }
        guard !e1.coreTokens.isEmpty, !e2.coreTokens.isEmpty else { return false }

        let shorter = e1.coreTokens.count <= e2.coreTokens.count ? e1.coreTokens : e2.coreTokens
        let longer = e1.coreTokens.count <= e2.coreTokens.count ? e2.coreTokens : e1.coreTokens

        // Every core token in the shorter entity must match a distinct core token in the longer entity.
        // This lets "Miller" or "Millar" match "Jordan Miller" while keeping "Sam Chen" distinct from "Sam Rivera".
        var usedLongerIndices: Set<Int> = []
        for sToken in shorter {
            guard let matchIdx = longer.indices.first(where: {
                !usedLongerIndices.contains($0) && areEntityTokensMatching(sToken, longer[$0])
            }) else {
                return false
            }
            usedLongerIndices.insert(matchIdx)
        }
        return true
    }

    private static func extractEntities(from text: String) -> [QueryEntity] {
        // Split on whitespace and slashes so "Acme/Northwind" yields two separate words.
        let rawWords = text
            .replacingOccurrences(of: "/", with: " / ")
            .split(whereSeparator: \.isWhitespace)
            .map(String.init)

        var entities: [QueryEntity] = []
        var seenPhrases: Set<String> = []
        var currentTokens: [String] = []

        func flushPhrase() {
            guard !currentTokens.isEmpty else { return }
            let phrase = currentTokens.joined(separator: " ")
            let distinctive = currentTokens.filter { !genericOrgSuffixes.contains($0) }
            let coreTokens = distinctive.isEmpty ? currentTokens : distinctive
            if !distinctive.isEmpty && seenPhrases.insert(phrase).inserted {
                entities.append(QueryEntity(phrase: phrase, allTokens: currentTokens, coreTokens: coreTokens))
            }
            currentTokens = []
        }

        for rawWord in rawWords {
            if rawWord == "/" {
                flushPhrase()
                continue
            }

            let endsClause = rawWord.last.map { ",.;:!?)]".contains($0) } ?? false
            var trimmed = rawWord.trimmingCharacters(in: CharacterSet.punctuationCharacters)
            if trimmed.hasSuffix("'s") || trimmed.hasSuffix("\u{2019}s") {
                trimmed = String(trimmed.dropLast(2))
            } else if trimmed.hasSuffix("'") || trimmed.hasSuffix("\u{2019}") {
                trimmed = String(trimmed.dropLast())
            }

            guard trimmed.count >= 2 else {
                flushPhrase()
                continue
            }

            let isCapitalized = isProperNounCased(trimmed)
            guard isCapitalized else {
                flushPhrase()
                continue
            }

            let subTokens = trimmed.lowercased()
                .components(separatedBy: CharacterSet.alphanumerics.inverted)
                .filter { $0.count >= 2 }

            guard !subTokens.isEmpty else {
                flushPhrase()
                continue
            }

            if subTokens.count == 1, let single = subTokens.first {
                if genericAcronyms.contains(single) || stopwords.contains(single) || commonNonEntityWords.contains(single) {
                    flushPhrase()
                    continue
                }
                if genericOrgSuffixes.contains(single) {
                    if !currentTokens.isEmpty {
                        currentTokens.append(single)
                        if endsClause { flushPhrase() }
                    }
                    continue
                }
                if genericEntityLookupTokens.contains(single) {
                    flushPhrase()
                    continue
                }
                currentTokens.append(single)
            } else {
                // Hyphenated proper noun (e.g. "Bright-Star")
                currentTokens.append(contentsOf: subTokens)
            }

            if endsClause {
                flushPhrase()
            }
        }

        flushPhrase()
        return entities
    }

    private static func isProperNounCased(_ word: String) -> Bool {
        guard let first = word.first else { return false }
        if first.isUppercase {
            return true
        }
        // Catch camelCase product/brand names like "iPhone" or "macOS"
        return word.dropFirst().contains(where: \.isUppercase)
    }

    private static func isASCIIAlpha(_ text: String) -> Bool {
        !text.isEmpty && text.unicodeScalars.allSatisfy { scalar in
            (scalar.value >= 97 && scalar.value <= 122) || (scalar.value >= 65 && scalar.value <= 90)
        }
    }

    /// Lightweight English ASR phonetic normalizer so homophone proper-noun misspellings
    /// (e.g. "Keller"/"Kellar", "Smyth"/"Smith", "Vance"/"Vanse", or "ck"/"k" and "ey"/"ia" shifts)
    /// converge to the same phonetic key without collapsing unrelated words.
    private static func phoneticEntityKey(_ token: String) -> String {
        var s = token.lowercased()
        s = s.replacingOccurrences(of: "ph", with: "f")
        s = s.replacingOccurrences(of: "sch", with: "sh")
        s = s.replacingOccurrences(of: "ck", with: "k")
        s = s.replacingOccurrences(of: "qu", with: "kw")

        let scalars = Array(s.unicodeScalars)
        var mapped: [UnicodeScalar] = []
        mapped.reserveCapacity(scalars.count)
        for idx in scalars.indices {
            let ch = scalars[idx]
            if ch == "c" {
                let next: UnicodeScalar? = idx + 1 < scalars.count ? scalars[idx + 1] : nil
                if next == "e" || next == "i" || next == "y" {
                    mapped.append("s")
                } else if next == "h" {
                    mapped.append("c")
                } else {
                    mapped.append("k")
                }
            } else if ch == "y" && idx > 0 {
                mapped.append("i")
            } else {
                mapped.append(ch)
            }
        }

        var collapsed: [UnicodeScalar] = []
        collapsed.reserveCapacity(mapped.count)
        for ch in mapped {
            if let last = collapsed.last {
                if last == ch {
                    continue
                }
                if (last == "e" && ch == "i") || (last == "i" && ch == "e") {
                    collapsed[collapsed.count - 1] = "i"
                    continue
                }
            }
            collapsed.append(ch)
        }

        return String(String.UnicodeScalarView(collapsed))
    }

    private static func findingRelevanceScore(_ finding: ResearchFinding, against querySig: QuerySignature) -> Int {
        guard !querySig.tokens.isEmpty else { return 0 }

        var score = 0
        let findingQuerySig = querySignature(for: finding.query)
        if !findingQuerySig.tokens.isEmpty && areSignaturesOverlapping(querySig, findingQuerySig) {
            score += 100
        }

        let findingTextSig = querySignature(for: "\(finding.query) \(finding.factSummary)")
        if !querySig.entities.isEmpty && !findingTextSig.entities.isEmpty {
            score += countMatchedEntities(querySig.entities, findingTextSig.entities) * 25
        }

        let exactOverlap = querySig.tokens.intersection(findingTextSig.tokens)
        score += exactOverlap.count * 6

        let unmatchedQueryTokens = querySig.tokens.subtracting(exactOverlap)
        let unmatchedFindingTokens = findingTextSig.tokens.subtracting(exactOverlap)
        for qTok in unmatchedQueryTokens {
            if unmatchedFindingTokens.contains(where: { areEntityTokensMatching(qTok, $0) }) {
                score += 4
            }
        }

        return score
    }

    private static func normalizeMemoryEntityKey(_ raw: String) -> String {
        raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    }

    private func renderWorkerMemoryContext(forQuery query: String, maxChars: Int) -> String {
        guard maxChars > 0 else { return "" }
        guard !memoryHotContext.isEmpty || !memoryEntityBlocks.isEmpty else { return "" }

        let querySig = Self.querySignature(for: query)
        let scored = memoryEntityBlocks.enumerated().map { index, entry in
            (
                index: index,
                entry: entry,
                score: Self.memoryEntityRelevanceScore(key: entry.key, block: entry.block, against: querySig)
            )
        }
        let matched = scored
            .filter { $0.score > 0 }
            .sorted { lhs, rhs in
                if lhs.score != rhs.score {
                    return lhs.score > rhs.score
                }
                return lhs.index < rhs.index
            }
            .map(\.entry)
        let unmatched = scored
            .filter { $0.score == 0 }
            .sorted { $0.index < $1.index }
            .map(\.entry)

        var parts: [String] = []
        var usedChars = 0
        let separatorCost = 2

        if !matched.isEmpty {
            let reservedHot = memoryHotContext.isEmpty ? 0 : min(memoryHotContext.count, min(360, maxChars / 3))
            let entityBudget = max(0, maxChars - (reservedHot > 0 ? reservedHot + separatorCost : 0))

            for entry in matched {
                let prefixCost = parts.isEmpty ? 0 : separatorCost
                let available = entityBudget - usedChars - prefixCost
                guard available > 24 else { break }
                let bounded = Self.truncatePreservingNewlines(entry.block, maxChars: available)
                parts.append(bounded)
                usedChars += prefixCost + bounded.count
            }

            if !memoryHotContext.isEmpty {
                let prefixCost = parts.isEmpty ? 0 : separatorCost
                let remaining = maxChars - usedChars - prefixCost
                if remaining > 24 {
                    let boundedHot = Self.truncatePreservingNewlines(memoryHotContext, maxChars: remaining)
                    parts.append(boundedHot)
                    usedChars += prefixCost + boundedHot.count
                }
            }
        } else {
            if !memoryHotContext.isEmpty {
                let hotLimit = unmatched.isEmpty ? maxChars : min(memoryHotContext.count, (maxChars * 2) / 3)
                let boundedHot = Self.truncatePreservingNewlines(memoryHotContext, maxChars: hotLimit)
                parts.append(boundedHot)
                usedChars += boundedHot.count
            }

            for entry in unmatched {
                let prefixCost = parts.isEmpty ? 0 : separatorCost
                let available = maxChars - usedChars - prefixCost
                guard available > 80 else { break }
                let bounded = Self.truncatePreservingNewlines(entry.block, maxChars: available)
                parts.append(bounded)
                usedChars += prefixCost + bounded.count
            }
        }

        return Self.truncatePreservingNewlines(parts.joined(separator: "\n\n"), maxChars: maxChars)
    }

    private static func memoryEntityRelevanceScore(
        key: String,
        block: String,
        against querySig: QuerySignature
    ) -> Int {
        guard !querySig.tokens.isEmpty else { return 0 }

        var score = 0
        let cleanedKey = key
            .replacingOccurrences(of: "/", with: " ")
            .replacingOccurrences(of: "-", with: " ")
            .replacingOccurrences(of: "_", with: " ")
        let keySig = querySignature(for: cleanedKey)
        if !keySig.tokens.isEmpty && areSignaturesOverlapping(querySig, keySig) {
            score += 100
        }
        score += querySig.tokens.intersection(keySig.tokens).count * 15

        let blockSample = String(block.prefix(500))
        let blockSig = querySignature(for: blockSample)
        if !querySig.entities.isEmpty && !blockSig.entities.isEmpty {
            score += countMatchedEntities(querySig.entities, blockSig.entities) * 25
        }

        let exactOverlap = querySig.tokens.intersection(blockSig.tokens)
        score += exactOverlap.count * 6

        let unmatchedQueryTokens = querySig.tokens.subtracting(exactOverlap)
        let candidateTokens = keySig.tokens.union(blockSig.tokens).subtracting(exactOverlap)
        for qTok in unmatchedQueryTokens {
            if candidateTokens.contains(where: { areEntityTokensMatching(qTok, $0) }) {
                score += 4
            }
        }

        return score
    }

    private static func compactLine(_ text: String, maxChars: Int = 140) -> String {
        let collapsed = text
            .components(separatedBy: .whitespacesAndNewlines)
            .filter { !$0.isEmpty }
            .joined(separator: " ")
        guard maxChars > 1, collapsed.count > maxChars else { return collapsed }
        return String(collapsed.prefix(maxChars - 1)) + "…"
    }

    private static func truncatePreservingNewlines(_ text: String, maxChars: Int) -> String {
        guard maxChars > 0 else { return "" }
        guard text.count > maxChars else { return text }
        if maxChars == 1 {
            return String(text.prefix(1))
        }
        return String(text.prefix(maxChars - 1)) + "…"
    }
}
