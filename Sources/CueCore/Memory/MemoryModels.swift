import Foundation

// MARK: - Entity Kinds & Frontmatter

public enum MemoryEntityKind: String, Codable, Sendable, CaseIterable {
    case person
    case org
    case topic

    public var folderName: String {
        switch self {
        case .person: return "people"
        case .org: return "orgs"
        case .topic: return "topics"
        }
    }

    public var displayLabel: String {
        switch self {
        case .person: return "Person"
        case .org: return "Organization"
        case .topic: return "Topic"
        }
    }

    /// Leniently maps common LLM/case variants (e.g. `"organization"`, `"Company"`, `"People"`)
    /// onto one of the three canonical vault folders, falling back to `.topic` for unknown kinds.
    public static func parseLenient(_ raw: String?) -> MemoryEntityKind {
        let normalized = (raw ?? "")
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .lowercased()
        switch normalized {
        case "person", "people", "individual", "contact", "attendee", "human", "stakeholder":
            return .person
        case "org", "orgs", "organization", "organisation", "company", "firm", "fund",
             "account", "vendor", "client", "partner", "team", "enterprise":
            return .org
        case "topic", "topics", "project", "product", "deal", "initiative", "concept", "theme":
            return .topic
        default:
            return .topic
        }
    }

    public init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let raw = try container.decode(String.self)
        self = Self.parseLenient(raw)
    }
}

public struct MemoryFrontmatter: Codable, Sendable, Equatable {
    public var name: String
    public var org: String?
    public var emails: [String]
    public var domains: [String]
    public var aliases: [String]
    public var lastCall: String?
    public var callCount: Int

    enum CodingKeys: String, CodingKey {
        case name
        case org
        case emails
        case domains
        case aliases
        case lastCall = "last_call"
        case callCount = "call_count"
    }

    public init(
        name: String,
        org: String? = nil,
        emails: [String] = [],
        domains: [String] = [],
        aliases: [String] = [],
        lastCall: String? = nil,
        callCount: Int = 0
    ) {
        self.name = name
        self.org = org
        self.emails = emails
        self.domains = domains
        self.aliases = aliases
        self.lastCall = lastCall
        self.callCount = max(0, callCount)
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.name = (try? c.decodeIfPresent(String.self, forKey: .name)) ?? ""
        self.org = Self.cleanOptional(try? c.decodeIfPresent(String.self, forKey: .org))
        self.emails = (try? c.decodeIfPresent([String].self, forKey: .emails)) ?? []
        self.domains = (try? c.decodeIfPresent([String].self, forKey: .domains)) ?? []
        self.aliases = (try? c.decodeIfPresent([String].self, forKey: .aliases)) ?? []
        self.lastCall = Self.cleanOptional(try? c.decodeIfPresent(String.self, forKey: .lastCall))
        self.callCount = max(0, (try? c.decodeIfPresent(Int.self, forKey: .callCount)) ?? 0)
    }

    private static func cleanOptional(_ value: String?) -> String? {
        guard let trimmed = value?.trimmingCharacters(in: .whitespacesAndNewlines),
              !trimmed.isEmpty,
              trimmed.lowercased() != "null" else {
            return nil
        }
        return trimmed
    }
}

// MARK: - Post-Call Structured Memory Patch Models

private struct LossyDecodable<T: Decodable>: Decodable {
    let value: T?

    init(from decoder: Decoder) throws {
        self.value = try? T(from: decoder)
    }
}

private func decodeLossyArray<T: Decodable, K: CodingKey>(
    _ type: T.Type,
    from container: KeyedDecodingContainer<K>,
    forKey key: K
) -> [T]? {
    guard container.contains(key) else { return nil }
    if (try? container.decodeNil(forKey: key)) == true {
        return nil
    }
    if let lossy = try? container.decode([LossyDecodable<T>].self, forKey: key) {
        return lossy.compactMap(\.value)
    }
    if let single = try? container.decode(T.self, forKey: key) {
        return [single]
    }
    return nil
}

private func decodeLossyStringArray<K: CodingKey>(
    from container: KeyedDecodingContainer<K>,
    forKey key: K
) -> [String]? {
    guard container.contains(key) else { return nil }
    if (try? container.decodeNil(forKey: key)) == true {
        return nil
    }
    if let strings = try? container.decode([LossyDecodable<String>].self, forKey: key) {
        return strings.compactMap(\.value)
    }
    if let single = try? container.decode(String.self, forKey: key) {
        let trimmed = single.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty ? [] : [trimmed]
    }
    return nil
}

private func normalizeOptionalString(_ value: String?) -> String? {
    guard let trimmed = value?.trimmingCharacters(in: .whitespacesAndNewlines),
          !trimmed.isEmpty,
          trimmed.lowercased() != "null",
          trimmed.lowercased() != "none" else {
        return nil
    }
    return trimmed
}

public struct MemoryFactUpdate: Codable, Sendable, Equatable {
    public let fact: String
    public let supersedes: String?
    public let sourceSpeaker: String?

    enum CodingKeys: String, CodingKey {
        case fact
        case supersedes
        case sourceSpeaker = "source_speaker"
    }

    public init(
        fact: String,
        supersedes: String? = nil,
        sourceSpeaker: String? = nil
    ) {
        self.fact = fact.trimmingCharacters(in: .whitespacesAndNewlines)
        self.supersedes = normalizeOptionalString(supersedes)
        self.sourceSpeaker = normalizeOptionalString(sourceSpeaker)
    }

    public init(from decoder: Decoder) throws {
        if let single = try? decoder.singleValueContainer(),
           let raw = try? single.decode(String.self) {
            self.init(fact: raw, supersedes: nil, sourceSpeaker: nil)
            return
        }
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let rawFact = (try? c.decodeIfPresent(String.self, forKey: .fact)) ?? ""
        let rawSupersedes = try? c.decodeIfPresent(String.self, forKey: .supersedes)
        let rawSpeaker = try? c.decodeIfPresent(String.self, forKey: .sourceSpeaker)
        self.init(fact: rawFact, supersedes: rawSupersedes, sourceSpeaker: rawSpeaker)
    }
}

public struct MemoryCommitmentUpdate: Codable, Sendable, Equatable {
    public let owner: String
    public let text: String
    public let status: String?

    enum CodingKeys: String, CodingKey {
        case owner
        case text
        case status
    }

    public init(
        owner: String,
        text: String,
        status: String? = "open"
    ) {
        self.owner = owner.trimmingCharacters(in: .whitespacesAndNewlines)
        self.text = text.trimmingCharacters(in: .whitespacesAndNewlines)
        self.status = Self.normalizeStatus(status)
    }

    public init(from decoder: Decoder) throws {
        if let single = try? decoder.singleValueContainer(),
           let raw = try? single.decode(String.self) {
            let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            if let parsed = Self.parseExplicitOwnerPrefix(trimmed) {
                self.init(owner: parsed.owner, text: parsed.text, status: "open")
                return
            }
            self.init(owner: "", text: trimmed, status: "open")
            return
        }
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let owner = (try? c.decodeIfPresent(String.self, forKey: .owner)) ?? ""
        let text = (try? c.decodeIfPresent(String.self, forKey: .text)) ?? ""
        let status = try? c.decodeIfPresent(String.self, forKey: .status)
        self.init(owner: owner, text: text, status: status)
    }

    /// Parses an explicit owner marker (`**Alex:** ...`, `@Alex: ...`) or a strict 1–2 capitalized-word
    /// person name prefix (`Alex: ...`, `Priya Nair: ...`) without fabricating owners from colons inside
    /// ownerless commitments such as `"Send deck: v2 by Friday"`.
    internal static func parseExplicitOwnerPrefix(_ raw: String) -> (owner: String, text: String)? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)

        // 1. Explicit Markdown bold marker: **Owner:** text
        if trimmed.hasPrefix("**"),
           let closeRange = trimmed.range(of: ":**", range: trimmed.index(trimmed.startIndex, offsetBy: 2)..<trimmed.endIndex) {
            let ownerPart = String(trimmed[trimmed.index(trimmed.startIndex, offsetBy: 2)..<closeRange.lowerBound])
                .trimmingCharacters(in: .whitespacesAndNewlines)
            let textPart = String(trimmed[closeRange.upperBound...])
                .trimmingCharacters(in: .whitespacesAndNewlines)
            if !ownerPart.isEmpty && !textPart.isEmpty && ownerPart.count <= 40 {
                return (ownerPart, textPart)
            }
        }

        // 2. Explicit @Owner: text
        if trimmed.hasPrefix("@"), let colon = trimmed.firstIndex(of: ":") {
            let ownerPart = String(trimmed[trimmed.index(after: trimmed.startIndex)..<colon])
                .trimmingCharacters(in: .whitespacesAndNewlines)
            let textPart = String(trimmed[trimmed.index(after: colon)...])
                .trimmingCharacters(in: .whitespacesAndNewlines)
            if !ownerPart.isEmpty && !textPart.isEmpty && ownerPart.count <= 40 {
                return (ownerPart, textPart)
            }
        }

        // 3. Conservative legacy Name: text (only 1–2 Title-Cased words, never "Send deck: v2")
        if let colon = trimmed.firstIndex(of: ":") {
            let ownerPart = String(trimmed[..<colon]).trimmingCharacters(in: .whitespacesAndNewlines)
            let textPart = String(trimmed[trimmed.index(after: colon)...]).trimmingCharacters(in: .whitespacesAndNewlines)
            let words = ownerPart.split(whereSeparator: \.isWhitespace)
            let looksLikeName = !words.isEmpty
                && words.count <= 2
                && ownerPart.count <= 32
                && words.allSatisfy { word in
                    guard let first = word.first, first.isUppercase else { return false }
                    return word.allSatisfy { $0.isLetter || $0 == "-" || $0 == "'" || $0 == "." }
                }
            if looksLikeName && !textPart.isEmpty {
                return (ownerPart, textPart)
            }
        }

        return nil
    }

    private static func normalizeStatus(_ raw: String?) -> String? {
        guard let cleaned = normalizeOptionalString(raw)?.lowercased() else {
            return nil
        }
        switch cleaned {
        case "resolved", "done", "completed", "complete", "closed":
            return "resolved"
        case "open", "pending", "active", "todo", "in_progress":
            return "open"
        default:
            return cleaned
        }
    }
}

public struct MemoryLinkEntry: Codable, Sendable, Equatable {
    public let label: String
    public let url: String

    enum CodingKeys: String, CodingKey {
        case label
        case url
    }

    public init(label: String, url: String) {
        self.label = label.trimmingCharacters(in: .whitespacesAndNewlines)
        self.url = url.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let label = (try? c.decodeIfPresent(String.self, forKey: .label)) ?? ""
        let url = (try? c.decodeIfPresent(String.self, forKey: .url)) ?? ""
        self.init(label: label, url: url)
    }
}

public struct MemoryEntityUpdate: Codable, Sendable, Equatable {
    public let kind: MemoryEntityKind
    public let name: String
    public let org: String?
    public let emails: [String]?
    public let domains: [String]?
    public let aliases: [String]?
    public let callDynamic: String?
    public let snapshot: [String]?
    public let facts: [MemoryFactUpdate]?
    public let commitments: [MemoryCommitmentUpdate]?
    public let links: [MemoryLinkEntry]?

    enum CodingKeys: String, CodingKey {
        case kind
        case name
        case org
        case emails
        case domains
        case aliases
        case callDynamic = "call_dynamic"
        case snapshot
        case facts
        case commitments
        case links
    }

    public init(
        kind: MemoryEntityKind,
        name: String,
        org: String? = nil,
        emails: [String]? = nil,
        domains: [String]? = nil,
        aliases: [String]? = nil,
        callDynamic: String? = nil,
        snapshot: [String]? = nil,
        facts: [MemoryFactUpdate]? = nil,
        commitments: [MemoryCommitmentUpdate]? = nil,
        links: [MemoryLinkEntry]? = nil
    ) {
        self.kind = kind
        self.name = name.trimmingCharacters(in: .whitespacesAndNewlines)
        self.org = normalizeOptionalString(org)
        self.emails = emails
        self.domains = domains
        self.aliases = aliases
        self.callDynamic = normalizeOptionalString(callDynamic)
        self.snapshot = snapshot
        self.facts = facts
        self.commitments = commitments
        self.links = links
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let rawKind = try? c.decodeIfPresent(String.self, forKey: .kind)
        let kind = MemoryEntityKind.parseLenient(rawKind)
        let name = (try? c.decodeIfPresent(String.self, forKey: .name)) ?? ""
        let org = try? c.decodeIfPresent(String.self, forKey: .org)
        let emails = decodeLossyStringArray(from: c, forKey: .emails)
        let domains = decodeLossyStringArray(from: c, forKey: .domains)
        let aliases = decodeLossyStringArray(from: c, forKey: .aliases)
        let callDynamic = try? c.decodeIfPresent(String.self, forKey: .callDynamic)
        let snapshot = decodeLossyStringArray(from: c, forKey: .snapshot)
        let facts = decodeLossyArray(MemoryFactUpdate.self, from: c, forKey: .facts)
        let commitments = decodeLossyArray(MemoryCommitmentUpdate.self, from: c, forKey: .commitments)
        let links = decodeLossyArray(MemoryLinkEntry.self, from: c, forKey: .links)

        self.init(
            kind: kind,
            name: name,
            org: org,
            emails: emails,
            domains: domains,
            aliases: aliases,
            callDynamic: callDynamic,
            snapshot: snapshot,
            facts: facts,
            commitments: commitments,
            links: links
        )
    }
}

public struct MemoryObjectionAnswer: Codable, Sendable, Equatable {
    public let question: String
    public let answer: String
    public let context: String?

    enum CodingKeys: String, CodingKey {
        case question
        case answer
        case context
    }

    public init(question: String, answer: String, context: String? = nil) {
        self.question = question.trimmingCharacters(in: .whitespacesAndNewlines)
        self.answer = answer.trimmingCharacters(in: .whitespacesAndNewlines)
        self.context = normalizeOptionalString(context)
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let question = (try? c.decodeIfPresent(String.self, forKey: .question)) ?? ""
        let answer = (try? c.decodeIfPresent(String.self, forKey: .answer)) ?? ""
        let context = try? c.decodeIfPresent(String.self, forKey: .context)
        self.init(question: question, answer: answer, context: context)
    }
}

public struct MemoryPatch: Codable, Sendable, Equatable {
    public let userSnapshotUpdates: [MemoryFactUpdate]?
    public let entities: [MemoryEntityUpdate]?
    public let objectionsAndAnswers: [MemoryObjectionAnswer]?
    public let newVocabulary: [String]?
    public let keyLinks: [MemoryLinkEntry]?

    enum CodingKeys: String, CodingKey {
        case userSnapshotUpdates = "user_snapshot_updates"
        case entities
        case objectionsAndAnswers = "objections_and_answers"
        case newVocabulary = "new_vocabulary"
        case keyLinks = "key_links"
    }

    public init(
        userSnapshotUpdates: [MemoryFactUpdate]? = nil,
        entities: [MemoryEntityUpdate]? = nil,
        objectionsAndAnswers: [MemoryObjectionAnswer]? = nil,
        newVocabulary: [String]? = nil,
        keyLinks: [MemoryLinkEntry]? = nil
    ) {
        self.userSnapshotUpdates = userSnapshotUpdates
        self.entities = entities
        self.objectionsAndAnswers = objectionsAndAnswers
        self.newVocabulary = newVocabulary
        self.keyLinks = keyLinks
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.userSnapshotUpdates = decodeLossyArray(MemoryFactUpdate.self, from: c, forKey: .userSnapshotUpdates)
        self.entities = decodeLossyArray(MemoryEntityUpdate.self, from: c, forKey: .entities)
        self.objectionsAndAnswers = decodeLossyArray(MemoryObjectionAnswer.self, from: c, forKey: .objectionsAndAnswers)
        self.newVocabulary = decodeLossyStringArray(from: c, forKey: .newVocabulary)
        self.keyLinks = decodeLossyArray(MemoryLinkEntry.self, from: c, forKey: .keyLinks)
    }

    public var isEmpty: Bool {
        (userSnapshotUpdates?.isEmpty ?? true)
            && (entities?.isEmpty ?? true)
            && (objectionsAndAnswers?.isEmpty ?? true)
            && (newVocabulary?.isEmpty ?? true)
            && (keyLinks?.isEmpty ?? true)
    }
}

// MARK: - HUD Feedback Signals

public struct MemoryFeedbackSignals: Codable, Sendable, Equatable {
    public var pinnedKinds: [String]
    public var dismissedKinds: [String]
    public var pinnedTitles: [String]
    public var dismissedTitles: [String]
    public var manualQuestions: [String]
    public var totalTipsShown: Int

    public init(
        pinnedKinds: [String] = [],
        dismissedKinds: [String] = [],
        pinnedTitles: [String] = [],
        dismissedTitles: [String] = [],
        manualQuestions: [String] = [],
        totalTipsShown: Int = 0
    ) {
        self.pinnedKinds = pinnedKinds
        self.dismissedKinds = dismissedKinds
        self.pinnedTitles = pinnedTitles
        self.dismissedTitles = dismissedTitles
        self.manualQuestions = manualQuestions
        self.totalTipsShown = max(0, totalTipsShown)
    }

    public var hasSignals: Bool {
        !pinnedKinds.isEmpty || !dismissedKinds.isEmpty || !manualQuestions.isEmpty || totalTipsShown > 0
    }
}

// MARK: - Store Query, Apply, Stats, & Compaction Results

public struct MatchedMemoryEntity: Sendable, Equatable {
    public let key: String
    public let kind: MemoryEntityKind
    public let name: String
    public let relativePath: String
    public let content: String
    public let vocabularyTerms: [String]

    public init(
        key: String,
        kind: MemoryEntityKind,
        name: String,
        relativePath: String,
        content: String,
        vocabularyTerms: [String] = []
    ) {
        self.key = key
        self.kind = kind
        self.name = name
        self.relativePath = relativePath
        self.content = content
        self.vocabularyTerms = vocabularyTerms
    }
}

public struct MemoryHydrationResult: Sendable, Equatable {
    public let hotMemory: String
    public let matchedEntities: [MatchedMemoryEntity]
    public let learnedVocabulary: [String]
    public let renderedDigest: String

    public static let empty = MemoryHydrationResult(
        hotMemory: "",
        matchedEntities: [],
        learnedVocabulary: [],
        renderedDigest: ""
    )

    public init(
        hotMemory: String,
        matchedEntities: [MatchedMemoryEntity] = [],
        learnedVocabulary: [String] = [],
        renderedDigest: String = ""
    ) {
        self.hotMemory = hotMemory
        self.matchedEntities = matchedEntities
        self.learnedVocabulary = learnedVocabulary
        self.renderedDigest = renderedDigest
    }
}

public struct MemoryApplyResult: Sendable, Equatable {
    public let changedFiles: [String]
    public let summaryItems: [String]
    public let didCreateUndoSnapshot: Bool
    public let totalCallsRecorded: Int
    public let shouldRunCompaction: Bool

    public init(
        changedFiles: [String],
        summaryItems: [String],
        didCreateUndoSnapshot: Bool,
        totalCallsRecorded: Int,
        shouldRunCompaction: Bool
    ) {
        self.changedFiles = changedFiles
        self.summaryItems = summaryItems
        self.didCreateUndoSnapshot = didCreateUndoSnapshot
        self.totalCallsRecorded = totalCallsRecorded
        self.shouldRunCompaction = shouldRunCompaction
    }
}

public struct MemoryVaultStats: Sendable, Equatable {
    public let directoryPath: String
    public let memoryFilePath: String
    public let exists: Bool
    public let peopleCount: Int
    public let orgsCount: Int
    public let topicsCount: Int
    public let vocabularyCount: Int
    public let totalCallsRecorded: Int
    public let callsSinceCompaction: Int
    public let totalBytes: Int
    public let lastUpdatedAt: Date?
    public let canUndoLastUpdate: Bool

    public init(
        directoryPath: String,
        memoryFilePath: String,
        exists: Bool,
        peopleCount: Int,
        orgsCount: Int,
        topicsCount: Int,
        vocabularyCount: Int,
        totalCallsRecorded: Int,
        callsSinceCompaction: Int,
        totalBytes: Int,
        lastUpdatedAt: Date?,
        canUndoLastUpdate: Bool
    ) {
        self.directoryPath = directoryPath
        self.memoryFilePath = memoryFilePath
        self.exists = exists
        self.peopleCount = peopleCount
        self.orgsCount = orgsCount
        self.topicsCount = topicsCount
        self.vocabularyCount = vocabularyCount
        self.totalCallsRecorded = totalCallsRecorded
        self.callsSinceCompaction = callsSinceCompaction
        self.totalBytes = totalBytes
        self.lastUpdatedAt = lastUpdatedAt
        self.canUndoLastUpdate = canUndoLastUpdate
    }
}

public struct MemoryCompactionResult: Sendable, Equatable {
    public let filesCompacted: Int
    public let staleCommitmentsPruned: Int
    public let duplicateFactsRemoved: Int
    public let bytesSaved: Int

    public init(
        filesCompacted: Int,
        staleCommitmentsPruned: Int,
        duplicateFactsRemoved: Int,
        bytesSaved: Int
    ) {
        self.filesCompacted = filesCompacted
        self.staleCommitmentsPruned = staleCommitmentsPruned
        self.duplicateFactsRemoved = duplicateFactsRemoved
        self.bytesSaved = bytesSaved
    }
}
