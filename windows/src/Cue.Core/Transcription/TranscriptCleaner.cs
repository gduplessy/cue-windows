// Ported from macos/Sources/CueCore/Transcription/TranscriptCleaner.swift @ upstream 3c93cab

using System.Text;
using Cue.Core.Models;

namespace Cue.Core.Transcription;

/// <summary>Swift enum with payloads: one nested record per case.</summary>
public abstract record TranscriptCleaningDecision
{
    private TranscriptCleaningDecision()
    {
    }

    /// <summary>Keep the new segment as-is.</summary>
    public sealed record Accept : TranscriptCleaningDecision;

    /// <summary>Drop the incoming segment (punctuation noise, speaker echo, or duplicate tail).</summary>
    public sealed record Drop(string Reason) : TranscriptCleaningDecision;

    /// <summary>Accept the incoming <c>.remoteSystem</c> segment and remove a previously recorded <c>.localMic</c> echo segment.</summary>
    public sealed record AcceptAndRemoveEcho(Guid EchoSegmentID) : TranscriptCleaningDecision;

    /// <summary>Accept the incoming <c>.remoteSystem</c> segment and remove multiple previously recorded <c>.localMic</c> echo segments.</summary>
    public sealed record AcceptAndRemoveEchoes(EquatableArray<Guid> EchoSegmentIDs) : TranscriptCleaningDecision;
}

/// <summary>
/// Cleans live dual-channel transcripts by suppressing:
/// 1. Punctuation-only / empty artifacts (e.g. ".").
/// 2. Cross-channel acoustic echo when speaker audio bleeds into the local microphone.
/// 3. Short-window same-channel suffix/tail duplicates emitted during streaming finalization.
/// </summary>
public static class TranscriptCleaner
{
    public static TranscriptCleaningDecision Evaluate(
        TranscriptSegment incoming,
        IReadOnlyList<TranscriptSegment> recentHistory,
        double echoWindowSeconds = 4.5,
        double repeatWindowSeconds = 2.5)
    {
        ArgumentNullException.ThrowIfNull(recentHistory);
        var incomingTokens = NormalizedTokens(incoming.Text);
        if (incomingTokens.IsEmpty)
        {
            return new TranscriptCleaningDecision.Drop("empty_or_punctuation");
        }

        var safeRepeatWindow = Math.Max(0, repeatWindowSeconds);
        var safeEchoWindow = Math.Max(0, echoWindowSeconds);

        // Check most recent segments within a small bounded window
        var windowSegments = recentHistory.Skip(Math.Max(0, recentHistory.Count - 12)).ToList();

        // 1. Same-channel immediate repeat or suffix repeat
        for (var i = windowSegments.Count - 1; i >= 0; i--)
        {
            var existing = windowSegments[i];
            if (existing.Channel != incoming.Channel)
            {
                continue;
            }
            var dt = Math.Abs((incoming.Timestamp - existing.Timestamp).TotalSeconds);
            if (dt > safeRepeatWindow)
            {
                continue;
            }
            var existingTokens = NormalizedTokens(existing.Text);
            if (existingTokens.IsEmpty)
            {
                continue;
            }

            if (existingTokens == incomingTokens)
            {
                return new TranscriptCleaningDecision.Drop("same_channel_duplicate");
            }
            // E.g. "Yeah, but it was good." followed 0.4s later by "It was good."
            if (incomingTokens.Count <= existingTokens.Count
                && incomingTokens.Count >= 2
                && existingTokens.AsSpan()[(existingTokens.Count - incomingTokens.Count)..].SequenceEqual(incomingTokens.AsSpan()))
            {
                return new TranscriptCleaningDecision.Drop("same_channel_tail_repeat");
            }
        }

        // 2. Cross-channel acoustic echo (speaker output leaking into local microphone)
        if (incoming.Channel == AudioChannel.LocalMic)
        {
            for (var i = windowSegments.Count - 1; i >= 0; i--)
            {
                var existing = windowSegments[i];
                if (existing.Channel != AudioChannel.RemoteSystem)
                {
                    continue;
                }
                var dt = Math.Abs((incoming.Timestamp - existing.Timestamp).TotalSeconds);
                if (dt > safeEchoWindow)
                {
                    continue;
                }
                var existingTokens = NormalizedTokens(existing.Text);
                if (existingTokens.IsEmpty)
                {
                    continue;
                }
                if (IsLikelyEcho(incomingTokens, existingTokens))
                {
                    // Remote audio already captured cleanly; drop the mic bleed copy
                    return new TranscriptCleaningDecision.Drop("mic_echo_of_remote");
                }
            }
        }
        else if (incoming.Channel == AudioChannel.RemoteSystem)
        {
            var matchedEchoIDs = new List<Guid>();
            var seenEchoIDs = new HashSet<Guid>();
            foreach (var existing in windowSegments)
            {
                if (existing.Channel != AudioChannel.LocalMic)
                {
                    continue;
                }
                var dt = Math.Abs((incoming.Timestamp - existing.Timestamp).TotalSeconds);
                if (dt > safeEchoWindow)
                {
                    continue;
                }
                var existingTokens = NormalizedTokens(existing.Text);
                if (existingTokens.IsEmpty)
                {
                    continue;
                }
                if (IsLikelyEcho(incomingTokens, existingTokens) && seenEchoIDs.Add(existing.Id))
                {
                    matchedEchoIDs.Add(existing.Id);
                }
            }
            if (matchedEchoIDs.Count == 1)
            {
                // Local mic finalized slightly before remote; keep clean remote and remove mic bleed
                return new TranscriptCleaningDecision.AcceptAndRemoveEcho(matchedEchoIDs[0]);
            }
            else if (matchedEchoIDs.Count >= 2)
            {
                // Multiple local mic fragments bled from one remote utterance; remove all matched echoes
                return new TranscriptCleaningDecision.AcceptAndRemoveEchoes([.. matchedEchoIDs]);
            }
        }

        return new TranscriptCleaningDecision.Accept();
    }

    public static bool IsLikelyEcho(EquatableArray<string> a, EquatableArray<string> b)
    {
        if (a.IsEmpty || b.IsEmpty)
        {
            return false;
        }
        if (a == b)
        {
            return true;
        }

        var setA = new HashSet<string>(a, StringComparer.Ordinal);
        var setB = new HashSet<string>(b, StringComparer.Ordinal);
        var overlap = setA.Count(setB.Contains);
        var minCount = Math.Min(setA.Count, setB.Count);
        var maxCount = Math.Max(setA.Count, setB.Count);

        // For 1-word utterances ("Okay", "Yeah"), require exact match (already handled above)
        if (minCount < 2 || maxCount <= 0)
        {
            return false;
        }

        var unionCount = setA.Count + setB.Count - overlap;
        if (unionCount <= 0)
        {
            return false;
        }

        var containment = (double)overlap / minCount;
        var lengthRatio = (double)minCount / maxCount;
        var jaccard = (double)overlap / unionCount;

        // High containment with reasonably similar length indicates acoustic echo
        if (containment >= 0.70 && lengthRatio >= 0.45)
        {
            return true;
        }
        if (jaccard >= 0.55)
        {
            return true;
        }

        // Asymmetric partial-sentence acoustic echo (e.g., a 4-15 word localMic fragment
        // bleeding from a 30+ word remoteSystem sentence where lengthRatio < 0.45).
        // Require >= 3 unique tokens and >= 75% in-order subsequence match to avoid false positives
        // on short replies like "Yeah" or "Got it".
        if (minCount >= 3 && containment >= 0.80 && lengthRatio >= 0.15)
        {
            var shorter = a.Count <= b.Count ? a : b;
            var longer = a.Count <= b.Count ? b : a;
            var inOrderMatches = LongestCommonSubsequenceLength(shorter, longer);
            if (inOrderMatches >= 3 && (double)inOrderMatches / shorter.Count >= 0.75)
            {
                return true;
            }
        }

        return false;
    }

    private static int LongestCommonSubsequenceLength(EquatableArray<string> shorter, EquatableArray<string> longer)
    {
        if (shorter.IsEmpty || longer.IsEmpty)
        {
            return 0;
        }

        var shorterSet = new HashSet<string>(shorter, StringComparer.Ordinal);
        var longerSet = new HashSet<string>(longer, StringComparer.Ordinal);
        var filteredShorter = shorter.Where(longerSet.Contains).ToList();
        var filteredLonger = longer.Where(shorterSet.Contains).ToList();
        if (filteredShorter.Count == 0 || filteredLonger.Count == 0)
        {
            return 0;
        }

        List<string> rows;
        List<string> cols;
        if (filteredShorter.Count <= filteredLonger.Count)
        {
            cols = filteredShorter;
            rows = filteredLonger;
        }
        else
        {
            cols = filteredLonger;
            rows = filteredShorter;
        }

        var prev = new int[cols.Count + 1];
        var curr = new int[cols.Count + 1];

        foreach (var rToken in rows)
        {
            curr[0] = 0;
            for (var j = 0; j < cols.Count; j++)
            {
                if (string.Equals(rToken, cols[j], StringComparison.Ordinal))
                {
                    curr[j + 1] = prev[j] + 1;
                }
                else
                {
                    curr[j + 1] = Math.Max(prev[j + 1], curr[j]);
                }
            }
            (prev, curr) = (curr, prev);
        }

        return prev[cols.Count];
    }

    /// <summary>
    /// Linear-time, regex-free Unicode tokenizer that normalizes canonical combining marks (NFC),
    /// lowercases, and splits on punctuation/whitespace/symbols without backtracking.
    /// </summary>
    public static EquatableArray<string> NormalizedTokens(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }
        // Swift precomposedStringWithCanonicalMapping (NFC) then lowercased().
        var normalized = text.Normalize(NormalizationForm.FormC).ToLowerInvariant();

        var tokens = new List<string>();
        var current = new StringBuilder();
        var hasAlphanumeric = false;

        foreach (var scalar in normalized.EnumerateRunes())
        {
            if (SwiftText.IsAlphanumeric(scalar))
            {
                current.Append(scalar.ToString());
                hasAlphanumeric = true;
            }
            else if (hasAlphanumeric && SwiftText.IsNonBaseCharacter(scalar))
            {
                current.Append(scalar.ToString());
            }
            else if (hasAlphanumeric)
            {
                tokens.Add(current.ToString());
                current.Clear();
                hasAlphanumeric = false;
            }
        }

        if (hasAlphanumeric)
        {
            tokens.Add(current.ToString());
        }

        return [.. tokens];
    }
}
