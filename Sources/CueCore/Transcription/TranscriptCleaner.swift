import Foundation

public enum TranscriptCleaningDecision: Equatable, Sendable {
    /// Keep the new segment as-is.
    case accept
    /// Drop the incoming segment (punctuation noise, speaker echo, or duplicate tail).
    case drop(reason: String)
    /// Accept the incoming `.remoteSystem` segment and remove a previously recorded `.localMic` echo segment.
    case acceptAndRemoveEcho(echoSegmentID: UUID)
    /// Accept the incoming `.remoteSystem` segment and remove multiple previously recorded `.localMic` echo segments.
    case acceptAndRemoveEchoes(echoSegmentIDs: [UUID])
}

/// Cleans live dual-channel transcripts by suppressing:
/// 1. Punctuation-only / empty artifacts (e.g. ".").
/// 2. Cross-channel acoustic echo when speaker audio bleeds into the local microphone.
/// 3. Short-window same-channel suffix/tail duplicates emitted during streaming finalization.
public enum TranscriptCleaner: Sendable {
    public static func evaluate(
        incoming: TranscriptSegment,
        recentHistory: [TranscriptSegment],
        echoWindowSeconds: TimeInterval = 4.5,
        repeatWindowSeconds: TimeInterval = 2.5
    ) -> TranscriptCleaningDecision {
        let incomingTokens = normalizedTokens(incoming.text)
        guard !incomingTokens.isEmpty else {
            return .drop(reason: "empty_or_punctuation")
        }

        let safeRepeatWindow = max(0, repeatWindowSeconds)
        let safeEchoWindow = max(0, echoWindowSeconds)

        // Check most recent segments within a small bounded window
        let windowSegments = recentHistory.suffix(12)

        // 1. Same-channel immediate repeat or suffix repeat
        for existing in windowSegments.reversed() where existing.channel == incoming.channel {
            let dt = abs(incoming.timestamp.timeIntervalSince(existing.timestamp))
            guard dt <= safeRepeatWindow else { continue }
            let existingTokens = normalizedTokens(existing.text)
            guard !existingTokens.isEmpty else { continue }

            if existingTokens == incomingTokens {
                return .drop(reason: "same_channel_duplicate")
            }
            // E.g. "Yeah, but it was good." followed 0.4s later by "It was good."
            if incomingTokens.count <= existingTokens.count,
               incomingTokens.count >= 2,
               existingTokens.suffix(incomingTokens.count).elementsEqual(incomingTokens) {
                return .drop(reason: "same_channel_tail_repeat")
            }
        }

        // 2. Cross-channel acoustic echo (speaker output leaking into local microphone)
        if incoming.channel == .localMic {
            for existing in windowSegments.reversed() where existing.channel == .remoteSystem {
                let dt = abs(incoming.timestamp.timeIntervalSince(existing.timestamp))
                guard dt <= safeEchoWindow else { continue }
                let existingTokens = normalizedTokens(existing.text)
                guard !existingTokens.isEmpty else { continue }
                if isLikelyEcho(incomingTokens, existingTokens) {
                    // Remote audio already captured cleanly; drop the mic bleed copy
                    return .drop(reason: "mic_echo_of_remote")
                }
            }
        } else if incoming.channel == .remoteSystem {
            var matchedEchoIDs: [UUID] = []
            var seenEchoIDs: Set<UUID> = []
            for existing in windowSegments where existing.channel == .localMic {
                let dt = abs(incoming.timestamp.timeIntervalSince(existing.timestamp))
                guard dt <= safeEchoWindow else { continue }
                let existingTokens = normalizedTokens(existing.text)
                guard !existingTokens.isEmpty else { continue }
                if isLikelyEcho(incomingTokens, existingTokens),
                   seenEchoIDs.insert(existing.id).inserted {
                    matchedEchoIDs.append(existing.id)
                }
            }
            if matchedEchoIDs.count == 1 {
                // Local mic finalized slightly before remote; keep clean remote and remove mic bleed
                return .acceptAndRemoveEcho(echoSegmentID: matchedEchoIDs[0])
            } else if matchedEchoIDs.count >= 2 {
                // Multiple local mic fragments bled from one remote utterance; remove all matched echoes
                return .acceptAndRemoveEchoes(echoSegmentIDs: matchedEchoIDs)
            }
        }

        return .accept
    }

    public static func isLikelyEcho(_ a: [String], _ b: [String]) -> Bool {
        guard !a.isEmpty, !b.isEmpty else { return false }
        if a == b { return true }

        let setA = Set(a)
        let setB = Set(b)
        let overlap = setA.intersection(setB).count
        let minCount = min(setA.count, setB.count)
        let maxCount = max(setA.count, setB.count)

        // For 1-word utterances ("Okay", "Yeah"), require exact match (already handled above)
        guard minCount >= 2, maxCount > 0 else { return false }

        let unionCount = setA.count + setB.count - overlap
        guard unionCount > 0 else { return false }

        let containment = Double(overlap) / Double(minCount)
        let lengthRatio = Double(minCount) / Double(maxCount)
        let jaccard = Double(overlap) / Double(unionCount)

        // High containment with reasonably similar length indicates acoustic echo
        if containment >= 0.70 && lengthRatio >= 0.45 {
            return true
        }
        if jaccard >= 0.55 {
            return true
        }

        // Asymmetric partial-sentence acoustic echo (e.g., a 4-15 word localMic fragment
        // bleeding from a 30+ word remoteSystem sentence where lengthRatio < 0.45).
        // Require >= 3 unique tokens and >= 75% in-order subsequence match to avoid false positives
        // on short replies like "Yeah" or "Got it".
        if minCount >= 3,
           containment >= 0.80,
           lengthRatio >= 0.15 {
            let shorter = a.count <= b.count ? a : b
            let longer = a.count <= b.count ? b : a
            let inOrderMatches = longestCommonSubsequenceLength(shorter, longer)
            if inOrderMatches >= 3 && Double(inOrderMatches) / Double(shorter.count) >= 0.75 {
                return true
            }
        }

        return false
    }

    private static func longestCommonSubsequenceLength(_ shorter: [String], _ longer: [String]) -> Int {
        guard !shorter.isEmpty, !longer.isEmpty else { return 0 }

        let shorterSet = Set(shorter)
        let longerSet = Set(longer)
        let filteredShorter = shorter.filter { longerSet.contains($0) }
        let filteredLonger = longer.filter { shorterSet.contains($0) }
        guard !filteredShorter.isEmpty, !filteredLonger.isEmpty else { return 0 }

        let rows: [String]
        let cols: [String]
        if filteredShorter.count <= filteredLonger.count {
            cols = filteredShorter
            rows = filteredLonger
        } else {
            cols = filteredLonger
            rows = filteredShorter
        }

        var prev = [Int](repeating: 0, count: cols.count + 1)
        var curr = [Int](repeating: 0, count: cols.count + 1)

        for rToken in rows {
            curr[0] = 0
            for j in 0..<cols.count {
                if rToken == cols[j] {
                    curr[j + 1] = prev[j] + 1
                } else {
                    curr[j + 1] = max(prev[j + 1], curr[j])
                }
            }
            swap(&prev, &curr)
        }

        return prev[cols.count]
    }

    /// Linear-time, regex-free Unicode tokenizer that normalizes canonical combining marks (NFC),
    /// lowercases, and splits on punctuation/whitespace/symbols without backtracking.
    public static func normalizedTokens(_ text: String) -> [String] {
        guard !text.isEmpty else { return [] }
        let normalized = text.precomposedStringWithCanonicalMapping.lowercased()
        let alphanumerics = CharacterSet.alphanumerics
        let combiningMarks = CharacterSet.nonBaseCharacters

        var tokens: [String] = []
        var current = String.UnicodeScalarView()
        var hasAlphanumeric = false

        for scalar in normalized.unicodeScalars {
            if alphanumerics.contains(scalar) {
                current.append(scalar)
                hasAlphanumeric = true
            } else if hasAlphanumeric && combiningMarks.contains(scalar) {
                current.append(scalar)
            } else if hasAlphanumeric {
                tokens.append(String(current))
                current.removeAll(keepingCapacity: true)
                hasAlphanumeric = false
            }
        }

        if hasAlphanumeric {
            tokens.append(String(current))
        }

        return tokens
    }
}
