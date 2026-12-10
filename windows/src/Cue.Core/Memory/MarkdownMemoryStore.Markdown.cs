// Ported from macos/Sources/CueCore/Memory/MarkdownMemoryStore.swift @ upstream 3c93cab
// MARK: - Markdown Rendering, Parsing, Merging, Entity Matching, and Low-Level String/Date/Email/YAML Utilities.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cue.Core.Agents;
using Cue.Core.Models;

namespace Cue.Core.Memory;

public sealed partial class MarkdownMemoryStore
{
    // MARK: - Markdown Rendering & Budget Enforcement

    private static HotMemoryDocument MakeInitialHotMemory(string userDisplayName, string userContext)
    {
        var titleName = SwiftText.TrimWhitespaceAndNewlines(userDisplayName);
        var title = titleName.Length == 0 ? "# Cue Memory" : $"# Cue Memory — {titleName}";
        var snapshot = new List<DatedFact>();
        var cleanedContext = SanitizeSingleLineFact(userContext);
        if (cleanedContext.Length != 0)
        {
            snapshot.Add(new DatedFact(null, cleanedContext));
        }
        return new HotMemoryDocument { Title = title, UserSnapshot = snapshot };
    }

    private static string RenderHotMemory(HotMemoryDocument doc)
    {
        var userNotesBlock = FormatUserNotesFooter(doc.UserNotes);
        var managedBudget = FixedManagedBudget(MaxHotMemoryChars);

        var working = doc.Clone();
        var managed = AssembleHotManagedMarkdown(working);

        // Progressively shed oldest lower-priority managed items until within fixed managed budget (never touching Your Notes)
        while (SwiftText.CharacterCount(managed) > managedBudget)
        {
            if (working.KeyLinks.Count != 0)
            {
                working.KeyLinks.RemoveAt(0);
            }
            else if (working.Objections.Count != 0)
            {
                working.Objections.RemoveAt(0);
            }
            else if (working.UserSnapshot.Count > 1)
            {
                working.UserSnapshot.RemoveAt(0);
            }
            else if (working.CoachingPreferences.Count > 1)
            {
                working.CoachingPreferences.RemoveAt(working.CoachingPreferences.Count - 1);
            }
            else
            {
                managed = TruncatePreservingNewlines(managed, managedBudget);
                break;
            }
            managed = AssembleHotManagedMarkdown(working);
        }

        return managed + userNotesBlock;
    }

    private static string AssembleHotManagedMarkdown(HotMemoryDocument doc)
    {
        var sections = new List<string> { doc.Title };

        sections.Add(doc.UserSnapshot.Count != 0
            ? "## User & Company Snapshot\n" + string.Join("\n", doc.UserSnapshot.Select(f => f.Rendered))
            : "## User & Company Snapshot");

        sections.Add(doc.CoachingPreferences.Count != 0
            ? "## Coaching Preferences\n" + string.Join("\n", doc.CoachingPreferences.Select(p => $"- {p}"))
            : "## Coaching Preferences");

        if (doc.Objections.Count != 0)
        {
            sections.Add("## Recurring Objections & Prepared Answers\n" + string.Join("\n", doc.Objections.Select(o => o.Rendered)));
        }

        if (doc.KeyLinks.Count != 0)
        {
            sections.Add("## Key Links\n" + string.Join("\n", doc.KeyLinks.Select(l => l.Rendered)));
        }

        return string.Join("\n\n", sections);
    }

    private static string RenderEntityDocument(EntityDocument doc)
    {
        var userNotesBlock = FormatUserNotesFooter(doc.UserNotes);
        var managedBudget = FixedManagedBudget(MaxEntityFileChars);

        var working = doc.Clone();
        var managed = AssembleEntityManagedMarkdown(working);

        // Progressively shed oldest lower-priority managed items until within fixed managed budget.
        // Never depend on `## Your Notes` length and NEVER drop open commitments silently —
        // prompt-time digest truncation enforces token caps without losing commitments on disk.
        while (SwiftText.CharacterCount(managed) > managedBudget)
        {
            var resolvedIdx = working.Commitments.FindIndex(c => c.IsResolved);
            if (working.Links.Count != 0)
            {
                working.Links.RemoveAt(0);
            }
            else if (resolvedIdx >= 0)
            {
                working.Commitments.RemoveAt(resolvedIdx);
            }
            else if (working.Facts.Count > 1)
            {
                working.Facts.RemoveAt(0);
            }
            else if (working.Snapshot.Count > 1)
            {
                working.Snapshot.RemoveAt(0);
            }
            else if (working.CallDynamic is not null)
            {
                working.CallDynamic = null;
            }
            else if (working.Commitments.Any(c => !c.IsResolved))
            {
                // Preserve all open commitments intact rather than truncating or deleting them
                break;
            }
            else
            {
                // Keep YAML frontmatter intact while truncating the body tail cleanly
                var fmText = SerializeFrontmatter(working.Frontmatter);
                var remaining = Math.Max(0, managedBudget - SwiftText.CharacterCount(fmText) - 2);
                if (remaining > 0)
                {
                    var bodyOnly = AssembleEntityBodyMarkdown(working);
                    managed = fmText + "\n\n" + TruncatePreservingNewlines(bodyOnly, remaining);
                }
                else
                {
                    managed = TruncatePreservingNewlines(managed, managedBudget);
                }
                break;
            }
            managed = AssembleEntityManagedMarkdown(working);
        }

        return managed + userNotesBlock;
    }

    private static string AssembleEntityManagedMarkdown(EntityDocument doc)
    {
        var fmText = SerializeFrontmatter(doc.Frontmatter);
        var body = AssembleEntityBodyMarkdown(doc);
        return fmText + "\n\n" + body;
    }

    private static string AssembleEntityBodyMarkdown(EntityDocument doc)
    {
        var sections = new List<string> { $"# {doc.Frontmatter.Name}" };

        if (doc.Snapshot.Count != 0)
        {
            sections.Add("## Snapshot\n" + string.Join("\n", doc.Snapshot.Select(s => $"- {s}")));
        }

        if (!string.IsNullOrEmpty(doc.CallDynamic))
        {
            sections.Add($"## Call Dynamic\n- {doc.CallDynamic}");
        }

        if (doc.Facts.Count != 0)
        {
            sections.Add("## Key Facts\n" + string.Join("\n", doc.Facts.Select(f => f.Rendered)));
        }

        if (doc.Commitments.Count != 0)
        {
            sections.Add("## Open Commitments\n" + string.Join("\n", doc.Commitments.Select(c => c.Rendered)));
        }

        if (doc.Links.Count != 0)
        {
            sections.Add("## Links\n" + string.Join("\n", doc.Links.Select(l => l.Rendered)));
        }

        return string.Join("\n\n", sections);
    }

    private static string FormatUserNotesFooter(string? userNotes)
    {
        if (userNotes is not null)
        {
            var trimmedTail = userNotes.EndsWith('\n') ? userNotes : userNotes + "\n";
            return $"\n\n{UserNotesHeading}\n{trimmedTail}";
        }
        return $"\n\n{UserNotesHeading}\n";
    }

    /// <summary>
    /// Fixed budget for Cue-managed sections that never shrinks when a user adds long notes
    /// inside <c>## Your Notes</c>. Guarantees total file size &lt;= <paramref name="totalBudget"/> when <c>## Your Notes</c> is empty.
    /// </summary>
    private static int FixedManagedBudget(int totalBudget)
    {
        var emptyFooterOverhead = SwiftText.CharacterCount(FormatUserNotesFooter(null));
        return Math.Max(200, totalBudget - emptyFooterOverhead);
    }

    private static string RenderVocabulary(IEnumerable<string> terms)
    {
        var lines = new List<string> { "# Learned Vocabulary" };
        var list = terms.ToList();
        if (list.Count != 0)
        {
            lines.Add("");
            lines.AddRange(list.Select(term => $"- {term}"));
        }
        return string.Join("\n", lines) + "\n";
    }

    // MARK: - Markdown Parsing (Preserving `## Your Notes` Verbatim)

    private static HotMemoryDocument ParseHotMemory(string raw)
    {
        var (title, sections, userNotes) = SplitManagedSections(raw, HotManagedHeadings);
        return new HotMemoryDocument
        {
            Title = title ?? "# Cue Memory",
            UserSnapshot = ParseDatedFacts(sections.GetValueOrDefault("## User & Company Snapshot") ?? ""),
            CoachingPreferences = ParsePlainBullets(sections.GetValueOrDefault("## Coaching Preferences") ?? ""),
            Objections = ParseObjections(sections.GetValueOrDefault("## Recurring Objections & Prepared Answers") ?? ""),
            KeyLinks = ParseLinks(sections.GetValueOrDefault("## Key Links") ?? ""),
            UserNotes = userNotes,
        };
    }

    private static EntityDocument ParseEntityDocument(string raw, string fallbackName)
    {
        var (parsedFM, body) = ParseFrontmatter(raw);
        var fm = parsedFM ?? new MemoryFrontmatter(name: fallbackName);
        var (title, sections, userNotes) = SplitManagedSections(body, EntityManagedHeadings);

        if (SwiftText.TrimWhitespaceAndNewlines(fm.Name).Length == 0)
        {
            fm.Name = title is not null && title.StartsWith("# ", StringComparison.Ordinal)
                ? SwiftText.TrimWhitespaceAndNewlines(title[2..])
                : fallbackName;
        }

        var dynamicBullets = ParsePlainBullets(sections.GetValueOrDefault("## Call Dynamic") ?? "");
        var callDynamic = dynamicBullets.Count == 0 ? null : SanitizeMarkdownBulletValue(dynamicBullets[0]);
        if (callDynamic is { Length: 0 })
        {
            callDynamic = null;
        }

        return new EntityDocument
        {
            Frontmatter = fm,
            Snapshot = ParsePlainBullets(sections.GetValueOrDefault("## Snapshot") ?? ""),
            CallDynamic = callDynamic,
            Facts = ParseDatedFacts(sections.GetValueOrDefault("## Key Facts") ?? ""),
            Commitments = ParseCommitments(sections.GetValueOrDefault("## Open Commitments") ?? ""),
            Links = ParseLinks(sections.GetValueOrDefault("## Links") ?? ""),
            UserNotes = userNotes,
        };
    }

    /// <summary>
    /// Splits a Markdown document into an optional <c># Title</c>, Cue-managed <c>## </c> sections, and
    /// verbatim <c>## Your Notes</c> content. Anything inside <c>## Your Notes</c> is preserved verbatim.
    /// Any user-authored content written outside <c>## Your Notes</c> (such as text under <c># Title</c> or
    /// custom unrecognized <c>##</c> sections) ends the active managed section and is preserved by moving
    /// it into <c>## Your Notes</c> rather than discarding or mis-parsing it.
    /// </summary>
    private static (string? Title, Dictionary<string, string> Sections, string? UserNotes) SplitManagedSections(
        string body,
        string[] managedHeadings)
    {
        var normalized = NormalizeNewlines(body);
        var lines = normalized.Split('\n');

        var managedLookup = managedHeadings.ToDictionary(h => h.ToLowerInvariant(), h => h, StringComparer.Ordinal);

        string? title = null;
        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? activeHeading = null;
        var inUserNotes = false;
        var inUnrecognizedSection = false;
        var sawUserNotesHeading = false;
        var userNotesLines = new List<string>();
        var strayLines = new List<string>();

        foreach (var line in lines)
        {
            if (inUserNotes)
            {
                userNotesLines.Add(line);
                continue;
            }

            var trimmed = TrimWhitespaces(line);
            var lowered = trimmed.ToLowerInvariant();

            if (string.Equals(trimmed, UserNotesHeading, StringComparison.OrdinalIgnoreCase))
            {
                inUserNotes = true;
                inUnrecognizedSection = false;
                sawUserNotesHeading = true;
                activeHeading = null;
                continue;
            }

            if (managedLookup.TryGetValue(lowered, out var canonicalManaged))
            {
                activeHeading = canonicalManaged;
                inUnrecognizedSection = false;
                if (!sections.ContainsKey(canonicalManaged))
                {
                    sections[canonicalManaged] = [];
                }
                continue;
            }

            // Any unrecognized `##` heading terminates the active managed section and is preserved
            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                activeHeading = null;
                inUnrecognizedSection = true;
                if (strayLines.Count != 0 && strayLines[^1].Length != 0)
                {
                    strayLines.Add("");
                }
                strayLines.Add(line);
                continue;
            }

            if (inUnrecognizedSection)
            {
                strayLines.Add(line);
                continue;
            }

            if (activeHeading is null)
            {
                if (title is null && trimmed.StartsWith("# ", StringComparison.Ordinal))
                {
                    title = trimmed;
                }
                else if (trimmed.Length != 0 || strayLines.Count != 0)
                {
                    strayLines.Add(line);
                }
                continue;
            }

            sections[activeHeading].Add(line);
        }

        var joinedSections = sections.ToDictionary(
            kv => kv.Key,
            kv => SwiftText.TrimWhitespaceAndNewlines(string.Join("\n", kv.Value)),
            StringComparer.Ordinal);

        string? existingUserNotes = null;
        if (sawUserNotesHeading)
        {
            // Drop the single trailing empty string created by splitting a file ending in "\n"
            var rawLines = userNotesLines;
            if (rawLines.Count != 0 && rawLines[^1].Length == 0)
            {
                rawLines.RemoveAt(rawLines.Count - 1);
            }
            var joined = string.Join("\n", rawLines);
            existingUserNotes = SwiftText.TrimWhitespaceAndNewlines(joined).Length == 0 ? null : joined;
        }

        // Trim leading/trailing blank lines from preserved stray/unrecognized user content
        while (strayLines.Count != 0 && TrimWhitespaces(strayLines[0]).Length == 0)
        {
            strayLines.RemoveAt(0);
        }
        while (strayLines.Count != 0 && TrimWhitespaces(strayLines[^1]).Length == 0)
        {
            strayLines.RemoveAt(strayLines.Count - 1);
        }
        var strayBlock = string.Join("\n", strayLines);

        string? mergedUserNotes;
        if (strayBlock.Length == 0)
        {
            mergedUserNotes = existingUserNotes;
        }
        else if (existingUserNotes is not null)
        {
            mergedUserNotes = $"{strayBlock}\n\n{existingUserNotes}";
        }
        else
        {
            mergedUserNotes = strayBlock;
        }

        return (title, joinedSections, mergedUserNotes);
    }

    private static List<string> ParsePlainBullets(string section)
    {
        var items = new List<string>();
        foreach (var rawLine in section.Split('\n'))
        {
            var trimmed = TrimWhitespaces(rawLine);
            if (trimmed.Length == 0)
            {
                continue;
            }
            var text = trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal)
                ? TrimWhitespaces(trimmed[2..])
                : trimmed;
            if (text.Length != 0)
            {
                items.Add(text);
            }
        }
        return items;
    }

    private static List<DatedFact> ParseDatedFacts(string section)
    {
        var results = new List<DatedFact>();
        foreach (var line in ParsePlainBullets(section))
        {
            var (date, text) = ExtractLeadingDate(line);
            var cleaned = SwiftText.TrimWhitespaceAndNewlines(text);
            if (cleaned.Length == 0)
            {
                continue;
            }
            results.Add(new DatedFact(date, cleaned));
        }
        return results;
    }

    private static List<CommitmentItem> ParseCommitments(string section)
    {
        var results = new List<CommitmentItem>();
        foreach (var rawLine in section.Split('\n'))
        {
            var trimmed = TrimWhitespaces(rawLine);
            if (trimmed.Length == 0)
            {
                continue;
            }
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                trimmed = TrimWhitespaces(trimmed[2..]);
            }

            var isResolved = false;
            if (trimmed.StartsWith("[x] ", StringComparison.Ordinal) || trimmed.StartsWith("[X] ", StringComparison.Ordinal))
            {
                isResolved = true;
                trimmed = TrimWhitespaces(trimmed[4..]);
            }
            else if (trimmed.StartsWith("[ ] ", StringComparison.Ordinal))
            {
                isResolved = false;
                trimmed = TrimWhitespaces(trimmed[4..]);
            }

            var (date, remainder) = ExtractLeadingDate(trimmed);
            var owner = "";
            var text = SwiftText.TrimWhitespaceAndNewlines(remainder);

            if (MemoryCommitmentUpdate.ParseExplicitOwnerPrefix(text) is { } parsed)
            {
                owner = parsed.Owner;
                text = parsed.Text;
            }

            if (text.Length == 0)
            {
                continue;
            }
            results.Add(new CommitmentItem(isResolved, date, owner, text));
        }
        return results;
    }

    private static List<ObjectionItem> ParseObjections(string section)
    {
        var results = new List<ObjectionItem>();
        const string separator = " — **A:** ";
        foreach (var line in ParsePlainBullets(section))
        {
            var rangeA = line.IndexOf(separator, StringComparison.Ordinal);
            if (rangeA < 0)
            {
                continue;
            }
            var qPart = TrimWhitespaces(line[..rangeA]);
            if (qPart.StartsWith("**Q:** ", StringComparison.Ordinal))
            {
                qPart = TrimWhitespaces(qPart[7..]);
            }
            var aPart = TrimWhitespaces(line[(rangeA + separator.Length)..]);
            string? context = null;
            var openParen = aPart.LastIndexOf('(');
            if (aPart.EndsWith(')') && openParen >= 0)
            {
                var prefix = TrimWhitespaces(aPart[..openParen]);
                var inside = TrimWhitespaces(aPart[(openParen + 1)..^1]);
                if (prefix.Length != 0 && inside.Length != 0)
                {
                    aPart = prefix;
                    context = inside;
                }
            }
            if (qPart.Length != 0 && aPart.Length != 0)
            {
                results.Add(new ObjectionItem(qPart, aPart, context));
            }
        }
        return results;
    }

    [GeneratedRegex(@"^\[([^\]]+)\]\(([^)]+)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkLineRegex();

    [GeneratedRegex(@"[a-z0-9._%+\-]+@[a-z0-9.\-]+\.[a-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex EmailInTextRegex();

    private static List<SafeLinkItem> ParseLinks(string section)
    {
        var results = new List<SafeLinkItem>();
        foreach (var line in ParsePlainBullets(section))
        {
            var match = MarkdownLinkLineRegex().Match(line);
            if (match.Success && match.Index == 0 && match.Length == line.Length)
            {
                var label = match.Groups[1].Value;
                var url = match.Groups[2].Value;
                if (ValidateLink(new MemoryLinkEntry(label, url)) is { } safe)
                {
                    results.Add(safe);
                }
            }
        }
        return results;
    }

    private static List<string> ParseVocabulary(string raw)
    {
        var terms = new List<string>();
        foreach (var line in NormalizeNewlines(raw).Split('\n'))
        {
            var trimmed = TrimWhitespaces(line);
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("<!--", StringComparison.Ordinal))
            {
                continue;
            }
            var term = trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal)
                ? TrimWhitespaces(trimmed[2..])
                : trimmed;
            if (term.Length != 0)
            {
                terms.Add(term);
            }
        }
        return terms;
    }

    // MARK: - Fact, Commitment, Link, & Coaching Preference Merging

    private static bool ApplyFactUpdate(List<DatedFact> facts, string fact, string? supersedes, string isoDate)
    {
        var (_, strippedFact) = ExtractLeadingDate(fact);
        var cleanFact = SanitizeMarkdownBulletValue(strippedFact);
        if (cleanFact.Length == 0)
        {
            return false;
        }

        if (supersedes is not null
            && SwiftText.TrimWhitespaceAndNewlines(supersedes) is { Length: > 0 } rawSupersedes
            && BestSupersededFactIndex(facts, rawSupersedes) is { } bestIdx)
        {
            // Remove at most ONE fact (the single highest-scoring word-boundary match)
            facts.RemoveAt(bestIdx);
        }

        var newKey = NormalizeFactComparisonKey(cleanFact);
        var idx = facts.FindIndex(f => NormalizeFactComparisonKey(f.Text) == newKey);
        if (idx >= 0)
        {
            var updated = new DatedFact(isoDate, cleanFact);
            if (facts[idx] != updated)
            {
                facts[idx] = updated;
                return true;
            }
            return false;
        }

        facts.Add(new DatedFact(isoDate, cleanFact));
        return true;
    }

    private static void ApplyCommitmentUpdate(List<CommitmentItem> commitments, MemoryCommitmentUpdate update, string isoDate)
    {
        var cleanText = SanitizeMarkdownBulletValue(update.Text);
        if (cleanText.Length == 0)
        {
            return;
        }
        var cleanOwner = SanitizeMarkdownBulletValue(update.Owner);
        var isResolved = update.Status?.ToLowerInvariant() == "resolved";

        if (MatchingCommitmentIndex(commitments, cleanOwner, cleanText) is { } idx)
        {
            if (isResolved)
            {
                commitments[idx] = commitments[idx] with { IsResolved = true };
            }
            else
            {
                var existing = commitments[idx];
                // Refresh last-confirmed date whenever an open commitment is re-confirmed
                commitments[idx] = existing with
                {
                    IsResolved = false,
                    Owner = cleanOwner.Length != 0 && existing.Owner.Length == 0 ? cleanOwner : existing.Owner,
                    Date = isoDate,
                };
            }
            return;
        }

        if (!isResolved)
        {
            commitments.Add(new CommitmentItem(false, isoDate, cleanOwner, cleanText));
        }
    }

    private static SafeLinkItem? ValidateLink(MemoryLinkEntry entry)
    {
        var rawURL = SwiftText.TrimWhitespaceAndNewlines(entry.Url);
        if (rawURL.Length == 0)
        {
            return null;
        }
        var cardLink = new CardLink(label: entry.Label, urlString: rawURL);
        if (cardLink.ValidatedURL is not { } validated)
        {
            return null;
        }

        // Swift: URL.absoluteString is the original (already percent-encoded) string, not a re-escaped form.
        var safeURLString = validated.OriginalString
            .Replace(")", "%29", StringComparison.Ordinal)
            .Replace(" ", "%20", StringComparison.Ordinal);
        var cleanLabel = string.Join(" ", cardLink.Label
            .Replace("[", "(", StringComparison.Ordinal)
            .Replace("]", ")", StringComparison.Ordinal)
            .SplitWhere(SwiftText.IsWhitespaceOrNewline)
            .Where(p => p.Length != 0));

        if (cleanLabel.Length == 0 || safeURLString.Length == 0)
        {
            return null;
        }
        return new SafeLinkItem(cleanLabel, safeURLString, cardLink.CanonicalKey);
    }

    private static bool UpsertLink(List<SafeLinkItem> links, SafeLinkItem newLink)
    {
        var idx = links.FindIndex(l => l.CanonicalKey == newLink.CanonicalKey);
        if (idx >= 0)
        {
            if (links[idx] != newLink)
            {
                links[idx] = newLink;
                return true;
            }
            return false;
        }
        links.Add(newLink);
        return true;
    }

    /// <summary>
    /// Deterministically renders <c>## Coaching Preferences</c> solely from persisted aggregate HUD
    /// feedback counters (strictly allowlisted <see cref="TipKind"/> raw values + integers). Never interpolates
    /// transcript text, card titles, or LLM patch prose.
    /// </summary>
    private static List<string> ComputeCoachingPreferences(VaultMetadata meta)
    {
        var lines = new List<string>();

        var totalPins = meta.PinnedKindCounts.Values.Sum();
        var totalDismissals = meta.DismissedKindCounts.Values.Sum();

        foreach (var kind in TipKind.AllCases)
        {
            var key = kind.RawValue;
            var pins = meta.PinnedKindCounts.GetValueOrDefault(key);
            var dismissals = meta.DismissedKindCounts.GetValueOrDefault(key);

            if (pins >= 2 && pins > dismissals)
            {
                lines.Add($"Values {kind.DisplayName} (`{key}`) cards ({pins} pinned vs {dismissals} dismissed) — prioritize crisp, high-signal {kind.DisplayName.ToLowerInvariant()} cards.");
            }
            else if (dismissals >= 2 && dismissals > pins)
            {
                lines.Add($"Frequently dismisses {kind.DisplayName} (`{key}`) cards ({dismissals} dismissed vs {pins} pinned) — raise threshold and keep brief.");
            }
        }

        if (totalDismissals >= 3 && totalDismissals >= totalPins * 2)
        {
            lines.Add($"Prefers a quiet, high signal-to-noise HUD ({totalDismissals} dismissed vs {totalPins} pinned) — stay silent unless impact is high.");
        }
        else if (totalPins >= 3 && totalPins >= totalDismissals)
        {
            var recordedCalls = Math.Max(1, meta.TotalCallsRecorded);
            var callWord = recordedCalls == 1 ? "call" : "calls";
            lines.Add($"Actively engages with surfaced cards ({totalPins} pinned across {recordedCalls} {callWord}) — continue surfacing verified facts and links.");
        }

        if (meta.ManualQuestionCount >= 2)
        {
            lines.Add($"Frequently triggers manual look-ups ({meta.ManualQuestionCount} recorded) — proactively surface supporting numbers and relevant docs.");
        }

        return lines;
    }

    private static List<DatedFact> DeduplicateFacts(List<DatedFact> facts)
    {
        // Keep the newest occurrence of any duplicate fact text
        var result = new List<DatedFact>();
        var keyToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var fact in facts)
        {
            var key = NormalizeFactComparisonKey(fact.Text);
            if (key.Length == 0)
            {
                continue;
            }
            if (keyToIndex.TryGetValue(key, out var idx))
            {
                var existingDate = result[idx].Date ?? "";
                var incomingDate = fact.Date ?? "";
                if (string.CompareOrdinal(incomingDate, existingDate) >= 0)
                {
                    result[idx] = fact;
                }
            }
            else
            {
                keyToIndex[key] = result.Count;
                result.Add(fact);
            }
        }
        return result;
    }

    private static List<ObjectionItem> DeduplicateObjections(List<ObjectionItem> items)
    {
        var result = new List<ObjectionItem>();
        var keyToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = NormalizeFactComparisonKey(item.Question);
            if (key.Length == 0)
            {
                continue;
            }
            if (keyToIndex.TryGetValue(key, out var idx))
            {
                result[idx] = item;
            }
            else
            {
                keyToIndex[key] = result.Count;
                result.Add(item);
            }
        }
        return result;
    }

    private static List<SafeLinkItem> DeduplicateLinks(List<SafeLinkItem> links)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return links.Where(l => seen.Add(l.CanonicalKey)).ToList();
    }

    // MARK: - Entity Matching & Rendering Helpers

    private static MatchedMemoryEntity MakeMatchedEntity(IndexedEntity entity) => new(
        key: entity.Key,
        kind: entity.Kind,
        name: entity.Frontmatter.Name,
        relativePath: entity.RelativePath,
        content: RenderCompactEntityForDigest(entity, includeUserNotes: true),
        vocabularyTerms: entity.VocabularyTerms);

    private static string RenderHydrationDigest(string hotMemory, MatchedMemoryEntity[] matchedEntities, int maxChars)
    {
        if (maxChars <= 0)
        {
            return "";
        }

        var parts = new List<string>();
        var trimmedHot = SwiftText.TrimWhitespaceAndNewlines(hotMemory);
        if (trimmedHot.Length != 0)
        {
            var hotCap = matchedEntities.Length == 0 ? maxChars : Math.Min(MaxHotMemoryChars, Math.Max(1_000, maxChars / 2));
            parts.Add(TruncatePreservingNewlines(trimmedHot, hotCap));
        }

        if (matchedEntities.Length != 0)
        {
            var currentLen = SwiftText.CharacterCount(string.Join("\n\n", parts));
            var remaining = Math.Max(0, maxChars - currentLen - 24);
            if (remaining > 0)
            {
                var perEntityCap = Math.Max(350, remaining / matchedEntities.Length);
                var entityBlocks = new List<string>();
                foreach (var entity in matchedEntities)
                {
                    var bounded = TruncatePreservingNewlines(entity.Content, perEntityCap);
                    if (bounded.Length != 0)
                    {
                        entityBlocks.Add(bounded);
                    }
                }
                if (entityBlocks.Count != 0)
                {
                    parts.Add("## Matched Call Entities\n" + string.Join("\n\n", entityBlocks));
                }
            }
        }

        var joined = SwiftText.TrimWhitespaceAndNewlines(string.Join("\n\n", parts));
        return TruncatePreservingNewlines(joined, maxChars);
    }

    private static string RenderCompactEntityForDigest(IndexedEntity entity, bool includeUserNotes)
    {
        var fm = entity.Frontmatter;
        var headerMeta = new List<string>();
        if (!string.IsNullOrEmpty(fm.Org))
        {
            headerMeta.Add($"org: {fm.Org}");
        }
        if (!fm.Emails.IsEmpty)
        {
            headerMeta.Add($"email: {string.Join(", ", fm.Emails.Take(2))}");
        }
        if (!string.IsNullOrEmpty(fm.LastCall))
        {
            headerMeta.Add($"last_call: {fm.LastCall}");
        }
        if (fm.CallCount > 0)
        {
            headerMeta.Add($"calls: {fm.CallCount.ToString(CultureInfo.InvariantCulture)}");
        }

        var lines = new List<string> { $"### [{entity.Kind.DisplayLabel}] {fm.Name} (`{entity.RelativePath}`)" };
        if (headerMeta.Count != 0)
        {
            lines.Add(string.Join(" | ", headerMeta));
        }

        var body = SwiftText.TrimWhitespaceAndNewlines(entity.Body);
        if (body.StartsWith("# ", StringComparison.Ordinal))
        {
            var nl = body.IndexOf('\n', StringComparison.Ordinal);
            body = nl >= 0 ? SwiftText.TrimWhitespaceAndNewlines(body[(nl + 1)..]) : "";
        }
        if (!includeUserNotes)
        {
            var notesIdx = body.IndexOf(UserNotesHeading, StringComparison.OrdinalIgnoreCase);
            if (notesIdx >= 0)
            {
                body = SwiftText.TrimWhitespaceAndNewlines(body[..notesIdx]);
            }
        }
        if (body.Length != 0)
        {
            lines.Add(body);
        }
        return string.Join("\n", lines);
    }

    private static EquatableArray<string> ExtractVocabularyTerms(MemoryFrontmatter fm)
    {
        var terms = new List<string>();
        if (fm.Name.Length != 0 && !fm.Name.Contains('@', StringComparison.Ordinal))
        {
            terms.Add(fm.Name);
        }
        if (!string.IsNullOrEmpty(fm.Org))
        {
            terms.Add(fm.Org);
        }
        terms.AddRange(fm.Aliases.Where(a => a.Length != 0 && !a.Contains('@', StringComparison.Ordinal)));
        return VocabularyHelper.Normalize(terms, 12);
    }

    private static int ScoreEntityNameMatch(string queryPhrase, MemoryFrontmatter fm)
    {
        var queryNorm = NormalizePhrase(queryPhrase);
        if (queryNorm.Length == 0)
        {
            return 0;
        }
        var queryTokens = AlphaTokens(queryNorm);
        if (queryTokens.Count == 0)
        {
            return 0;
        }

        var candidates = new[] { fm.Name }.Concat(fm.Aliases).ToList();
        var best = 0;

        for (var idx = 0; idx < candidates.Count; idx++)
        {
            var candNorm = NormalizePhrase(candidates[idx]);
            if (candNorm.Length == 0)
            {
                continue;
            }
            if (queryNorm == candNorm)
            {
                best = Math.Max(best, idx == 0 ? 90 : 80);
                continue;
            }

            var candTokens = AlphaTokens(candNorm);
            var candCore = candTokens.Where(t => !GenericOrgSuffixes.Contains(t)).ToList();
            var effectiveCand = candCore.Count == 0 ? candTokens : candCore;
            var queryCore = queryTokens.Where(t => !GenericOrgSuffixes.Contains(t)).ToList();
            var effectiveQuery = queryCore.Count == 0 ? queryTokens : queryCore;

            if (effectiveCand.Count == 0 || effectiveQuery.Count == 0)
            {
                continue;
            }

            // Multi-token query: all query core tokens must match distinct candidate tokens
            // (so "Sam Rivera" never matches "Sam Chen").
            if (effectiveQuery.Count >= 2)
            {
                if (AllTokensMatchDistinct(effectiveQuery, effectiveCand))
                {
                    best = Math.Max(best, idx == 0 ? 85 : 75);
                }
            }
            else
            {
                // Single-token query (e.g. "Prya" -> "Priya Nair" or "Northwind" -> "Northwind Labs")
                var singleQuery = effectiveQuery[0];
                if (effectiveCand.Count == 1 && TokensMatch(singleQuery, effectiveCand[0]))
                {
                    best = Math.Max(best, idx == 0 ? 80 : 75);
                }
                else if (SwiftText.CharacterCount(singleQuery) >= 4
                    && effectiveCand.Any(t => SwiftText.CharacterCount(t) >= 4 && TokensMatch(singleQuery, t)))
                {
                    best = Math.Max(best, 60);
                }
            }
        }
        return best;
    }

    private static int ScoreEntityInText(
        string textLower,
        IReadOnlyList<string> extractedEntities,
        HashSet<string> semanticTokens,
        MemoryFrontmatter fm,
        MemoryEntityKind kind)
    {
        var best = 0;

        // 1. Direct case-insensitive word-boundary match for full name or aliases (length >= 4)
        var names = new[] { fm.Name }.Concat(fm.Aliases).ToList();
        for (var idx = 0; idx < names.Count; idx++)
        {
            var lower = SwiftText.TrimWhitespaceAndNewlines(names[idx]).ToLowerInvariant();
            if (SwiftText.CharacterCount(lower) < 4)
            {
                continue;
            }
            if (ContainsWordBoundary(lower, textLower))
            {
                best = Math.Max(best, idx == 0 ? 75 : 65);
            }
        }

        // 2. Proper-noun entity phrases extracted via CallContextStore.ExtractEntityKeys + phonetic matching
        foreach (var extracted in extractedEntities)
        {
            var s = ScoreEntityNameMatch(extracted, fm);
            if (s > 0)
            {
                best = Math.Max(best, s);
            }
        }

        // 3. Semantic token fallback for topics/orgs with multi-token overlap or distinctive single token
        if (best == 0 && semanticTokens.Count != 0)
        {
            var nameTokens = AlphaTokens(NormalizePhrase(fm.Name))
                .Where(t => !GenericOrgSuffixes.Contains(t) && !GenericTitleWords.Contains(t))
                .ToList();
            if (nameTokens.Count >= 2)
            {
                var matched = nameTokens.Count(nTok => semanticTokens.Any(st => TokensMatch(nTok, st)));
                if (matched == nameTokens.Count)
                {
                    best = Math.Max(best, 55);
                }
            }
            else if (kind != MemoryEntityKind.Person
                && nameTokens.Count != 0
                && SwiftText.CharacterCount(nameTokens[0]) >= 5
                && semanticTokens.Any(st => TokensMatch(nameTokens[0], st)))
            {
                best = Math.Max(best, 50);
            }
        }

        return best;
    }

    private static bool AllTokensMatchDistinct(List<string> shorter, List<string> longer)
    {
        if (shorter.Count > longer.Count)
        {
            return false;
        }
        var used = new HashSet<int>();
        foreach (var sTok in shorter)
        {
            var matchIdx = -1;
            for (var i = 0; i < longer.Count; i++)
            {
                if (!used.Contains(i) && TokensMatch(sTok, longer[i]))
                {
                    matchIdx = i;
                    break;
                }
            }
            if (matchIdx < 0)
            {
                return false;
            }
            used.Add(matchIdx);
        }
        return true;
    }

    /// <summary>
    /// Combines <c>CallContextStore.AreEntityTokensMatching</c> with safe 4-char ASR vowel-drop/typo matching
    /// (e.g. <c>"prya"</c> &lt;-&gt; <c>"priya"</c>) while keeping short 2–3 char tokens exact-only.
    /// </summary>
    internal static bool TokensMatch(string a, string b)
    {
        if (a == b)
        {
            return true;
        }
        if (CallContextStore.AreEntityTokensMatching(a, b))
        {
            return true;
        }
        var aCount = SwiftText.CharacterCount(a);
        var bCount = SwiftText.CharacterCount(b);
        var minLen = Math.Min(aCount, bCount);
        var maxLen = Math.Max(aCount, bCount);
        if (minLen < 4 || maxLen < 5 || Math.Abs(aCount - bCount) > 1)
        {
            return false;
        }
        if (a[0] != b[0] || !IsASCIIAlpha(a) || !IsASCIIAlpha(b))
        {
            return false;
        }
        return CallContextStore.LevenshteinDistance(a, b) <= 1;
    }

    // MARK: - Low-Level String, Date, Email, & YAML Utilities

    /// <summary>
    /// Finds the single best existing fact matching a <c>supersedes</c> query using word-boundary
    /// containment or high multi-token semantic overlap (never raw substring matches like
    /// <c>"seed"</c> matching <c>"seedling"</c>).
    /// </summary>
    private static int? BestSupersededFactIndex(List<DatedFact> facts, string query)
    {
        var queryKey = NormalizeFactComparisonKey(query);
        if (queryKey.Length == 0)
        {
            return null;
        }
        var queryTokens = CallContextStore.SemanticTokens(query);
        var queryKeyCount = SwiftText.CharacterCount(queryKey);

        int? bestIndex = null;
        var bestScore = 0;

        for (var idx = 0; idx < facts.Count; idx++)
        {
            var existingKey = NormalizeFactComparisonKey(facts[idx].Text);
            if (existingKey.Length == 0)
            {
                continue;
            }
            var existingKeyCount = SwiftText.CharacterCount(existingKey);

            var score = 0;
            if (existingKey == queryKey)
            {
                score = 1_000;
            }
            else if (ContainsWordBoundary(queryKey, existingKey))
            {
                var lengthGap = Math.Abs(existingKeyCount - queryKeyCount);
                score = 600 + Math.Min(200, queryKeyCount * 4) - Math.Min(150, lengthGap);
            }
            else if (existingKeyCount >= 6 && ContainsWordBoundary(existingKey, queryKey))
            {
                var lengthGap = Math.Abs(queryKeyCount - existingKeyCount);
                score = 500 + Math.Min(150, existingKeyCount * 3) - Math.Min(150, lengthGap);
            }
            else if (queryTokens.Count >= 2)
            {
                var existingTokens = CallContextStore.SemanticTokens(facts[idx].Text);
                if (existingTokens.Count != 0)
                {
                    var overlap = existingTokens.Count(queryTokens.Contains);
                    var coverage = (double)overlap / queryTokens.Count;
                    var unionCount = existingTokens.Count + queryTokens.Count - overlap;
                    var jaccard = unionCount > 0 ? (double)overlap / unionCount : 0;
                    if (overlap >= 2 && coverage >= 0.75 && jaccard >= 0.45)
                    {
                        score = 250 + (int)(jaccard * 100) + (overlap * 10);
                    }
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = idx;
            }
        }
        return bestIndex;
    }

    /// <summary>
    /// Strictly matches an incoming commitment update against existing commitments:
    /// requires compatible owners plus either exact normalized text or high Jaccard token similarity
    /// (<c>&gt;= 0.75</c> with at least 3 overlapping semantic tokens), preventing distinct tasks that share
    /// boilerplate words from colliding or resolving one another.
    /// </summary>
    private static int? MatchingCommitmentIndex(List<CommitmentItem> commitments, string owner, string text)
    {
        var queryKey = NormalizeFactComparisonKey(text);
        if (queryKey.Length == 0)
        {
            return null;
        }
        var queryTokens = CallContextStore.SemanticTokens(text);

        int? bestIndex = null;
        var bestScore = 0.0;

        for (var idx = 0; idx < commitments.Count; idx++)
        {
            var existing = commitments[idx];
            var ownerCompatible = owner.Length == 0
                || existing.Owner.Length == 0
                || string.Equals(existing.Owner, owner, StringComparison.OrdinalIgnoreCase);
            if (!ownerCompatible)
            {
                continue;
            }

            var existingKey = NormalizeFactComparisonKey(existing.Text);
            if (existingKey.Length == 0)
            {
                continue;
            }

            if (existingKey == queryKey)
            {
                return idx;
            }

            var existingTokens = CallContextStore.SemanticTokens(existing.Text);
            if (existingTokens.Count == 0 || queryTokens.Count == 0)
            {
                continue;
            }
            var overlap = existingTokens.Count(queryTokens.Contains);
            var unionCount = existingTokens.Count + queryTokens.Count - overlap;
            var jaccard = unionCount > 0 ? (double)overlap / unionCount : 0.0;

            if (overlap >= 3 && jaccard >= 0.75 && jaccard > bestScore)
            {
                bestScore = jaccard;
                bestIndex = idx;
            }
        }

        return bestIndex;
    }

    private static string NormalizeFactComparisonKey(string text) =>
        string.Join(" ", SplitOnNonAlphanumerics(text.ToLowerInvariant()).Where(p => p.Length != 0));

    private static string SanitizeSingleLineFact(string raw) =>
        string.Join(" ", raw.SplitWhere(SwiftText.IsWhitespaceOrNewline).Where(p => p.Length != 0));

    /// <summary>
    /// Sanitizes model-supplied values written into managed Markdown sections: collapses newlines,
    /// strips leading Markdown heading markers (<c>#</c>), and removes redundant bullet prefixes so
    /// untrusted model output can never inject structural headings like <c>## Your Notes</c>.
    /// </summary>
    private static string SanitizeMarkdownBulletValue(string raw)
    {
        var cleaned = SanitizeSingleLineFact(raw);
        while (cleaned.StartsWith('#'))
        {
            cleaned = TrimWhitespaces(cleaned[1..]);
        }
        if (cleaned.StartsWith("- ", StringComparison.Ordinal) || cleaned.StartsWith("* ", StringComparison.Ordinal))
        {
            cleaned = TrimWhitespaces(cleaned[2..]);
        }
        return cleaned;
    }

    private static (string? Date, string Remainder) ExtractLeadingDate(string text)
    {
        var trimmed = TrimWhitespaces(text);
        if (!trimmed.StartsWith('[') || trimmed.Length < 12 || trimmed[11] != ']')
        {
            return (null, trimmed);
        }
        var dateCandidate = trimmed[1..11];
        if (ParseISODate(dateCandidate) is null)
        {
            return (null, trimmed);
        }
        var rest = TrimWhitespaces(trimmed[12..]);
        return (dateCandidate, rest);
    }

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

    private static string TruncatePreservingNewlines(string text, int maxChars)
    {
        if (maxChars <= 0)
        {
            return "";
        }
        if (SwiftText.CharacterCount(text) <= maxChars)
        {
            return text;
        }
        if (maxChars == 1)
        {
            return SwiftText.PrefixCharacters(text, 1);
        }
        var prefix = SwiftText.PrefixCharacters(text, maxChars - 1);
        var lastNewline = prefix.LastIndexOf('\n');
        if (lastNewline >= 0 && SwiftText.CharacterCount(prefix[..lastNewline]) > maxChars / 2)
        {
            return SwiftText.TrimWhitespaceAndNewlines(prefix[..lastNewline]) + "\n…";
        }
        return SwiftText.TrimWhitespaceAndNewlines(prefix) + "…";
    }

    private static string FallbackName(string relativePath)
    {
        var baseName = Path.GetFileNameWithoutExtension(relativePath);
        return string.Join(" ", baseName
            .Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
    }

    /// <summary>Swift <c>folding([.diacriticInsensitive, .caseInsensitive])</c> + <c>lowercased()</c>, then alphanumeric tokens joined by spaces.</summary>
    private static string NormalizePhrase(string text) =>
        string.Join(" ", SplitOnNonAlphanumerics(FoldDiacriticsAndCase(text)).Where(p => p.Length != 0));

    private static List<string> AlphaTokens(string normalized) =>
        SplitOnNonAlphanumerics(normalized).Where(t => SwiftText.CharacterCount(t) >= 2).ToList();

    private static bool IsASCIIAlpha(string text) =>
        text.Length != 0 && text.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z'));

    private static bool ContainsWordBoundary(string needleLower, string haystackLower)
    {
        if (needleLower.Length == 0)
        {
            return false;
        }
        var searchStart = 0;
        while (searchStart <= haystackLower.Length)
        {
            var idx = haystackLower.IndexOf(needleLower, searchStart, StringComparison.Ordinal);
            if (idx < 0)
            {
                return false;
            }
            var end = idx + needleLower.Length;
            var leftOK = idx == 0 || !IsLetterOrNumberBefore(haystackLower, idx);
            var rightOK = end >= haystackLower.Length || !IsLetterOrNumberAt(haystackLower, end);
            if (leftOK && rightOK)
            {
                return true;
            }
            searchStart = end;
        }
        return false;
    }

    private static bool IsLetterOrNumberBefore(string text, int index) =>
        Rune.DecodeLastFromUtf16(text.AsSpan(0, index), out var rune, out _) == System.Buffers.OperationStatus.Done
        && (Rune.IsLetter(rune) || Rune.IsNumber(rune));

    private static bool IsLetterOrNumberAt(string text, int index) =>
        Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out _) == System.Buffers.OperationStatus.Done
        && (Rune.IsLetter(rune) || Rune.IsNumber(rune));

    private static string? ExtractEmailDomain(string email)
    {
        var lower = SwiftText.TrimWhitespaceAndNewlines(email).ToLowerInvariant();
        var atIdx = lower.LastIndexOf('@');
        if (atIdx < 0)
        {
            return null;
        }
        var domain = lower[(atIdx + 1)..];
        if (!domain.Contains('.', StringComparison.Ordinal) || domain.EndsWith(".calendar.google.com", StringComparison.Ordinal))
        {
            return null;
        }
        return domain;
    }

    private static string? ExtractDomainStem(string domain)
    {
        var labels = domain.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2)
        {
            return null;
        }
        var stem = labels.Length >= 3 && labels[^1].Length == 2 && CommonSecondLevelTLDs.Contains(labels[^2])
            ? labels[^3]
            : labels[^2];
        if (SwiftText.CharacterCount(stem) < 2 || !stem.Any(char.IsLetter) || PersonalEmailDomains.Contains(stem))
        {
            return null;
        }
        return stem.Replace('-', ' ').Replace('_', ' ');
    }

    private static bool IsPersonalDomain(string domain)
    {
        var labels = domain.ToLowerInvariant().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2)
        {
            return true;
        }
        var stem = labels.Length >= 3 && labels[^1].Length == 2 && CommonSecondLevelTLDs.Contains(labels[^2])
            ? labels[^3]
            : labels[^2];
        return PersonalEmailDomains.Contains(stem);
    }

    private static HashSet<string> ExtractEmailsFromText(string lowerText) =>
        new(EmailInTextRegex().Matches(lowerText).Select(m => m.Value), StringComparer.Ordinal);

    private static EquatableArray<string> DedupeLowercased(IEnumerable<string> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var item in items)
        {
            var clean = SwiftText.TrimWhitespaceAndNewlines(item).ToLowerInvariant();
            if (clean.Length != 0 && seen.Add(clean))
            {
                result.Add(clean);
            }
        }
        return result;
    }

    private static EquatableArray<string> DedupePreservingCase(IEnumerable<string> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var item in items)
        {
            var clean = SwiftText.TrimWhitespaceAndNewlines(item);
            if (clean.Length != 0 && seen.Add(clean.ToLowerInvariant()))
            {
                result.Add(clean);
            }
        }
        return result;
    }

    private static string YamlScalar(string value)
    {
        var cleaned = SwiftText.TrimWhitespaceAndNewlines(
            value.Replace("\r\n", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal));
        if (cleaned.Length == 0)
        {
            return "\"\"";
        }
        var needsQuotes = cleaned.IndexOfAny([':', '#', '[', ']', '{', '}', ',', '"', '\'']) >= 0
            || cleaned[0] is '-' or '?' or '!' or '&' or '*' or '%' or '@' or '`';
        if (needsQuotes)
        {
            var escaped = cleaned.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
            return $"\"{escaped}\"";
        }
        return cleaned;
    }

    private static string UnquoteYAMLScalar(string raw)
    {
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(raw);
        if (trimmed.Length >= 2 && trimmed.StartsWith('"') && trimmed.EndsWith('"'))
        {
            return trimmed[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
        }
        if (trimmed.Length >= 2 && trimmed.StartsWith('\'') && trimmed.EndsWith('\''))
        {
            return trimmed[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }
        return trimmed;
    }

    private static List<string> ParseYAMLInlineList(string raw)
    {
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(raw);
        if (!(trimmed.StartsWith('[') && trimmed.EndsWith(']')))
        {
            var single = UnquoteYAMLScalar(trimmed);
            return single.Length == 0 ? [] : [single];
        }
        trimmed = trimmed.Length >= 2 ? SwiftText.TrimWhitespaceAndNewlines(trimmed[1..^1]) : "";
        if (trimmed.Length == 0)
        {
            return [];
        }

        var items = new List<string>();
        var current = new StringBuilder();
        var inDoubleQuotes = false;
        var inSingleQuotes = false;
        var escaped = false;

        foreach (var ch in trimmed)
        {
            if (escaped)
            {
                current.Append(ch);
                escaped = false;
                continue;
            }
            if (ch == '\\' && inDoubleQuotes)
            {
                current.Append(ch);
                escaped = true;
                continue;
            }
            if (ch == '"' && !inSingleQuotes)
            {
                inDoubleQuotes = !inDoubleQuotes;
                current.Append(ch);
            }
            else if (ch == '\'' && !inDoubleQuotes)
            {
                inSingleQuotes = !inSingleQuotes;
                current.Append(ch);
            }
            else if (ch == ',' && !inDoubleQuotes && !inSingleQuotes)
            {
                var parsed = UnquoteYAMLScalar(current.ToString());
                if (parsed.Length != 0)
                {
                    items.Add(parsed);
                }
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        var tail = UnquoteYAMLScalar(current.ToString());
        if (tail.Length != 0)
        {
            items.Add(tail);
        }
        return items;
    }

    // MARK: - Windows helpers for Swift String/CharacterSet semantics (not in Swift)

    /// <summary>Swift <c>trimmingCharacters(in: .whitespaces)</c>: general category Zs plus tab (no newlines).</summary>
    private static string TrimWhitespaces(string text) =>
        SwiftText.Trim(text, c => c == '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator);

    /// <summary>Swift <c>split(whereSeparator: \.isWhitespace)</c>.</summary>
    private static string[] SplitWhitespace(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Swift <c>folding(options: [.diacriticInsensitive, .caseInsensitive], locale: en_US_POSIX).lowercased()</c>.
    /// Windows: canonical decomposition with combining marks removed, then invariant lowercasing.
    /// </summary>
    private static string FoldDiacriticsAndCase(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var rune in decomposed.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(rune.ToString());
            }
        }
        return builder.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    /// <summary>Swift <c>components(separatedBy: CharacterSet.alphanumerics.inverted)</c> (empty components kept).</summary>
    private static List<string> SplitOnNonAlphanumerics(string text)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (SwiftText.IsAlphanumeric(rune))
            {
                current.Append(rune.ToString());
            }
            else
            {
                parts.Add(current.ToString());
                current.Clear();
            }
        }
        parts.Add(current.ToString());
        return parts;
    }

    private static HashSet<string> Subtracting(IReadOnlySet<string> set, HashSet<string> excluded)
    {
        var result = new HashSet<string>(set, StringComparer.Ordinal);
        result.ExceptWith(excluded);
        return result;
    }
}

internal static class MemoryStringExtensions
{
    /// <summary>Swift <c>components(separatedBy: CharacterSet)</c> for a character predicate (empty components kept).</summary>
    public static List<string> SplitWhere(this string text, Func<char, bool> isSeparator)
    {
        var parts = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (isSeparator(text[i]))
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }
        parts.Add(text[start..]);
        return parts;
    }
}
