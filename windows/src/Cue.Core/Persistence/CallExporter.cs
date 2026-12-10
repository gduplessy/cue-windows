// Ported from macos/Sources/CueCore/Persistence/CallExporter.swift @ upstream 3c93cab

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cue.Core.Memory;
using Cue.Core.Models;
using Cue.Core.Platform;

namespace Cue.Core.Persistence;

/// <summary>
/// Writes post-call Markdown reports (dossier, summary, decisions, action items, tips, and full transcript)
/// and optionally hands the saved file to the user's configured CLI agent to sync with their own installed skills.
/// </summary>
public static partial class CallExporter
{
    private const string FallbackName = "Call Notes";

    public static string ExportMarkdown(
        string title,
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        CallDossier? dossier,
        string summary,
        IReadOnlyList<string> keyDecisions,
        IReadOnlyList<string> actionItems,
        IReadOnlyList<TipCard> tips,
        IReadOnlyList<TranscriptSegment> segments,
        string exportDirectory,
        IReadOnlyList<CardLink>? referencedLinks = null,
        string? existingPath = null)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(keyDecisions);
        ArgumentNullException.ThrowIfNull(actionItems);
        ArgumentNullException.ThrowIfNull(tips);
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(exportDirectory);

        var displayTitle = SwiftText.TrimWhitespaceAndNewlines(title);
        var resolvedTitle = displayTitle.Length == 0 ? FallbackName : displayTitle;

        var fullPath = ResolveTargetPath(resolvedTitle, startedAt, exportDirectory, existingPath);

        var md = new List<string>
        {
            $"# {resolvedTitle}",
            "",
            $"- **Started:** {Iso8601(startedAt)}",
            $"- **Ended:** {Iso8601(endedAt)}",
        };

        if (dossier is { } brief && !brief.Attendees.IsEmpty)
        {
            md.Add($"- **Attendees:** {string.Join(", ", brief.Attendees)}");
        }

        md.AddRange(["", "## Summary", "", summary.Length == 0 ? "_No summary generated._" : summary]);

        if (keyDecisions.Count > 0)
        {
            md.AddRange(["", "## Key Decisions", ""]);
            md.AddRange(keyDecisions.Select(d => $"- {d}"));
        }

        if (actionItems.Count > 0)
        {
            md.AddRange(["", "## Action Items", ""]);
            md.AddRange(actionItems.Select(a => $"- [ ] {a}"));
        }

        // Deduplicate & validate links across explicit referencedLinks + tips using CardLink.ValidatedURL
        var allLinks = new List<(CardLink Link, string Target)>();
        var seenLinks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in (referencedLinks ?? []).Concat(tips.SelectMany(t => t.Links)))
        {
            var target = MarkdownTargetURL(link);
            if (target.Length != 0 && seenLinks.Add(link.CanonicalKey))
            {
                allLinks.Add((link, target));
            }
        }
        if (allLinks.Count > 0)
        {
            md.AddRange(["", "## Referenced Docs & Links", ""]);
            md.AddRange(allLinks.Select(e => $"- **[{e.Link.Kind.BadgeLabel}]** [{EscapeMarkdownLabel(e.Link.Label)}]({e.Target})"));
        }

        var pinnedOrResearch = tips
            .Where(t => !t.IsDismissed && (t.IsPinned || t.Kind is TipKind.Research or TipKind.Contradiction))
            .ToList();
        if (pinnedOrResearch.Count > 0)
        {
            md.AddRange(["", "## Key Research & Pinned Tips", ""]);
            foreach (var tip in pinnedOrResearch)
            {
                md.Add($"### {tip.Title} ({tip.Kind.DisplayName})");
                md.AddRange(tip.Bullets.Select(b => $"- {b}"));
                if (tip.Visual is { } visual)
                {
                    var visualLines = RenderVisualMarkdown(visual);
                    if (visualLines.Count > 0)
                    {
                        md.Add("");
                        md.AddRange(visualLines);
                    }
                }
                var validTipLinks = tip.Links
                    .Select(link => (link.Label, Target: MarkdownTargetURL(link)))
                    .Where(l => l.Target.Length != 0)
                    .Select(l => $"[{EscapeMarkdownLabel(l.Label)}]({l.Target})")
                    .ToList();
                if (validTipLinks.Count > 0)
                {
                    md.Add($"- _Links: {string.Join(" \u00B7 ", validTipLinks)}_");
                }
                if (!tip.Sources.IsEmpty)
                {
                    md.Add($"- _Sources: {string.Join(", ", tip.Sources)}_");
                }
                md.Add("");
            }
        }

        md.AddRange(["", "## Transcript", ""]);
        if (segments.Count == 0)
        {
            md.Add("_No transcript captured._");
        }
        else
        {
            md.AddRange(segments.Select(s => s.FormattedLine));
        }
        md.Add("");

        // Windows: LF line endings and no BOM, so the file is byte-identical to the macOS export.
        MarkdownMemoryStore.WriteBytesAtomic(
            Path.GetFullPath(fullPath),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(string.Join('\n', md)));
        return fullPath;
    }

    /// <summary>Returns a validated URL string suitable for Markdown links, or an empty string if the URL scheme is disallowed.</summary>
#pragma warning disable CA1055 // Swift name and String result kept 1:1; "" means blocked.
    public static string MarkdownTargetURL(CardLink link)
#pragma warning restore CA1055
    {
        ArgumentNullException.ThrowIfNull(link);
        var url = link.ValidatedURL;
        if (url is null)
        {
            return "";
        }
        var raw = SwiftText.TrimWhitespaceAndNewlines(link.UrlString);
        // Local paths ("/…", "~/…") become file URLs; everything else keeps the author's spelling.
        // Windows: Uri.AbsoluteUri would lower-case hosts and add trailing slashes, which Foundation's
        // absoluteString does not, so only the characters Foundation percent-encodes are rewritten.
        // Windows: drive-letter paths ("C:\…") are local paths too.
        return CardLink.IsLocalPath(raw)
            ? url.AbsoluteUri
            : PercentEncodeInvalidCharacters(raw);
    }

    /// <summary>Resolves a collision-free file path inside <paramref name="directory"/> (<c>baseName.md</c>, <c>baseName (2).md</c>, ...).</summary>
    public static string UniqueFilePath(string directory, string baseName, string fileExtension = "md")
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(baseName);
        ArgumentNullException.ThrowIfNull(fileExtension);

        var ext = fileExtension.Trim('.');
        string Candidate(string stem) => Path.Join(directory, ext.Length == 0 ? stem : $"{stem}.{ext}");

        var firstPath = Candidate(baseName);
        if (!Path.Exists(firstPath))
        {
            return firstPath;
        }

        for (var index = 2; index <= 999; index++)
        {
            var candidatePath = Candidate(string.Create(CultureInfo.InvariantCulture, $"{baseName} ({index})"));
            if (!Path.Exists(candidatePath))
            {
                return candidatePath;
            }
        }

        var suffix = Guid.NewGuid().ToString("N")[..8];
        return Candidate($"{baseName} ({suffix})");
    }

    /// <summary>
    /// Sanitizes an arbitrary call title into a safe, portable single-component filename slug:
    /// strips path separators (<c>/</c>, <c>\</c>, <c>:</c>), control characters, collapses <c>..</c> traversal sequences,
    /// handles empty/whitespace/dot-only inputs, and truncates cleanly at word boundaries.
    /// </summary>
    /// <remarks>
    /// Windows: the result also never ends in a dot or space and is never a reserved device name
    /// (<c>CON</c> -> <c>CON_</c>, <c>nul.txt</c> -> <c>nul_.txt</c>).
    /// </remarks>
    public static string SanitizeFilename(string raw, int maxLength = 80)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var effectiveMax = Math.Max(1, maxLength);

        var cleaned = string.Create(raw.Length, raw, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = c is '/' or '\\' or ':' or '?' or '%' or '*' or '|' or '"' or '<' or '>'
                    || SwiftText.IsControlCharacter(c) ? ' ' : c;
            }
        });

        while (cleaned.Contains("..", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("..", " ", StringComparison.Ordinal);
        }

        cleaned = SwiftText.Trim(
            WhitespaceRunRegex().Replace(cleaned, " "),
            static c => c == '.' || SwiftText.IsWhitespaceOrNewline(c));

        if (cleaned.Length == 0)
        {
            return FallbackName;
        }
        if (SwiftText.CharacterCount(cleaned) <= effectiveMax)
        {
            return AvoidReservedDeviceName(cleaned, effectiveMax);
        }

        // Truncate cleanly at a word boundary so filenames never end mid-word
        var prefix = SwiftText.PrefixCharacters(cleaned, effectiveMax);
        var lastSpace = prefix.LastIndexOf(' ');
        if (lastSpace >= 0 && SwiftText.CharacterCount(prefix[..lastSpace]) > effectiveMax / 2)
        {
            prefix = prefix[..lastSpace];
        }
        var trimmed = SwiftText.Trim(prefix, " -_.,");
        return trimmed.Length == 0 ? FallbackName : AvoidReservedDeviceName(trimmed, effectiveMax);
    }

    // Windows: "CON", "con.md" and "nul .txt" all open a device instead of a file.
    private static string AvoidReservedDeviceName(string name, int maxLength)
    {
        var firstDot = name.IndexOf('.', StringComparison.Ordinal);
        var stem = (firstDot < 0 ? name : name[..firstDot]).TrimEnd(' ');
        if (!MarkdownMemoryStore.ReservedDeviceNames.Contains(stem))
        {
            return name;
        }
        var renamed = name.Insert(stem.Length, "_");
        if (SwiftText.CharacterCount(renamed) <= maxLength || maxLength <= stem.Length)
        {
            return renamed;
        }
        return SwiftText.PrefixCharacters(renamed, maxLength).TrimEnd(' ', '.');
    }

    private static string ResolveTargetPath(string resolvedTitle, DateTimeOffset startedAt, string exportDirectory, string? existingPath)
    {
        var rawExisting = existingPath is null ? "" : SwiftText.TrimWhitespaceAndNewlines(existingPath);
        if (rawExisting.Length != 0)
        {
            var expandedExisting = ExpandTilde(rawExisting);
            // Windows: either separator marks a directory.
            if (!Directory.Exists(expandedExisting) && !Path.EndsInDirectorySeparator(expandedExisting))
            {
                var parentDir = Path.GetDirectoryName(expandedExisting);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }
                return expandedExisting;
            }
        }

        var expandedDir = ExpandTilde(exportDirectory);
        Directory.CreateDirectory(expandedDir);

        var stamp = TimeZoneInfo.ConvertTime(startedAt, TimeZoneInfo.Local)
            .ToString("yyyy-MM-dd HH-mm", CultureInfo.InvariantCulture);
        var baseName = $"{stamp} - {SanitizeFilename(resolvedTitle)}";
        return UniqueFilePath(expandedDir, baseName);
    }

    /// <summary>Swift <c>NSString.expandingTildeInPath</c> for <c>~</c> and <c>~/</c>.</summary>
    private static string ExpandTilde(string path)
    {
        if (path == "~")
        {
            return CuePaths.Home();
        }
        return path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal)
            ? Path.Join(CuePaths.Home(), path[2..])
            : path;
    }

    /// <summary><c>ISO8601DateFormatter()</c> defaults: internet date-time in UTC.</summary>
    private static string Iso8601(DateTimeOffset date) => SwiftTimeZone.Iso8601InternetDateTime(date, TimeZoneInfo.Utc);

    private static List<string> RenderVisualMarkdown(CardVisual visual)
    {
        switch (visual)
        {
            case CardVisual.Metrics { Items: var items }:
                if (items.IsEmpty)
                {
                    return [];
                }
                return
                [
                    TableRow(items.Select(i => i.Label)),
                    TableRow(items.Select(_ => "---")),
                    TableRow(items.Select(i => i.Note is null ? $"**{i.Value}**" : $"**{i.Value}** ({i.Note})")),
                ];

            case CardVisual.Table { Value: var table }:
                if (table.Headers.IsEmpty)
                {
                    return [];
                }
                var lines = new List<string> { TableRow(table.Headers), TableRow(table.Headers.Select(_ => "---")) };
                lines.AddRange(table.Rows.Select(row => TableRow(row)));
                return lines;

            case CardVisual.Chart { Value: var chart }:
                var unit = chart.Unit ?? "";
                return [.. chart.Points.Select(p => $"- {p.Label}: {SwiftDescription(p.Value)}{unit}")];

            case CardVisual.Quote { Value: var quote }:
                var meta = string.Join(" \u00B7 ", new[] { quote.Speaker, quote.Timestamp }.OfType<string>());
                return [$"> \"{quote.Text}\" \u2014 _{meta}_"];

            case CardVisual.Person { Value: var person }:
                var header = string.Join(" \u00B7 ", new[] { person.Name, person.Role, person.Org }.OfType<string>());
                return [$"- **{header}**", .. person.Facts.Select(f => $"  - {f}")];

            case CardVisual.Checklist { Items: var checklist }:
                return [.. checklist.Select(i => $"- [{(i.IsChecked ? "x" : " ")}] {i.Text}")];

            default:
                throw new ArgumentOutOfRangeException(nameof(visual));
        }
    }

    private static string TableRow(IEnumerable<string> cells) => $"| {string.Join(" | ", cells)} |";

    /// <summary>
    /// Swift <c>Double.description</c>: shortest round-trip digits, always with a fraction ("10.0"),
    /// exponent form only below 1e-4 or above 2^53.
    /// </summary>
    private static string SwiftDescription(double value)
    {
        // "R" gives the shortest round-trip digits; "E16" gives the decimal exponent of the first one.
        var roundTrip = value.ToString("R", CultureInfo.InvariantCulture);
        var mantissa = roundTrip.Split('E')[0];
        var sign = mantissa.StartsWith('-') ? "-" : "";
        var digits = mantissa[sign.Length..].Replace(".", "", StringComparison.Ordinal).Trim('0');
        if (digits.Length == 0)
        {
            return sign + "0.0";
        }
        var full = value.ToString("E16", CultureInfo.InvariantCulture);
        var exponent = int.Parse(full[(full.IndexOf('E', StringComparison.Ordinal) + 1)..], CultureInfo.InvariantCulture);
        var magnitude = Math.Abs(value);
        var scientific = magnitude < 1e-4 || magnitude > 9_007_199_254_740_992d;

        if (scientific)
        {
            var fraction = digits.Length > 1 ? "." + digits[1..] : "";
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{sign}{digits[0]}{fraction}e{(exponent < 0 ? '-' : '+')}{Math.Abs(exponent):00}");
        }
        if (exponent < 0)
        {
            return $"{sign}0.{new string('0', -exponent - 1)}{digits}";
        }
        var integerPart = digits.Length > exponent + 1 ? digits[..(exponent + 1)] : digits.PadRight(exponent + 1, '0');
        var fractionPart = digits.Length > exponent + 1 ? digits[(exponent + 1)..] : "0";
        return $"{sign}{integerPart}.{fractionPart}";
    }

    private static string PercentEncodeInvalidCharacters(string url)
    {
        var encoded = new StringBuilder(url.Length);
        Span<byte> utf8 = stackalloc byte[4];
        foreach (var rune in url.EnumerateRunes())
        {
            if (rune.Value is > 0x20 and < 0x7F and not ('"' or '<' or '>' or '\\' or '^' or '`' or '{' or '|' or '}'))
            {
                encoded.Append((char)rune.Value);
                continue;
            }
            var length = rune.EncodeToUtf8(utf8);
            for (var i = 0; i < length; i++)
            {
                encoded.Append(CultureInfo.InvariantCulture, $"%{utf8[i]:X2}");
            }
        }
        return encoded.ToString();
    }

    private static string EscapeMarkdownLabel(string raw) =>
        SwiftText.TrimWhitespaceAndNewlines(raw
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal));

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRunRegex();
}
