// Ported from macos/Tests/CueCoreTests/PersistenceAndSecurityTests.swift @ upstream 3c93cab
// Plan 007 ports the CardLink/CardVisual tests (Swift lines 43, 66, 166, 300); plan 011 un-skipped line 66.
// The CallExporter tests (plan 014) are in PersistenceAndSecurityTests.Exporter.cs.

using System.Text;
using Cue.Core.Agents;
using Cue.Core.Models;
using Cue.Core.Persistence;
using Cue.Core.Platform;

namespace Cue.Core.Tests;

public sealed partial class PersistenceAndSecurityTests
{
    [Fact(DisplayName = "CardLink classifies Google Docs, Sheets, Slides, rejects unsafe schemes, and extracts from sources")]
    public void CardLinkClassificationAndSafety()
    {
        var doc = new CardLink(label: "Q4 Plan", urlString: "https://docs.google.com/document/d/example-doc/edit");
        var sheet = new CardLink(label: "Financial Model", urlString: "https://docs.google.com/spreadsheets/d/example-sheet/edit");
        var slides = new CardLink(label: "Roadmap Deck", urlString: "https://docs.google.com/presentation/d/example-slides/edit");
        var dangerous = new CardLink(label: "Evil", urlString: "javascript:alert(1)");

        Assert.Equal(LinkKind.GoogleDoc, doc.Kind);
        Assert.NotNull(doc.SafeURL);
        Assert.Equal(LinkKind.GoogleSheet, sheet.Kind);
        Assert.NotNull(sheet.SafeURL);
        Assert.Equal(LinkKind.GoogleSlides, slides.Kind);
        Assert.Null(dangerous.SafeURL);

        var extracted = CardLink.ExtractFromSources(
        [
            "Meeting note https://notes.granola.ai/d/example-note-id",
            "Budget sheet https://docs.google.com/spreadsheets/d/example-budget/edit",
        ]);
        Assert.Equal(2, extracted.Count);
        Assert.Contains(extracted, l => l.Kind == LinkKind.Granola);
        Assert.Contains(extracted, l => l.Kind == LinkKind.GoogleSheet);
    }

    [Fact(DisplayName = "CardVisual decodes primitives and leniently ignores unknown visual types")]
    public void CardVisualDecoding()
    {
        var researchJSON = """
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
        """;
        var decoded = PromptTemplates.DecodeJSON<ResearchWorkerOutput>(researchJSON);
        Assert.True(decoded?.Found == true);
        Assert.Equal(1, decoded?.Links?.Count);
        if (decoded?.Visual?.Value is CardVisual.Metrics metrics)
        {
            Assert.Equal(2, metrics.Items.Count);
            Assert.Equal("$2.4M", metrics.Items[0].Value);
        }
        else
        {
            Assert.Fail("Expected metrics visual");
        }

        var badVisualJSON = """
        {
          "found": true,
          "title": "Still Works",
          "bullets": ["Fallback text preserved"],
          "visual": { "type": "hologram_3d", "data": 42 },
          "context_fact": "Fallback fact."
        }
        """;
        var resilient = PromptTemplates.DecodeJSON<ResearchWorkerOutput>(badVisualJSON);
        Assert.Equal("Still Works", resilient?.Title);
        Assert.Null(resilient?.Visual?.Value);
    }

    [Fact(DisplayName = "CardLink.validatedURL enforces strict scheme allowlist and blocks dangerous schemes, remote file hosts, and control chars")]
    public void CardLinkValidatedURLAllowAndBlockList()
    {
        string[] allowedInputs =
        [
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
            "zoommtg://zoom.us/join?confno=123456789",
        ];
        foreach (var raw in allowedInputs)
        {
            var link = new CardLink(label: "Allowed", urlString: raw);
            Assert.True(link.ValidatedURL is not null, $"Expected allowlisted URL to pass: {raw}");
        }

        string[] blockedInputs =
        [
            "javascript:alert(1)",
            "JAVASCRIPT:alert(1)",
            "data:text/html,<script>alert(1)</script>",
            "vbscript:msgbox(1)",
            "applescript://com.apple.scripteditor?action=new&script=test",
            "ssh://user@host.example",
            "smb://files.example/private",
            "file://evil.example/etc/passwd",
            "https://example.com/path\0null",
            "https://example.com/line\nbreak",
            "https://",
            "mailto:",
            "",
            "   ",
        ];
        foreach (var raw in blockedInputs)
        {
            var link = new CardLink(label: "Blocked", urlString: raw);
            Assert.True(link.ValidatedURL is null, $"Expected unsafe URL to be blocked: {raw}");
            Assert.Null(CardLink.ValidatedURLFrom(raw));
        }
    }

    [Fact(DisplayName = "CardVisual clamps tables, charts, metrics, checklists, and person facts to safe rendering bounds")]
    public void CardVisualClamping()
    {
        // 1. TableVisual clamps columns (6), rows (12), and cell text length
        var wideHeaders = Enumerable.Range(1, 10).Select(i => $"Col {i}").ToArray();
        var longCell = new string('A', 300);
        var manyRows = Enumerable.Range(1, 20).Select(rowIdx =>
            Enumerable.Range(1, 10).Select(colIdx =>
                (rowIdx == 1 && colIdx == 1) ? longCell : $"R{rowIdx}C{colIdx}").ToArray()).ToArray();
        var table = new TableVisual(headers: wideHeaders, rows: manyRows);
        Assert.Equal(CardVisual.MaxTableColumns, table.Headers.Count);
        Assert.Equal(CardVisual.MaxTableRows, table.Rows.Count);
        Assert.All(table.Rows, row => Assert.Equal(CardVisual.MaxTableColumns, row.Count));
        Assert.Equal(CardVisual.MaxFieldTextLength, table.Rows[0][0].Length);
        Assert.EndsWith("\u2026", table.Rows[0][0], StringComparison.Ordinal);

        // 2. ChartPoint & ChartVisual clamp count (10) and sanitize non-finite numbers
        var nanPoint = new ChartPoint(label: "NaN", value: double.NaN);
        var infPoint = new ChartPoint(label: "Inf", value: double.PositiveInfinity);
        Assert.Equal(0, nanPoint.Value);
        Assert.Equal(0, infPoint.Value);

        var manyPoints = Enumerable.Range(1, 16).Select(i => new ChartPoint(label: $"P{i}", value: i * 10.0));
        var chart = new ChartVisual(style: ChartStyle.Bar, unit: "$k", points: manyPoints);
        Assert.Equal(CardVisual.MaxChartPoints, chart.Points.Count);
        Assert.All(chart.Points, p => Assert.True(double.IsFinite(p.Value)));

        // 3. Metrics decoding clamps items to maxMetricItems (4) and clamps long labels
        var longLabel = new string('L', 120);
        var metricsItemsJSON = string.Join(",", Enumerable.Range(1, 7).Select(idx =>
            $$"""
            {"label": "{{(idx == 1 ? longLabel : $"M{idx}")}}", "value": "{{idx}}0%"}
            """));
        var metricsData = Encoding.UTF8.GetBytes($$"""
        {"type": "metrics", "items": [{{metricsItemsJSON}}]}
        """);
        var decodedMetrics = CueJson.Deserialize<CardVisual>(metricsData);
        if (decodedMetrics is CardVisual.Metrics { Items: var items })
        {
            Assert.Equal(CardVisual.MaxMetricItems, items.Count);
            Assert.Equal(CardVisual.MaxShortLabelLength, items[0].Label.Length);
            Assert.EndsWith("\u2026", items[0].Label, StringComparison.Ordinal);
        }
        else
        {
            Assert.Fail("Expected clamped metrics visual");
        }

        // 4. Checklist decoding clamps items to maxChecklistItems (6) and drops blanks
        var checklistJSON = Encoding.UTF8.GetBytes("""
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
        """);
        var decodedChecklist = CueJson.Deserialize<CardVisual>(checklistJSON);
        if (decodedChecklist is CardVisual.Checklist { Items: var checklistItems })
        {
            Assert.Equal(CardVisual.MaxChecklistItems, checklistItems.Count);
            Assert.Equal("Item 1", checklistItems[0].Text);
            Assert.Equal("Item 6", checklistItems[^1].Text);
        }
        else
        {
            Assert.Fail("Expected clamped checklist visual");
        }

        // 5. PersonVisual clamps facts to maxPersonFacts (8) and filters empty strings
        string[] blankFacts = ["", "   "];
        var manyFacts = blankFacts.Concat(Enumerable.Range(1, 12).Select(i => $"Fact {i}"));
        var person = new PersonVisual(
            name: new string('N', 120),
            role: "VP Engineering",
            org: "Northwind",
            facts: manyFacts);
        Assert.Equal(CardVisual.MaxShortLabelLength, person.Name.Length);
        Assert.Equal(CardVisual.MaxPersonFacts, person.Facts.Count);
        Assert.Equal("Fact 1", person.Facts[0]);
        Assert.Equal("Fact 8", person.Facts[person.Facts.Count - 1]);
    }

    // MARK: - Windows-specific

    [Fact(DisplayName = "CardLink.validatedURL rejects Windows protocol handlers and UNC file targets")]
    public void CardLinkRejectsWindowsProtocolHandlers()
    {
        string[] blockedInputs =
        [
            "ms-msdt:/id PCWDiagnostic /skip force /param \"IT_BrowseForFile=calc\"",
            "search-ms:query=report&crumb=location:\\\\evil.example\\share",
            "ms-officecmd:{\"id\":3,\"LocalProviders.LaunchOfficeAppForResult\":{}}",
            "ms-excel:ofe|u|https://evil.example/payload.xlsx",
            "file://server/share/payload.exe",
            // UNC spellings that also reach a remote host on Windows.
            "file:////server/share/payload.exe",
            "file://localhost//server/share/payload.exe",
            "//server/share/payload.exe",
            "\\\\server\\share\\payload.exe",
        ];
        foreach (var raw in blockedInputs)
        {
            var link = new CardLink(label: "Blocked", urlString: raw);
            Assert.True(link.ValidatedURL is null, $"Expected Windows-dangerous URL to be blocked: {raw}");
            Assert.Null(CardLink.ValidatedURLFrom(raw));
        }

        // Local, non-UNC file URLs stay allowed.
        Assert.NotNull(CardLink.ValidatedURLFrom("file:///C:/Users/me/notes.md"));
    }

    [Theory(DisplayName = "CardLink accepts drive-letter absolute paths as local files and exports file:/// URLs")]
    [InlineData(@"C:\Users\me\notes.md", @"C:\Users\me\notes.md", "file:///C:/Users/me/notes.md")]
    [InlineData("C:/Users/me/notes.md", @"C:\Users\me\notes.md", "file:///C:/Users/me/notes.md")]
    [InlineData(@"d:\work\a.cs:42", @"d:\work\a.cs", "file:///d:/work/a.cs")]
    [InlineData(@"C:\My Docs\100%25 #1.md", @"C:\My Docs\100%25 #1.md", "file:///C:/My%20Docs/100%2525%20%231.md")]
    public void CardLinkAcceptsDriveLetterPaths(string raw, string localPath, string target)
    {
        var link = new CardLink(label: "", urlString: raw);

        Assert.Equal(LinkKind.LocalFile, link.Kind);
        var url = link.ValidatedURL;
        Assert.NotNull(url);
        Assert.True(url.IsFile);
        Assert.False(url.IsUnc);
        Assert.Equal(localPath, url.LocalPath);
        // MarkdownMemoryStore writes OriginalString, so it must be the URL form too.
        Assert.Equal(target, url.OriginalString);
        Assert.Equal(target, CallExporter.MarkdownTargetURL(link));
    }

    [Theory(DisplayName = "CardLink rejects UNC, device, drive-relative, stream and control-character paths")]
    [InlineData(@"\\server\share\a.md")]
    [InlineData(@"\\?\C:\Users\me\a.md")]
    [InlineData(@"\\?\UNC\server\share\a.md")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData("//?/C:/Users/me/a.md")]
    [InlineData("//./pipe/cue")]
    [InlineData(@"\??\C:\a.md")]
    [InlineData("C:")]
    [InlineData("C:notes.md")]
    [InlineData(@"\Users\me\a.md")]
    [InlineData(@"C:\Users\me\a.md:hidden")]
    [InlineData(@"C:\Users\me\a.md::$DATA")]
    [InlineData("C:\\Users\\me\\a\0.md")]
    [InlineData("C:\\Users\\me\\a\nb.md")]
    [InlineData(@"1:\a.md")]
    public void CardLinkRejectsUnsafeWindowsPaths(string raw)
    {
        var link = new CardLink(label: "Blocked", urlString: raw);

        Assert.Null(CardLink.ValidatedURLFrom(raw));
        Assert.Empty(CallExporter.MarkdownTargetURL(link));
    }

    [Fact(DisplayName = "CardLink.extractFromSources keeps ~/ files as valid, exportable links")]
    public void CardLinkExtractsHomeRelativeSources()
    {
        var folder = ".cue-test-" + Guid.NewGuid().ToString("N");
        var directory = Directory.CreateDirectory(Path.Join(CuePaths.Home(), folder));
        try
        {
            var file = Path.Join(directory.FullName, "notes.md");
            File.WriteAllText(file, "x");

            var link = Assert.Single(CardLink.ExtractFromSources([$"See ~/{folder}/notes.md for details"]));

            Assert.Equal(LinkKind.LocalFile, link.Kind);
            Assert.Equal("notes.md", link.Label);
            Assert.Equal(file, link.SafeURL?.LocalPath);
            Assert.Equal(new Uri(file).AbsoluteUri, CallExporter.MarkdownTargetURL(link));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact(DisplayName = "CardLink.ExtractFromSources extracts existing Windows drive-letter paths and skips missing or invalid ones")]
    public void CardLinkExtractsExistingWindowsDrivePaths()
    {
        var directory = Directory.CreateTempSubdirectory("cue-link-");
        try
        {
            var existing = Path.Join(directory.FullName, "brief.md");
            var missing = Path.Join(directory.FullName, "missing.md");
            File.WriteAllText(existing, "notes");

            var extracted = CardLink.ExtractFromSources(
            [
                $"Context in {existing} and missing {missing}.",
                @"Invalid \\server\share\notes.md and C:\not-here\nope.md",
            ]);

            var link = Assert.Single(extracted);
            Assert.Equal(LinkKind.LocalFile, link.Kind);
            Assert.Equal("brief.md", link.Label);
            Assert.Equal(existing, link.SafeURL?.LocalPath);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
