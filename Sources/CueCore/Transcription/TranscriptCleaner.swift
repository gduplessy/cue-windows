import Foundation

public enum TranscriptCleaningDecision: Equatable, Sendable {
    /// Keep the new segment as-is.
    case accept
    /// Drop the incoming segment (punctuation noise, speaker echo, or duplicate tail).
    case drop(reason: String)
    /// Accept the incoming `.remoteSystem` segment and remove a previously recorded `.localMic` echo segment.
    case acceptAndRemoveEcho(echoSegmentID: UUID)
}

/// Cleans live dual-channel transcripts by suppressing:
/// 1. Punctuation-only / empty artifacts (e.g. ".").
/// 2. Cross-channel acoustic echo when speaker audio bleeds into the local microphone.
/// 3. Short-window same-channel suffix/tail duplicates emitted during streaming finalization.
public enum TranscriptCleaner: Sendable {
    public static func evaluate(
        incoming: TranscriptSegment,
        recentHistory: [TranscriptSegment],
        echoWindowSeconds: TimeInterval = 3.0,
        repeatWindowSeconds: TimeInterval = 2.5
    ) -> TranscriptCleaningDecision {
        let incomingTokens = normalizedTokens(incoming.text)
        guard !incomingTokens.isEmpty else {
            return .drop(reason: "empty_or_punctuation")
        }

        let safeRepeatWindow = max(0, repeatWindowSeconds)
        let safeEchoWindow = max(0, echoWindowSeconds)

        // Check most recent segments within a small bounded window
        let windowSegments = recentHistory.suffix(10)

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
        for existing in windowSegments.reversed() where existing.channel != incoming.channel {
            let dt = abs(incoming.timestamp.timeIntervalSince(existing.timestamp))
            guard dt <= safeEchoWindow else { continue }
            let existingTokens = normalizedTokens(existing.text)
            guard !existingTokens.isEmpty else { continue }
            guard isLikelyEcho(incomingTokens, existingTokens) else { continue }

            if incoming.channel == .localMic && existing.channel == .remoteSystem {
                // Remote audio already captured cleanly; drop the mic bleed copy
                return .drop(reason: "mic_echo_of_remote")
            } else if incoming.channel == .remoteSystem && existing.channel == .localMic {
                // Local mic finalized slightly before remote; keep clean remote and remove mic bleed
                return .acceptAndRemoveEcho(echoSegmentID: existing.id)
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
        let jaccard = Double(overlap) / Double(unionCount)

        // High containment with reasonably similar length indicates acoustic echo
        if containment >= 0.70 && Double(minCount) / Double(maxCount) >= 0.45 {
            return true
        }
        return jaccard >= 0.55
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
