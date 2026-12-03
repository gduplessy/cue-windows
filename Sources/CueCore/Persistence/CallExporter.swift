import Foundation

/// Writes post-call Markdown reports (dossier, summary, decisions, action items, tips, and full transcript)
/// and optionally hands the saved file to the user's configured CLI agent to sync with their own installed skills.
public enum CallExporter {
    public static func exportMarkdown(
        title: String,
        startedAt: Date,
        endedAt: Date,
        dossier: CallDossier?,
        summary: String,
        keyDecisions: [String],
        actionItems: [String],
        tips: [TipCard],
        referencedLinks: [CardLink] = [],
        segments: [TranscriptSegment],
        exportDirectory: String,
        existingPath: String? = nil
    ) throws -> String {
        let displayTitle = title.trimmingCharacters(in: .whitespacesAndNewlines)
        let resolvedTitle = displayTitle.isEmpty ? "Call Notes" : displayTitle

        let fullPath: String
        if let rawExisting = existingPath?.trimmingCharacters(in: .whitespacesAndNewlines),
           !rawExisting.isEmpty
        {
            let expandedExisting = (rawExisting as NSString).expandingTildeInPath
            var isDir: ObjCBool = false
            let existsAsDirectory = FileManager.default.fileExists(atPath: expandedExisting, isDirectory: &isDir) && isDir.boolValue
            if !existsAsDirectory && !expandedExisting.hasSuffix("/") {
                let parentDir = (expandedExisting as NSString).deletingLastPathComponent
                if !parentDir.isEmpty {
                    try FileManager.default.createDirectory(atPath: parentDir, withIntermediateDirectories: true)
                }
                fullPath = expandedExisting
            } else {
                let expandedDir = (exportDirectory as NSString).expandingTildeInPath
                try FileManager.default.createDirectory(atPath: expandedDir, withIntermediateDirectories: true)
                let dateFmt = DateFormatter()
                dateFmt.locale = Locale(identifier: "en_US_POSIX")
                dateFmt.dateFormat = "yyyy-MM-dd HH-mm"
                let safeTitle = sanitizeFilename(resolvedTitle)
                let baseName = "\(dateFmt.string(from: startedAt)) - \(safeTitle)"
                fullPath = uniqueFilePath(in: expandedDir, baseName: baseName, fileExtension: "md")
            }
        } else {
            let expandedDir = (exportDirectory as NSString).expandingTildeInPath
            try FileManager.default.createDirectory(atPath: expandedDir, withIntermediateDirectories: true)

            let dateFmt = DateFormatter()
            dateFmt.locale = Locale(identifier: "en_US_POSIX")
            dateFmt.dateFormat = "yyyy-MM-dd HH-mm"
            let safeTitle = sanitizeFilename(resolvedTitle)
            let baseName = "\(dateFmt.string(from: startedAt)) - \(safeTitle)"
            fullPath = uniqueFilePath(in: expandedDir, baseName: baseName, fileExtension: "md")
        }

        let iso = ISO8601DateFormatter()
        var md: [String] = [
            "# \(resolvedTitle)",
            "",
            "- **Started:** \(iso.string(from: startedAt))",
            "- **Ended:** \(iso.string(from: endedAt))"
        ]

        if let dossier, !dossier.attendees.isEmpty {
            md.append("- **Attendees:** \(dossier.attendees.joined(separator: ", "))")
        }

        md += ["", "## Summary", "", summary.isEmpty ? "_No summary generated._" : summary]

        if !keyDecisions.isEmpty {
            md += ["", "## Key Decisions", ""]
            md += keyDecisions.map { "- \($0)" }
        }

        if !actionItems.isEmpty {
            md += ["", "## Action Items", ""]
            md += actionItems.map { "- [ ] \($0)" }
        }

        // Deduplicate & validate links across explicit referencedLinks + tips using CardLink.validatedURL
        var allLinks: [(link: CardLink, target: String)] = []
        var seenLinks: Set<String> = []
        for link in referencedLinks + tips.flatMap(\.links) {
            guard let validURL = link.validatedURL else { continue }
            if seenLinks.insert(link.canonicalKey).inserted {
                allLinks.append((link, validURL.absoluteString))
            }
        }
        if !allLinks.isEmpty {
            md += ["", "## Referenced Docs & Links", ""]
            for entry in allLinks {
                let safeLabel = escapeMarkdownLabel(entry.link.label)
                md.append("- **[\(entry.link.kind.badgeLabel)]** [\(safeLabel)](\(entry.target))")
            }
        }

        let pinnedOrResearch = tips.filter { !$0.isDismissed && ($0.isPinned || $0.kind == .research || $0.kind == .contradiction) }
        if !pinnedOrResearch.isEmpty {
            md += ["", "## Key Research & Pinned Tips", ""]
            for tip in pinnedOrResearch {
                md.append("### \(tip.title) (\(tip.kind.displayName))")
                for b in tip.bullets {
                    md.append("- \(b)")
                }
                if let visual = tip.visual {
                    let visualLines = renderVisualMarkdown(visual)
                    if !visualLines.isEmpty {
                        md.append("")
                        md += visualLines
                    }
                }
                let validTipLinks: [String] = tip.links.compactMap { link in
                    guard let validURL = link.validatedURL else { return nil }
                    return "[\(escapeMarkdownLabel(link.label))](\(validURL.absoluteString))"
                }
                if !validTipLinks.isEmpty {
                    md.append("- _Links: \(validTipLinks.joined(separator: " · "))_")
                }
                if !tip.sources.isEmpty {
                    md.append("- _Sources: \(tip.sources.joined(separator: ", "))_")
                }
                md.append("")
            }
        }

        md += ["", "## Transcript", ""]
        if segments.isEmpty {
            md.append("_No transcript captured._")
        } else {
            md += segments.map(\.formattedLine)
        }
        md.append("")

        let content = md.joined(separator: "\n")
        try content.write(toFile: fullPath, atomically: true, encoding: .utf8)
        return fullPath
    }

    private static func renderVisualMarkdown(_ visual: CardVisual) -> [String] {
        switch visual {
        case .metrics(let items):
            guard !items.isEmpty else { return [] }
            let header = "| " + items.map(\.label).joined(separator: " | ") + " |"
            let sep = "| " + items.map { _ in "---" }.joined(separator: " | ") + " |"
            let values = "| " + items.map { item in
                item.note.map { "**\(item.value)** (\($0))" } ?? "**\(item.value)**"
            }.joined(separator: " | ") + " |"
            return [header, sep, values]

        case .table(let table):
            guard !table.headers.isEmpty else { return [] }
            var lines = [
                "| " + table.headers.joined(separator: " | ") + " |",
                "| " + table.headers.map { _ in "---" }.joined(separator: " | ") + " |"
            ]
            for row in table.rows {
                lines.append("| " + row.joined(separator: " | ") + " |")
            }
            return lines

        case .chart(let chart):
            let unit = chart.unit ?? ""
            return chart.points.map { "- \($0.label): \($0.value)\(unit)" }

        case .quote(let quote):
            let meta = [quote.speaker, quote.timestamp].compactMap { $0 }.joined(separator: " · ")
            return ["> \"\(quote.text)\" — _\(meta)_"]

        case .person(let person):
            let header = [person.name, person.role, person.org].compactMap { $0 }.joined(separator: " · ")
            return ["- **\(header)**"] + person.facts.map { "  - \($0)" }

        case .checklist(let items):
            return items.map { "- [\($0.isChecked ? "x" : " ")] \($0.text)" }
        }
    }

    /// Returns a validated URL string suitable for Markdown links, or an empty string if the URL scheme is disallowed.
    public static func markdownTargetURL(for link: CardLink) -> String {
        link.validatedURL?.absoluteString ?? ""
    }

    /// Resolves a collision-free file path inside `directory` (`baseName.md`, `baseName (2).md`, `baseName (3).md`, ...).
    public static func uniqueFilePath(
        in directory: String,
        baseName: String,
        fileExtension: String = "md"
    ) -> String {
        let fm = FileManager.default
        let ext = fileExtension.trimmingCharacters(in: CharacterSet(charactersIn: "."))
        let firstFilename = ext.isEmpty ? baseName : "\(baseName).\(ext)"
        let firstPath = (directory as NSString).appendingPathComponent(firstFilename)
        if !fm.fileExists(atPath: firstPath) {
            return firstPath
        }

        for index in 2...999 {
            let candidateName = ext.isEmpty ? "\(baseName) (\(index))" : "\(baseName) (\(index)).\(ext)"
            let candidatePath = (directory as NSString).appendingPathComponent(candidateName)
            if !fm.fileExists(atPath: candidatePath) {
                return candidatePath
            }
        }

        let suffix = String(UUID().uuidString.prefix(8)).lowercased()
        let fallbackName = ext.isEmpty ? "\(baseName) (\(suffix))" : "\(baseName) (\(suffix)).\(ext)"
        return (directory as NSString).appendingPathComponent(fallbackName)
    }

    /// Sanitizes an arbitrary call title into a safe, portable single-component filename slug:
    /// strips path separators (`/`, `\`, `:`), control characters, collapses `..` traversal sequences,
    /// handles empty/whitespace/dot-only inputs, and truncates cleanly at word boundaries.
    public static func sanitizeFilename(_ raw: String, maxLength: Int = 80) -> String {
        let effectiveMax = max(1, maxLength)
        let forbidden = CharacterSet(charactersIn: "/\\:?%*|\"<>").union(.controlCharacters)

        var cleaned = raw
            .components(separatedBy: forbidden)
            .joined(separator: " ")

        while cleaned.contains("..") {
            cleaned = cleaned.replacingOccurrences(of: "..", with: " ")
        }

        cleaned = cleaned
            .replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression)
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: ".")))

        guard !cleaned.isEmpty else { return "Call Notes" }
        guard cleaned.count > effectiveMax else { return cleaned }

        // Truncate cleanly at a word boundary so filenames never end mid-word
        let prefix = String(cleaned.prefix(effectiveMax))
        let trimmed: String
        if let lastSpace = prefix.lastIndex(of: " "),
           prefix.distance(from: prefix.startIndex, to: lastSpace) > effectiveMax / 2 {
            trimmed = String(prefix[..<lastSpace]).trimmingCharacters(in: CharacterSet(charactersIn: " -_.,"))
        } else {
            trimmed = prefix.trimmingCharacters(in: CharacterSet(charactersIn: " -_.,"))
        }
        return trimmed.isEmpty ? "Call Notes" : trimmed
    }

    private static func escapeMarkdownLabel(_ raw: String) -> String {
        raw
            .replacingOccurrences(of: "\r", with: " ")
            .replacingOccurrences(of: "\n", with: " ")
            .replacingOccurrences(of: "[", with: "\\[")
            .replacingOccurrences(of: "]", with: "\\]")
            .trimmingCharacters(in: .whitespacesAndNewlines)
    }
}
