import Foundation

// MARK: - Universal Clickable Links (Google Docs, Sheets, Slides, Local Files, Web)

public enum LinkKind: String, Codable, Sendable, CaseIterable {
    case googleDoc = "google_doc"
    case googleSheet = "google_sheet"
    case googleSlides = "google_slides"
    case googleDrive = "google_drive"
    case gmail = "gmail"
    case github = "github"
    case notion = "notion"
    case linear = "linear"
    case figma = "figma"
    case granola = "granola"
    case localFile = "local_file"
    case web = "web"

    public var badgeLabel: String {
        switch self {
        case .googleDoc: return "Doc"
        case .googleSheet: return "Sheet"
        case .googleSlides: return "Slides"
        case .googleDrive: return "Drive"
        case .gmail: return "Gmail"
        case .github: return "GitHub"
        case .notion: return "Notion"
        case .linear: return "Linear"
        case .figma: return "Figma"
        case .granola: return "Granola"
        case .localFile: return "File"
        case .web: return "Link"
        }
    }

    public var symbolName: String {
        switch self {
        case .googleDoc: return "doc.text.fill"
        case .googleSheet: return "tablecells.fill"
        case .googleSlides: return "rectangle.on.rectangle.angled"
        case .googleDrive: return "folder.fill"
        case .gmail: return "envelope.fill"
        case .github: return "chevron.left.forwardslash.chevron.right"
        case .notion: return "doc.richtext"
        case .linear: return "checklist"
        case .figma: return "paintbrush.pointed.fill"
        case .granola: return "waveform.circle.fill"
        case .localFile: return "doc.fill"
        case .web: return "safari"
        }
    }
}

public struct CardLink: Identifiable, Codable, Sendable, Equatable, Hashable {
    public let id: UUID
    public let label: String
    public let urlString: String
    public let kind: LinkKind

    public init(
        id: UUID = UUID(),
        label: String,
        urlString: String,
        kind: LinkKind? = nil
    ) {
        self.id = id
        let trimmedURL = urlString.trimmingCharacters(in: .whitespacesAndNewlines)
        self.urlString = trimmedURL
        self.kind = kind ?? Self.classify(urlString: trimmedURL)
        let trimmedLabel = label.trimmingCharacters(in: .whitespacesAndNewlines)
        self.label = trimmedLabel.isEmpty ? Self.defaultLabel(for: trimmedURL, kind: self.kind) : trimmedLabel
    }

    /// Strict allowlist of URL schemes permitted for clickable HUD chips and Markdown exports.
    public static let allowedURLSchemes: Set<String> = [
        "https",
        "http",
        "file",
        "mailto",
        "notion",
        "slack",
        "obsidian",
        "reflect",
        "linear",
        "zoommtg"
    ]

    /// Safely parses `urlString` and ONLY returns a URL when its lowercased scheme is in
    /// `allowedURLSchemes`. Rejects dangerous schemes (`javascript:`, `data:`, `vbscript:`,
    /// `applescript:`, `ssh:`, `smb:`, etc.) by returning `nil`.
    public var validatedURL: URL? {
        Self.validatedURL(from: urlString)
    }

    /// Validates that the URL uses an allowlisted safe scheme AND, for local `file://` URLs,
    /// verifies the referenced path exists on disk.
    public var safeURL: URL? {
        Self.resolveSafeURL(urlString)
    }

    public var isLocalFile: Bool {
        kind == .localFile || validatedURL?.isFileURL == true
    }

    public var canonicalKey: String {
        if let url = validatedURL {
            if url.isFileURL {
                return url.standardizedFileURL.path.lowercased()
            }
            var comps = URLComponents(url: url, resolvingAgainstBaseURL: false)
            comps?.fragment = nil
            return (comps?.string ?? url.absoluteString).lowercased()
        }
        return urlString.lowercased()
    }

    /// Parses and validates a raw URL or local file path against the strict safe scheme allowlist.
    public static func validatedURL(from raw: String) -> URL? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        guard !trimmed.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) else {
            return nil
        }

        // Local path starting with / or ~/
        if trimmed.hasPrefix("/") || trimmed.hasPrefix("~/") {
            let expanded = (trimmed as NSString).expandingTildeInPath
            let cleanPath = stripLineSuffix(expanded)
            guard !cleanPath.isEmpty, cleanPath.hasPrefix("/") else { return nil }
            return URL(fileURLWithPath: cleanPath)
        }

        guard let url = URL(string: trimmed),
              let scheme = url.scheme?.lowercased(),
              allowedURLSchemes.contains(scheme) else {
            return nil
        }

        switch scheme {
        case "https", "http":
            guard let host = url.host, !host.isEmpty else { return nil }
            return url
        case "file":
            let host = url.host?.lowercased() ?? ""
            guard host.isEmpty || host == "localhost" else { return nil }
            guard !url.path.isEmpty else { return nil }
            return url
        case "mailto":
            let recipient = trimmed.dropFirst("mailto:".count).trimmingCharacters(in: .whitespacesAndNewlines)
            guard !recipient.isEmpty else { return nil }
            return url
        default:
            // Deep-link app schemes (notion, slack, obsidian, reflect, linear, zoommtg)
            let hasHost = !(url.host?.isEmpty ?? true)
            let hasPath = !url.path.isEmpty && url.path != "/"
            let hasQuery = !(url.query?.isEmpty ?? true)
            guard hasHost || hasPath || hasQuery else { return nil }
            return url
        }
    }

    public static func resolveSafeURL(_ raw: String) -> URL? {
        guard let url = validatedURL(from: raw) else { return nil }
        if url.isFileURL {
            guard FileManager.default.fileExists(atPath: url.path) else { return nil }
        }
        return url
    }

    public static func classify(urlString: String, explicitKind: String? = nil) -> LinkKind {
        if let explicit = explicitKind?.lowercased(), let parsed = LinkKind(rawValue: explicit) {
            return parsed
        }

        let lower = urlString.lowercased()
        if lower.hasPrefix("/") || lower.hasPrefix("~/") || lower.hasPrefix("file://") {
            return .localFile
        }
        if lower.contains("docs.google.com/document") {
            return .googleDoc
        }
        if lower.contains("docs.google.com/spreadsheets") {
            return .googleSheet
        }
        if lower.contains("docs.google.com/presentation") {
            return .googleSlides
        }
        if lower.contains("drive.google.com") {
            return .googleDrive
        }
        if lower.contains("mail.google.com") {
            return .gmail
        }
        if lower.contains("github.com") {
            return .github
        }
        if lower.contains("notion.so") || lower.contains("notion.site") || lower.hasPrefix("notion://") {
            return .notion
        }
        if lower.contains("linear.app") || lower.hasPrefix("linear://") {
            return .linear
        }
        if lower.contains("figma.com") {
            return .figma
        }
        if lower.contains("granola.ai") {
            return .granola
        }
        return .web
    }

    /// Extracts safe clickable `CardLink`s automatically from legacy plain-text `sources` strings
    /// (e.g. containing `https://docs.google.com/...` or `/Users/.../file.md`).
    public static func extractFromSources(_ sources: [String]) -> [CardLink] {
        var results: [CardLink] = []
        var seen: Set<String> = []

        let urlRegex = try? NSRegularExpression(pattern: #"https?://[^\s\)\]>,"']+"#)
        let pathRegex = try? NSRegularExpression(pattern: #"(?:^|[\s(])((?:/Users/|~/)[A-Za-z0-9._/\-~]+)"#)

        for source in sources {
            let ns = source as NSString
            let range = NSRange(location: 0, length: ns.length)

            if let matches = urlRegex?.matches(in: source, range: range) {
                for match in matches {
                    let rawURL = ns.substring(with: match.range)
                        .trimmingCharacters(in: CharacterSet(charactersIn: ".,;:)]}"))
                    if resolveSafeURL(rawURL) != nil {
                        let kind = classify(urlString: rawURL)
                        let label = inferLabelFromSource(source, removing: rawURL, kind: kind)
                        let link = CardLink(label: label, urlString: rawURL, kind: kind)
                        if seen.insert(link.canonicalKey).inserted {
                            results.append(link)
                        }
                    }
                }
            }

            if let matches = pathRegex?.matches(in: source, range: range) {
                for match in matches where match.numberOfRanges > 1 {
                    let rawPath = ns.substring(with: match.range(at: 1))
                        .trimmingCharacters(in: CharacterSet(charactersIn: ".,;:)]}"))
                    if let resolved = resolveSafeURL(rawPath) {
                        let label = resolved.lastPathComponent
                        let link = CardLink(label: label, urlString: resolved.path, kind: .localFile)
                        if seen.insert(link.canonicalKey).inserted {
                            results.append(link)
                        }
                    }
                }
            }
        }

        return results
    }

    private static func stripLineSuffix(_ path: String) -> String {
        if let colon = path.lastIndex(of: ":"),
           path[path.index(after: colon)...].allSatisfy(\.isNumber) {
            return String(path[..<colon])
        }
        return path
    }

    private static func inferLabelFromSource(_ source: String, removing url: String, kind: LinkKind) -> String {
        let stripped = source.replacingOccurrences(of: url, with: "")
            .trimmingCharacters(in: CharacterSet(charactersIn: " -–—:,()[]'\""))
        if !stripped.isEmpty && stripped.count <= 42 {
            return stripped
        }
        return defaultLabel(for: url, kind: kind)
    }

    private static func defaultLabel(for urlString: String, kind: LinkKind) -> String {
        if kind == .localFile {
            let expanded = (urlString as NSString).expandingTildeInPath
            return URL(fileURLWithPath: expanded).lastPathComponent
        }
        if let url = URL(string: urlString), let host = url.host {
            let cleanHost = host.replacingOccurrences(of: "www.", with: "")
            switch kind {
            case .googleDoc: return "Google Doc"
            case .googleSheet: return "Google Sheet"
            case .googleSlides: return "Google Slides"
            case .googleDrive: return "Google Drive"
            case .gmail: return "Gmail Thread"
            case .granola: return "Granola Note"
            default: return cleanHost
            }
        }
        return kind.badgeLabel
    }
}

// MARK: - Native Typed Visual Card Primitives

public struct MetricItem: Identifiable, Codable, Sendable, Equatable {
    public let id: UUID
    public let label: String
    public let value: String
    public let note: String?
    public let accent: String?

    public init(id: UUID = UUID(), label: String, value: String, note: String? = nil, accent: String? = nil) {
        self.id = id
        self.label = CardVisual.clampText(label, maxLength: CardVisual.maxShortLabelLength)
        self.value = CardVisual.clampText(value, maxLength: CardVisual.maxShortLabelLength)
        self.note = note.map { CardVisual.clampText($0, maxLength: CardVisual.maxFieldTextLength) }
        self.accent = accent
    }

    enum CodingKeys: String, CodingKey {
        case label, value, note, accent
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let label = try c.decode(String.self, forKey: .label)
        let value = try c.decode(String.self, forKey: .value)
        let note = try c.decodeIfPresent(String.self, forKey: .note)
        let accent = try c.decodeIfPresent(String.self, forKey: .accent)
        self.init(id: UUID(), label: label, value: value, note: note, accent: accent)
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(label, forKey: .label)
        try c.encode(value, forKey: .value)
        try c.encodeIfPresent(note, forKey: .note)
        try c.encodeIfPresent(accent, forKey: .accent)
    }
}

public struct TableVisual: Codable, Sendable, Equatable {
    public let headers: [String]
    public let rows: [[String]]
    public let caption: String?

    public init(headers: [String], rows: [[String]], caption: String? = nil) {
        let clampedHeaders = Array(headers.prefix(CardVisual.maxTableColumns)).map {
            CardVisual.clampText($0, maxLength: CardVisual.maxFieldTextLength)
        }
        let colCount = clampedHeaders.isEmpty ? CardVisual.maxTableColumns : clampedHeaders.count
        let clampedRows = Array(rows.prefix(CardVisual.maxTableRows)).map { row in
            Array(row.prefix(colCount)).map {
                CardVisual.clampText($0, maxLength: CardVisual.maxFieldTextLength)
            }
        }
        self.headers = clampedHeaders
        self.rows = clampedRows
        self.caption = caption.map { CardVisual.clampText($0, maxLength: CardVisual.maxFieldTextLength) }
    }
}

public enum ChartStyle: String, Codable, Sendable {
    case bar
    case horizontalBar = "horizontal_bar"
    case line
}

public struct ChartPoint: Identifiable, Codable, Sendable, Equatable {
    public let id: UUID
    public let label: String
    public let value: Double
    public let accent: String?

    public init(id: UUID = UUID(), label: String, value: Double, accent: String? = nil) {
        self.id = id
        self.label = CardVisual.clampText(label, maxLength: CardVisual.maxShortLabelLength)
        self.value = value.isFinite ? value : 0
        self.accent = accent
    }

    enum CodingKeys: String, CodingKey {
        case label, value, accent
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let label = try c.decode(String.self, forKey: .label)
        let value = try c.decode(Double.self, forKey: .value)
        guard value.isFinite else {
            throw DecodingError.dataCorruptedError(forKey: .value, in: c, debugDescription: "Non-finite chart value")
        }
        let accent = try c.decodeIfPresent(String.self, forKey: .accent)
        self.init(id: UUID(), label: label, value: value, accent: accent)
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(label, forKey: .label)
        try c.encode(value, forKey: .value)
        try c.encodeIfPresent(accent, forKey: .accent)
    }
}

public struct ChartVisual: Codable, Sendable, Equatable {
    public let style: ChartStyle
    public let unit: String?
    public let points: [ChartPoint]
    public let caption: String?

    public init(style: ChartStyle = .bar, unit: String? = nil, points: [ChartPoint], caption: String? = nil) {
        self.style = style
        self.unit = unit.map { CardVisual.clampText($0, maxLength: 32) }
        self.points = Array(points.filter { $0.value.isFinite }.prefix(CardVisual.maxChartPoints))
        self.caption = caption.map { CardVisual.clampText($0, maxLength: CardVisual.maxFieldTextLength) }
    }
}

public struct QuoteVisual: Codable, Sendable, Equatable {
    public let speaker: String
    public let timestamp: String?
    public let text: String

    public init(speaker: String, timestamp: String? = nil, text: String) {
        self.speaker = CardVisual.clampText(speaker, maxLength: CardVisual.maxShortLabelLength)
        self.timestamp = timestamp.map { CardVisual.clampText($0, maxLength: 64) }
        self.text = CardVisual.clampText(text, maxLength: CardVisual.maxQuoteTextLength)
    }
}

public struct PersonVisual: Codable, Sendable, Equatable {
    public let name: String
    public let role: String?
    public let org: String?
    public let lastInteraction: String?
    public let facts: [String]

    enum CodingKeys: String, CodingKey {
        case name, role, org, facts
        case lastInteraction = "last_interaction"
    }

    public init(
        name: String,
        role: String? = nil,
        org: String? = nil,
        lastInteraction: String? = nil,
        facts: [String] = []
    ) {
        self.name = CardVisual.clampText(name, maxLength: CardVisual.maxShortLabelLength)
        self.role = role.map { CardVisual.clampText($0, maxLength: CardVisual.maxShortLabelLength) }
        self.org = org.map { CardVisual.clampText($0, maxLength: CardVisual.maxShortLabelLength) }
        self.lastInteraction = lastInteraction.map { CardVisual.clampText($0, maxLength: CardVisual.maxShortLabelLength) }
        self.facts = Array(
            facts
                .map { CardVisual.clampText($0, maxLength: CardVisual.maxFieldTextLength) }
                .filter { !$0.isEmpty }
                .prefix(CardVisual.maxPersonFacts)
        )
    }
}

public struct ChecklistItem: Identifiable, Codable, Sendable, Equatable {
    public let id: UUID
    public let text: String
    public var isChecked: Bool

    public init(id: UUID = UUID(), text: String, isChecked: Bool = false) {
        self.id = id
        self.text = CardVisual.clampText(text, maxLength: CardVisual.maxFieldTextLength)
        self.isChecked = isChecked
    }

    enum CodingKeys: String, CodingKey {
        case text
        case isChecked = "checked"
    }

    public init(from decoder: Decoder) throws {
        if let single = try? decoder.singleValueContainer(), let str = try? single.decode(String.self) {
            self.init(id: UUID(), text: str, isChecked: false)
            return
        }
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let text = try c.decode(String.self, forKey: .text)
        let isChecked = try c.decodeIfPresent(Bool.self, forKey: .isChecked) ?? false
        self.init(id: UUID(), text: text, isChecked: isChecked)
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(text, forKey: .text)
        try c.encode(isChecked, forKey: .isChecked)
    }
}

public enum CardVisual: Codable, Sendable, Equatable {
    public static let maxMetricItems = 4
    public static let maxTableColumns = 6
    public static let maxTableRows = 12
    public static let maxChartPoints = 10
    public static let maxChecklistItems = 6
    public static let maxPersonFacts = 8
    public static let maxShortLabelLength = 80
    public static let maxFieldTextLength = 240
    public static let maxQuoteTextLength = 600

    case metrics([MetricItem])
    case table(TableVisual)
    case chart(ChartVisual)
    case quote(QuoteVisual)
    case person(PersonVisual)
    case checklist([ChecklistItem])

    private enum CodingKeys: String, CodingKey {
        case type
        case items
        case headers, rows, caption
        case style, unit, points
        case speaker, timestamp, text
        case name, role, org, facts
        case lastInteraction = "last_interaction"
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let type = try c.decode(String.self, forKey: .type).lowercased()

        switch type {
        case "metrics":
            let rawItems = try c.decode([MetricItem].self, forKey: .items)
            let items = Array(rawItems.filter { !$0.label.isEmpty || !$0.value.isEmpty }.prefix(Self.maxMetricItems))
            guard !items.isEmpty else {
                throw DecodingError.dataCorruptedError(forKey: .items, in: c, debugDescription: "Empty metrics")
            }
            self = .metrics(items)

        case "table":
            let headers = try c.decode([String].self, forKey: .headers)
            let rows = try c.decode([[String]].self, forKey: .rows)
            let caption = try c.decodeIfPresent(String.self, forKey: .caption)
            let table = TableVisual(headers: headers, rows: rows, caption: caption)
            guard !table.headers.isEmpty, !table.rows.isEmpty else {
                throw DecodingError.dataCorruptedError(forKey: .rows, in: c, debugDescription: "Empty table")
            }
            self = .table(table)

        case "chart":
            let styleStr = try c.decodeIfPresent(String.self, forKey: .style)?.lowercased() ?? "bar"
            let style = ChartStyle(rawValue: styleStr) ?? .bar
            let unit = try c.decodeIfPresent(String.self, forKey: .unit)
            let points = try c.decode([ChartPoint].self, forKey: .points)
            let caption = try c.decodeIfPresent(String.self, forKey: .caption)
            let chart = ChartVisual(style: style, unit: unit, points: points, caption: caption)
            guard !chart.points.isEmpty else {
                throw DecodingError.dataCorruptedError(forKey: .points, in: c, debugDescription: "Empty chart")
            }
            self = .chart(chart)

        case "quote":
            let speaker = try c.decode(String.self, forKey: .speaker)
            let timestamp = try c.decodeIfPresent(String.self, forKey: .timestamp)
            let text = try c.decode(String.self, forKey: .text)
            let quote = QuoteVisual(speaker: speaker, timestamp: timestamp, text: text)
            guard !quote.text.isEmpty else {
                throw DecodingError.dataCorruptedError(forKey: .text, in: c, debugDescription: "Empty quote")
            }
            self = .quote(quote)

        case "person":
            let name = try c.decode(String.self, forKey: .name)
            let role = try c.decodeIfPresent(String.self, forKey: .role)
            let org = try c.decodeIfPresent(String.self, forKey: .org)
            let lastInteraction = try c.decodeIfPresent(String.self, forKey: .lastInteraction)
            let facts = try c.decodeIfPresent([String].self, forKey: .facts) ?? []
            let person = PersonVisual(name: name, role: role, org: org, lastInteraction: lastInteraction, facts: facts)
            guard !person.name.isEmpty else {
                throw DecodingError.dataCorruptedError(forKey: .name, in: c, debugDescription: "Empty person name")
            }
            self = .person(person)

        case "checklist":
            let rawItems = try c.decode([ChecklistItem].self, forKey: .items)
            let items = Array(rawItems.filter { !$0.text.isEmpty }.prefix(Self.maxChecklistItems))
            guard !items.isEmpty else {
                throw DecodingError.dataCorruptedError(forKey: .items, in: c, debugDescription: "Empty checklist")
            }
            self = .checklist(items)

        default:
            throw DecodingError.dataCorruptedError(forKey: .type, in: c, debugDescription: "Unknown visual type: \(type)")
        }
    }

    internal static func clampText(_ text: String, maxLength: Int) -> String {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard maxLength > 1, trimmed.count > maxLength else { return trimmed }
        return String(trimmed.prefix(maxLength - 1)) + "…"
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        switch self {
        case .metrics(let items):
            try c.encode("metrics", forKey: .type)
            try c.encode(items, forKey: .items)
        case .table(let table):
            try c.encode("table", forKey: .type)
            try c.encode(table.headers, forKey: .headers)
            try c.encode(table.rows, forKey: .rows)
            try c.encodeIfPresent(table.caption, forKey: .caption)
        case .chart(let chart):
            try c.encode("chart", forKey: .type)
            try c.encode(chart.style.rawValue, forKey: .style)
            try c.encodeIfPresent(chart.unit, forKey: .unit)
            try c.encode(chart.points, forKey: .points)
            try c.encodeIfPresent(chart.caption, forKey: .caption)
        case .quote(let quote):
            try c.encode("quote", forKey: .type)
            try c.encode(quote.speaker, forKey: .speaker)
            try c.encodeIfPresent(quote.timestamp, forKey: .timestamp)
            try c.encode(quote.text, forKey: .text)
        case .person(let person):
            try c.encode("person", forKey: .type)
            try c.encode(person.name, forKey: .name)
            try c.encodeIfPresent(person.role, forKey: .role)
            try c.encodeIfPresent(person.org, forKey: .org)
            try c.encodeIfPresent(person.lastInteraction, forKey: .lastInteraction)
            try c.encode(person.facts, forKey: .facts)
        case .checklist(let items):
            try c.encode("checklist", forKey: .type)
            try c.encode(items, forKey: .items)
        }
    }
}

/// Wrapper that decodes `CardVisual` leniently: if an LLM emits an unknown visual type or
/// partial/malformed visual block, it decodes as `nil` instead of failing the entire parent tip payload!
public struct LenientCardVisual: Codable, Sendable, Equatable {
    public let value: CardVisual?

    public init(_ value: CardVisual?) {
        self.value = value
    }

    public init(from decoder: Decoder) throws {
        self.value = try? CardVisual(from: decoder)
    }

    public func encode(to encoder: Encoder) throws {
        if let value {
            try value.encode(to: encoder)
        }
    }
}
