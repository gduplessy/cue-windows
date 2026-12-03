import Foundation
import Testing
@testable import CueCore

@Suite("Persistence, Exporter, Visual Models & URL Security")
struct PersistenceAndSecurityTests {

    @Test("CallExporter writes well-formed Markdown file")
    func markdownExport() throws {
        let tmpDir = NSTemporaryDirectory() + "cue-test-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }

        let path = try CallExporter.exportMarkdown(
            title: "Product Sync / Q4: Review",
            startedAt: Date(),
            endedAt: Date().addingTimeInterval(600),
            dossier: CallDossier(meetingTitle: "Product Sync", attendees: ["Jordan", "Taylor"]),
            summary: "Aligned on launch timeline.",
            keyDecisions: ["Ship beta on Oct 15"],
            actionItems: ["Jordan: share updated spec"],
            tips: [TipCard(kind: .research, title: "Spec v2", bullets: ["Includes offline mode"], sources: ["docs/spec.md"])],
            segments: [TranscriptSegment(channel: .remoteSystem, speakerLabel: "Jordan", text: "Let's target Oct 15.")],
            exportDirectory: tmpDir
        )

        #expect(FileManager.default.fileExists(atPath: path))
        let content = try String(contentsOfFile: path, encoding: .utf8)
        #expect(content.contains("# Product Sync / Q4: Review"))
        #expect(content.contains("Aligned on launch timeline."))
        #expect(content.contains("- [ ] Jordan: share updated spec"))
        #expect(content.contains("Jordan: Let's target Oct 15."))
    }

    @Test("CallExporter truncates long filenames cleanly at word boundaries")
    func wordBoundaryFilenameTruncation() {
        let raw = "Product call: debrief on Northwind Q4 roadmap review and demo of new live copilot app"
        let sanitized = CallExporter.sanitizeFilename(raw, maxLength: 60)
        #expect(sanitized.count <= 60)
        #expect(!sanitized.hasSuffix(" a"))
        #expect(!sanitized.contains(":"))
    }

    @Test("CardLink classifies Google Docs, Sheets, Slides, rejects unsafe schemes, and extracts from sources")
    func cardLinkClassificationAndSafety() {
        let doc = CardLink(label: "Q4 Plan", urlString: "https://docs.google.com/document/d/example-doc/edit")
        let sheet = CardLink(label: "Financial Model", urlString: "https://docs.google.com/spreadsheets/d/example-sheet/edit")
        let slides = CardLink(label: "Roadmap Deck", urlString: "https://docs.google.com/presentation/d/example-slides/edit")
        let dangerous = CardLink(label: "Evil", urlString: "javascript:alert(1)")

        #expect(doc.kind == .googleDoc)
        #expect(doc.safeURL != nil)
        #expect(sheet.kind == .googleSheet)
        #expect(sheet.safeURL != nil)
        #expect(slides.kind == .googleSlides)
        #expect(dangerous.safeURL == nil)

        let extracted = CardLink.extractFromSources([
            "Meeting note https://notes.granola.ai/d/example-note-id",
            "Budget sheet https://docs.google.com/spreadsheets/d/example-budget/edit"
        ])
        #expect(extracted.count == 2)
        #expect(extracted.contains { $0.kind == .granola })
        #expect(extracted.contains { $0.kind == .googleSheet })
    }

    @Test("CardVisual decodes primitives and leniently ignores unknown visual types")
    func cardVisualDecoding() {
        let researchJSON = """
        {
          "found": true,
          "title": "Q4 Budget",
          "bullets": ["Target runway is 24 months."],
          "links": [
            { "label": "Budget Sheet", "url": "https://docs.google.com/spreadsheets/d/example-abc/edit" }
          ],
          "visual": {
            "type": "metrics",
            "items": [
              { "label": "ARR", "value": "$2.4M", "note": "+34% YoY", "accent": "green" },
              { "label": "Runway", "value": "24 mo" }
            ]
          },
          "context_fact": "Current ARR is $2.4M with 24 months of runway."
        }
        """
        let decoded = PromptTemplates.decodeJSON(ResearchWorkerOutput.self, from: researchJSON)
        #expect(decoded?.found == true)
        #expect(decoded?.links?.count == 1)
        if case .metrics(let items) = decoded?.visual?.value {
            #expect(items.count == 2)
            #expect(items[0].value == "$2.4M")
        } else {
            Issue.record("Expected metrics visual")
        }

        let badVisualJSON = """
        {
          "found": true,
          "title": "Still Works",
          "bullets": ["Fallback text preserved"],
          "visual": { "type": "hologram_3d", "data": 42 },
          "context_fact": "Fallback fact."
        }
        """
        let resilient = PromptTemplates.decodeJSON(ResearchWorkerOutput.self, from: badVisualJSON)
        #expect(resilient?.title == "Still Works")
        #expect(resilient?.visual?.value == nil)
    }

    @Test("CallContextStore deduplicates referenced links and CallExporter writes Referenced Docs & visual tables")
    func linksRegistryAndMarkdownVisualExport() async throws {
        let store = CallContextStore()
        let sheet1 = CardLink(label: "Model", urlString: "https://docs.google.com/spreadsheets/d/example-model/edit#gid=0")
        let sheet2 = CardLink(label: "Model Dup", urlString: "https://docs.google.com/spreadsheets/d/example-model/edit#gid=99")
        let added = await store.registerLinks([sheet1, sheet2])
        #expect(added.count == 1)

        let digest = await store.renderContextDigest()
        #expect(digest.contains("Known Docs & Links"))
        #expect(digest.contains("[Sheet] Model"))

        let tmpDir = NSTemporaryDirectory() + "cue-visual-test-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }

        let tip = TipCard(
            kind: .research,
            title: "Regional Pricing Comparison",
            bullets: ["North America enterprise tier is $500/seat."],
            links: [sheet1],
            visual: .table(TableVisual(headers: ["Region", "Price"], rows: [["US", "$500"], ["EU", "$550"]]))
        )
        let path = try CallExporter.exportMarkdown(
            title: "Pricing Review",
            startedAt: Date(),
            endedAt: Date().addingTimeInterval(300),
            dossier: nil,
            summary: "Reviewed regional pricing.",
            keyDecisions: [],
            actionItems: [],
            tips: [tip],
            referencedLinks: [sheet1],
            segments: [],
            exportDirectory: tmpDir
        )
        let md = try String(contentsOfFile: path, encoding: .utf8)
        #expect(md.contains("## Referenced Docs & Links"))
        #expect(md.contains("**[Sheet]** [Model](https://docs.google.com/spreadsheets/d/example-model/edit#gid=0)"))
        #expect(md.contains("| Region | Price |"))
        #expect(md.contains("| US | $500 |"))
    }

    @Test("CallContextStore unregisters failed/empty research queries for retry and CallExporter avoids double file://")
    func retryUnregistrationAndLocalFileMarkdownLinks() async {
        let store = CallContextStore()
        #expect(await store.registerResearchQueryIfNew("Confirmed Q4 investors") == true)
        #expect(await store.registerResearchQueryIfNew("Confirmed Q4 investors") == false)
        await store.unregisterResearchQuery("Confirmed Q4 investors")
        #expect(await store.registerResearchQueryIfNew("Confirmed Q4 investors") == true)

        let rawPathLink = CardLink(label: "spec.md", urlString: "/tmp/spec.md", kind: .localFile)
        let alreadyFileURL = CardLink(label: "spec.md", urlString: "file:///tmp/spec.md", kind: .localFile)
        #expect(CallExporter.markdownTargetURL(for: rawPathLink) == "file:///tmp/spec.md")
        #expect(CallExporter.markdownTargetURL(for: alreadyFileURL) == "file:///tmp/spec.md")
    }

    @Test("CardLink.validatedURL enforces strict scheme allowlist and blocks dangerous schemes, remote file hosts, and control chars")
    func cardLinkValidatedURLAllowAndBlockList() {
        let allowedInputs = [
            "https://example.com/docs/q4-plan",
            "http://example.com/status",
            "file:///tmp/local-notes.md",
            "file://localhost/tmp/local-notes.md",
            "/tmp/local-notes.md",
            "mailto:team@example.com",
            "notion://www.notion.so/acme/q4-plan",
            "slack://channel?team=T123&id=C456",
            "obsidian://open?vault=Workspace&file=Roadmap",
            "reflect://graph/note/abc123",
            "linear://acme/issue/ENG-42",
            "zoommtg://zoom.us/join?confno=123456789"
        ]
        for raw in allowedInputs {
            let link = CardLink(label: "Allowed", urlString: raw)
            #expect(link.validatedURL != nil, "Expected allowlisted URL to pass: \(raw)")
        }

        let blockedInputs = [
            "javascript:alert(1)",
            "JAVASCRIPT:alert(1)",
            "data:text/html,<script>alert(1)</script>",
            "vbscript:msgbox(1)",
            "applescript://com.apple.scripteditor?action=new&script=test",
            "ssh://user@host.example",
            "smb://files.example/private",
            "file://evil.example/etc/passwd",
            "https://example.com/path\u{0000}null",
            "https://example.com/line\nbreak",
            "https://",
            "mailto:",
            "",
            "   "
        ]
        for raw in blockedInputs {
            let link = CardLink(label: "Blocked", urlString: raw)
            #expect(link.validatedURL == nil, "Expected unsafe URL to be blocked: \(raw)")
            #expect(CardLink.validatedURL(from: raw) == nil)
        }
    }

    @Test("CallExporter.sanitizeFilename strips traversal/forbidden chars and uniqueFilePath avoids filename collisions")
    func exporterFilenameSanitizationAndUniquePaths() throws {
        // Traversal, path separators, colons, and control chars
        let malicious = "../../etc/passwd\\secret:title\u{0000}\u{0007}\nreview"
        let sanitized = CallExporter.sanitizeFilename(malicious)
        #expect(!sanitized.contains("/"))
        #expect(!sanitized.contains("\\"))
        #expect(!sanitized.contains(":"))
        #expect(!sanitized.contains(".."))
        #expect(!sanitized.unicodeScalars.contains { CharacterSet.controlCharacters.contains($0) })
        #expect(!sanitized.isEmpty)

        // Empty, whitespace-only, dot-only, and forbidden-only fall back to "Call Notes"
        #expect(CallExporter.sanitizeFilename("") == "Call Notes")
        #expect(CallExporter.sanitizeFilename("   \n\t  ") == "Call Notes")
        #expect(CallExporter.sanitizeFilename("....") == "Call Notes")
        #expect(CallExporter.sanitizeFilename("///\\:::") == "Call Notes")

        // Length cap
        let longTitle = String(repeating: "Quarterly ", count: 20)
        #expect(CallExporter.sanitizeFilename(longTitle, maxLength: 40).count <= 40)
        #expect(CallExporter.sanitizeFilename(longTitle).count <= 80)

        // Collision handling in uniqueFilePath: base.md -> base (2).md -> base (3).md
        let tmpDir = NSTemporaryDirectory() + "cue-unique-\(UUID().uuidString)"
        try FileManager.default.createDirectory(atPath: tmpDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }

        let firstPath = CallExporter.uniqueFilePath(in: tmpDir, baseName: "Weekly Sync", fileExtension: "md")
        #expect(firstPath.hasSuffix("/Weekly Sync.md"))
        try "first".write(toFile: firstPath, atomically: true, encoding: .utf8)

        let secondPath = CallExporter.uniqueFilePath(in: tmpDir, baseName: "Weekly Sync", fileExtension: "md")
        #expect(secondPath.hasSuffix("/Weekly Sync (2).md"))
        try "second".write(toFile: secondPath, atomically: true, encoding: .utf8)

        let thirdPath = CallExporter.uniqueFilePath(in: tmpDir, baseName: "Weekly Sync", fileExtension: "md")
        #expect(thirdPath.hasSuffix("/Weekly Sync (3).md"))
    }

    @Test("CallExporter omits blocked URL schemes from exported Markdown links")
    func exporterFiltersBlockedURLSchemes() throws {
        let tmpDir = NSTemporaryDirectory() + "cue-url-filter-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }

        let safeWeb = CardLink(label: "Q4 Spec", urlString: "https://example.com/q4-spec")
        let safeMail = CardLink(label: "Email Legal", urlString: "mailto:legal@example.com")
        let blockedJS = CardLink(label: "Run JS", urlString: "javascript:alert(1)")
        let blockedData = CardLink(label: "Data URI", urlString: "data:text/html,<b>hi</b>")
        let blockedAppleScript = CardLink(label: "Script", urlString: "applescript://com.apple.scripteditor?action=new")
        let blockedRemoteFile = CardLink(label: "Remote File", urlString: "file://evil.example/secret.txt")
        let blockedSSH = CardLink(label: "SSH Host", urlString: "ssh://admin@host.example")

        #expect(CallExporter.markdownTargetURL(for: blockedJS).isEmpty)
        #expect(CallExporter.markdownTargetURL(for: blockedData).isEmpty)
        #expect(CallExporter.markdownTargetURL(for: blockedAppleScript).isEmpty)
        #expect(CallExporter.markdownTargetURL(for: blockedRemoteFile).isEmpty)
        #expect(CallExporter.markdownTargetURL(for: blockedSSH).isEmpty)

        let tip = TipCard(
            kind: .research,
            title: "Security Review",
            bullets: ["Verified link allowlist."],
            links: [safeWeb, blockedJS, blockedAppleScript, blockedRemoteFile]
        )

        let path = try CallExporter.exportMarkdown(
            title: "Security Check",
            startedAt: Date(),
            endedAt: Date().addingTimeInterval(120),
            dossier: nil,
            summary: "Checked export link hygiene.",
            keyDecisions: [],
            actionItems: [],
            tips: [tip],
            referencedLinks: [safeMail, blockedData, blockedSSH],
            segments: [],
            exportDirectory: tmpDir
        )

        let md = try String(contentsOfFile: path, encoding: .utf8)
        #expect(md.contains("[Q4 Spec](https://example.com/q4-spec)"))
        #expect(md.contains("[Email Legal](mailto:legal@example.com)"))
        #expect(!md.contains("javascript:"))
        #expect(!md.contains("data:text/html"))
        #expect(!md.contains("applescript:"))
        #expect(!md.contains("file://evil.example"))
        #expect(!md.contains("ssh://"))
    }

    @Test("CardVisual clamps tables, charts, metrics, checklists, and person facts to safe rendering bounds")
    func cardVisualClamping() throws {
        // 1. TableVisual clamps columns (6), rows (12), and cell text length
        let wideHeaders = (1...10).map { "Col \($0)" }
        let longCell = String(repeating: "A", count: 300)
        let manyRows = (1...20).map { rowIdx in
            (1...10).map { colIdx in
                (rowIdx == 1 && colIdx == 1) ? longCell : "R\(rowIdx)C\(colIdx)"
            }
        }
        let table = TableVisual(headers: wideHeaders, rows: manyRows)
        #expect(table.headers.count == CardVisual.maxTableColumns)
        #expect(table.rows.count == CardVisual.maxTableRows)
        #expect(table.rows.allSatisfy { $0.count == CardVisual.maxTableColumns })
        #expect(table.rows[0][0].count == CardVisual.maxFieldTextLength)
        #expect(table.rows[0][0].hasSuffix("…"))

        // 2. ChartPoint & ChartVisual clamp count (10) and sanitize non-finite numbers
        let nanPoint = ChartPoint(label: "NaN", value: .nan)
        let infPoint = ChartPoint(label: "Inf", value: .infinity)
        #expect(nanPoint.value == 0)
        #expect(infPoint.value == 0)

        let manyPoints = (1...16).map { ChartPoint(label: "P\($0)", value: Double($0) * 10) }
        let chart = ChartVisual(style: .bar, unit: "$k", points: manyPoints)
        #expect(chart.points.count == CardVisual.maxChartPoints)
        #expect(chart.points.allSatisfy { $0.value.isFinite })

        // 3. Metrics decoding clamps items to maxMetricItems (4) and clamps long labels
        let longLabel = String(repeating: "L", count: 120)
        let metricsItemsJSON = (1...7).map { idx in
            """
            {"label": "\(idx == 1 ? longLabel : "M\(idx)")", "value": "\(idx)0%"}
            """
        }.joined(separator: ",")
        let metricsData = Data("""
        {"type": "metrics", "items": [\(metricsItemsJSON)]}
        """.utf8)
        let decodedMetrics = try JSONDecoder().decode(CardVisual.self, from: metricsData)
        if case .metrics(let items) = decodedMetrics {
            #expect(items.count == CardVisual.maxMetricItems)
            #expect(items[0].label.count == CardVisual.maxShortLabelLength)
            #expect(items[0].label.hasSuffix("…"))
        } else {
            Issue.record("Expected clamped metrics visual")
        }

        // 4. Checklist decoding clamps items to maxChecklistItems (6) and drops blanks
        let checklistJSON = Data("""
        {
          "type": "checklist",
          "items": [
            {"text": "   "},
            {"text": "Item 1"},
            {"text": "Item 2"},
            {"text": "Item 3"},
            {"text": "Item 4"},
            {"text": "Item 5"},
            {"text": "Item 6"},
            {"text": "Item 7"},
            {"text": "Item 8"}
          ]
        }
        """.utf8)
        let decodedChecklist = try JSONDecoder().decode(CardVisual.self, from: checklistJSON)
        if case .checklist(let items) = decodedChecklist {
            #expect(items.count == CardVisual.maxChecklistItems)
            #expect(items.first?.text == "Item 1")
            #expect(items.last?.text == "Item 6")
        } else {
            Issue.record("Expected clamped checklist visual")
        }

        // 5. PersonVisual clamps facts to maxPersonFacts (8) and filters empty strings
        let manyFacts = ["", "   "] + (1...12).map { "Fact \($0)" }
        let person = PersonVisual(
            name: String(repeating: "N", count: 120),
            role: "VP Engineering",
            org: "Northwind",
            facts: manyFacts
        )
        #expect(person.name.count == CardVisual.maxShortLabelLength)
        #expect(person.facts.count == CardVisual.maxPersonFacts)
        #expect(person.facts.first == "Fact 1")
        #expect(person.facts.last == "Fact 8")
    }

    @Test("CallExporter.exportMarkdown overwrites existingPath in place and creates parent directories when needed")
    func exporterOverwritesExistingPathWithoutDuplicate() throws {
        let tmpDir = NSTemporaryDirectory() + "cue-overwrite-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }

        let started = Date()
        let firstEnded = started.addingTimeInterval(300)
        let initialPath = try CallExporter.exportMarkdown(
            title: "Quarterly Sync",
            startedAt: started,
            endedAt: firstEnded,
            dossier: nil,
            summary: "Initial premature summary.",
            keyDecisions: [],
            actionItems: [],
            tips: [],
            segments: [TranscriptSegment(channel: .localMic, text: "First half.", timestamp: started)],
            exportDirectory: tmpDir
        )

        // Overwriting with existingPath writes directly to the same file (no "(2).md" created)
        let secondEnded = started.addingTimeInterval(900)
        let resumedPath = try CallExporter.exportMarkdown(
            title: "Quarterly Sync",
            startedAt: started,
            endedAt: secondEnded,
            dossier: nil,
            summary: "Final complete summary after resume.",
            keyDecisions: ["Ship Phase 1"],
            actionItems: [],
            tips: [],
            segments: [
                TranscriptSegment(channel: .localMic, text: "First half.", timestamp: started),
                TranscriptSegment(channel: .remoteSystem, text: "Second half.", timestamp: started.addingTimeInterval(600))
            ],
            exportDirectory: tmpDir,
            existingPath: initialPath
        )

        #expect(resumedPath == initialPath)
        let files = try FileManager.default.contentsOfDirectory(atPath: tmpDir)
        #expect(files.count == 1)

        let updatedContent = try String(contentsOfFile: resumedPath, encoding: .utf8)
        #expect(updatedContent.contains("Final complete summary after resume."))
        #expect(!updatedContent.contains("Initial premature summary."))
        #expect(updatedContent.contains("Second half."))

        // Nested non-existent parent directory is created automatically for existingPath
        let nestedTarget = (tmpDir as NSString).appendingPathComponent("nested/sub/resumed-call.md")
        let nestedWritten = try CallExporter.exportMarkdown(
            title: "Nested Resume",
            startedAt: started,
            endedAt: secondEnded,
            dossier: nil,
            summary: "Nested export.",
            keyDecisions: [],
            actionItems: [],
            tips: [],
            segments: [],
            exportDirectory: tmpDir,
            existingPath: nestedTarget
        )
        #expect(nestedWritten == nestedTarget)
        #expect(FileManager.default.fileExists(atPath: nestedTarget))
    }
}
