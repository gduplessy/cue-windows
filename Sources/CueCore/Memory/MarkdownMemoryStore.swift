import CryptoKit
import Foundation

public enum MemoryStoreError: LocalizedError, Sendable, Equatable {
    case pathTraversalBlocked(String)
    case invalidEntityName
    case undoSnapshotCorrupted

    public var errorDescription: String? {
        switch self {
        case .pathTraversalBlocked(let path):
            return "Blocked unsafe memory path outside vault root: \(path)"
        case .invalidEntityName:
            return "Entity name cannot be empty."
        case .undoSnapshotCorrupted:
            return "Saved memory undo snapshot could not be decoded."
        }
    }
}

/// Local-first, plain-Markdown cross-call memory engine (`MEMORY.md`, `vocabulary.md`,
/// `people/<slug>.md`, `orgs/<slug>.md`, `topics/<slug>.md`) with strict char budgets,
/// verbatim `## Your Notes` preservation, speaker-trust enforcement, safe URL filtering,
/// phonetic entity matching, 1-click undo snapshots, and deterministic compaction.
public actor MarkdownMemoryStore {
    public static let maxHotMemoryChars = 2_000
    public static let maxEntityFileChars = 2_000
    public static let maxInjectedDigestChars = 4_000
    public static let staleCommitmentDays = 45
    public static let maxMatchedEntitiesOnCallStart = 4
    public static let maxMatchedEntitiesMidCall = 3
    public static let maxStoredVocabularyTerms = 200
    public static let userNotesHeading = "## Your Notes"

    private static let memoryFileName = "MEMORY.md"
    private static let vocabularyFileName = "vocabulary.md"
    private static let metadataFileName = ".cue-memory-meta.json"
    private static let undoFileName = ".cue-last-undo.json"

    private static let hotManagedHeadings: [String] = [
        "## User & Company Snapshot",
        "## Coaching Preferences",
        "## Recurring Objections & Prepared Answers",
        "## Key Links"
    ]

    private static let entityManagedHeadings: [String] = [
        "## Snapshot",
        "## Call Dynamic",
        "## Key Facts",
        "## Open Commitments",
        "## Links"
    ]

    private static let allowedFeedbackKinds: Set<String> = Set(TipKind.allCases.map(\.rawValue))

    private static let personalEmailDomains: Set<String> = [
        "gmail", "googlemail", "icloud", "me", "mac",
        "outlook", "hotmail", "live", "msn",
        "yahoo", "ymail", "aol",
        "proton", "protonmail", "pm",
        "fastmail", "hey",
        "zoho", "gmx", "mail", "inbox", "tutanota", "tuta", "duck",
        "comcast", "verizon", "att", "sbcglobal", "cox",
        "btinternet", "sky", "virginmedia"
    ]

    private static let commonSecondLevelTLDs: Set<String> = [
        "co", "com", "org", "net", "gov", "ac", "edu"
    ]

    private static let genericOrgSuffixes: Set<String> = [
        "capital", "ventures", "venture", "partners", "partner", "corp", "corporation",
        "inc", "incorporated", "llc", "ltd", "limited", "group", "labs", "lab",
        "holdings", "company", "co", "technologies", "technology", "tech", "solutions",
        "systems", "health", "healthcare", "bio", "med", "medical", "care", "cloud",
        "data", "software", "digital", "media", "studio", "studios", "global",
        "international", "financial", "bank", "insurance", "advisors", "consulting",
        "analytics", "security", "networks", "network", "fund", "funds", "ai"
    ]

    private static let genericTitleWords: Set<String> = [
        "live", "call", "calls", "meeting", "meetings", "sync", "syncs",
        "weekly", "biweekly", "monthly", "daily", "quarterly", "annual",
        "review", "reviews", "check", "checkin", "catch", "catchup", "up",
        "intro", "introduction", "debrief", "standup", "chat", "zoom", "meet", "teams",
        "with", "and", "for", "of", "on", "in", "to", "about", "the", "from",
        "update", "updates", "session", "discussion", "planning", "plan",
        "follow", "followup", "demo", "quick", "brief", "briefing", "prep",
        "invite", "re", "fw", "fwd", "kickoff", "retro", "touchbase", "hold"
    ]

    public let directoryPath: String
    private let rootURL: URL

    private struct EntityIndexCache {
        let signature: String
        let entities: [IndexedEntity]
    }
    private var entityIndexCache: EntityIndexCache?

    private static let sharedRegistryLock = NSLock()
    nonisolated(unsafe) private static var sharedInstances: [String: MarkdownMemoryStore] = [:]

    /// Returns a process-wide shared `MarkdownMemoryStore` actor for the normalized vault path,
    /// ensuring all call sites (Orchestrator, Settings, HUD, menu bar) serialize file access.
    public static func shared(for directoryPath: String) -> MarkdownMemoryStore {
        let normalizedPath = normalizedDirectoryURL(for: directoryPath).path
        sharedRegistryLock.lock()
        defer { sharedRegistryLock.unlock() }
        if let existing = sharedInstances[normalizedPath] {
            return existing
        }
        let store = MarkdownMemoryStore(directoryPath: normalizedPath)
        sharedInstances[normalizedPath] = store
        return store
    }

    private static func normalizedDirectoryURL(for directoryPath: String) -> URL {
        let trimmed = directoryPath.trimmingCharacters(in: .whitespacesAndNewlines)
        let effective = trimmed.isEmpty ? AppSettings.defaultMemoryDirectory : trimmed
        let expanded = (effective as NSString).expandingTildeInPath
        return URL(fileURLWithPath: expanded, isDirectory: true).standardizedFileURL
    }

    public init(directoryPath: String) {
        let url = Self.normalizedDirectoryURL(for: directoryPath)
        self.rootURL = url
        self.directoryPath = url.path
    }

    // MARK: - Internal Metadata & Undo Models

    private struct VaultMetadata: Codable, Sendable, Equatable {
        var totalCallsRecorded: Int = 0
        var callsSinceCompaction: Int = 0
        var lastUpdatedAt: Date?
        var lastCompactedAt: Date?
        var pinnedKindCounts: [String: Int] = [:]
        var dismissedKindCounts: [String: Int] = [:]
        var totalTipsShown: Int = 0
        var manualQuestionCount: Int = 0
    }

    private struct UndoSnapshot: Codable, Sendable {
        let createdAt: Date
        let callTitle: String
        let previousFiles: [String: String?]
        let previousMetadata: VaultMetadata?
    }

    private struct DatedFact: Equatable {
        var date: String?
        var text: String

        var rendered: String {
            if let date, !date.isEmpty {
                return "- [\(date)] \(text)"
            }
            return "- \(text)"
        }
    }

    private struct CommitmentItem: Equatable {
        var isResolved: Bool
        var date: String?
        var owner: String
        var text: String

        var rendered: String {
            let box = isResolved ? "[x]" : "[ ]"
            let datePrefix = (date?.isEmpty == false) ? "[\(date!)] " : ""
            if owner.isEmpty {
                return "- \(box) \(datePrefix)\(text)"
            }
            return "- \(box) \(datePrefix)**\(owner):** \(text)"
        }
    }

    private struct ObjectionItem: Equatable {
        var question: String
        var answer: String
        var context: String?

        var rendered: String {
            if let context, !context.isEmpty {
                return "- **Q:** \(question) — **A:** \(answer) (\(context))"
            }
            return "- **Q:** \(question) — **A:** \(answer)"
        }
    }

    private struct SafeLinkItem: Equatable {
        var label: String
        var url: String
        var canonicalKey: String

        var rendered: String {
            "- [\(label)](\(url))"
        }
    }

    private struct EntityDocument {
        var frontmatter: MemoryFrontmatter
        var snapshot: [String]
        var callDynamic: String?
        var facts: [DatedFact]
        var commitments: [CommitmentItem]
        var links: [SafeLinkItem]
        var userNotes: String?
    }

    private struct HotMemoryDocument {
        var title: String
        var userSnapshot: [DatedFact]
        var coachingPreferences: [String]
        var objections: [ObjectionItem]
        var keyLinks: [SafeLinkItem]
        var userNotes: String?
    }

    private struct IndexedEntity {
        let key: String
        let kind: MemoryEntityKind
        let relativePath: String
        let frontmatter: MemoryFrontmatter
        let body: String
        let rawContent: String
        let vocabularyTerms: [String]
    }

    // MARK: - Static Helpers (Slug, Speaker Trust, Frontmatter, Dates)

    /// Produces a strict lowercase ASCII kebab-case slug safe for single-component filenames.
    /// Eliminates path traversal (`..`, `/`, `\`), control chars, and punctuation.
    public static func slugify(_ raw: String) -> String {
        let folded = raw.folding(
            options: [.diacriticInsensitive, .caseInsensitive],
            locale: Locale(identifier: "en_US_POSIX")
        ).lowercased()

        var slug = ""
        slug.reserveCapacity(min(folded.count, 64))
        var lastWasDash = true

        for scalar in folded.unicodeScalars {
            let v = scalar.value
            let isLowerAlpha = v >= 97 && v <= 122
            let isDigit = v >= 48 && v <= 57
            if isLowerAlpha || isDigit {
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

        if slug.count > 64 {
            slug = String(slug.prefix(64))
            while slug.hasSuffix("-") {
                slug.removeLast()
            }
        }

        if slug.isEmpty || slug == "." || slug == ".." {
            let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            if trimmed.unicodeScalars.contains(where: { CharacterSet.alphanumerics.contains($0) }) {
                let canonical = trimmed.precomposedStringWithCanonicalMapping.lowercased()
                let digest = SHA256.hash(data: Data(canonical.utf8))
                let hex = digest.prefix(4).map { String(format: "%02x", $0) }.joined()
                return "entity-\(hex)"
            }
            return "unnamed"
        }
        return slug
    }

    public static func entityKey(kind: MemoryEntityKind, name: String) -> String {
        "\(kind.folderName)/\(slugify(name))"
    }

    public static func entityRelativePath(kind: MemoryEntityKind, name: String) -> String {
        "\(kind.folderName)/\(slugify(name)).md"
    }

    /// Speaker-trust guard for `MEMORY.md` User & Company Snapshot updates:
    /// fails closed — requires an explicit trusted speaker label (`you`, `verified_tool`, etc.)
    /// so untagged or `remote`-only claims can never mutate the user's own profile.
    public static func isTrustedUserSnapshotSpeaker(_ sourceSpeaker: String?) -> Bool {
        guard let trimmed = sourceSpeaker?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(),
              !trimmed.isEmpty else {
            return false
        }
        let trusted: Set<String> = ["you", "verified_tool", "verified", "local", "user"]
        return trusted.contains(trimmed)
    }

    public static func formatISODate(_ date: Date) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = TimeZone.current
        formatter.dateFormat = "yyyy-MM-dd"
        return formatter.string(from: date)
    }

    public static func parseISODate(_ raw: String) -> Date? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed.count == 10 else { return nil }
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = TimeZone.current
        formatter.dateFormat = "yyyy-MM-dd"
        return formatter.date(from: trimmed)
    }

    /// Serializes `MemoryFrontmatter` into clean YAML frontmatter (`--- ... ---`).
    public static func serializeFrontmatter(_ fm: MemoryFrontmatter) -> String {
        var lines: [String] = ["---"]
        lines.append("name: \(yamlScalar(fm.name))")
        if let org = fm.org?.trimmingCharacters(in: .whitespacesAndNewlines), !org.isEmpty {
            lines.append("org: \(yamlScalar(org))")
        }
        if !fm.emails.isEmpty {
            lines.append("emails:")
            for email in fm.emails {
                lines.append("  - \(yamlScalar(email))")
            }
        }
        if !fm.domains.isEmpty {
            lines.append("domains:")
            for domain in fm.domains {
                lines.append("  - \(yamlScalar(domain))")
            }
        }
        if !fm.aliases.isEmpty {
            lines.append("aliases:")
            for alias in fm.aliases {
                lines.append("  - \(yamlScalar(alias))")
            }
        }
        if let lastCall = fm.lastCall?.trimmingCharacters(in: .whitespacesAndNewlines), !lastCall.isEmpty {
            lines.append("last_call: \(yamlScalar(lastCall))")
        }
        lines.append("call_count: \(max(0, fm.callCount))")
        lines.append("---")
        return lines.joined(separator: "\n")
    }

    /// Parses YAML frontmatter (`--- ... ---`) at the top of a Markdown file, supporting both
    /// block lists (`- item`) and inline lists (`[a, b]`). Returns `(nil, markdown)` when absent.
    public static func parseFrontmatter(from markdown: String) -> (frontmatter: MemoryFrontmatter?, body: String) {
        let normalized = normalizeNewlines(markdown)
        let lines = normalized.components(separatedBy: "\n")
        guard lines.first?.trimmingCharacters(in: .whitespaces) == "---" else {
            return (nil, normalized)
        }

        var endIndex: Int?
        for idx in 1..<lines.count {
            if lines[idx].trimmingCharacters(in: .whitespaces) == "---" {
                endIndex = idx
                break
            }
        }
        guard let closeIdx = endIndex else {
            return (nil, normalized)
        }

        let yamlLines = Array(lines[1..<closeIdx])
        let bodyLines = closeIdx + 1 < lines.count ? Array(lines[(closeIdx + 1)...]) : []
        var body = bodyLines.joined(separator: "\n")
        while body.hasPrefix("\n") {
            body.removeFirst()
        }

        var name = ""
        var org: String?
        var emails: [String] = []
        var domains: [String] = []
        var aliases: [String] = []
        var lastCall: String?
        var callCount = 0

        var activeListKey: String?

        for rawLine in yamlLines {
            let trimmed = rawLine.trimmingCharacters(in: .whitespaces)
            if trimmed.isEmpty || trimmed.hasPrefix("#") {
                continue
            }

            if trimmed.hasPrefix("- ") || trimmed == "-" {
                guard let key = activeListKey else { continue }
                let rawValue = trimmed.count > 2 ? String(trimmed.dropFirst(2)) : ""
                let value = unquoteYAMLScalar(rawValue)
                guard !value.isEmpty else { continue }
                switch key {
                case "emails": emails.append(value)
                case "domains": domains.append(value)
                case "aliases": aliases.append(value)
                default: break
                }
                continue
            }

            guard let colonIdx = trimmed.firstIndex(of: ":") else {
                activeListKey = nil
                continue
            }
            let key = String(trimmed[..<colonIdx]).trimmingCharacters(in: .whitespaces).lowercased()
            let rawVal = String(trimmed[trimmed.index(after: colonIdx)...]).trimmingCharacters(in: .whitespaces)

            switch key {
            case "name":
                activeListKey = nil
                name = unquoteYAMLScalar(rawVal)
            case "org":
                activeListKey = nil
                let parsed = unquoteYAMLScalar(rawVal)
                org = parsed.isEmpty || parsed.lowercased() == "null" ? nil : parsed
            case "last_call", "lastcall":
                activeListKey = nil
                let parsed = unquoteYAMLScalar(rawVal)
                lastCall = parsed.isEmpty || parsed.lowercased() == "null" ? nil : parsed
            case "call_count", "callcount":
                activeListKey = nil
                callCount = max(0, Int(unquoteYAMLScalar(rawVal)) ?? 0)
            case "emails", "domains", "aliases":
                if rawVal.isEmpty {
                    activeListKey = key
                } else {
                    activeListKey = nil
                    let parsedItems = parseYAMLInlineList(rawVal)
                    switch key {
                    case "emails": emails.append(contentsOf: parsedItems)
                    case "domains": domains.append(contentsOf: parsedItems)
                    case "aliases": aliases.append(contentsOf: parsedItems)
                    default: break
                    }
                }
            default:
                activeListKey = nil
            }
        }

        let fm = MemoryFrontmatter(
            name: name,
            org: org,
            emails: Self.dedupeLowercased(emails),
            domains: Self.dedupeLowercased(domains),
            aliases: Self.dedupePreservingCase(aliases),
            lastCall: lastCall,
            callCount: callCount
        )
        return (fm, body)
    }

    // MARK: - Path Security

    /// Validates that `relativePath` resolves strictly inside `rootURL` without traversal or symlink escape.
    public func validatedFileURL(relativePath: String) throws -> URL {
        let trimmed = relativePath.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            throw MemoryStoreError.pathTraversalBlocked(relativePath)
        }
        if trimmed.hasPrefix("/")
            || trimmed.hasPrefix("~")
            || trimmed.contains("\\")
            || trimmed.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) {
            throw MemoryStoreError.pathTraversalBlocked(relativePath)
        }
        let pathComponents = trimmed.split(separator: "/").map(String.init)
        if pathComponents.isEmpty || pathComponents.contains("..") || pathComponents.contains(".") {
            throw MemoryStoreError.pathTraversalBlocked(relativePath)
        }

        let candidate = rootURL.appendingPathComponent(trimmed).standardizedFileURL
        let rootPath = rootURL.standardizedFileURL.path
        let candidatePath = candidate.path
        guard candidatePath.hasPrefix(rootPath + "/") else {
            throw MemoryStoreError.pathTraversalBlocked(relativePath)
        }

        // Also enforce containment after symlink resolution when root/parent already exists.
        let fm = FileManager.default
        if fm.fileExists(atPath: rootPath) {
            let resolvedRoot = rootURL.resolvingSymlinksInPath().standardizedFileURL.path
            let resolvedCandidate: String
            if fm.fileExists(atPath: candidatePath) {
                resolvedCandidate = candidate.resolvingSymlinksInPath().standardizedFileURL.path
            } else {
                let parent = candidate.deletingLastPathComponent()
                if fm.fileExists(atPath: parent.path) {
                    resolvedCandidate = parent.resolvingSymlinksInPath()
                        .appendingPathComponent(candidate.lastPathComponent)
                        .standardizedFileURL.path
                } else {
                    resolvedCandidate = resolvedRoot + "/" + pathComponents.joined(separator: "/")
                }
            }
            guard resolvedCandidate.hasPrefix(resolvedRoot + "/") else {
                throw MemoryStoreError.pathTraversalBlocked(relativePath)
            }
        }

        return candidate
    }

    // MARK: - Vault Initialization

    /// Creates vault folders (`people/`, `orgs/`, `topics/`), `MEMORY.md`, and `vocabulary.md` if missing.
    /// Never overwrites existing files.
    public func ensureVaultInitialized(
        userDisplayName: String = "",
        userContext: String = ""
    ) throws {
        try ensureDirectoriesExist()

        let memoryURL = try validatedFileURL(relativePath: Self.memoryFileName)
        if !FileManager.default.fileExists(atPath: memoryURL.path) {
            let doc = makeInitialHotMemory(userDisplayName: userDisplayName, userContext: userContext)
            let rendered = renderHotMemory(doc)
            try writeAtomic(rendered, to: memoryURL)
        }

        let vocabURL = try validatedFileURL(relativePath: Self.vocabularyFileName)
        if !FileManager.default.fileExists(atPath: vocabURL.path) {
            try writeAtomic(renderVocabulary([]), to: vocabURL)
        }
    }

    // MARK: - Hydration & Entity Retrieval

    /// Hydrates hot memory (`MEMORY.md`), learned vocabulary (`vocabulary.md`), and top matching
    /// entity files (people/orgs/topics) at call start using Calendar attendees, emails, domains, and call title.
    public func hydrateForCallStart(
        calendarMeeting: CalendarMeetingContext? = nil,
        callLabel: String = ""
    ) -> MemoryHydrationResult {
        let hotMemory = readRawFile(relativePath: Self.memoryFileName)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let fileVocab = loadLearnedVocabulary(limit: 60)
        let indexed = loadAllIndexedEntities()

        var attendeeEmails: Set<String> = []
        var attendeeDomains: Set<String> = []
        var attendeeDomainStems: Set<String> = []
        var attendeeNames: [String] = []

        if let meeting = calendarMeeting {
            for attendee in meeting.externalAttendees {
                let rawName = attendee.name.trimmingCharacters(in: .whitespacesAndNewlines)
                if !rawName.isEmpty && !rawName.contains("@") {
                    attendeeNames.append(rawName)
                }
                let rawEmail = attendee.email ?? (rawName.contains("@") ? rawName : nil)
                if let email = rawEmail?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(),
                   email.contains("@") {
                    attendeeEmails.insert(email)
                    if let domain = Self.extractEmailDomain(from: email),
                       !Self.isPersonalDomain(domain) {
                        attendeeDomains.insert(domain)
                        if let stem = Self.extractDomainStem(fromDomain: domain) {
                            attendeeDomainStems.insert(stem)
                        }
                    }
                }
            }
        }

        let titleCombined = [calendarMeeting?.title, callLabel]
            .compactMap { $0?.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
            .joined(separator: " ")

        let titleEntities = CallContextStore.extractEntityKeys(titleCombined)
        let titleTokens = CallContextStore.semanticTokens(titleCombined)
            .subtracting(Self.genericTitleWords)
        let titleLower = titleCombined.lowercased()

        let notesText = calendarMeeting?.notes?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let notesEntities = notesText.isEmpty ? [] : CallContextStore.extractEntityKeys(String(notesText.prefix(600)))

        var scored: [(entity: IndexedEntity, score: Int)] = []

        for entity in indexed {
            var score = 0
            let fm = entity.frontmatter

            // 1. Exact attendee email match (highest confidence)
            let entityEmails = Set(fm.emails.map { $0.lowercased() })
            if !attendeeEmails.isEmpty && !attendeeEmails.isDisjoint(with: entityEmails) {
                score += 120
            }

            // 2. Domain / domain-stem match (org or colleague)
            var entityDomains = Set(fm.domains.map { $0.lowercased() })
            for email in fm.emails {
                if let dom = Self.extractEmailDomain(from: email), !Self.isPersonalDomain(dom) {
                    entityDomains.insert(dom)
                }
            }
            var domainMatched = false
            for attDom in attendeeDomains {
                if entityDomains.contains(where: { $0 == attDom || attDom.hasSuffix("." + $0) || $0.hasSuffix("." + attDom) }) {
                    domainMatched = true
                    break
                }
            }
            if !domainMatched && !attendeeDomainStems.isEmpty {
                let candidateNames = ([fm.name, fm.org ?? ""] + fm.aliases)
                    .map { Self.normalizePhrase($0) }
                    .filter { !$0.isEmpty }
                for stem in attendeeDomainStems {
                    let stemTokens = Self.alphaTokens(stem)
                    guard !stemTokens.isEmpty else { continue }
                    if candidateNames.contains(where: { name in
                        let nameTokens = Self.alphaTokens(name).filter { !Self.genericOrgSuffixes.contains($0) }
                        return !nameTokens.isEmpty && stemTokens.allSatisfy { sTok in
                            nameTokens.contains(where: { Self.tokensMatch(sTok, $0) })
                        }
                    }) {
                        domainMatched = true
                        break
                    }
                }
            }
            if domainMatched {
                score += (entity.kind == .org ? 75 : 40)
            }

            // 3. Attendee name / alias exact & phonetic match
            for attName in attendeeNames {
                let nameScore = Self.scoreEntityNameMatch(queryPhrase: attName, frontmatter: fm)
                if nameScore > 0 {
                    score += nameScore
                }
            }

            // 4. Meeting title / callLabel entity & keyword match
            if !titleCombined.isEmpty {
                let phraseScore = Self.scoreEntityInText(
                    textLower: titleLower,
                    extractedEntities: titleEntities,
                    semanticTokens: titleTokens,
                    frontmatter: fm,
                    kind: entity.kind
                )
                score += phraseScore
            }

            // 5. Lower-weight calendar notes entity match
            if !notesEntities.isEmpty {
                for noteEntity in notesEntities {
                    let ns = Self.scoreEntityNameMatch(queryPhrase: noteEntity, frontmatter: fm)
                    if ns >= 50 {
                        score += 20
                        break
                    }
                }
            }

            if score > 0 {
                scored.append((entity, score))
            }
        }

        scored.sort { lhs, rhs in
            if lhs.score != rhs.score { return lhs.score > rhs.score }
            let lhsDate = lhs.entity.frontmatter.lastCall ?? ""
            let rhsDate = rhs.entity.frontmatter.lastCall ?? ""
            if lhsDate != rhsDate { return lhsDate > rhsDate }
            if lhs.entity.frontmatter.callCount != rhs.entity.frontmatter.callCount {
                return lhs.entity.frontmatter.callCount > rhs.entity.frontmatter.callCount
            }
            return lhs.entity.key < rhs.entity.key
        }

        let matched = scored.prefix(Self.maxMatchedEntitiesOnCallStart).map { item in
            Self.makeMatchedEntity(from: item.entity)
        }

        let matchedVocab = matched.flatMap(\.vocabularyTerms)
        let combinedVocab = VocabularyHelper.normalize(fileVocab + matchedVocab, limit: 80)

        let digest = Self.renderHydrationDigest(
            hotMemory: hotMemory,
            matchedEntities: matched,
            maxChars: Self.maxInjectedDigestChars
        )

        return MemoryHydrationResult(
            hotMemory: hotMemory,
            matchedEntities: matched,
            learnedVocabulary: combinedVocab,
            renderedDigest: digest
        )
    }

    /// Lazily matches people, organizations, or topics mentioned mid-call using `CallContextStore.extractEntityKeys`,
    /// phonetic token matching (`CallContextStore.areEntityTokensMatching` + 4-char ASR variant support),
    /// and direct phrase/email/domain matching.
    public func matchEntitiesInText(
        _ text: String,
        excludingKeys: Set<String> = []
    ) -> [MatchedMemoryEntity] {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return [] }

        let indexed = loadAllIndexedEntities()
        guard !indexed.isEmpty else { return [] }

        let extractedEntities = CallContextStore.extractEntityKeys(trimmed)
        let semanticTokens = CallContextStore.semanticTokens(trimmed)
            .subtracting(Self.genericTitleWords)
        let textLower = trimmed.lowercased()
        let textEmails = Self.extractEmailsFromText(textLower)

        var scored: [(entity: IndexedEntity, score: Int)] = []

        for entity in indexed {
            if excludingKeys.contains(entity.key) {
                continue
            }

            var score = 0
            let fm = entity.frontmatter

            // Email match in text
            if !textEmails.isEmpty {
                let entityEmails = Set(fm.emails.map { $0.lowercased() })
                if !textEmails.isDisjoint(with: entityEmails) {
                    score += 100
                }
            }

            // Domain match in text
            for domain in fm.domains {
                let domLower = domain.lowercased()
                if domLower.count >= 4, Self.containsWordBoundary(domLower, in: textLower) {
                    score += 65
                    break
                }
            }

            // Proper-noun entity extraction + phonetic matching + direct phrase matching
            score += Self.scoreEntityInText(
                textLower: textLower,
                extractedEntities: extractedEntities,
                semanticTokens: semanticTokens,
                frontmatter: fm,
                kind: entity.kind
            )

            if score > 0 {
                scored.append((entity, score))
            }
        }

        scored.sort { lhs, rhs in
            if lhs.score != rhs.score { return lhs.score > rhs.score }
            let lhsDate = lhs.entity.frontmatter.lastCall ?? ""
            let rhsDate = rhs.entity.frontmatter.lastCall ?? ""
            if lhsDate != rhsDate { return lhsDate > rhsDate }
            return lhs.entity.key < rhs.entity.key
        }

        return scored.prefix(Self.maxMatchedEntitiesMidCall).map { Self.makeMatchedEntity(from: $0.entity) }
    }

    /// Loads learned proper-noun vocabulary terms from `vocabulary.md`.
    public func loadLearnedVocabulary(limit: Int = 60) -> [String] {
        guard limit > 0 else { return [] }
        guard let raw = readRawFile(relativePath: Self.vocabularyFileName) else {
            return []
        }
        let terms = Self.parseVocabulary(from: raw)
        return VocabularyHelper.normalize(terms, limit: limit)
    }

    /// Renders a compact index of `MEMORY.md` plus matched entity files (and a brief directory of
    /// known entity keys) so the post-call consolidation LLM sees existing facts to supersede and
    /// open commitments to resolve.
    public func renderExistingMemoryIndexForConsolidation(
        matchedEntityKeys: [String] = [],
        maxChars: Int = 3_500
    ) -> String {
        guard maxChars > 0 else { return "" }

        var parts: [String] = []
        let hotBudget = min(1_500, max(500, maxChars / 2))

        if let rawHot = readRawFile(relativePath: Self.memoryFileName)?.trimmingCharacters(in: .whitespacesAndNewlines),
           !rawHot.isEmpty {
            let parsedHot = Self.parseHotMemory(rawHot)
            var compactHot = parsedHot
            compactHot.userNotes = nil // Don't waste consolidation prompt budget on private user notes
            let renderedHot = renderHotMemory(compactHot)
                .replacingOccurrences(of: "\n## Your Notes\n", with: "")
                .trimmingCharacters(in: .whitespacesAndNewlines)
            if !renderedHot.isEmpty {
                parts.append(Self.truncatePreservingNewlines(renderedHot, maxChars: hotBudget))
            }
        }

        let indexed = loadAllIndexedEntities()
        let indexedByKey = Dictionary(uniqueKeysWithValues: indexed.map { ($0.key, $0) })

        var seenKeys = Set<String>()
        var loadedBlocks: [String] = []
        for key in matchedEntityKeys {
            let normalizedKey = key.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            guard seenKeys.insert(normalizedKey).inserted,
                  let entity = indexedByKey[normalizedKey] else {
                continue
            }
            let block = Self.renderCompactEntityForDigest(entity, includeUserNotes: false)
            if !block.isEmpty {
                loadedBlocks.append(block)
            }
        }

        if !loadedBlocks.isEmpty {
            parts.append("## Loaded Entity Files\n" + loadedBlocks.joined(separator: "\n\n"))
        }

        let otherEntities = indexed
            .filter { !seenKeys.contains($0.key) }
            .prefix(25)
            .map { "\($0.key) (\($0.frontmatter.name))" }
        if !otherEntities.isEmpty {
            parts.append("## Other Known Entities\n" + otherEntities.joined(separator: ", "))
        }

        let combined = parts.joined(separator: "\n\n").trimmingCharacters(in: .whitespacesAndNewlines)
        return Self.truncatePreservingNewlines(combined, maxChars: maxChars)
    }

    // MARK: - Applying Patches & Feedback

    /// Applies a structured post-call `MemoryPatch` and optional aggregate HUD `MemoryFeedbackSignals`
    /// atomically, capturing a full 1-click undo snapshot in `.cue-last-undo.json` before mutating files.
    @discardableResult
    public func applyPatch(
        _ patch: MemoryPatch,
        callTitle: String = "",
        callDate: Date = Date(),
        feedback: MemoryFeedbackSignals? = nil,
        userDisplayName: String = "",
        userContext: String = "",
        compactionIntervalCalls: Int = 10
    ) throws -> MemoryApplyResult {
        let clampedInterval = max(3, min(100, compactionIntervalCalls))
        let isoDate = Self.formatISODate(callDate)

        // Load existing metadata before mutation (for undo restoration)
        let previousMetadata = loadMetadata()
        var meta = previousMetadata ?? VaultMetadata()

        var summaryItems: [String] = []
        var plannedWrites: [String: String] = [:]

        // 1. Update aggregate HUD feedback counters (deterministic Coaching Preferences source)
        var feedbackUpdated = false
        if let feedback, feedback.hasSignals {
            for rawKind in feedback.pinnedKinds {
                let kind = rawKind.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
                if Self.allowedFeedbackKinds.contains(kind) {
                    meta.pinnedKindCounts[kind, default: 0] += 1
                    feedbackUpdated = true
                }
            }
            for rawKind in feedback.dismissedKinds {
                let kind = rawKind.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
                if Self.allowedFeedbackKinds.contains(kind) {
                    meta.dismissedKindCounts[kind, default: 0] += 1
                    feedbackUpdated = true
                }
            }
            if feedback.totalTipsShown > 0 {
                meta.totalTipsShown += feedback.totalTipsShown
                feedbackUpdated = true
            }
            if !feedback.manualQuestions.isEmpty {
                meta.manualQuestionCount += feedback.manualQuestions.count
                feedbackUpdated = true
            }
        }

        // 2. Plan MEMORY.md updates
        let existingHotRaw = readRawFile(relativePath: Self.memoryFileName)
        var hotDoc: HotMemoryDocument = {
            if let existingHotRaw {
                return Self.parseHotMemory(existingHotRaw)
            }
            return makeInitialHotMemory(userDisplayName: userDisplayName, userContext: userContext)
        }()
        var hotChanged = false

        // 2a. User & Company Snapshot updates (STRICT fail-closed speaker-trust enforcement)
        if let snapshotUpdates = patch.userSnapshotUpdates {
            var addedCount = 0
            for update in snapshotUpdates {
                guard Self.isTrustedUserSnapshotSpeaker(update.sourceSpeaker) else {
                    continue
                }
                let cleaned = Self.sanitizeMarkdownBulletValue(update.fact)
                guard !cleaned.isEmpty else { continue }
                if Self.applyFactUpdate(&hotDoc.userSnapshot, fact: cleaned, supersedes: update.supersedes, isoDate: isoDate) {
                    addedCount += 1
                    hotChanged = true
                }
            }
            if addedCount > 0 {
                summaryItems.append("Updated User & Company Snapshot (\(addedCount) fact\(addedCount == 1 ? "" : "s"))")
            }
        }

        // 2b. Coaching Preferences (deterministically computed ONLY from aggregate feedback counters)
        if feedbackUpdated {
            var projectedMeta = meta
            projectedMeta.totalCallsRecorded += 1
            let newPrefs = Self.computeCoachingPreferences(from: projectedMeta)
            if newPrefs != hotDoc.coachingPreferences {
                hotDoc.coachingPreferences = newPrefs
                hotChanged = true
                summaryItems.append("Updated Coaching Preferences from HUD feedback")
            }
        }

        // 2c. Recurring Objections & Prepared Answers
        if let objections = patch.objectionsAndAnswers {
            var objCount = 0
            for obj in objections {
                let q = Self.sanitizeSingleLineFact(obj.question)
                let a = Self.sanitizeSingleLineFact(obj.answer)
                guard !q.isEmpty, !a.isEmpty else { continue }
                let ctx = obj.context.map { Self.sanitizeSingleLineFact($0) }.flatMap { $0.isEmpty ? nil : $0 }
                let item = ObjectionItem(question: q, answer: a, context: ctx)
                let qKey = Self.normalizeFactComparisonKey(q)
                if let idx = hotDoc.objections.firstIndex(where: { Self.normalizeFactComparisonKey($0.question) == qKey }) {
                    if hotDoc.objections[idx] != item {
                        hotDoc.objections[idx] = item
                        objCount += 1
                        hotChanged = true
                    }
                } else {
                    hotDoc.objections.append(item)
                    objCount += 1
                    hotChanged = true
                }
            }
            if objCount > 0 {
                summaryItems.append("Saved \(objCount) recurring objection answer\(objCount == 1 ? "" : "s")")
            }
        }

        // 2d. Key Links (strict CardLink.validatedURL filtering)
        if let links = patch.keyLinks {
            var linkCount = 0
            for entry in links {
                guard let safeLink = Self.validateLink(entry) else { continue }
                if Self.upsertLink(&hotDoc.keyLinks, safeLink) {
                    linkCount += 1
                    hotChanged = true
                }
            }
            if linkCount > 0 {
                summaryItems.append("Added \(linkCount) key link\(linkCount == 1 ? "" : "s") to MEMORY.md")
            }
        }

        if hotChanged {
            let renderedHot = renderHotMemory(hotDoc)
            if renderedHot != existingHotRaw {
                plannedWrites[Self.memoryFileName] = renderedHot
            }
        }

        // 3. Plan entity file updates (`people/`, `orgs/`, `topics/`)
        if let entityUpdates = patch.entities {
            // Preload existing entity index once so updates resolve against emails, domains,
            // aliases, and orgs before allocating a new slug (disambiguating same-name collisions).
            let existingIndexed = loadAllIndexedEntities()
            var stagedEntities: [String: (kind: MemoryEntityKind, doc: EntityDocument, existingRaw: String?, isNew: Bool)] = [:]

            for update in entityUpdates {
                let cleanedName = Self.sanitizeMarkdownBulletValue(update.name)
                guard !cleanedName.isEmpty else { continue }

                let relativePath = resolveTargetEntityPath(
                    for: update,
                    cleanedName: cleanedName,
                    existingIndexed: existingIndexed,
                    stagedEntities: stagedEntities
                )
                // Validate path containment before touching anything
                _ = try validatedFileURL(relativePath: relativePath)

                var state: (kind: MemoryEntityKind, doc: EntityDocument, existingRaw: String?, isNew: Bool)
                if let existing = stagedEntities[relativePath] {
                    state = existing
                } else {
                    let existingRaw = readRawFile(relativePath: relativePath)
                    if let existingRaw {
                        state = (update.kind, Self.parseEntityDocument(existingRaw, fallbackName: cleanedName), existingRaw, false)
                    } else {
                        let initial = EntityDocument(
                            frontmatter: MemoryFrontmatter(name: cleanedName, callCount: 0),
                            snapshot: [],
                            callDynamic: nil,
                            facts: [],
                            commitments: [],
                            links: [],
                            userNotes: nil
                        )
                        state = (update.kind, initial, nil, true)
                    }
                    state.doc.frontmatter.callCount += 1
                    state.doc.frontmatter.lastCall = isoDate
                }

                if state.doc.frontmatter.name.isEmpty {
                    state.doc.frontmatter.name = cleanedName
                } else if cleanedName.caseInsensitiveCompare(state.doc.frontmatter.name) != .orderedSame {
                    // Preserve shorter/alternate name as an alias when resolved onto an existing entity
                    let existingNameWords = state.doc.frontmatter.name.split(whereSeparator: \.isWhitespace).count
                    let incomingWords = cleanedName.split(whereSeparator: \.isWhitespace).count
                    if incomingWords > existingNameWords,
                       cleanedName.lowercased().contains(state.doc.frontmatter.name.lowercased()) {
                        let oldName = state.doc.frontmatter.name
                        state.doc.frontmatter.name = cleanedName
                        state.doc.frontmatter.aliases = Self.dedupePreservingCase(state.doc.frontmatter.aliases + [oldName])
                    } else {
                        state.doc.frontmatter.aliases = Self.dedupePreservingCase(state.doc.frontmatter.aliases + [cleanedName])
                    }
                }
                if let org = update.org.map({ Self.sanitizeMarkdownBulletValue($0) }), !org.isEmpty {
                    state.doc.frontmatter.org = org
                }
                if let emails = update.emails {
                    let validEmails = emails
                        .map { $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }
                        .filter { $0.contains("@") && !$0.contains(" ") }
                    state.doc.frontmatter.emails = Self.dedupeLowercased(state.doc.frontmatter.emails + validEmails)
                    // Infer corporate domain from newly added emails when non-personal
                    let inferredDomains = validEmails.compactMap { email -> String? in
                        guard let dom = Self.extractEmailDomain(from: email), !Self.isPersonalDomain(dom) else { return nil }
                        return dom
                    }
                    if !inferredDomains.isEmpty {
                        state.doc.frontmatter.domains = Self.dedupeLowercased(state.doc.frontmatter.domains + inferredDomains)
                    }
                }
                if let domains = update.domains {
                    let cleanDomains = domains
                        .map { $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }
                        .filter { $0.contains(".") && !$0.contains(" ") && !$0.contains("/") }
                    state.doc.frontmatter.domains = Self.dedupeLowercased(state.doc.frontmatter.domains + cleanDomains)
                }
                if let aliases = update.aliases {
                    let cleanAliases = aliases
                        .map { Self.sanitizeMarkdownBulletValue($0) }
                        .filter { !$0.isEmpty && $0.caseInsensitiveCompare(state.doc.frontmatter.name) != .orderedSame }
                    state.doc.frontmatter.aliases = Self.dedupePreservingCase(state.doc.frontmatter.aliases + cleanAliases)
                }
                if let callDynamic = update.callDynamic.map({ Self.sanitizeMarkdownBulletValue($0) }), !callDynamic.isEmpty {
                    state.doc.callDynamic = callDynamic
                }
                if let snapshots = update.snapshot {
                    for bullet in snapshots {
                        let clean = Self.sanitizeMarkdownBulletValue(bullet)
                        guard !clean.isEmpty else { continue }
                        let key = Self.normalizeFactComparisonKey(clean)
                        if !state.doc.snapshot.contains(where: { Self.normalizeFactComparisonKey($0) == key }) {
                            state.doc.snapshot.append(clean)
                        }
                    }
                }
                if let facts = update.facts {
                    for factUpdate in facts {
                        let baseClean = Self.sanitizeMarkdownBulletValue(factUpdate.fact)
                        guard !baseClean.isEmpty else { continue }
                        let attributed = Self.attributeRemoteFactIfNeeded(
                            baseClean,
                            sourceSpeaker: factUpdate.sourceSpeaker,
                            entityKind: update.kind,
                            entityName: state.doc.frontmatter.name
                        )
                        _ = Self.applyFactUpdate(
                            &state.doc.facts,
                            fact: attributed,
                            supersedes: factUpdate.supersedes,
                            isoDate: isoDate
                        )
                    }
                }
                if let commitments = update.commitments {
                    for comm in commitments {
                        Self.applyCommitmentUpdate(&state.doc.commitments, update: comm, isoDate: isoDate)
                    }
                }
                if let links = update.links {
                    for linkEntry in links {
                        if let safe = Self.validateLink(linkEntry) {
                            _ = Self.upsertLink(&state.doc.links, safe)
                        }
                    }
                }

                stagedEntities[relativePath] = state
            }

            for relativePath in stagedEntities.keys.sorted() {
                guard let state = stagedEntities[relativePath] else { continue }
                let rendered = renderEntityDocument(state.doc)
                if rendered != state.existingRaw {
                    plannedWrites[relativePath] = rendered
                    let verb = state.isNew ? "Created" : "Updated"
                    summaryItems.append("\(verb) \(state.kind.displayLabel.lowercased()) memory: \(state.doc.frontmatter.name)")
                }
            }
        }

        // 4. Plan vocabulary.md updates
        if let newVocab = patch.newVocabulary, !newVocab.isEmpty {
            let existingVocabRaw = readRawFile(relativePath: Self.vocabularyFileName)
            let existingTerms = existingVocabRaw.map(Self.parseVocabulary(from:)) ?? []
            let cleanedNew = newVocab
                .map { Self.sanitizeSingleLineFact($0) }
                .filter { !$0.isEmpty && !$0.contains("@") && !$0.contains("://") && $0.count >= 2 }
            let merged = VocabularyHelper.normalize(existingTerms + cleanedNew, limit: Self.maxStoredVocabularyTerms)
            let addedCount = max(0, merged.count - existingTerms.count)
            if addedCount > 0 || existingVocabRaw == nil {
                let renderedVocab = renderVocabulary(merged)
                if renderedVocab != existingVocabRaw {
                    plannedWrites[Self.vocabularyFileName] = renderedVocab
                    if addedCount > 0 {
                        summaryItems.append("Learned \(addedCount) vocabulary term\(addedCount == 1 ? "" : "s")")
                    }
                }
            }
        }

        // Ensure MEMORY.md is initialized when any entity or vocabulary update mutates a brand-new vault
        if existingHotRaw == nil && !plannedWrites.isEmpty && plannedWrites[Self.memoryFileName] == nil {
            plannedWrites[Self.memoryFileName] = renderHotMemory(hotDoc)
        }

        // 5. Commit metadata + capture undo snapshot BEFORE mutating any file on disk
        let changedPaths = plannedWrites.keys.sorted()
        let hasAnyMutation = !changedPaths.isEmpty || feedbackUpdated

        if hasAnyMutation {
            try ensureDirectoriesExist()

            // Capture exact pre-update file states (nil if file did not exist prior to this call)
            var previousFiles: [String: String?] = [:]
            for relPath in changedPaths {
                previousFiles[relPath] = readRawFile(relativePath: relPath)
            }
            let undoSnapshot = UndoSnapshot(
                createdAt: callDate,
                callTitle: callTitle,
                previousFiles: previousFiles,
                previousMetadata: previousMetadata
            )
            let undoURL = try validatedFileURL(relativePath: Self.undoFileName)
            try writeJSONAtomic(undoSnapshot, to: undoURL)

            // Write all planned Markdown files atomically
            for relPath in changedPaths {
                guard let content = plannedWrites[relPath] else { continue }
                let fileURL = try validatedFileURL(relativePath: relPath)
                try writeAtomic(content, to: fileURL)
            }

            // Advance counters and persist metadata atomically
            meta.totalCallsRecorded += 1
            meta.callsSinceCompaction += 1
            meta.lastUpdatedAt = callDate
            try saveMetadata(meta)
            entityIndexCache = nil

            return MemoryApplyResult(
                changedFiles: changedPaths,
                summaryItems: summaryItems,
                didCreateUndoSnapshot: true,
                totalCallsRecorded: meta.totalCallsRecorded,
                shouldRunCompaction: meta.callsSinceCompaction >= clampedInterval
            )
        }

        return MemoryApplyResult(
            changedFiles: [],
            summaryItems: [],
            didCreateUndoSnapshot: false,
            totalCallsRecorded: meta.totalCallsRecorded,
            shouldRunCompaction: meta.callsSinceCompaction >= clampedInterval
        )
    }

    // MARK: - 1-Click Undo

    /// Restores the Cue-managed portions of every file mutated by the most recent `applyPatch` call
    /// while preserving any `## Your Notes` edits made after the update. Newly created files are deleted
    /// only if they contain no user notes; otherwise their user notes are retained in a clean stub.
    @discardableResult
    public func undoLastUpdate() throws -> [String] {
        let undoURL = try validatedFileURL(relativePath: Self.undoFileName)
        guard FileManager.default.fileExists(atPath: undoURL.path) else {
            return []
        }

        let data = try Data(contentsOf: undoURL)
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        guard let snapshot = try? decoder.decode(UndoSnapshot.self, from: data) else {
            throw MemoryStoreError.undoSnapshotCorrupted
        }

        var affectedPaths: [String] = []
        let fm = FileManager.default

        for relPath in snapshot.previousFiles.keys.sorted() {
            let targetURL = try validatedFileURL(relativePath: relPath)
            let previousContent = snapshot.previousFiles[relPath] ?? nil
            let currentRaw = readRawFile(relativePath: relPath)

            if let content = previousContent {
                let restoredContent: String
                if relPath == Self.memoryFileName, let currentRaw {
                    let currentNotes = Self.parseHotMemory(currentRaw).userNotes
                    var prevDoc = Self.parseHotMemory(content)
                    if currentNotes != prevDoc.userNotes {
                        prevDoc.userNotes = currentNotes
                        restoredContent = renderHotMemory(prevDoc)
                    } else {
                        restoredContent = content
                    }
                } else if Self.isEntityRelativePath(relPath), let currentRaw {
                    let fallback = Self.fallbackName(fromRelativePath: relPath)
                    let currentNotes = Self.parseEntityDocument(currentRaw, fallbackName: fallback).userNotes
                    var prevDoc = Self.parseEntityDocument(content, fallbackName: fallback)
                    if currentNotes != prevDoc.userNotes {
                        prevDoc.userNotes = currentNotes
                        restoredContent = renderEntityDocument(prevDoc)
                    } else {
                        restoredContent = content
                    }
                } else {
                    restoredContent = content
                }

                let parent = targetURL.deletingLastPathComponent()
                try fm.createDirectory(at: parent, withIntermediateDirectories: true)
                try writeAtomic(restoredContent, to: targetURL)
            } else if fm.fileExists(atPath: targetURL.path) {
                // Newly created file: preserve if the user wrote notes inside `## Your Notes` after the update
                if relPath == Self.memoryFileName,
                   let currentRaw,
                   let currentNotes = Self.parseHotMemory(currentRaw).userNotes,
                   !currentNotes.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    let currentTitle = Self.parseHotMemory(currentRaw).title
                    let stub = HotMemoryDocument(
                        title: currentTitle,
                        userSnapshot: [],
                        coachingPreferences: [],
                        objections: [],
                        keyLinks: [],
                        userNotes: currentNotes
                    )
                    try writeAtomic(renderHotMemory(stub), to: targetURL)
                } else if Self.isEntityRelativePath(relPath),
                          let currentRaw {
                    let fallback = Self.fallbackName(fromRelativePath: relPath)
                    let currentDoc = Self.parseEntityDocument(currentRaw, fallbackName: fallback)
                    if let currentNotes = currentDoc.userNotes,
                       !currentNotes.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                        let stub = EntityDocument(
                            frontmatter: MemoryFrontmatter(name: currentDoc.frontmatter.name, callCount: 0),
                            snapshot: [],
                            callDynamic: nil,
                            facts: [],
                            commitments: [],
                            links: [],
                            userNotes: currentNotes
                        )
                        try writeAtomic(renderEntityDocument(stub), to: targetURL)
                    } else {
                        try fm.removeItem(at: targetURL)
                    }
                } else {
                    try fm.removeItem(at: targetURL)
                }
            }
            affectedPaths.append(relPath)
        }

        let metaURL = try validatedFileURL(relativePath: Self.metadataFileName)
        if let prevMeta = snapshot.previousMetadata {
            try saveMetadata(prevMeta)
        } else if fm.fileExists(atPath: metaURL.path) {
            try fm.removeItem(at: metaURL)
        }

        if fm.fileExists(atPath: undoURL.path) {
            try fm.removeItem(at: undoURL)
        }

        entityIndexCache = nil
        return affectedPaths
    }

    // MARK: - Deterministic Compaction

    /// Deterministically compacts the vault: prunes resolved commitments and open commitments older than
    /// `staleCommitmentDays` (45d), removes duplicate facts/links, drops invalid URLs, enforces managed-section
    /// char budgets while preserving `## Your Notes` verbatim, and resets `callsSinceCompaction` to 0.
    @discardableResult
    public func compactDeterministic(now: Date = Date()) throws -> MemoryCompactionResult {
        var filesCompacted = 0
        var staleCommitmentsPruned = 0
        var duplicateFactsRemoved = 0
        var bytesSaved = 0

        let cutoffDate = Calendar(identifier: .gregorian).date(
            byAdding: .day,
            value: -Self.staleCommitmentDays,
            to: now
        ) ?? now.addingTimeInterval(-Double(Self.staleCommitmentDays) * 86_400)

        var meta = loadMetadata() ?? VaultMetadata()

        // 1. Compact MEMORY.md
        if let rawHot = readRawFile(relativePath: Self.memoryFileName) {
            let beforeBytes = rawHot.utf8.count
            var doc = Self.parseHotMemory(rawHot)

            let beforeFacts = doc.userSnapshot.count
            doc.userSnapshot = Self.deduplicateFacts(doc.userSnapshot)
            duplicateFactsRemoved += max(0, beforeFacts - doc.userSnapshot.count)

            doc.objections = Self.deduplicateObjections(doc.objections)
            doc.keyLinks = Self.deduplicateLinks(doc.keyLinks)

            if meta.totalTipsShown > 0 || !meta.pinnedKindCounts.isEmpty || !meta.dismissedKindCounts.isEmpty || meta.manualQuestionCount > 0 {
                doc.coachingPreferences = Self.computeCoachingPreferences(from: meta)
            }

            let compacted = renderHotMemory(doc)
            if compacted != rawHot {
                let url = try validatedFileURL(relativePath: Self.memoryFileName)
                try writeAtomic(compacted, to: url)
                filesCompacted += 1
                bytesSaved += max(0, beforeBytes - compacted.utf8.count)
            }
        }

        // 2. Compact all entity files
        for kind in MemoryEntityKind.allCases {
            for relPath in listMarkdownRelativePaths(inFolder: kind.folderName) {
                guard let raw = readRawFile(relativePath: relPath) else { continue }
                let beforeBytes = raw.utf8.count
                var doc = Self.parseEntityDocument(raw, fallbackName: Self.fallbackName(fromRelativePath: relPath))

                // Deduplicate snapshot bullets
                var seenSnapshot = Set<String>()
                doc.snapshot = doc.snapshot.filter { seenSnapshot.insert(Self.normalizeFactComparisonKey($0)).inserted }

                // Deduplicate facts
                let beforeFacts = doc.facts.count
                doc.facts = Self.deduplicateFacts(doc.facts)
                duplicateFactsRemoved += max(0, beforeFacts - doc.facts.count)

                // Prune resolved commitments and stale open commitments (> staleCommitmentDays)
                var keptCommitments: [CommitmentItem] = []
                var seenCommitments = Set<String>()
                for item in doc.commitments {
                    if item.isResolved {
                        staleCommitmentsPruned += 1
                        continue
                    }
                    if let dateStr = item.date,
                       let parsedDate = Self.parseISODate(dateStr),
                       parsedDate < cutoffDate {
                        staleCommitmentsPruned += 1
                        continue
                    }
                    let dedupeKey = Self.normalizeFactComparisonKey("\(item.owner):\(item.text)")
                    if seenCommitments.insert(dedupeKey).inserted {
                        keptCommitments.append(item)
                    } else {
                        duplicateFactsRemoved += 1
                    }
                }
                doc.commitments = keptCommitments

                // Deduplicate and sanitize links
                doc.links = Self.deduplicateLinks(doc.links)

                // Deduplicate frontmatter lists
                doc.frontmatter.emails = Self.dedupeLowercased(doc.frontmatter.emails)
                doc.frontmatter.domains = Self.dedupeLowercased(doc.frontmatter.domains)
                doc.frontmatter.aliases = Self.dedupePreservingCase(doc.frontmatter.aliases)

                let compacted = renderEntityDocument(doc)
                if compacted != raw {
                    let url = try validatedFileURL(relativePath: relPath)
                    try writeAtomic(compacted, to: url)
                    filesCompacted += 1
                    bytesSaved += max(0, beforeBytes - compacted.utf8.count)
                }
            }
        }

        // 3. Compact vocabulary.md
        if let rawVocab = readRawFile(relativePath: Self.vocabularyFileName) {
            let beforeBytes = rawVocab.utf8.count
            let terms = VocabularyHelper.normalize(Self.parseVocabulary(from: rawVocab), limit: Self.maxStoredVocabularyTerms)
            let compacted = renderVocabulary(terms)
            if compacted != rawVocab {
                let url = try validatedFileURL(relativePath: Self.vocabularyFileName)
                try writeAtomic(compacted, to: url)
                filesCompacted += 1
                bytesSaved += max(0, beforeBytes - compacted.utf8.count)
            }
        }

        // 4. Reset compaction counter
        if FileManager.default.fileExists(atPath: rootURL.path) {
            meta.callsSinceCompaction = 0
            meta.lastCompactedAt = now
            try saveMetadata(meta)
        }

        entityIndexCache = nil

        return MemoryCompactionResult(
            filesCompacted: filesCompacted,
            staleCommitmentsPruned: staleCommitmentsPruned,
            duplicateFactsRemoved: duplicateFactsRemoved,
            bytesSaved: bytesSaved
        )
    }

    // MARK: - Vault Stats

    public func vaultStats() -> MemoryVaultStats {
        let fm = FileManager.default
        let memoryPath = rootURL.appendingPathComponent(Self.memoryFileName).path
        let vocabPath = rootURL.appendingPathComponent(Self.vocabularyFileName).path
        let undoPath = rootURL.appendingPathComponent(Self.undoFileName).path

        let peoplePaths = listMarkdownRelativePaths(inFolder: MemoryEntityKind.person.folderName)
        let orgsPaths = listMarkdownRelativePaths(inFolder: MemoryEntityKind.org.folderName)
        let topicsPaths = listMarkdownRelativePaths(inFolder: MemoryEntityKind.topic.folderName)

        let memoryExists = fm.fileExists(atPath: memoryPath)
        let exists = memoryExists || !peoplePaths.isEmpty || !orgsPaths.isEmpty || !topicsPaths.isEmpty

        var totalBytes = 0
        func addFileSize(_ path: String) {
            if let attrs = try? fm.attributesOfItem(atPath: path),
               let size = attrs[.size] as? NSNumber {
                totalBytes += size.intValue
            }
        }
        addFileSize(memoryPath)
        addFileSize(vocabPath)
        for rel in peoplePaths + orgsPaths + topicsPaths {
            addFileSize(rootURL.appendingPathComponent(rel).path)
        }

        let vocabCount = loadLearnedVocabulary(limit: Self.maxStoredVocabularyTerms).count
        let meta = loadMetadata()

        let lastUpdated: Date? = meta?.lastUpdatedAt ?? {
            guard let attrs = try? fm.attributesOfItem(atPath: memoryPath) else { return nil }
            return attrs[.modificationDate] as? Date
        }()

        return MemoryVaultStats(
            directoryPath: directoryPath,
            memoryFilePath: memoryPath,
            exists: exists,
            peopleCount: peoplePaths.count,
            orgsCount: orgsPaths.count,
            topicsCount: topicsPaths.count,
            vocabularyCount: vocabCount,
            totalCallsRecorded: meta?.totalCallsRecorded ?? 0,
            callsSinceCompaction: meta?.callsSinceCompaction ?? 0,
            totalBytes: totalBytes,
            lastUpdatedAt: lastUpdated,
            canUndoLastUpdate: fm.fileExists(atPath: undoPath)
        )
    }

    // MARK: - File I/O Helpers

    private func ensureDirectoriesExist() throws {
        let fm = FileManager.default
        try fm.createDirectory(at: rootURL, withIntermediateDirectories: true)
        for kind in MemoryEntityKind.allCases {
            let sub = rootURL.appendingPathComponent(kind.folderName, isDirectory: true)
            try fm.createDirectory(at: sub, withIntermediateDirectories: true)
        }
    }

    private func readRawFile(relativePath: String) -> String? {
        guard let url = try? validatedFileURL(relativePath: relativePath) else { return nil }
        guard FileManager.default.fileExists(atPath: url.path) else { return nil }
        return try? String(contentsOf: url, encoding: .utf8)
    }

    private func writeAtomic(_ content: String, to url: URL) throws {
        let parent = url.deletingLastPathComponent()
        try FileManager.default.createDirectory(at: parent, withIntermediateDirectories: true)
        try Data(content.utf8).write(to: url, options: .atomic)
    }

    private func writeJSONAtomic<T: Encodable>(_ value: T, to url: URL) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        encoder.dateEncodingStrategy = .iso8601
        let data = try encoder.encode(value)
        let parent = url.deletingLastPathComponent()
        try FileManager.default.createDirectory(at: parent, withIntermediateDirectories: true)
        try data.write(to: url, options: .atomic)
    }

    private func loadMetadata() -> VaultMetadata? {
        guard let url = try? validatedFileURL(relativePath: Self.metadataFileName),
              FileManager.default.fileExists(atPath: url.path),
              let data = try? Data(contentsOf: url) else {
            return nil
        }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return try? decoder.decode(VaultMetadata.self, from: data)
    }

    private func saveMetadata(_ meta: VaultMetadata) throws {
        let url = try validatedFileURL(relativePath: Self.metadataFileName)
        try writeJSONAtomic(meta, to: url)
    }

    private func listMarkdownRelativePaths(inFolder folder: String) -> [String] {
        let dirURL = rootURL.appendingPathComponent(folder, isDirectory: true)
        guard let entries = try? FileManager.default.contentsOfDirectory(atPath: dirURL.path) else {
            return []
        }
        return entries
            .filter { $0.hasSuffix(".md") && !$0.hasPrefix(".") }
            .sorted()
            .map { "\(folder)/\($0)" }
    }

    private func computeEntityIndexSignature() -> String {
        let fm = FileManager.default
        var parts: [String] = []
        let keys: Set<URLResourceKey> = [.contentModificationDateKey, .fileSizeKey]
        for kind in MemoryEntityKind.allCases {
            let dirURL = rootURL.appendingPathComponent(kind.folderName, isDirectory: true)
            guard let urls = try? fm.contentsOfDirectory(
                at: dirURL,
                includingPropertiesForKeys: Array(keys),
                options: [.skipsHiddenFiles]
            ) else {
                parts.append("\(kind.folderName):missing")
                continue
            }
            let mdURLs = urls
                .filter { $0.pathExtension.lowercased() == "md" }
                .sorted { $0.lastPathComponent < $1.lastPathComponent }
            for fileURL in mdURLs {
                let vals = try? fileURL.resourceValues(forKeys: keys)
                let mtime = vals?.contentModificationDate?.timeIntervalSince1970 ?? 0
                let size = vals?.fileSize ?? 0
                parts.append("\(kind.folderName)/\(fileURL.lastPathComponent):\(Int64(mtime * 1000)):\(size)")
            }
        }
        return parts.joined(separator: "|")
    }

    private func loadAllIndexedEntities() -> [IndexedEntity] {
        let signature = computeEntityIndexSignature()
        if let cached = entityIndexCache, cached.signature == signature {
            return cached.entities
        }

        var results: [IndexedEntity] = []
        for kind in MemoryEntityKind.allCases {
            for relPath in listMarkdownRelativePaths(inFolder: kind.folderName) {
                guard let raw = readRawFile(relativePath: relPath) else { continue }
                let (parsedFM, body) = Self.parseFrontmatter(from: raw)
                var fm = parsedFM ?? MemoryFrontmatter(name: Self.fallbackName(fromRelativePath: relPath))
                if fm.name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    fm.name = Self.fallbackName(fromRelativePath: relPath)
                }
                let slug = String(relPath.dropFirst(kind.folderName.count + 1).dropLast(3))
                let key = "\(kind.folderName)/\(slug)"
                let vocab = Self.extractVocabularyTerms(from: fm)
                results.append(IndexedEntity(
                    key: key,
                    kind: kind,
                    relativePath: relPath,
                    frontmatter: fm,
                    body: body,
                    rawContent: raw,
                    vocabularyTerms: vocab
                ))
            }
        }
        entityIndexCache = EntityIndexCache(signature: signature, entities: results)
        return results
    }

    // MARK: - Entity Identity Resolution & Attribution

    private static func isEntityRelativePath(_ relativePath: String) -> Bool {
        MemoryEntityKind.allCases.contains { relativePath.hasPrefix("\($0.folderName)/") }
    }

    /// Resolves an incoming `MemoryEntityUpdate` against existing vault entities and staged updates
    /// by email, domain, exact name/alias, or unambiguous first name, and disambiguates same-name
    /// collisions across different organizations via `<name>-<org>.md`.
    private func resolveTargetEntityPath(
        for update: MemoryEntityUpdate,
        cleanedName: String,
        existingIndexed: [IndexedEntity],
        stagedEntities: [String: (kind: MemoryEntityKind, doc: EntityDocument, existingRaw: String?, isNew: Bool)]
    ) -> String {
        let incomingEmails = Set(
            (update.emails ?? [])
                .map { $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }
                .filter { $0.contains("@") && !$0.contains(" ") }
        )
        let incomingDomains = Set(
            (update.domains ?? [])
                .map { $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }
                .filter { $0.contains(".") && !$0.contains(" ") && !$0.contains("/") }
        )
        let incomingOrg = update.org.map { Self.normalizePhrase($0) } ?? ""
        let incomingNameNorm = Self.normalizePhrase(cleanedName)
        let incomingAliasesNorm = Set((update.aliases ?? []).map { Self.normalizePhrase($0) }.filter { !$0.isEmpty })

        // Build unified candidate list (existing + already staged in this patch) for the same kind
        var candidates: [(relativePath: String, fm: MemoryFrontmatter)] = []
        var seenPaths = Set<String>()
        for (path, staged) in stagedEntities where staged.kind == update.kind {
            seenPaths.insert(path)
            candidates.append((path, staged.doc.frontmatter))
        }
        for indexed in existingIndexed where indexed.kind == update.kind && !seenPaths.contains(indexed.relativePath) {
            candidates.append((indexed.relativePath, indexed.frontmatter))
        }

        func orgsConflict(_ existingOrgRaw: String?) -> Bool {
            guard !incomingOrg.isEmpty,
                  let existingOrgRaw,
                  !existingOrgRaw.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
                return false
            }
            let existingNorm = Self.normalizePhrase(existingOrgRaw)
            guard !existingNorm.isEmpty else { return false }
            if existingNorm == incomingOrg { return false }
            if existingNorm.contains(incomingOrg) || incomingOrg.contains(existingNorm) { return false }
            return true
        }

        // 1. Exact email match (strongest person identifier)
        if !incomingEmails.isEmpty {
            if let match = candidates.first(where: { cand in
                !incomingEmails.isDisjoint(with: Set(cand.fm.emails.map { $0.lowercased() }))
            }) {
                return match.relativePath
            }
        }

        // 2. Exact domain match (strongest org identifier)
        if update.kind == .org && !incomingDomains.isEmpty {
            if let match = candidates.first(where: { cand in
                !incomingDomains.isDisjoint(with: Set(cand.fm.domains.map { $0.lowercased() }))
            }) {
                return match.relativePath
            }
        }

        // 3. Exact name or alias match (respecting org collision disambiguation)
        var hadOrgCollisionOnCanonicalName = false
        for cand in candidates {
            let candNameNorm = Self.normalizePhrase(cand.fm.name)
            let candAliasesNorm = Set(cand.fm.aliases.map { Self.normalizePhrase($0) }.filter { !$0.isEmpty })
            let nameMatches = (!incomingNameNorm.isEmpty && (candNameNorm == incomingNameNorm || candAliasesNorm.contains(incomingNameNorm)))
                || (!candNameNorm.isEmpty && incomingAliasesNorm.contains(candNameNorm))
            guard nameMatches else { continue }

            if orgsConflict(cand.fm.org) {
                hadOrgCollisionOnCanonicalName = true
                continue
            }
            return cand.relativePath
        }

        // 4. Unambiguous single-word first-name match (e.g. "Priya" -> existing "Priya Nair")
        if update.kind == .person {
            let incomingTokens = Self.alphaTokens(incomingNameNorm)
            if incomingTokens.count == 1, let single = incomingTokens.first, single.count >= 3 {
                let firstNameMatches = candidates.filter { cand in
                    guard !orgsConflict(cand.fm.org) else { return false }
                    let candTokens = Self.alphaTokens(Self.normalizePhrase(cand.fm.name))
                    return candTokens.first == single
                }
                if firstNameMatches.count == 1 {
                    return firstNameMatches[0].relativePath
                }
            }
        }

        // 5. Default slug — disambiguate with org if canonical slug collides with another person/org
        let defaultPath = Self.entityRelativePath(kind: update.kind, name: cleanedName)
        if hadOrgCollisionOnCanonicalName,
           let rawOrg = update.org.map({ Self.sanitizeMarkdownBulletValue($0) }),
           !rawOrg.isEmpty {
            return "\(update.kind.folderName)/\(Self.slugify("\(cleanedName) \(rawOrg)")).md"
        }
        return defaultPath
    }

    private static func attributeRemoteFactIfNeeded(
        _ fact: String,
        sourceSpeaker: String?,
        entityKind: MemoryEntityKind,
        entityName: String
    ) -> String {
        guard let speaker = sourceSpeaker?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(),
              speaker == "remote" else {
            return fact
        }
        let lowered = fact.lowercased()
        if lowered.contains("(per ") || lowered.hasPrefix("per ") {
            return fact
        }
        let label = entityKind == .person && !entityName.isEmpty ? entityName : "Remote"
        return "\(fact) (per \(label))"
    }

    // MARK: - Markdown Rendering & Budget Enforcement

    private func makeInitialHotMemory(userDisplayName: String, userContext: String) -> HotMemoryDocument {
        let titleName = userDisplayName.trimmingCharacters(in: .whitespacesAndNewlines)
        let title = titleName.isEmpty ? "# Cue Memory" : "# Cue Memory — \(titleName)"
        var snapshot: [DatedFact] = []
        let cleanedContext = Self.sanitizeSingleLineFact(userContext)
        if !cleanedContext.isEmpty {
            snapshot.append(DatedFact(date: nil, text: cleanedContext))
        }
        return HotMemoryDocument(
            title: title,
            userSnapshot: snapshot,
            coachingPreferences: [],
            objections: [],
            keyLinks: [],
            userNotes: nil
        )
    }

    private func renderHotMemory(_ doc: HotMemoryDocument) -> String {
        let userNotesBlock = Self.formatUserNotesFooter(doc.userNotes)
        let managedBudget = Self.fixedManagedBudget(totalBudget: Self.maxHotMemoryChars)

        var working = doc
        var managed = Self.assembleHotManagedMarkdown(working)

        // Progressively shed oldest lower-priority managed items until within fixed managed budget (never touching Your Notes)
        while managed.count > managedBudget {
            if !working.keyLinks.isEmpty {
                working.keyLinks.removeFirst()
            } else if !working.objections.isEmpty {
                working.objections.removeFirst()
            } else if working.userSnapshot.count > 1 {
                working.userSnapshot.removeFirst()
            } else if working.coachingPreferences.count > 1 {
                working.coachingPreferences.removeLast()
            } else {
                managed = Self.truncatePreservingNewlines(managed, maxChars: managedBudget)
                break
            }
            managed = Self.assembleHotManagedMarkdown(working)
        }

        return managed + userNotesBlock
    }

    private static func assembleHotManagedMarkdown(_ doc: HotMemoryDocument) -> String {
        var sections: [String] = [doc.title]

        if !doc.userSnapshot.isEmpty {
            sections.append("## User & Company Snapshot\n" + doc.userSnapshot.map(\.rendered).joined(separator: "\n"))
        } else {
            sections.append("## User & Company Snapshot")
        }

        if !doc.coachingPreferences.isEmpty {
            sections.append("## Coaching Preferences\n" + doc.coachingPreferences.map { "- \($0)" }.joined(separator: "\n"))
        } else {
            sections.append("## Coaching Preferences")
        }

        if !doc.objections.isEmpty {
            sections.append("## Recurring Objections & Prepared Answers\n" + doc.objections.map(\.rendered).joined(separator: "\n"))
        }

        if !doc.keyLinks.isEmpty {
            sections.append("## Key Links\n" + doc.keyLinks.map(\.rendered).joined(separator: "\n"))
        }

        return sections.joined(separator: "\n\n")
    }

    private func renderEntityDocument(_ doc: EntityDocument) -> String {
        let userNotesBlock = Self.formatUserNotesFooter(doc.userNotes)
        let managedBudget = Self.fixedManagedBudget(totalBudget: Self.maxEntityFileChars)

        var working = doc
        var managed = Self.assembleEntityManagedMarkdown(working)

        // Progressively shed oldest lower-priority managed items until within fixed managed budget.
        // Never depend on `## Your Notes` length and NEVER drop open commitments silently —
        // prompt-time digest truncation enforces token caps without losing commitments on disk.
        while managed.count > managedBudget {
            if !working.links.isEmpty {
                working.links.removeFirst()
            } else if let resolvedIdx = working.commitments.firstIndex(where: \.isResolved) {
                working.commitments.remove(at: resolvedIdx)
            } else if working.facts.count > 1 {
                working.facts.removeFirst()
            } else if working.snapshot.count > 1 {
                working.snapshot.removeFirst()
            } else if working.callDynamic != nil {
                working.callDynamic = nil
            } else if working.commitments.contains(where: { !$0.isResolved }) {
                // Preserve all open commitments intact rather than truncating or deleting them
                break
            } else {
                // Keep YAML frontmatter intact while truncating the body tail cleanly
                let fmText = Self.serializeFrontmatter(working.frontmatter)
                let remaining = max(0, managedBudget - fmText.count - 2)
                if remaining > 0 {
                    let bodyOnly = Self.assembleEntityBodyMarkdown(working)
                    managed = fmText + "\n\n" + Self.truncatePreservingNewlines(bodyOnly, maxChars: remaining)
                } else {
                    managed = Self.truncatePreservingNewlines(managed, maxChars: managedBudget)
                }
                break
            }
            managed = Self.assembleEntityManagedMarkdown(working)
        }

        return managed + userNotesBlock
    }

    private static func assembleEntityManagedMarkdown(_ doc: EntityDocument) -> String {
        let fmText = serializeFrontmatter(doc.frontmatter)
        let body = assembleEntityBodyMarkdown(doc)
        return fmText + "\n\n" + body
    }

    private static func assembleEntityBodyMarkdown(_ doc: EntityDocument) -> String {
        var sections: [String] = ["# \(doc.frontmatter.name)"]

        if !doc.snapshot.isEmpty {
            sections.append("## Snapshot\n" + doc.snapshot.map { "- \($0)" }.joined(separator: "\n"))
        }

        if let dynamic = doc.callDynamic, !dynamic.isEmpty {
            sections.append("## Call Dynamic\n- \(dynamic)")
        }

        if !doc.facts.isEmpty {
            sections.append("## Key Facts\n" + doc.facts.map(\.rendered).joined(separator: "\n"))
        }

        if !doc.commitments.isEmpty {
            sections.append("## Open Commitments\n" + doc.commitments.map(\.rendered).joined(separator: "\n"))
        }

        if !doc.links.isEmpty {
            sections.append("## Links\n" + doc.links.map(\.rendered).joined(separator: "\n"))
        }

        return sections.joined(separator: "\n\n")
    }

    private static func formatUserNotesFooter(_ userNotes: String?) -> String {
        if let userNotes {
            let trimmedTail = userNotes.hasSuffix("\n") ? userNotes : (userNotes + "\n")
            return "\n\n\(userNotesHeading)\n\(trimmedTail)"
        }
        return "\n\n\(userNotesHeading)\n"
    }

    /// Fixed budget for Cue-managed sections that never shrinks when a user adds long notes
    /// inside `## Your Notes`. Guarantees total file size <= `totalBudget` when `## Your Notes` is empty.
    private static func fixedManagedBudget(totalBudget: Int) -> Int {
        let emptyFooterOverhead = formatUserNotesFooter(nil).count
        return max(200, totalBudget - emptyFooterOverhead)
    }

    private func renderVocabulary(_ terms: [String]) -> String {
        var lines: [String] = ["# Learned Vocabulary"]
        if !terms.isEmpty {
            lines.append("")
            for term in terms {
                lines.append("- \(term)")
            }
        }
        return lines.joined(separator: "\n") + "\n"
    }

    // MARK: - Markdown Parsing (Preserving `## Your Notes` Verbatim)

    private static func parseHotMemory(_ raw: String) -> HotMemoryDocument {
        let (title, sections, userNotes) = splitManagedSections(body: raw, managedHeadings: hotManagedHeadings)
        let resolvedTitle = title ?? "# Cue Memory"

        let snapshotLines = sections["## User & Company Snapshot"] ?? ""
        let prefsLines = sections["## Coaching Preferences"] ?? ""
        let objectionsLines = sections["## Recurring Objections & Prepared Answers"] ?? ""
        let linksLines = sections["## Key Links"] ?? ""

        return HotMemoryDocument(
            title: resolvedTitle,
            userSnapshot: parseDatedFacts(from: snapshotLines),
            coachingPreferences: parsePlainBullets(from: prefsLines),
            objections: parseObjections(from: objectionsLines),
            keyLinks: parseLinks(from: linksLines),
            userNotes: userNotes
        )
    }

    private static func parseEntityDocument(_ raw: String, fallbackName: String) -> EntityDocument {
        let (parsedFM, body) = parseFrontmatter(from: raw)
        var fm = parsedFM ?? MemoryFrontmatter(name: fallbackName)
        let (title, sections, userNotes) = splitManagedSections(body: body, managedHeadings: entityManagedHeadings)

        if fm.name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            if let title, title.hasPrefix("# ") {
                fm.name = String(title.dropFirst(2)).trimmingCharacters(in: .whitespacesAndNewlines)
            } else {
                fm.name = fallbackName
            }
        }

        let snapshot = parsePlainBullets(from: sections["## Snapshot"] ?? "")
        let dynamicBullets = parsePlainBullets(from: sections["## Call Dynamic"] ?? "")
        let callDynamic = dynamicBullets.first.map { sanitizeMarkdownBulletValue($0) }.flatMap { $0.isEmpty ? nil : $0 }
        let facts = parseDatedFacts(from: sections["## Key Facts"] ?? "")
        let commitments = parseCommitments(from: sections["## Open Commitments"] ?? "")
        let links = parseLinks(from: sections["## Links"] ?? "")

        return EntityDocument(
            frontmatter: fm,
            snapshot: snapshot,
            callDynamic: callDynamic,
            facts: facts,
            commitments: commitments,
            links: links,
            userNotes: userNotes
        )
    }

    /// Splits a Markdown document into an optional `# Title`, Cue-managed `## ` sections, and
    /// verbatim `## Your Notes` content. Anything inside `## Your Notes` (including `###` subheadings,
    /// custom `##` sub-sections, code blocks, checklists, and blank lines) is preserved verbatim.
    /// Any user-authored content written outside `## Your Notes` (such as text under `# Title` or
    /// custom unrecognized `##` sections) ends the active managed section and is preserved by moving
    /// it into `## Your Notes` rather than discarding or mis-parsing it.
    private static func splitManagedSections(
        body: String,
        managedHeadings: [String]
    ) -> (title: String?, sections: [String: String], userNotes: String?) {
        let normalized = normalizeNewlines(body)
        let lines = normalized.components(separatedBy: "\n")

        let managedLookup = Dictionary(uniqueKeysWithValues: managedHeadings.map { ($0.lowercased(), $0) })

        var title: String?
        var sections: [String: [String]] = [:]
        var activeHeading: String?
        var inUserNotes = false
        var inUnrecognizedSection = false
        var sawUserNotesHeading = false
        var userNotesLines: [String] = []
        var strayLines: [String] = []

        for line in lines {
            if inUserNotes {
                userNotesLines.append(line)
                continue
            }

            let trimmed = line.trimmingCharacters(in: .whitespaces)
            let lowered = trimmed.lowercased()

            if lowered == userNotesHeading.lowercased() {
                inUserNotes = true
                inUnrecognizedSection = false
                sawUserNotesHeading = true
                activeHeading = nil
                continue
            }

            if let canonicalManaged = managedLookup[lowered] {
                activeHeading = canonicalManaged
                inUnrecognizedSection = false
                if sections[canonicalManaged] == nil {
                    sections[canonicalManaged] = []
                }
                continue
            }

            // Any unrecognized `##` heading terminates the active managed section and is preserved
            if trimmed.hasPrefix("## ") {
                activeHeading = nil
                inUnrecognizedSection = true
                if !strayLines.isEmpty && strayLines.last != "" {
                    strayLines.append("")
                }
                strayLines.append(line)
                continue
            }

            if inUnrecognizedSection {
                strayLines.append(line)
                continue
            }

            if activeHeading == nil {
                if title == nil && trimmed.hasPrefix("# ") {
                    title = trimmed
                } else if !trimmed.isEmpty || !strayLines.isEmpty {
                    strayLines.append(line)
                }
                continue
            }

            if let heading = activeHeading {
                sections[heading, default: []].append(line)
            }
        }

        let joinedSections = sections.mapValues { $0.joined(separator: "\n").trimmingCharacters(in: .whitespacesAndNewlines) }

        let existingUserNotes: String?
        if sawUserNotesHeading {
            // Drop the single trailing empty string created by splitting a file ending in "\n"
            var rawLines = userNotesLines
            if rawLines.last == "" {
                rawLines.removeLast()
            }
            let joined = rawLines.joined(separator: "\n")
            existingUserNotes = joined.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? nil : joined
        } else {
            existingUserNotes = nil
        }

        // Trim leading/trailing blank lines from preserved stray/unrecognized user content
        while strayLines.first?.trimmingCharacters(in: .whitespaces).isEmpty == true {
            strayLines.removeFirst()
        }
        while strayLines.last?.trimmingCharacters(in: .whitespaces).isEmpty == true {
            strayLines.removeLast()
        }
        let strayBlock = strayLines.joined(separator: "\n")

        let mergedUserNotes: String?
        if strayBlock.isEmpty {
            mergedUserNotes = existingUserNotes
        } else if let existingUserNotes {
            mergedUserNotes = "\(strayBlock)\n\n\(existingUserNotes)"
        } else {
            mergedUserNotes = strayBlock
        }

        return (title, joinedSections, mergedUserNotes)
    }

    private static func parsePlainBullets(from section: String) -> [String] {
        var items: [String] = []
        for rawLine in section.components(separatedBy: "\n") {
            let trimmed = rawLine.trimmingCharacters(in: .whitespaces)
            guard !trimmed.isEmpty else { continue }
            let text: String
            if trimmed.hasPrefix("- ") || trimmed.hasPrefix("* ") {
                text = String(trimmed.dropFirst(2)).trimmingCharacters(in: .whitespaces)
            } else {
                text = trimmed
            }
            if !text.isEmpty {
                items.append(text)
            }
        }
        return items
    }

    private static func parseDatedFacts(from section: String) -> [DatedFact] {
        var results: [DatedFact] = []
        for line in parsePlainBullets(from: section) {
            let (date, text) = extractLeadingDate(from: line)
            let cleaned = text.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !cleaned.isEmpty else { continue }
            results.append(DatedFact(date: date, text: cleaned))
        }
        return results
    }

    private static func parseCommitments(from section: String) -> [CommitmentItem] {
        var results: [CommitmentItem] = []
        for rawLine in section.components(separatedBy: "\n") {
            var trimmed = rawLine.trimmingCharacters(in: .whitespaces)
            guard !trimmed.isEmpty else { continue }
            if trimmed.hasPrefix("- ") || trimmed.hasPrefix("* ") {
                trimmed = String(trimmed.dropFirst(2)).trimmingCharacters(in: .whitespaces)
            }

            var isResolved = false
            if trimmed.hasPrefix("[x] ") || trimmed.hasPrefix("[X] ") {
                isResolved = true
                trimmed = String(trimmed.dropFirst(4)).trimmingCharacters(in: .whitespaces)
            } else if trimmed.hasPrefix("[ ] ") {
                isResolved = false
                trimmed = String(trimmed.dropFirst(4)).trimmingCharacters(in: .whitespaces)
            }

            let (date, remainder) = extractLeadingDate(from: trimmed)
            var owner = ""
            var text = remainder.trimmingCharacters(in: .whitespacesAndNewlines)

            if let parsed = MemoryCommitmentUpdate.parseExplicitOwnerPrefix(text) {
                owner = parsed.owner
                text = parsed.text
            }

            guard !text.isEmpty else { continue }
            results.append(CommitmentItem(isResolved: isResolved, date: date, owner: owner, text: text))
        }
        return results
    }

    private static func parseObjections(from section: String) -> [ObjectionItem] {
        var results: [ObjectionItem] = []
        for line in parsePlainBullets(from: section) {
            if let rangeA = line.range(of: " — **A:** ") {
                var qPart = String(line[..<rangeA.lowerBound]).trimmingCharacters(in: .whitespaces)
                if qPart.hasPrefix("**Q:** ") {
                    qPart = String(qPart.dropFirst(7)).trimmingCharacters(in: .whitespaces)
                }
                var aPart = String(line[rangeA.upperBound...]).trimmingCharacters(in: .whitespaces)
                var context: String?
                if aPart.hasSuffix(")"), let openParen = aPart.lastIndex(of: "(") {
                    let prefix = String(aPart[..<openParen]).trimmingCharacters(in: .whitespaces)
                    let inside = String(aPart[aPart.index(after: openParen)..<aPart.index(before: aPart.endIndex)])
                        .trimmingCharacters(in: .whitespaces)
                    if !prefix.isEmpty && !inside.isEmpty {
                        aPart = prefix
                        context = inside
                    }
                }
                if !qPart.isEmpty && !aPart.isEmpty {
                    results.append(ObjectionItem(question: qPart, answer: aPart, context: context))
                }
            }
        }
        return results
    }

    private static func parseLinks(from section: String) -> [SafeLinkItem] {
        var results: [SafeLinkItem] = []
        guard let regex = try? NSRegularExpression(pattern: #"^\[([^\]]+)\]\(([^)]+)\)$"#) else {
            return []
        }
        for line in parsePlainBullets(from: section) {
            let ns = line as NSString
            let fullRange = NSRange(location: 0, length: ns.length)
            if let match = regex.firstMatch(in: line, range: fullRange), match.numberOfRanges == 3 {
                let label = ns.substring(with: match.range(at: 1))
                let url = ns.substring(with: match.range(at: 2))
                if let safe = validateLink(MemoryLinkEntry(label: label, url: url)) {
                    results.append(safe)
                }
            }
        }
        return results
    }

    private static func parseVocabulary(from raw: String) -> [String] {
        var terms: [String] = []
        for line in normalizeNewlines(raw).components(separatedBy: "\n") {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            guard !trimmed.isEmpty, !trimmed.hasPrefix("#"), !trimmed.hasPrefix("<!--") else { continue }
            let term: String
            if trimmed.hasPrefix("- ") || trimmed.hasPrefix("* ") {
                term = String(trimmed.dropFirst(2)).trimmingCharacters(in: .whitespaces)
            } else {
                term = trimmed
            }
            if !term.isEmpty {
                terms.append(term)
            }
        }
        return terms
    }

    // MARK: - Fact, Commitment, Link, & Coaching Preference Merging

    private static func applyFactUpdate(
        _ facts: inout [DatedFact],
        fact: String,
        supersedes: String?,
        isoDate: String
    ) -> Bool {
        let (_, strippedFact) = extractLeadingDate(from: fact)
        let cleanFact = sanitizeMarkdownBulletValue(strippedFact)
        guard !cleanFact.isEmpty else { return false }

        if let rawSupersedes = supersedes?.trimmingCharacters(in: .whitespacesAndNewlines),
           !rawSupersedes.isEmpty,
           let bestIdx = bestSupersededFactIndex(in: facts, query: rawSupersedes) {
            // Remove at most ONE fact (the single highest-scoring word-boundary match)
            facts.remove(at: bestIdx)
        }

        let newKey = normalizeFactComparisonKey(cleanFact)
        if let idx = facts.firstIndex(where: { normalizeFactComparisonKey($0.text) == newKey }) {
            let updated = DatedFact(date: isoDate, text: cleanFact)
            if facts[idx] != updated {
                facts[idx] = updated
                return true
            }
            return false
        }

        facts.append(DatedFact(date: isoDate, text: cleanFact))
        return true
    }

    private static func applyCommitmentUpdate(
        _ commitments: inout [CommitmentItem],
        update: MemoryCommitmentUpdate,
        isoDate: String
    ) {
        let cleanText = sanitizeMarkdownBulletValue(update.text)
        guard !cleanText.isEmpty else { return }
        let cleanOwner = sanitizeMarkdownBulletValue(update.owner)
        let isResolved = update.status?.lowercased() == "resolved"

        if let idx = matchingCommitmentIndex(in: commitments, owner: cleanOwner, text: cleanText) {
            if isResolved {
                commitments[idx].isResolved = true
            } else {
                commitments[idx].isResolved = false
                if !cleanOwner.isEmpty && commitments[idx].owner.isEmpty {
                    commitments[idx].owner = cleanOwner
                }
                // Refresh last-confirmed date whenever an open commitment is re-confirmed
                commitments[idx].date = isoDate
            }
            return
        }

        if !isResolved {
            commitments.append(CommitmentItem(
                isResolved: false,
                date: isoDate,
                owner: cleanOwner,
                text: cleanText
            ))
        }
    }

    private static func validateLink(_ entry: MemoryLinkEntry) -> SafeLinkItem? {
        let rawURL = entry.url.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !rawURL.isEmpty else { return nil }
        let cardLink = CardLink(label: entry.label, urlString: rawURL)
        guard let validated = cardLink.validatedURL else { return nil }

        let safeURLString = validated.absoluteString
            .replacingOccurrences(of: ")", with: "%29")
            .replacingOccurrences(of: " ", with: "%20")
        let cleanLabel = cardLink.label
            .replacingOccurrences(of: "[", with: "(")
            .replacingOccurrences(of: "]", with: ")")
            .components(separatedBy: .whitespacesAndNewlines)
            .filter { !$0.isEmpty }
            .joined(separator: " ")

        guard !cleanLabel.isEmpty, !safeURLString.isEmpty else { return nil }
        return SafeLinkItem(label: cleanLabel, url: safeURLString, canonicalKey: cardLink.canonicalKey)
    }

    private static func upsertLink(_ links: inout [SafeLinkItem], _ newLink: SafeLinkItem) -> Bool {
        if let idx = links.firstIndex(where: { $0.canonicalKey == newLink.canonicalKey }) {
            if links[idx] != newLink {
                links[idx] = newLink
                return true
            }
            return false
        }
        links.append(newLink)
        return true
    }

    /// Deterministically renders `## Coaching Preferences` solely from persisted aggregate HUD
    /// feedback counters (strictly allowlisted `TipKind` raw values + integers). Never interpolates
    /// transcript text, card titles, or LLM patch prose.
    private static func computeCoachingPreferences(from meta: VaultMetadata) -> [String] {
        var lines: [String] = []

        let totalPins = meta.pinnedKindCounts.values.reduce(0, +)
        let totalDismissals = meta.dismissedKindCounts.values.reduce(0, +)

        for kind in TipKind.allCases {
            let key = kind.rawValue
            let pins = meta.pinnedKindCounts[key, default: 0]
            let dismissals = meta.dismissedKindCounts[key, default: 0]

            if pins >= 2 && pins > dismissals {
                lines.append("Values \(kind.displayName) (`\(key)`) cards (\(pins) pinned vs \(dismissals) dismissed) — prioritize crisp, high-signal \(kind.displayName.lowercased()) cards.")
            } else if dismissals >= 2 && dismissals > pins {
                lines.append("Frequently dismisses \(kind.displayName) (`\(key)`) cards (\(dismissals) dismissed vs \(pins) pinned) — raise threshold and keep brief.")
            }
        }

        if totalDismissals >= 3 && totalDismissals >= totalPins * 2 {
            lines.append("Prefers a quiet, high signal-to-noise HUD (\(totalDismissals) dismissed vs \(totalPins) pinned) — stay silent unless impact is high.")
        } else if totalPins >= 3 && totalPins >= totalDismissals {
            let recordedCalls = max(1, meta.totalCallsRecorded)
            let callWord = recordedCalls == 1 ? "call" : "calls"
            lines.append("Actively engages with surfaced cards (\(totalPins) pinned across \(recordedCalls) \(callWord)) — continue surfacing verified facts and links.")
        }

        if meta.manualQuestionCount >= 2 {
            lines.append("Frequently triggers manual look-ups (\(meta.manualQuestionCount) recorded) — proactively surface supporting numbers and relevant docs.")
        }

        return lines
    }

    private static func deduplicateFacts(_ facts: [DatedFact]) -> [DatedFact] {
        // Keep the newest occurrence of any duplicate fact text
        var result: [DatedFact] = []
        var keyToIndex: [String: Int] = [:]
        for fact in facts {
            let key = normalizeFactComparisonKey(fact.text)
            guard !key.isEmpty else { continue }
            if let idx = keyToIndex[key] {
                let existingDate = result[idx].date ?? ""
                let incomingDate = fact.date ?? ""
                if incomingDate >= existingDate {
                    result[idx] = fact
                }
            } else {
                keyToIndex[key] = result.count
                result.append(fact)
            }
        }
        return result
    }

    private static func deduplicateObjections(_ items: [ObjectionItem]) -> [ObjectionItem] {
        var result: [ObjectionItem] = []
        var keyToIndex: [String: Int] = [:]
        for item in items {
            let key = normalizeFactComparisonKey(item.question)
            guard !key.isEmpty else { continue }
            if let idx = keyToIndex[key] {
                result[idx] = item
            } else {
                keyToIndex[key] = result.count
                result.append(item)
            }
        }
        return result
    }

    private static func deduplicateLinks(_ links: [SafeLinkItem]) -> [SafeLinkItem] {
        var result: [SafeLinkItem] = []
        var seen = Set<String>()
        for link in links {
            if seen.insert(link.canonicalKey).inserted {
                result.append(link)
            }
        }
        return result
    }

    // MARK: - Entity Matching & Rendering Helpers

    private static func makeMatchedEntity(from entity: IndexedEntity) -> MatchedMemoryEntity {
        MatchedMemoryEntity(
            key: entity.key,
            kind: entity.kind,
            name: entity.frontmatter.name,
            relativePath: entity.relativePath,
            content: renderCompactEntityForDigest(entity, includeUserNotes: true),
            vocabularyTerms: entity.vocabularyTerms
        )
    }

    private static func renderHydrationDigest(
        hotMemory: String,
        matchedEntities: [MatchedMemoryEntity],
        maxChars: Int
    ) -> String {
        guard maxChars > 0 else { return "" }

        var parts: [String] = []
        let trimmedHot = hotMemory.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmedHot.isEmpty {
            let hotCap = matchedEntities.isEmpty ? maxChars : min(maxHotMemoryChars, max(1_000, maxChars / 2))
            parts.append(truncatePreservingNewlines(trimmedHot, maxChars: hotCap))
        }

        if !matchedEntities.isEmpty {
            let currentLen = parts.joined(separator: "\n\n").count
            let remaining = max(0, maxChars - currentLen - 24)
            if remaining > 0 {
                let perEntityCap = max(350, remaining / matchedEntities.count)
                var entityBlocks: [String] = []
                for entity in matchedEntities {
                    let bounded = truncatePreservingNewlines(entity.content, maxChars: perEntityCap)
                    if !bounded.isEmpty {
                        entityBlocks.append(bounded)
                    }
                }
                if !entityBlocks.isEmpty {
                    parts.append("## Matched Call Entities\n" + entityBlocks.joined(separator: "\n\n"))
                }
            }
        }

        let joined = parts.joined(separator: "\n\n").trimmingCharacters(in: .whitespacesAndNewlines)
        return truncatePreservingNewlines(joined, maxChars: maxChars)
    }

    private static func renderCompactEntityForDigest(_ entity: IndexedEntity, includeUserNotes: Bool) -> String {
        let fm = entity.frontmatter
        var headerMeta: [String] = []
        if let org = fm.org, !org.isEmpty { headerMeta.append("org: \(org)") }
        if !fm.emails.isEmpty { headerMeta.append("email: \(fm.emails.prefix(2).joined(separator: ", "))") }
        if let lastCall = fm.lastCall, !lastCall.isEmpty { headerMeta.append("last_call: \(lastCall)") }
        if fm.callCount > 0 { headerMeta.append("calls: \(fm.callCount)") }

        var lines: [String] = ["### [\(entity.kind.displayLabel)] \(fm.name) (`\(entity.relativePath)`)"]
        if !headerMeta.isEmpty {
            lines.append(headerMeta.joined(separator: " | "))
        }

        var body = entity.body.trimmingCharacters(in: .whitespacesAndNewlines)
        if body.hasPrefix("# ") {
            if let nl = body.firstIndex(of: "\n") {
                body = String(body[body.index(after: nl)...]).trimmingCharacters(in: .whitespacesAndNewlines)
            } else {
                body = ""
            }
        }
        if !includeUserNotes, let notesRange = body.range(of: userNotesHeading, options: .caseInsensitive) {
            body = String(body[..<notesRange.lowerBound]).trimmingCharacters(in: .whitespacesAndNewlines)
        }
        if !body.isEmpty {
            lines.append(body)
        }
        return lines.joined(separator: "\n")
    }

    private static func extractVocabularyTerms(from fm: MemoryFrontmatter) -> [String] {
        var terms: [String] = []
        if !fm.name.isEmpty && !fm.name.contains("@") {
            terms.append(fm.name)
        }
        if let org = fm.org, !org.isEmpty {
            terms.append(org)
        }
        for alias in fm.aliases where !alias.isEmpty && !alias.contains("@") {
            terms.append(alias)
        }
        return VocabularyHelper.normalize(terms, limit: 12)
    }

    private static func scoreEntityNameMatch(queryPhrase: String, frontmatter fm: MemoryFrontmatter) -> Int {
        let queryNorm = normalizePhrase(queryPhrase)
        guard !queryNorm.isEmpty else { return 0 }
        let queryTokens = alphaTokens(queryNorm)
        guard !queryTokens.isEmpty else { return 0 }

        let candidates = [fm.name] + fm.aliases
        var best = 0

        for (idx, rawCandidate) in candidates.enumerated() {
            let candNorm = normalizePhrase(rawCandidate)
            guard !candNorm.isEmpty else { continue }
            if queryNorm == candNorm {
                best = max(best, idx == 0 ? 90 : 80)
                continue
            }

            let candTokens = alphaTokens(candNorm)
            let candCore = candTokens.filter { !genericOrgSuffixes.contains($0) }
            let effectiveCand = candCore.isEmpty ? candTokens : candCore
            let queryCore = queryTokens.filter { !genericOrgSuffixes.contains($0) }
            let effectiveQuery = queryCore.isEmpty ? queryTokens : queryCore

            guard !effectiveCand.isEmpty, !effectiveQuery.isEmpty else { continue }

            // Multi-token query: all query core tokens must match distinct candidate tokens
            // (so "Sam Rivera" never matches "Sam Chen").
            if effectiveQuery.count >= 2 {
                if allTokensMatchDistinct(shorter: effectiveQuery, longer: effectiveCand) {
                    best = max(best, idx == 0 ? 85 : 75)
                }
            } else if let singleQuery = effectiveQuery.first {
                // Single-token query (e.g. "Prya" -> "Priya Nair" or "Northwind" -> "Northwind Labs")
                if effectiveCand.count == 1, tokensMatch(singleQuery, effectiveCand[0]) {
                    best = max(best, idx == 0 ? 80 : 75)
                } else if singleQuery.count >= 4,
                          effectiveCand.contains(where: { $0.count >= 4 && tokensMatch(singleQuery, $0) }) {
                    best = max(best, 60)
                }
            }
        }
        return best
    }

    private static func scoreEntityInText(
        textLower: String,
        extractedEntities: [String],
        semanticTokens: Set<String>,
        frontmatter fm: MemoryFrontmatter,
        kind: MemoryEntityKind
    ) -> Int {
        var best = 0

        // 1. Direct case-insensitive word-boundary match for full name or aliases (length >= 4)
        for (idx, candidate) in ([fm.name] + fm.aliases).enumerated() {
            let lower = candidate.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            guard lower.count >= 4 else { continue }
            if containsWordBoundary(lower, in: textLower) {
                best = max(best, idx == 0 ? 75 : 65)
            }
        }

        // 2. Proper-noun entity phrases extracted via CallContextStore.extractEntityKeys + phonetic matching
        for extracted in extractedEntities {
            let s = scoreEntityNameMatch(queryPhrase: extracted, frontmatter: fm)
            if s > 0 {
                best = max(best, s)
            }
        }

        // 3. Semantic token fallback for topics/orgs with multi-token overlap or distinctive single token
        if best == 0 && !semanticTokens.isEmpty {
            let nameTokens = alphaTokens(normalizePhrase(fm.name))
                .filter { !genericOrgSuffixes.contains($0) && !genericTitleWords.contains($0) }
            if nameTokens.count >= 2 {
                let matched = nameTokens.filter { nTok in
                    semanticTokens.contains(where: { tokensMatch(nTok, $0) })
                }
                if matched.count == nameTokens.count {
                    best = max(best, 55)
                }
            } else if kind != .person,
                      let sole = nameTokens.first,
                      sole.count >= 5,
                      semanticTokens.contains(where: { tokensMatch(sole, $0) }) {
                best = max(best, 50)
            }
        }

        return best
    }

    private static func allTokensMatchDistinct(shorter: [String], longer: [String]) -> Bool {
        guard shorter.count <= longer.count else { return false }
        var used = Set<Int>()
        for sTok in shorter {
            guard let matchIdx = longer.indices.first(where: { !used.contains($0) && tokensMatch(sTok, longer[$0]) }) else {
                return false
            }
            used.insert(matchIdx)
        }
        return true
    }

    /// Combines `CallContextStore.areEntityTokensMatching` with safe 4-char ASR vowel-drop/typo matching
    /// (e.g. `"prya"` <-> `"priya"`) while keeping short 2–3 char tokens exact-only.
    static func tokensMatch(_ a: String, _ b: String) -> Bool {
        if a == b { return true }
        if CallContextStore.areEntityTokensMatching(a, b) {
            return true
        }
        let minLen = min(a.count, b.count)
        let maxLen = max(a.count, b.count)
        guard minLen >= 4, maxLen >= 5, abs(a.count - b.count) <= 1 else {
            return false
        }
        guard a.first == b.first, isASCIIAlpha(a), isASCIIAlpha(b) else {
            return false
        }
        return CallContextStore.levenshteinDistance(a, b) <= 1
    }

    // MARK: - Low-Level String, Date, Email, & YAML Utilities

    /// Finds the single best existing fact matching a `supersedes` query using word-boundary
    /// containment or high multi-token semantic overlap (never raw substring matches like
    /// `"seed"` matching `"seedling"`).
    private static func bestSupersededFactIndex(in facts: [DatedFact], query: String) -> Int? {
        let queryKey = normalizeFactComparisonKey(query)
        guard !queryKey.isEmpty else { return nil }
        let queryTokens = CallContextStore.semanticTokens(query)

        var bestIndex: Int?
        var bestScore = 0

        for (idx, existing) in facts.enumerated() {
            let existingKey = normalizeFactComparisonKey(existing.text)
            guard !existingKey.isEmpty else { continue }

            var score = 0
            if existingKey == queryKey {
                score = 1_000
            } else if containsWordBoundary(queryKey, in: existingKey) {
                let lengthGap = abs(existingKey.count - queryKey.count)
                score = 600 + min(200, queryKey.count * 4) - min(150, lengthGap)
            } else if existingKey.count >= 6 && containsWordBoundary(existingKey, in: queryKey) {
                let lengthGap = abs(queryKey.count - existingKey.count)
                score = 500 + min(150, existingKey.count * 3) - min(150, lengthGap)
            } else if queryTokens.count >= 2 {
                let existingTokens = CallContextStore.semanticTokens(existing.text)
                if !existingTokens.isEmpty {
                    let overlap = existingTokens.intersection(queryTokens).count
                    let coverage = Double(overlap) / Double(queryTokens.count)
                    let unionCount = existingTokens.union(queryTokens).count
                    let jaccard = unionCount > 0 ? Double(overlap) / Double(unionCount) : 0
                    if overlap >= 2 && coverage >= 0.75 && jaccard >= 0.45 {
                        score = 250 + Int(jaccard * 100) + overlap * 10
                    }
                }
            }

            if score > bestScore {
                bestScore = score
                bestIndex = idx
            }
        }
        return bestIndex
    }

    /// Strictly matches an incoming commitment update against existing commitments:
    /// requires compatible owners plus either exact normalized text or high Jaccard token similarity
    /// (`>= 0.75` with at least 3 overlapping semantic tokens), preventing distinct tasks that share
    /// boilerplate words from colliding or resolving one another.
    private static func matchingCommitmentIndex(
        in commitments: [CommitmentItem],
        owner: String,
        text: String
    ) -> Int? {
        let queryKey = normalizeFactComparisonKey(text)
        guard !queryKey.isEmpty else { return nil }
        let queryTokens = CallContextStore.semanticTokens(text)

        var bestIndex: Int?
        var bestScore = 0.0

        for (idx, existing) in commitments.enumerated() {
            let ownerCompatible = owner.isEmpty
                || existing.owner.isEmpty
                || existing.owner.caseInsensitiveCompare(owner) == .orderedSame
            guard ownerCompatible else { continue }

            let existingKey = normalizeFactComparisonKey(existing.text)
            guard !existingKey.isEmpty else { continue }

            if existingKey == queryKey {
                return idx
            }

            let existingTokens = CallContextStore.semanticTokens(existing.text)
            guard !existingTokens.isEmpty, !queryTokens.isEmpty else { continue }
            let overlap = existingTokens.intersection(queryTokens).count
            let unionCount = existingTokens.union(queryTokens).count
            let jaccard = unionCount > 0 ? Double(overlap) / Double(unionCount) : 0.0

            if overlap >= 3 && jaccard >= 0.75 && jaccard > bestScore {
                bestScore = jaccard
                bestIndex = idx
            }
        }

        return bestIndex
    }

    private static func normalizeFactComparisonKey(_ text: String) -> String {
        text.lowercased()
            .components(separatedBy: CharacterSet.alphanumerics.inverted)
            .filter { !$0.isEmpty }
            .joined(separator: " ")
    }

    private static func sanitizeSingleLineFact(_ raw: String) -> String {
        raw.components(separatedBy: .whitespacesAndNewlines)
            .filter { !$0.isEmpty }
            .joined(separator: " ")
    }

    /// Sanitizes model-supplied values written into managed Markdown sections: collapses newlines,
    /// strips leading Markdown heading markers (`#`), and removes redundant bullet prefixes so
    /// untrusted model output can never inject structural headings like `## Your Notes`.
    private static func sanitizeMarkdownBulletValue(_ raw: String) -> String {
        var cleaned = sanitizeSingleLineFact(raw)
        while cleaned.hasPrefix("#") {
            cleaned.removeFirst()
            cleaned = cleaned.trimmingCharacters(in: .whitespaces)
        }
        if cleaned.hasPrefix("- ") || cleaned.hasPrefix("* ") {
            cleaned = String(cleaned.dropFirst(2)).trimmingCharacters(in: .whitespaces)
        }
        return cleaned
    }

    private static func extractLeadingDate(from text: String) -> (date: String?, remainder: String) {
        let trimmed = text.trimmingCharacters(in: .whitespaces)
        guard trimmed.hasPrefix("["), trimmed.count >= 12 else {
            return (nil, trimmed)
        }
        let endIdx = trimmed.index(trimmed.startIndex, offsetBy: 11)
        guard trimmed[endIdx] == "]" else {
            return (nil, trimmed)
        }
        let dateCandidate = String(trimmed[trimmed.index(after: trimmed.startIndex)..<endIdx])
        guard parseISODate(dateCandidate) != nil else {
            return (nil, trimmed)
        }
        let rest = String(trimmed[trimmed.index(after: endIdx)...]).trimmingCharacters(in: .whitespaces)
        return (dateCandidate, rest)
    }

    private static func normalizeNewlines(_ text: String) -> String {
        text.replacingOccurrences(of: "\r\n", with: "\n")
            .replacingOccurrences(of: "\r", with: "\n")
    }

    private static func truncatePreservingNewlines(_ text: String, maxChars: Int) -> String {
        guard maxChars > 0 else { return "" }
        guard text.count > maxChars else { return text }
        if maxChars == 1 { return String(text.prefix(1)) }
        let prefix = String(text.prefix(maxChars - 1))
        if let lastNewline = prefix.lastIndex(of: "\n"),
           prefix.distance(from: prefix.startIndex, to: lastNewline) > maxChars / 2 {
            return String(prefix[..<lastNewline]).trimmingCharacters(in: .whitespacesAndNewlines) + "\n…"
        }
        return prefix.trimmingCharacters(in: .whitespacesAndNewlines) + "…"
    }

    private static func fallbackName(fromRelativePath path: String) -> String {
        let base = URL(fileURLWithPath: path).deletingPathExtension().lastPathComponent
        return base
            .split(separator: "-")
            .map { part -> String in
                guard let first = part.first else { return "" }
                return first.uppercased() + part.dropFirst()
            }
            .joined(separator: " ")
    }

    private static func normalizePhrase(_ text: String) -> String {
        text.folding(options: [.diacriticInsensitive, .caseInsensitive], locale: Locale(identifier: "en_US_POSIX"))
            .lowercased()
            .components(separatedBy: CharacterSet.alphanumerics.inverted)
            .filter { !$0.isEmpty }
            .joined(separator: " ")
    }

    private static func alphaTokens(_ normalized: String) -> [String] {
        normalized
            .components(separatedBy: CharacterSet.alphanumerics.inverted)
            .filter { $0.count >= 2 }
    }

    private static func isASCIIAlpha(_ text: String) -> Bool {
        !text.isEmpty && text.unicodeScalars.allSatisfy { s in
            (s.value >= 97 && s.value <= 122) || (s.value >= 65 && s.value <= 90)
        }
    }

    private static func containsWordBoundary(_ needleLower: String, in haystackLower: String) -> Bool {
        var searchStart = haystackLower.startIndex
        while let range = haystackLower.range(of: needleLower, range: searchStart..<haystackLower.endIndex) {
            let leftOK: Bool = {
                guard range.lowerBound > haystackLower.startIndex else { return true }
                let prev = haystackLower[haystackLower.index(before: range.lowerBound)]
                return !prev.isLetter && !prev.isNumber
            }()
            let rightOK: Bool = {
                guard range.upperBound < haystackLower.endIndex else { return true }
                let next = haystackLower[range.upperBound]
                return !next.isLetter && !next.isNumber
            }()
            if leftOK && rightOK {
                return true
            }
            searchStart = range.upperBound
        }
        return false
    }

    private static func extractEmailDomain(from email: String) -> String? {
        let lower = email.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard let atIdx = lower.lastIndex(of: "@") else { return nil }
        let domain = String(lower[lower.index(after: atIdx)...])
        guard domain.contains("."), !domain.hasSuffix(".calendar.google.com") else { return nil }
        return domain
    }

    private static func extractDomainStem(fromDomain domain: String) -> String? {
        let labels = domain.split(separator: ".").map(String.init)
        guard labels.count >= 2 else { return nil }
        let stem: String
        if labels.count >= 3,
           labels[labels.count - 1].count == 2,
           commonSecondLevelTLDs.contains(labels[labels.count - 2]) {
            stem = labels[labels.count - 3]
        } else {
            stem = labels[labels.count - 2]
        }
        guard stem.count >= 2, stem.contains(where: \.isLetter), !personalEmailDomains.contains(stem) else {
            return nil
        }
        return stem.replacingOccurrences(of: "-", with: " ").replacingOccurrences(of: "_", with: " ")
    }

    private static func isPersonalDomain(_ domain: String) -> Bool {
        let labels = domain.lowercased().split(separator: ".").map(String.init)
        guard labels.count >= 2 else { return true }
        let stem = (labels.count >= 3 && labels[labels.count - 1].count == 2 && commonSecondLevelTLDs.contains(labels[labels.count - 2]))
            ? labels[labels.count - 3]
            : labels[labels.count - 2]
        return personalEmailDomains.contains(stem)
    }

    private static func extractEmailsFromText(_ lowerText: String) -> Set<String> {
        guard let regex = try? NSRegularExpression(pattern: #"[a-z0-9._%+\-]+@[a-z0-9.\-]+\.[a-z]{2,}"#) else {
            return []
        }
        let ns = lowerText as NSString
        let matches = regex.matches(in: lowerText, range: NSRange(location: 0, length: ns.length))
        return Set(matches.map { ns.substring(with: $0.range) })
    }

    private static func dedupeLowercased(_ items: [String]) -> [String] {
        var seen = Set<String>()
        var result: [String] = []
        for item in items {
            let clean = item.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            if !clean.isEmpty && seen.insert(clean).inserted {
                result.append(clean)
            }
        }
        return result
    }

    private static func dedupePreservingCase(_ items: [String]) -> [String] {
        var seen = Set<String>()
        var result: [String] = []
        for item in items {
            let clean = item.trimmingCharacters(in: .whitespacesAndNewlines)
            if !clean.isEmpty && seen.insert(clean.lowercased()).inserted {
                result.append(clean)
            }
        }
        return result
    }

    private static func yamlScalar(_ value: String) -> String {
        let cleaned = value.replacingOccurrences(of: "\r\n", with: " ")
            .replacingOccurrences(of: "\n", with: " ")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleaned.isEmpty else { return "\"\"" }
        let needsQuotes = cleaned.contains(":")
            || cleaned.contains("#")
            || cleaned.contains("[")
            || cleaned.contains("]")
            || cleaned.contains("{")
            || cleaned.contains("}")
            || cleaned.contains(",")
            || cleaned.contains("\"")
            || cleaned.contains("'")
            || cleaned.hasPrefix("-")
            || cleaned.hasPrefix("?")
            || cleaned.hasPrefix("!")
            || cleaned.hasPrefix("&")
            || cleaned.hasPrefix("*")
            || cleaned.hasPrefix("%")
            || cleaned.hasPrefix("@")
            || cleaned.hasPrefix("`")
        if needsQuotes {
            let escaped = cleaned
                .replacingOccurrences(of: "\\", with: "\\\\")
                .replacingOccurrences(of: "\"", with: "\\\"")
            return "\"\(escaped)\""
        }
        return cleaned
    }

    private static func unquoteYAMLScalar(_ raw: String) -> String {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.count >= 2 && trimmed.hasPrefix("\"") && trimmed.hasSuffix("\"") {
            let inner = String(trimmed.dropFirst().dropLast())
            return inner
                .replacingOccurrences(of: "\\\"", with: "\"")
                .replacingOccurrences(of: "\\\\", with: "\\")
        }
        if trimmed.count >= 2 && trimmed.hasPrefix("'") && trimmed.hasSuffix("'") {
            let inner = String(trimmed.dropFirst().dropLast())
            return inner.replacingOccurrences(of: "''", with: "'")
        }
        return trimmed
    }

    private static func parseYAMLInlineList(_ raw: String) -> [String] {
        var trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed.hasPrefix("[") && trimmed.hasSuffix("]") else {
            let single = unquoteYAMLScalar(trimmed)
            return single.isEmpty ? [] : [single]
        }
        trimmed = String(trimmed.dropFirst().dropLast()).trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return [] }

        var items: [String] = []
        var current = ""
        var inDoubleQuotes = false
        var inSingleQuotes = false
        var escaped = false

        for ch in trimmed {
            if escaped {
                current.append(ch)
                escaped = false
                continue
            }
            if ch == "\\" && inDoubleQuotes {
                current.append(ch)
                escaped = true
                continue
            }
            if ch == "\"" && !inSingleQuotes {
                inDoubleQuotes.toggle()
                current.append(ch)
            } else if ch == "'" && !inDoubleQuotes {
                inSingleQuotes.toggle()
                current.append(ch)
            } else if ch == "," && !inDoubleQuotes && !inSingleQuotes {
                let parsed = unquoteYAMLScalar(current)
                if !parsed.isEmpty { items.append(parsed) }
                current = ""
            } else {
                current.append(ch)
            }
        }
        let tail = unquoteYAMLScalar(current)
        if !tail.isEmpty { items.append(tail) }
        return items
    }
}
