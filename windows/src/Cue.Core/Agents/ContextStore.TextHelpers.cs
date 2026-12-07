// Ported from Sources/CueCore/Agents/ContextStore.swift @ upstream 3c93cab
// Windows: partial port (plan 013 seam). Only the static, stateless text helpers that MarkdownMemoryStore calls
// (semanticTokens, extractEntityKeys, levenshteinDistance, areEntityTokensMatching) and their private dependencies
// are ported here. Plan 012 ports the rest of CallContextStore into ContextStore.cs as another part of this
// partial class and must not duplicate these members (see "Carry-over from plan 013" in plans/012).

using System.Text;
using Cue.Core.Models;

namespace Cue.Core.Agents;

public sealed partial class CallContextStore
{
    private static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "but", "for", "of", "on", "in", "to", "from", "with",
        "up", "out", "into", "over", "by", "at", "as",
        "about", "what", "when", "where", "who", "how", "is", "are", "was", "were", "be",
        "been", "do", "does", "did", "have", "has", "had", "our", "my", "their", "your",
        "this", "that", "these", "those", "any", "plan", "notes", "info", "details", "check",
        "find", "lookup", "search", "recent", "call", "meeting", "question", "questions",
    };

    /// <summary>
    /// Generic bio/profile/lookup modifiers that do NOT represent a distinct specific metric or subtopic
    /// when attached to a named entity (e.g. "Jordan Miller background" vs "Jordan Millar prior emails").
    /// </summary>
    private static readonly HashSet<string> GenericEntityLookupTokens = new(StringComparer.Ordinal)
    {
        "background", "bio", "biography", "profile", "overview", "summary", "brief", "briefing",
        "history", "context", "relationship", "connection", "intro", "introduction", "contact",
        "role", "title", "position", "company", "firm", "fund", "organization", "org",
        "person", "founder", "partner", "ceo", "executive", "investor", "advisor", "portfolio",
        "crm", "email", "emails", "thread", "threads", "message", "messages",
        "note", "notes", "past", "prior", "previous", "last", "latest", "current", "status", "update",
        "mention", "mentioned", "discussion", "discussed", "talk", "talked", "said",
    };

    /// <summary>
    /// Generic organization suffixes that join an adjacent proper noun to form an org phrase
    /// (e.g. "Vance Capital", "Northwind Health") without acting as standalone matching keys.
    /// </summary>
    private static readonly HashSet<string> GenericOrgSuffixes = new(StringComparer.Ordinal)
    {
        "capital", "ventures", "venture", "partners", "partner", "corp", "corporation",
        "inc", "incorporated", "llc", "ltd", "limited", "group", "labs", "lab",
        "holdings", "company", "co", "technologies", "technology", "tech", "solutions",
        "systems", "health", "healthcare", "bio", "med", "medical", "care", "cloud",
        "data", "software", "digital", "media", "studio", "studios", "global",
        "international", "financial", "bank", "insurance", "advisors", "consulting",
        "analytics", "security", "networks", "network", "fund", "funds", "ai",
    };

    /// <summary>Generic uppercase business/tech/calendar acronyms that should not be treated as proper-noun entities.</summary>
    private static readonly HashSet<string> GenericAcronyms = new(StringComparer.Ordinal)
    {
        "arr", "mrr", "nrr", "grr", "cac", "ltv", "ebitda", "roi", "kpi", "okr",
        "sla", "api", "sdk", "crm", "erp", "pr", "mr", "ui", "ux", "qa", "hr", "it",
        "ai", "ml", "llm", "ceo", "cto", "cfo", "coo", "cmo", "cpo", "vp", "svp", "evp",
        "gm", "pm", "em", "ic", "nda", "msa", "sow", "loi", "mou", "ipo", "pe", "vc",
        "lp", "gp", "faq", "pdf", "csv", "json", "sql", "url", "us", "usa", "uk", "eu",
        "q1", "q2", "q3", "q4", "fy", "yoy", "mom", "qoq", "ytd", "mtd",
        "tbd", "tba", "asap", "fyi", "eod", "eow", "eta", "ooo", "pto", "b2b", "b2c", "d2c", "smb",
    };

    /// <summary>Common non-entity words that frequently appear capitalized at the start of a query.</summary>
    private static readonly HashSet<string> CommonNonEntityWords = new(StringComparer.Ordinal)
    {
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
        "list", "give", "explain", "define", "yes", "no",
    };

    private sealed record QueryEntity(string Phrase, EquatableArray<string> AllTokens, EquatableArray<string> CoreTokens);

    public static IReadOnlySet<string> SemanticTokens(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var raw = SplitOnNonAlphanumerics(text.ToLowerInvariant())
            .Where(t => SwiftText.CharacterCount(t) >= 2 && !Stopwords.Contains(t));
        return new HashSet<string>(raw, StringComparer.Ordinal);
    }

    /// <summary>Extracts normalized proper-noun entity phrases from a research query (e.g. <c>"jordan miller"</c>, <c>"vance capital"</c>).</summary>
    public static EquatableArray<string> ExtractEntityKeys(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return ExtractEntities(text).Select(e => e.Phrase).ToArray();
    }

    /// <summary>Computes Levenshtein edit distance between two strings (over Unicode scalars).</summary>
    public static int LevenshteinDistance(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return 0;
        }
        var aChars = a.EnumerateRunes().ToArray();
        var bChars = b.EnumerateRunes().ToArray();
        if (aChars.Length == 0)
        {
            return bChars.Length;
        }
        if (bChars.Length == 0)
        {
            return aChars.Length;
        }

        var previous = new int[bChars.Length + 1];
        for (var j = 0; j <= bChars.Length; j++)
        {
            previous[j] = j;
        }
        var current = new int[bChars.Length + 1];

        for (var i = 1; i <= aChars.Length; i++)
        {
            current[0] = i;
            var aScalar = aChars[i - 1];
            for (var j = 1; j <= bChars.Length; j++)
            {
                var cost = aScalar == bChars[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }

        return previous[bChars.Length];
    }

    /// <summary>
    /// Returns <c>true</c> when two normalized proper-noun tokens represent the same entity,
    /// allowing Levenshtein edit-distance &lt;= 1 (and phonetic ASR spelling variants)
    /// for purely alphabetic tokens of length &gt;= 5.
    /// </summary>
    public static bool AreEntityTokensMatching(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return true;
        }
        var aCount = SwiftText.CharacterCount(a);
        var bCount = SwiftText.CharacterCount(b);
        if (aCount < 5 || bCount < 5)
        {
            return false;
        }
        if (Math.Abs(aCount - bCount) > 2)
        {
            return false;
        }
        if (!IsASCIIAlpha(a) || !IsASCIIAlpha(b))
        {
            return false;
        }

        if (LevenshteinDistance(a, b) <= 1)
        {
            return true;
        }

        var normA = PhoneticEntityKey(a);
        var normB = PhoneticEntityKey(b);
        if (normA.Length < 4 || normB.Length < 4 || normA[0] != normB[0])
        {
            return false;
        }
        return LevenshteinDistance(normA, normB) <= 1;
    }

    private static List<QueryEntity> ExtractEntities(string text)
    {
        // Split on whitespace and slashes so "Acme/Northwind" yields two separate words.
        var rawWords = text.Replace("/", " / ", StringComparison.Ordinal)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        var entities = new List<QueryEntity>();
        var seenPhrases = new HashSet<string>(StringComparer.Ordinal);
        var currentTokens = new List<string>();

        void FlushPhrase()
        {
            if (currentTokens.Count == 0)
            {
                return;
            }
            var phrase = string.Join(" ", currentTokens);
            var distinctive = currentTokens.Where(t => !GenericOrgSuffixes.Contains(t)).ToArray();
            var coreTokens = distinctive.Length == 0 ? currentTokens.ToArray() : distinctive;
            if (distinctive.Length != 0 && seenPhrases.Add(phrase))
            {
                entities.Add(new QueryEntity(phrase, currentTokens.ToArray(), coreTokens));
            }
            currentTokens = [];
        }

        foreach (var rawWord in rawWords)
        {
            if (rawWord == "/")
            {
                FlushPhrase();
                continue;
            }

            var endsClause = ",.;:!?)]".Contains(rawWord[^1], StringComparison.Ordinal);
            var trimmed = SwiftText.Trim(rawWord, SwiftText.IsPunctuation);
            if (trimmed.EndsWith("'s", StringComparison.Ordinal) || trimmed.EndsWith("’s", StringComparison.Ordinal))
            {
                trimmed = trimmed[..^2];
            }
            else if (trimmed.EndsWith('\'') || trimmed.EndsWith('’'))
            {
                trimmed = trimmed[..^1];
            }

            if (SwiftText.CharacterCount(trimmed) < 2)
            {
                FlushPhrase();
                continue;
            }

            if (!IsProperNounCased(trimmed))
            {
                FlushPhrase();
                continue;
            }

            var subTokens = SplitOnNonAlphanumerics(trimmed.ToLowerInvariant())
                .Where(t => SwiftText.CharacterCount(t) >= 2)
                .ToList();

            if (subTokens.Count == 0)
            {
                FlushPhrase();
                continue;
            }

            if (subTokens.Count == 1)
            {
                var single = subTokens[0];
                if (GenericAcronyms.Contains(single) || Stopwords.Contains(single) || CommonNonEntityWords.Contains(single))
                {
                    FlushPhrase();
                    continue;
                }
                if (GenericOrgSuffixes.Contains(single))
                {
                    if (currentTokens.Count != 0)
                    {
                        currentTokens.Add(single);
                        if (endsClause)
                        {
                            FlushPhrase();
                        }
                    }
                    continue;
                }
                if (GenericEntityLookupTokens.Contains(single))
                {
                    FlushPhrase();
                    continue;
                }
                currentTokens.Add(single);
            }
            else
            {
                // Hyphenated proper noun (e.g. "Bright-Star")
                currentTokens.AddRange(subTokens);
            }

            if (endsClause)
            {
                FlushPhrase();
            }
        }

        FlushPhrase();
        return entities;
    }

    private static bool IsProperNounCased(string word)
    {
        if (word.Length == 0)
        {
            return false;
        }
        if (char.IsUpper(word[0]))
        {
            return true;
        }
        // Catch camelCase product/brand names like "iPhone" or "macOS"
        return word.Skip(1).Any(char.IsUpper);
    }

    private static bool IsASCIIAlpha(string text) =>
        text.Length != 0 && text.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z'));

    /// <summary>
    /// Lightweight English ASR phonetic normalizer so homophone proper-noun misspellings
    /// (e.g. "Keller"/"Kellar", "Smyth"/"Smith", "Vance"/"Vanse", or "ck"/"k" and "ey"/"ia" shifts)
    /// converge to the same phonetic key without collapsing unrelated words.
    /// </summary>
    private static string PhoneticEntityKey(string token)
    {
        var s = token.ToLowerInvariant()
            .Replace("ph", "f", StringComparison.Ordinal)
            .Replace("sch", "sh", StringComparison.Ordinal)
            .Replace("ck", "k", StringComparison.Ordinal)
            .Replace("qu", "kw", StringComparison.Ordinal);

        var mapped = new StringBuilder(s.Length);
        for (var idx = 0; idx < s.Length; idx++)
        {
            var ch = s[idx];
            if (ch == 'c')
            {
                char? next = idx + 1 < s.Length ? s[idx + 1] : null;
                if (next is 'e' or 'i' or 'y')
                {
                    mapped.Append('s');
                }
                else if (next == 'h')
                {
                    mapped.Append('c');
                }
                else
                {
                    mapped.Append('k');
                }
            }
            else if (ch == 'y' && idx > 0)
            {
                mapped.Append('i');
            }
            else
            {
                mapped.Append(ch);
            }
        }

        var collapsed = new StringBuilder(mapped.Length);
        for (var i = 0; i < mapped.Length; i++)
        {
            var ch = mapped[i];
            if (collapsed.Length != 0)
            {
                var last = collapsed[^1];
                if (last == ch)
                {
                    continue;
                }
                if ((last == 'e' && ch == 'i') || (last == 'i' && ch == 'e'))
                {
                    collapsed[^1] = 'i';
                    continue;
                }
            }
            collapsed.Append(ch);
        }

        return collapsed.ToString();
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
}
