// Ported from macos/Sources/CueCore/Agents/QuestionExtractor.swift @ upstream 3c93cab
// Windows: partial port. Only the extraction models and HeuristicSpeechTrigger are ported; the on-device
// Apple Foundation Models extractor (Tier 0) is out of scope for v1 (see plans/008, plans/011).

using System.Text;
using Cue.Core.Models;
using Cue.Core.Transcription;

namespace Cue.Core.Agents;

// MARK: - Public Extraction Models

public sealed record ExtractedIntent
{
    public ExtractedIntent(string query, bool needsResearch, string reason = "")
    {
        Query = query;
        NeedsResearch = needsResearch;
        Reason = reason;
    }

    public string Query { get; }

    public bool NeedsResearch { get; }

    public string Reason { get; }
}

public sealed record QuestionExtractionResult
{
    public QuestionExtractionResult(
        bool shouldTriggerCoach,
        EquatableArray<ExtractedIntent> intents,
        string sourceEngine,
        int durationMs)
    {
        ShouldTriggerCoach = shouldTriggerCoach;
        Intents = intents;
        SourceEngine = sourceEngine;
        DurationMs = durationMs;
    }

    public bool ShouldTriggerCoach { get; }

    public EquatableArray<ExtractedIntent> Intents { get; }

    public string SourceEngine { get; }

    public int DurationMs { get; }
}

// MARK: - Heuristic Speech Trigger (Zero-Latency Pre-Filter)

/// <summary>
/// Pure, fast, deterministic pre-filter that drops filler/acknowledgments
/// and identifies both direct questions and high-signal research topics/entities/docs.
/// </summary>
public static class HeuristicSpeechTrigger
{
    private static readonly HashSet<string> SingleWordFillers = new(StringComparer.Ordinal)
    {
        "yeah", "yea", "yep", "yup", "yes", "ya",
        "no", "nope", "nah",
        "ok", "okay", "alright",
        "uh-huh", "uhhuh", "mm-hmm", "mmhmm", "mhm", "hmm", "hm", "huh",
        "uh", "um", "umm", "er", "ah", "oh",
        "right", "cool", "great", "nice", "sure", "fine", "true", "fair",
        "sweet", "neat", "awesome", "amazing", "crazy", "wild", "wow", "whoa",
        "haha", "hahaha", "lol", "interesting", "perfect", "lovely", "good",
        "thanks", "thank", "gotcha", "cheers", "welcome", "please", "sorry",
        "totally", "exactly", "definitely", "absolutely", "literally", "honestly",
        "basically", "actually", "obviously", "probably", "maybe", "anyway", "anyways",
        "whatever", "really", "wait", "hold",
        "hello", "hi", "hey", "bye", "goodbye",
        "well", "so",
    };

    private static readonly string[] MultiWordFillers =
    [
        "uh huh",
        "mm hmm",
        "thank you so much",
        "thank you",
        "thanks a lot",
        "appreciate it",
        "got it",
        "makes total sense",
        "that makes sense",
        "makes sense",
        "sounds great",
        "sounds good",
        "sounds fair",
        "all right",
        "all good",
        "fair enough",
        "fair point",
        "good point",
        "good call",
        "for sure",
        "of course",
        "no worries",
        "no problem at all",
        "no problem",
        "no way",
        "my bad",
        "oh really",
        "you bet",
        "see you soon",
        "see you",
        "talk soon",
        "take care",
        "have a good one",
        "how are you",
        "how's it going",
        "hows it going",
        "doing well",
        "pretty good",
        "not bad",
        "can you hear me",
        "you're on mute",
        "youre on mute",
        "hold on",
        "hang on",
        "one second",
        "one sec",
        "wait a second",
        "wait a sec",
        "just a second",
        "let's see",
        "lets see",
        "i know",
        "i agree",
        "i see",
        "i hear you",
        "i get it",
        "i guess",
        "i mean",
        "you know",
        "kind of",
        "sort of",
        "pretty much",
        "not really",
        "me too",
        "same here",
        "that's right",
        "thats right",
        "that's true",
        "thats true",
        "that's fair",
        "thats fair",
        "that's funny",
        "thats funny",
        "that's crazy",
        "thats crazy",
        "that's awesome",
        "thats awesome",
        "that's great",
        "thats great",
        "that's cool",
        "thats cool",
        "that's nice",
        "thats nice",
        "that's wild",
        "thats wild",
        "very cool",
        "very nice",
        "so good",
        "so true",
    ];

    /// <summary>Low-information function/pronoun words excluded when counting content tokens in non-question banter.</summary>
    private static readonly HashSet<string> CasualFunctionWords = new(StringComparer.Ordinal)
    {
        "it", "its", "it's", "this", "that", "that's", "thats",
        "there", "there's", "here", "here's",
        "we", "we're", "you", "you're", "they", "they're",
        "he", "he's", "she", "she's", "me", "us", "him", "her", "them",
        "my", "our", "your", "their", "his",
        "is", "am", "are", "was", "were", "be", "been", "being",
        "to", "of", "in", "on", "at", "by", "for", "as", "or", "and", "but", "the", "an",
        "just", "very", "like", "too", "not", "with", "from", "about",
        "don't", "dont", "doesn't", "did", "didn't", "can", "can't", "cant",
        "won't", "wont", "would", "could", "should", "have", "has", "had",
        "got", "get", "going", "gonna", "thing", "stuff", "one", "man", "dude", "guys",
    };

    private static readonly HashSet<string> LeadingDiscoursePrefixes = new(StringComparer.Ordinal)
    {
        "so", "and", "but", "well", "hey", "wait", "actually", "also",
        "okay", "ok", "yeah", "right", "um", "uh", "like",
    };

    private static readonly HashSet<string> LeadingQuestionWords = new(StringComparer.Ordinal)
    {
        "what", "how", "when", "where", "who", "why",
    };

    private static readonly HashSet<string> QuestionContractions = new(StringComparer.Ordinal)
    {
        "what's", "how's", "when's", "where's", "who's", "why's",
    };

    private static readonly string[] QuestionPhrases =
    [
        "can you",
        "could you",
        "do you",
        "do we",
        "did we",
        "did you",
        "how much",
        "how many",
        "how long",
        "how far",
        "is there",
        "are we",
        "tell me",
    ];

    /// <summary>
    /// High-signal keywords indicating a research topic, referenced document, metric, or checkable claim
    /// even when NOT phrased as a question.
    /// </summary>
    private static readonly HashSet<string> ResearchSignalTerms = new(StringComparer.Ordinal)
    {
        "doc", "docs", "document", "sheet", "sheets", "spreadsheet", "deck", "slides", "memo",
        "email", "thread", "calendar", "invite", "notes", "contract", "proposal", "agreement",
        "invoice", "invoices", "pricing", "price", "quote", "quoted", "budget", "runway",
        "revenue", "margin", "arr", "mrr", "burn", "churn", "quota", "forecast",
        "raise", "valuation", "investor", "investors", "fund", "funding", "series", "equity",
        "term", "terms", "roadmap", "milestone", "milestones", "deadline", "launch",
        "metric", "metrics", "benchmark", "competitor", "partner", "partnership", "vendor",
        "client", "customer", "customers", "board", "headcount", "hiring", "candidate",
        "audit", "compliance", "sla",
        "pr", "repo", "commit", "ticket", "issue", "spec", "architecture", "database", "api",
        "last week", "yesterday", "last quarter", "last month",
    };

    /// <summary>Single-token pure conversational acknowledgments/backchannels (normalized via <c>TranscriptCleaner.NormalizedTokens</c>).</summary>
    private static readonly HashSet<string> BackchannelWords = new(StringComparer.Ordinal)
    {
        "yeah", "yea", "yes", "yep", "yup", "ya",
        "no", "nope", "nah",
        "right", "ok", "okay", "alright",
        "cool", "sure", "fine", "good", "nice", "great", "awesome", "perfect", "sweet", "neat",
        "uh", "um", "umm", "huh", "mm", "hm", "hmm", "mhm", "mmhmm", "uhhuh", "ah", "oh",
        "thanks", "gotcha", "cheers",
        "exactly", "totally", "definitely", "absolutely",
        "interesting", "agreed", "true", "fair", "understood",
        "haha", "hahaha", "lol", "wow", "whoa",
    };

    /// <summary>Multi-token pure conversational acknowledgment/backchannel phrases (normalized via <c>TranscriptCleaner.NormalizedTokens</c>).</summary>
    private static readonly HashSet<string> BackchannelPhrases = new(StringComparer.Ordinal)
    {
        "uh huh",
        "mm hmm",
        "got it",
        "makes sense",
        "that makes sense",
        "makes total sense",
        "thank you",
        "thanks a lot",
        "appreciate it",
        "fair enough",
        "fair point",
        "good point",
        "good call",
        "for sure",
        "of course",
        "no worries",
        "no problem",
        "all good",
        "all right",
        "sounds good",
        "sounds great",
        "sounds fair",
        "i see",
        "i agree",
        "i get it",
        "i hear you",
        "you bet",
        "same here",
        "me too",
        "pretty good",
        "not bad",
        "very cool",
        "very nice",
        "so good",
        "so true",
        "that s right",
        "thats right",
        "that s true",
        "thats true",
        "that s fair",
        "thats fair",
        "that s cool",
        "thats cool",
        "that s great",
        "thats great",
        "that s awesome",
        "thats awesome",
        "that s nice",
        "thats nice",
    };

    /// <summary>
    /// Returns <c>true</c> when a single transcript segment is empty/punctuation-only or consists solely of
    /// a short (&lt;= 3 tokens) conversational backchannel/acknowledgment without questions, numbers, or substantive words.
    /// </summary>
    public static bool IsBackchannelOnly(TranscriptSegment segment)
    {
        if (segment.Text.Contains('?', StringComparison.Ordinal))
        {
            return false;
        }

        var tokens = TranscriptCleaner.NormalizedTokens(segment.Text);
        if (tokens.IsEmpty)
        {
            return true;
        }
        if (tokens.Count > 3)
        {
            return false;
        }

        // Reject any utterance containing digits/numbers (e.g. "$40M", "2026").
        if (tokens.Any(SwiftText.ContainsDecimalDigit))
        {
            return false;
        }

        var joined = string.Join(' ', tokens);
        if (BackchannelPhrases.Contains(joined))
        {
            return true;
        }

        if (tokens.All(BackchannelWords.Contains))
        {
            return true;
        }

        if (tokens.Count == 3)
        {
            if (BackchannelWords.Contains(tokens[0]) && BackchannelPhrases.Contains($"{tokens[1]} {tokens[2]}"))
            {
                return true;
            }
            if (BackchannelPhrases.Contains($"{tokens[0]} {tokens[1]}") && BackchannelWords.Contains(tokens[2]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <c>true</c> when the segments contain meaningful speech rather than
    /// pure filler, acknowledgments, or short casual banter without factual/question signals.
    /// </summary>
    public static bool IsSubstantive(IReadOnlyList<TranscriptSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0)
        {
            return false;
        }

        var nonFillerTokens = ExtractNonFillerTokens(segments);
        if (nonFillerTokens.Count == 0)
        {
            return false;
        }

        if (ContainsLikelyQuestion(segments) || ContainsResearchSignal(segments))
        {
            return true;
        }

        if (nonFillerTokens.Any(SwiftText.ContainsDecimalDigit))
        {
            return true;
        }

        var contentTokens = nonFillerTokens.Where(token => !CasualFunctionWords.Contains(token));
        return contentTokens.Count() >= 3;
    }

    /// <summary>Returns <c>true</c> when any segment contains a substantive question mark or clear question phrasing.</summary>
    public static bool ContainsLikelyQuestion(IReadOnlyList<TranscriptSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        foreach (var segment in segments)
        {
            var raw = segment.Text;
            var nonFiller = ExtractNonFillerTokens([segment]);
            if (nonFiller.Count == 0)
            {
                continue;
            }

            if (raw.Contains('?', StringComparison.Ordinal))
            {
                return true;
            }

            var normalized = NormalizeForQuestionMatching(raw);
            if (normalized.Length == 0)
            {
                continue;
            }
            var padded = $" {normalized} ";

            var words = SplitOnWhitespace(normalized);
            var idx = 0;
            while (idx < Math.Min(2, words.Length) && LeadingDiscoursePrefixes.Contains(words[idx]))
            {
                idx += 1;
            }
            if (idx < words.Length)
            {
                var lead = words[idx];
                var remainingCount = words.Length - idx;
                if (remainingCount >= 3 && (LeadingQuestionWords.Contains(lead) || QuestionContractions.Contains(lead)))
                {
                    return true;
                }
            }

            foreach (var phrase in QuestionPhrases)
            {
                if (padded.Contains($" {phrase} ", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <c>true</c> when speech mentions a likely research topic, doc/artifact, currency/number,
    /// or named entity worth fast extraction even without question syntax.
    /// </summary>
    public static bool ContainsResearchSignal(IReadOnlyList<TranscriptSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        foreach (var segment in segments)
        {
            var raw = segment.Text;
            // Currency or quantitative figure (e.g. "$500", "24 months", "68%")
            if (raw.Contains('$', StringComparison.Ordinal) || raw.Contains('%', StringComparison.Ordinal))
            {
                return true;
            }

            var normalized = NormalizeForQuestionMatching(raw);
            if (normalized.Length == 0)
            {
                continue;
            }
            var padded = $" {normalized} ";

            foreach (var term in ResearchSignalTerms)
            {
                if (padded.Contains($" {term} ", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            // Mid-sentence capitalized proper noun (e.g. company, product, or person name).
            // Skip sentence-initial words (index 0 or immediately after '.', '!', '?') and common fillers.
            var words = SplitOnWhitespace(raw);
            if (words.Length >= 2)
            {
                for (var idx = 1; idx < words.Length; idx++)
                {
                    var prev = words[idx - 1];
                    if (prev[^1] is '.' or '!' or '?')
                    {
                        continue;
                    }
                    var clean = SwiftText.Trim(words[idx], SwiftText.IsPunctuation);
                    if (SwiftText.CharacterCount(clean) < 2 || clean == "I" || clean.StartsWith("I'", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (SingleWordFillers.Contains(clean.ToLowerInvariant()))
                    {
                        continue;
                    }
                    if (IsCapitalizedWord(clean))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>Swift <c>first.isUppercase &amp;&amp; clean.dropFirst().contains(where: \.isLowercase)</c>.</summary>
    private static bool IsCapitalizedWord(string word)
    {
        var first = true;
        foreach (var scalar in word.EnumerateRunes())
        {
            if (first)
            {
                if (!Rune.IsUpper(scalar))
                {
                    return false;
                }
                first = false;
            }
            else if (Rune.IsLower(scalar))
            {
                return true;
            }
        }
        return false;
    }

    private static string[] SplitOnWhitespace(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static List<string> ExtractNonFillerTokens(IReadOnlyList<TranscriptSegment> segments)
    {
        var combined = string.Join(' ', segments.Select(s => s.Text))
            .ToLowerInvariant()
            .Replace("\u2019", "'", StringComparison.Ordinal);

        combined = NormalizePreservingWordJoiners(combined);
        if (combined.Length == 0)
        {
            return [];
        }

        var padded = $" {combined} ";
        foreach (var phrase in MultiWordFillers)
        {
            padded = padded.Replace($" {phrase} ", " ", StringComparison.Ordinal);
        }

        var tokens = SplitOnWhitespace(padded)
            .Select(TrimEdgeJoiners)
            .Where(t => t.Length > 0);

        return tokens.Where(token =>
        {
            if (SingleWordFillers.Contains(token))
            {
                return false;
            }
            var hasDigit = SwiftText.ContainsDecimalDigit(token);
            return SwiftText.CharacterCount(token) >= 2 || hasDigit;
        }).ToList();
    }

    private static string NormalizePreservingWordJoiners(string text)
    {
        var result = new StringBuilder(text.Length);
        var lastWasSpace = true;

        foreach (var scalar in text.EnumerateRunes())
        {
            if (SwiftText.IsAlphanumeric(scalar) || scalar.Value == '-' || scalar.Value == '\'')
            {
                result.Append(scalar.ToString());
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                result.Append(' ');
                lastWasSpace = true;
            }
        }

        return result.ToString().Trim(' ');
    }

    private static string NormalizeForQuestionMatching(string text)
    {
        var lowered = text
            .ToLowerInvariant()
            .Replace("\u2019", "'", StringComparison.Ordinal);

        var result = new StringBuilder(lowered.Length);
        var lastWasSpace = true;

        foreach (var scalar in lowered.EnumerateRunes())
        {
            if (SwiftText.IsAlphanumeric(scalar) || scalar.Value == '\'')
            {
                result.Append(scalar.ToString());
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                result.Append(' ');
                lastWasSpace = true;
            }
        }

        return result.ToString().Trim(' ');
    }

    private static string TrimEdgeJoiners(string token) => SwiftText.Trim(token, c => c is '-' or '\'');
}
