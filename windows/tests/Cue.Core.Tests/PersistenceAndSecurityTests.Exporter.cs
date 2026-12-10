// Ported from macos/Tests/CueCoreTests/PersistenceAndSecurityTests.swift @ upstream 3c93cab
// Plan 014: the CallExporter tests (Swift lines 8, 34, 110, 152, 210, 250, 387) plus Windows-specific ones.

using System.Text;
using Cue.Core.Agents;
using Cue.Core.Models;
using Cue.Core.Persistence;

namespace Cue.Core.Tests;

public sealed partial class PersistenceAndSecurityTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    private string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cue-tests", Guid.NewGuid().ToString("N"));
        _tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs.Where(Directory.Exists))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact(DisplayName = "CallExporter writes well-formed Markdown file")]
    public void MarkdownExport()
    {
        var tmpDir = MakeTempDir();

        var path = CallExporter.ExportMarkdown(
            title: "Product Sync / Q4: Review",
            startedAt: DateTimeOffset.UtcNow,
            endedAt: DateTimeOffset.UtcNow.AddSeconds(600),
            dossier: new CallDossier(meetingTitle: "Product Sync", attendees: ["Jordan", "Taylor"]),
            summary: "Aligned on launch timeline.",
            keyDecisions: ["Ship beta on Oct 15"],
            actionItems: ["Jordan: share updated spec"],
            tips: [new TipCard(kind: TipKind.Research, title: "Spec v2", bullets: ["Includes offline mode"], sources: ["docs/spec.md"])],
            segments: [new TranscriptSegment(channel: AudioChannel.RemoteSystem, speakerLabel: "Jordan", text: "Let's target Oct 15.")],
            exportDirectory: tmpDir);

        Assert.True(File.Exists(path));
        var content = File.ReadAllText(path);
        Assert.Contains("# Product Sync / Q4: Review", content, StringComparison.Ordinal);
        Assert.Contains("Aligned on launch timeline.", content, StringComparison.Ordinal);
        Assert.Contains("- [ ] Jordan: share updated spec", content, StringComparison.Ordinal);
        Assert.Contains("Jordan: Let's target Oct 15.", content, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "CallExporter truncates long filenames cleanly at word boundaries")]
    public void WordBoundaryFilenameTruncation()
    {
        const string raw = "Product call: debrief on Northwind Q4 roadmap review and demo of new live copilot app";
        var sanitized = CallExporter.SanitizeFilename(raw, maxLength: 60);
        Assert.True(sanitized.Length <= 60);
        Assert.False(sanitized.EndsWith(" a", StringComparison.Ordinal));
        Assert.DoesNotContain(":", sanitized, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "CallContextStore deduplicates referenced links and CallExporter writes Referenced Docs & visual tables")]
    public async Task LinksRegistryAndMarkdownVisualExport()
    {
        var store = new CallContextStore();
        var sheet1 = new CardLink(label: "Model", urlString: "https://docs.google.com/spreadsheets/d/example-model/edit#gid=0");
        var sheet2 = new CardLink(label: "Model Dup", urlString: "https://docs.google.com/spreadsheets/d/example-model/edit#gid=99");
        var added = await store.RegisterLinks([sheet1, sheet2]);
        Assert.Single(added);

        var digest = await store.RenderContextDigest();
        Assert.Contains("Known Docs & Links", digest, StringComparison.Ordinal);
        Assert.Contains("[Sheet] Model", digest, StringComparison.Ordinal);

        var tmpDir = MakeTempDir();

        var tip = new TipCard(
            kind: TipKind.Research,
            title: "Regional Pricing Comparison",
            bullets: ["North America enterprise tier is $500/seat."],
            links: [sheet1],
            visual: new CardVisual.Table(new TableVisual(headers: ["Region", "Price"], rows: [["US", "$500"], ["EU", "$550"]])));
        var path = CallExporter.ExportMarkdown(
            title: "Pricing Review",
            startedAt: DateTimeOffset.UtcNow,
            endedAt: DateTimeOffset.UtcNow.AddSeconds(300),
            dossier: null,
            summary: "Reviewed regional pricing.",
            keyDecisions: [],
            actionItems: [],
            tips: [tip],
            referencedLinks: [sheet1],
            segments: [],
            exportDirectory: tmpDir);
        var md = File.ReadAllText(path);
        Assert.Contains("## Referenced Docs & Links", md, StringComparison.Ordinal);
        Assert.Contains("**[Sheet]** [Model](https://docs.google.com/spreadsheets/d/example-model/edit#gid=0)", md, StringComparison.Ordinal);
        Assert.Contains("| Region | Price |", md, StringComparison.Ordinal);
        Assert.Contains("| US | $500 |", md, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "CallContextStore unregisters failed/empty research queries for retry and CallExporter avoids double file://")]
    public async Task RetryUnregistrationAndLocalFileMarkdownLinks()
    {
        var store = new CallContextStore();
        Assert.True(await store.RegisterResearchQueryIfNew("Confirmed Q4 investors"));
        Assert.False(await store.RegisterResearchQueryIfNew("Confirmed Q4 investors"));
        await store.UnregisterResearchQuery("Confirmed Q4 investors");
        Assert.True(await store.RegisterResearchQueryIfNew("Confirmed Q4 investors"));

        var rawPathLink = new CardLink(label: "spec.md", urlString: "/tmp/spec.md", kind: LinkKind.LocalFile);
        var alreadyFileURL = new CardLink(label: "spec.md", urlString: "file:///tmp/spec.md", kind: LinkKind.LocalFile);
        Assert.Equal("file:///tmp/spec.md", CallExporter.MarkdownTargetURL(rawPathLink));
        Assert.Equal("file:///tmp/spec.md", CallExporter.MarkdownTargetURL(alreadyFileURL));
    }

    [Fact(DisplayName = "CallExporter.sanitizeFilename strips traversal/forbidden chars and uniqueFilePath avoids filename collisions")]
    public void ExporterFilenameSanitizationAndUniquePaths()
    {
        // Traversal, path separators, colons, and control chars
        const string malicious = "../../etc/passwd\\secret:title\0\u0007\nreview";
        var sanitized = CallExporter.SanitizeFilename(malicious);
        Assert.DoesNotContain("/", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(":", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("..", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(sanitized, char.IsControl);
        Assert.NotEmpty(sanitized);

        // Empty, whitespace-only, dot-only, and forbidden-only fall back to "Call Notes"
        Assert.Equal("Call Notes", CallExporter.SanitizeFilename(""));
        Assert.Equal("Call Notes", CallExporter.SanitizeFilename("   \n\t  "));
        Assert.Equal("Call Notes", CallExporter.SanitizeFilename("...."));
        Assert.Equal("Call Notes", CallExporter.SanitizeFilename("///\\:::"));

        // Length cap
        var longTitle = string.Concat(Enumerable.Repeat("Quarterly ", 20));
        Assert.True(CallExporter.SanitizeFilename(longTitle, maxLength: 40).Length <= 40);
        Assert.True(CallExporter.SanitizeFilename(longTitle).Length <= 80);

        // Collision handling in uniqueFilePath: base.md -> base (2).md -> base (3).md
        var tmpDir = MakeTempDir();
        Directory.CreateDirectory(tmpDir);

        // Windows: the separator before the file name is "\".
        var separator = Path.DirectorySeparatorChar;
        var firstPath = CallExporter.UniqueFilePath(tmpDir, baseName: "Weekly Sync", fileExtension: "md");
        Assert.EndsWith($"{separator}Weekly Sync.md", firstPath, StringComparison.Ordinal);
        File.WriteAllText(firstPath, "first");

        var secondPath = CallExporter.UniqueFilePath(tmpDir, baseName: "Weekly Sync", fileExtension: "md");
        Assert.EndsWith($"{separator}Weekly Sync (2).md", secondPath, StringComparison.Ordinal);
        File.WriteAllText(secondPath, "second");

        var thirdPath = CallExporter.UniqueFilePath(tmpDir, baseName: "Weekly Sync", fileExtension: "md");
        Assert.EndsWith($"{separator}Weekly Sync (3).md", thirdPath, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "CallExporter omits blocked URL schemes from exported Markdown links")]
    public void ExporterFiltersBlockedURLSchemes()
    {
        var tmpDir = MakeTempDir();

        var safeWeb = new CardLink(label: "Q4 Spec", urlString: "https://example.com/q4-spec");
        var safeMail = new CardLink(label: "Email Legal", urlString: "mailto:legal@example.com");
        var blockedJS = new CardLink(label: "Run JS", urlString: "javascript:alert(1)");
        var blockedData = new CardLink(label: "Data URI", urlString: "data:text/html,<b>hi</b>");
        var blockedAppleScript = new CardLink(label: "Script", urlString: "applescript://com.apple.scripteditor?action=new");
        var blockedRemoteFile = new CardLink(label: "Remote File", urlString: "file://evil.example/secret.txt");
        var blockedSSH = new CardLink(label: "SSH Host", urlString: "ssh://admin@host.example");

        Assert.Empty(CallExporter.MarkdownTargetURL(blockedJS));
        Assert.Empty(CallExporter.MarkdownTargetURL(blockedData));
        Assert.Empty(CallExporter.MarkdownTargetURL(blockedAppleScript));
        Assert.Empty(CallExporter.MarkdownTargetURL(blockedRemoteFile));
        Assert.Empty(CallExporter.MarkdownTargetURL(blockedSSH));

        var tip = new TipCard(
            kind: TipKind.Research,
            title: "Security Review",
            bullets: ["Verified link allowlist."],
            links: [safeWeb, blockedJS, blockedAppleScript, blockedRemoteFile]);

        var path = CallExporter.ExportMarkdown(
            title: "Security Check",
            startedAt: DateTimeOffset.UtcNow,
            endedAt: DateTimeOffset.UtcNow.AddSeconds(120),
            dossier: null,
            summary: "Checked export link hygiene.",
            keyDecisions: [],
            actionItems: [],
            tips: [tip],
            referencedLinks: [safeMail, blockedData, blockedSSH],
            segments: [],
            exportDirectory: tmpDir);

        var md = File.ReadAllText(path);
        Assert.Contains("[Q4 Spec](https://example.com/q4-spec)", md, StringComparison.Ordinal);
        Assert.Contains("[Email Legal](mailto:legal@example.com)", md, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:", md, StringComparison.Ordinal);
        Assert.DoesNotContain("data:text/html", md, StringComparison.Ordinal);
        Assert.DoesNotContain("applescript:", md, StringComparison.Ordinal);
        Assert.DoesNotContain("file://evil.example", md, StringComparison.Ordinal);
        Assert.DoesNotContain("ssh://", md, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "CallExporter.exportMarkdown overwrites existingPath in place and creates parent directories when needed")]
    public void ExporterOverwritesExistingPathWithoutDuplicate()
    {
        var tmpDir = MakeTempDir();

        var started = DateTimeOffset.UtcNow;
        var firstEnded = started.AddSeconds(300);
        var initialPath = CallExporter.ExportMarkdown(
            title: "Quarterly Sync",
            startedAt: started,
            endedAt: firstEnded,
            dossier: null,
            summary: "Initial premature summary.",
            keyDecisions: [],
            actionItems: [],
            tips: [],
            segments: [new TranscriptSegment(channel: AudioChannel.LocalMic, text: "First half.", timestamp: started)],
            exportDirectory: tmpDir);

        // Overwriting with existingPath writes directly to the same file (no "(2).md" created)
        var secondEnded = started.AddSeconds(900);
        var resumedPath = CallExporter.ExportMarkdown(
            title: "Quarterly Sync",
            startedAt: started,
            endedAt: secondEnded,
            dossier: null,
            summary: "Final complete summary after resume.",
            keyDecisions: ["Ship Phase 1"],
            actionItems: [],
            tips: [],
            segments:
            [
                new TranscriptSegment(channel: AudioChannel.LocalMic, text: "First half.", timestamp: started),
                new TranscriptSegment(channel: AudioChannel.RemoteSystem, text: "Second half.", timestamp: started.AddSeconds(600)),
            ],
            exportDirectory: tmpDir,
            existingPath: initialPath);

        Assert.Equal(initialPath, resumedPath);
        Assert.Single(Directory.GetFileSystemEntries(tmpDir));

        var updatedContent = File.ReadAllText(resumedPath);
        Assert.Contains("Final complete summary after resume.", updatedContent, StringComparison.Ordinal);
        Assert.DoesNotContain("Initial premature summary.", updatedContent, StringComparison.Ordinal);
        Assert.Contains("Second half.", updatedContent, StringComparison.Ordinal);

        // Nested non-existent parent directory is created automatically for existingPath
        var nestedTarget = Path.Combine(tmpDir, "nested", "sub", "resumed-call.md");
        var nestedWritten = CallExporter.ExportMarkdown(
            title: "Nested Resume",
            startedAt: started,
            endedAt: secondEnded,
            dossier: null,
            summary: "Nested export.",
            keyDecisions: [],
            actionItems: [],
            tips: [],
            segments: [],
            exportDirectory: tmpDir,
            existingPath: nestedTarget);
        Assert.Equal(nestedTarget, nestedWritten);
        Assert.True(File.Exists(nestedTarget));
    }

    // MARK: - Windows-specific

    [Fact(DisplayName = "CallExporter.sanitizeFilename handles Windows reserved names, forbidden characters and trailing dots")]
    public void SanitizeFilenameHandlesWindowsReservedNamesAndChars()
    {
        Assert.Equal("CON_", CallExporter.SanitizeFilename("CON"));
        Assert.Equal("nul_.txt", CallExporter.SanitizeFilename("nul.txt"));
        Assert.Equal("lpt1_ .log", CallExporter.SanitizeFilename("lpt1 .log"));
        Assert.Equal("Console", CallExporter.SanitizeFilename("Console"));

        var forbidden = CallExporter.SanitizeFilename("a:b|c?.md");
        Assert.Equal(-1, forbidden.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']));

        Assert.Equal("name", CallExporter.SanitizeFilename("name. "));

        Assert.True(CallExporter.SanitizeFilename(new string('x', 300)).Length <= 80);
        Assert.True(CallExporter.SanitizeFilename("aux." + new string('x', 300)).Length <= 80);
    }

    [Fact(DisplayName = "CallExporter output matches the macOS Markdown layout byte for byte")]
    public void ExporterMatchesMacOSLayout()
    {
        var tmpDir = MakeTempDir();
        var started = new DateTimeOffset(2026, 10, 2, 15, 4, 5, TimeSpan.Zero);
        var segment = new TranscriptSegment(channel: AudioChannel.LocalMic, text: "Hi.", timestamp: started);

        static TipCard Pinned(string title, CardVisual visual) =>
            new(kind: TipKind.Nudge, title: title, bullets: [], visual: visual, isPinned: true);

        var path = CallExporter.ExportMarkdown(
            title: "  ",
            startedAt: started,
            endedAt: started.AddSeconds(90),
            dossier: null,
            summary: "",
            keyDecisions: [],
            actionItems: [],
            tips:
            [
                Pinned("Chart", new CardVisual.Chart(new ChartVisual(
                    unit: "k",
                    points:
                    [
                        new ChartPoint("A", 10), new ChartPoint("B", -2.5), new ChartPoint("C", 0.00001),
                        new ChartPoint("D", 1e16), new ChartPoint("E", 0.0001), new ChartPoint("F", 1e15),
                    ]))),
                Pinned("Metrics", new CardVisual.Metrics([new MetricItem("ARR", "$2M", note: "up")])),
                Pinned("Quote", new CardVisual.Quote(new QuoteVisual("Sam", "Ship it", "00:12"))),
                Pinned("Person", new CardVisual.Person(new PersonVisual("Sam", org: "Northwind", facts: ["Likes brevity"]))),
                Pinned("List", new CardVisual.Checklist([new ChecklistItem("Done", isChecked: true), new ChecklistItem("Open")])),
            ],
            referencedLinks: [new CardLink("[Spec]", "https://Example.com/a b")],
            segments: [segment],
            exportDirectory: tmpDir);

        string[] expected =
        [
            "# Call Notes",
            "",
            "- **Started:** 2026-10-02T15:04:05Z",
            "- **Ended:** 2026-10-02T15:05:35Z",
            "",
            "## Summary",
            "",
            "_No summary generated._",
            "",
            "## Referenced Docs & Links",
            "",
            "- **[Link]** [\\[Spec\\]](https://Example.com/a%20b)",
            "",
            "## Key Research & Pinned Tips",
            "",
            "### Chart (Tip)",
            "",
            "- A: 10.0k",
            "- B: -2.5k",
            "- C: 1e-05k",
            "- D: 1e+16k",
            "- E: 0.0001k",
            "- F: 1000000000000000.0k",
            "",
            "### Metrics (Tip)",
            "",
            "| ARR |",
            "| --- |",
            "| **$2M** (up) |",
            "",
            "### Quote (Tip)",
            "",
            "> \"Ship it\" \u2014 _Sam \u00B7 00:12_",
            "",
            "### Person (Tip)",
            "",
            "- **Sam \u00B7 Northwind**",
            "  - Likes brevity",
            "",
            "### List (Tip)",
            "",
            "- [x] Done",
            "- [ ] Open",
            "",
            "",
            "## Transcript",
            "",
            segment.FormattedLine,
            "",
        ];
        Assert.Equal(Encoding.UTF8.GetBytes(string.Join('\n', expected)), File.ReadAllBytes(path));
    }
}
