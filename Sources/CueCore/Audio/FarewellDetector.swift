import Foundation

/// Reciprocity state of conversational farewells observed across `.localMic` and `.remoteSystem`.
public enum FarewellState: Sendable, Equatable {
    case none
    case unilateral(channel: AudioChannel, at: Date)
    case bilateral(at: Date)

    /// Timestamp when the active farewell state was detected, or `nil` when `.none`.
    public var detectedAt: Date? {
        switch self {
        case .none:
            return nil
        case .unilateral(_, let at), .bilateral(let at):
            return at
        }
    }
}

/// Classification of a single utterance against the deterministic farewell lexicon.
public enum FarewellUtteranceKind: Sendable, Equatable {
    case none
    case softWrapUp
    case strongFarewell
}

/// Pure, deterministic, zero-IO farewell detector operating on live dual-channel speech segments.
///
/// Tracks a two-tier lexicon (strong farewells + soft wrap-ups) with token-length, tail-position,
/// and quoted/subordinate-clause guards, promotes opposite-channel matches within `20s` to
/// `.bilateral`, and instantly invalidates back to `.none` on any subsequent substantive non-farewell
/// utterance on either channel.
public struct FarewellDetector: Sendable, Equatable {
    private struct ChannelCandidate: Sendable, Equatable {
        let kind: FarewellUtteranceKind
        let at: Date
    }

    public static let defaultBilateralWindowSeconds: TimeInterval = 20.0
    public static let strongMaxTokenCount: Int = 10
    public static let strongTailTokenWindow: Int = 4
    public static let softMaxTokenCount: Int = 14
    public static let softTailTokenWindow: Int = 6

    /// Strong farewell phrases normalized via `TranscriptCleaner.normalizedTokens`.
    public static let strongFarewellPhrases: [[String]] = [
        "bye",
        "bye bye",
        "goodbye",
        "see ya",
        "see you",
        "see you later",
        "see you next week",
        "see you tomorrow",
        "talk soon",
        "talk next week",
        "talk later",
        "take care",
        "have a good one",
        "have a great day",
        "have a great weekend",
        "have a good weekend",
        "have a nice day",
        "catch you later",
        "gotta run",
        "got to run"
    ].map(TranscriptCleaner.normalizedTokens)

    /// Soft wrap-up phrases normalized via `TranscriptCleaner.normalizedTokens`.
    public static let softWrapUpPhrases: [[String]] = [
        "thanks everyone",
        "thank you all",
        "thanks all",
        "appreciate your time",
        "let's wrap up",
        "lets wrap up",
        "give you back",
        "send the notes",
        "nothing else from me",
        "that's all from me",
        "thats all from me"
    ].map(TranscriptCleaner.normalizedTokens)

    /// Short conversational closing acknowledgments (<= 3 tokens) that should not invalidate
    /// an active farewell state.
    private static let closingBackchannelPhrases: Set<String> = [
        "you too",
        "same to you",
        "thanks so much",
        "my pleasure",
        "anytime",
        "all set"
    ]

    /// Subordinate or negation words that reject a farewell/wrap-up when they precede the match
    /// (e.g. "before we say goodbye to v1", "don't say goodbye yet", "before we wrap up").
    private static let subordinateOrNegationPrefixes: Set<String> = [
        "before", "until", "unless", "if", "when", "not", "never", "dont", "don"
    ]

    /// Reported-speech verbs immediately preceding a farewell phrase (e.g. "he said goodbye").
    private static let reportedSpeechVerbs: Set<String> = [
        "said", "says", "saying", "told", "telling", "kiss", "kissed", "kissing", "bid", "bidding", "wave", "waved", "waving"
    ]

    public let bilateralWindowSeconds: TimeInterval
    public private(set) var state: FarewellState = .none

    private var localCandidate: ChannelCandidate?
    private var remoteCandidate: ChannelCandidate?

    public init(bilateralWindowSeconds: TimeInterval = FarewellDetector.defaultBilateralWindowSeconds) {
        self.bilateralWindowSeconds = max(1.0, bilateralWindowSeconds)
    }

    /// Resets all tracked farewell state and per-channel candidates.
    public mutating func reset() {
        state = .none
        localCandidate = nil
        remoteCandidate = nil
    }

    /// Records a speech segment on `channel` at `timestamp` and returns the updated `FarewellState`.
    @discardableResult
    public mutating func record(
        channel: AudioChannel,
        text: String,
        at timestamp: Date
    ) -> FarewellState {
        let tokens = TranscriptCleaner.normalizedTokens(text)
        guard !tokens.isEmpty else {
            return state
        }

        let matchKind = Self.classify(text: text, normalizedTokens: tokens)

        switch matchKind {
        case .strongFarewell:
            let other = otherCandidate(for: channel)
            if let other, abs(timestamp.timeIntervalSince(other.at)) <= bilateralWindowSeconds {
                state = .bilateral(at: timestamp)
            } else if case .bilateral = state {
                state = .bilateral(at: timestamp)
            } else {
                state = .unilateral(channel: channel, at: timestamp)
            }
            setCandidate(ChannelCandidate(kind: .strongFarewell, at: timestamp), for: channel)
            return state

        case .softWrapUp:
            let other = otherCandidate(for: channel)
            if let other,
               other.kind == .strongFarewell,
               abs(timestamp.timeIntervalSince(other.at)) <= bilateralWindowSeconds {
                state = .bilateral(at: timestamp)
            } else if case .bilateral = state {
                state = .bilateral(at: timestamp)
            } else if case .unilateral(let existingChannel, _) = state, existingChannel == channel {
                state = .unilateral(channel: channel, at: timestamp)
            }

            // Preserve a recent strong farewell on the same channel rather than downgrading it to soft.
            if let existing = candidate(for: channel),
               existing.kind == .strongFarewell,
               abs(timestamp.timeIntervalSince(existing.at)) <= bilateralWindowSeconds {
                setCandidate(ChannelCandidate(kind: .strongFarewell, at: timestamp), for: channel)
            } else {
                setCandidate(ChannelCandidate(kind: .softWrapUp, at: timestamp), for: channel)
            }
            return state

        case .none:
            if Self.isNonInvalidatingBackchannel(text: text, normalizedTokens: tokens) {
                return state
            }
            // Instant invalidation on any subsequent substantive non-farewell segment on either channel.
            reset()
            return state
        }
    }

    /// Classifies a single utterance into `.strongFarewell`, `.softWrapUp`, or `.none`.
    public static func classify(text: String) -> FarewellUtteranceKind {
        let tokens = TranscriptCleaner.normalizedTokens(text)
        return classify(text: text, normalizedTokens: tokens)
    }

    private static func classify(text: String, normalizedTokens tokens: [String]) -> FarewellUtteranceKind {
        guard !tokens.isEmpty else { return .none }

        if matchesAnyPhrase(
            strongFarewellPhrases,
            in: tokens,
            maxTokensWithoutTailGuard: strongMaxTokenCount,
            tailWindow: strongTailTokenWindow,
            rejectPrepositionObject: true
        ) {
            return .strongFarewell
        }

        if matchesAnyPhrase(
            softWrapUpPhrases,
            in: tokens,
            maxTokensWithoutTailGuard: softMaxTokenCount,
            tailWindow: softTailTokenWindow,
            rejectPrepositionObject: false
        ) {
            return .softWrapUp
        }

        return .none
    }

    private static func matchesAnyPhrase(
        _ phrases: [[String]],
        in tokens: [String],
        maxTokensWithoutTailGuard: Int,
        tailWindow: Int,
        rejectPrepositionObject: Bool
    ) -> Bool {
        for phrase in phrases {
            guard !phrase.isEmpty, phrase.count <= tokens.count else { continue }
            let lastStart = tokens.count - phrase.count
            for start in 0...lastStart {
                if !matches(phrase, in: tokens, at: start) {
                    continue
                }
                let end = start + phrase.count

                // Length / tail-position guard: allow anywhere in short utterances, otherwise
                // require the matched phrase to sit within the final `tailWindow` tokens.
                if tokens.count > maxTokensWithoutTailGuard {
                    let tailFloor = max(0, tokens.count - max(tailWindow, phrase.count))
                    guard start >= tailFloor else { continue }
                }

                // Reject subordinate/negated uses such as "before we say goodbye to v1" or "before we wrap up".
                let lookbackStart = max(0, start - 3)
                if lookbackStart < start {
                    let prefixSlice = tokens[lookbackStart..<start]
                    if prefixSlice.contains(where: { subordinateOrNegationPrefixes.contains($0) }) {
                        continue
                    }
                }

                // Reject reported speech immediately preceding the farewell (e.g. "he said goodbye").
                if start > 0, reportedSpeechVerbs.contains(tokens[start - 1]) {
                    continue
                }

                // Reject metaphorical or third-person targets like "say goodbye to v1" / "bye to legacy".
                if rejectPrepositionObject,
                   end < tokens.count,
                   tokens[end] == "to",
                   end + 1 < tokens.count {
                    continue
                }

                return true
            }
        }
        return false
    }

    private static func matches(_ phrase: [String], in tokens: [String], at start: Int) -> Bool {
        for offset in 0..<phrase.count {
            if tokens[start + offset] != phrase[offset] {
                return false
            }
        }
        return true
    }

    private static func isNonInvalidatingBackchannel(text: String, normalizedTokens tokens: [String]) -> Bool {
        guard tokens.count <= 3 else { return false }
        guard !text.contains("?") else { return false }

        let joined = tokens.joined(separator: " ")
        if closingBackchannelPhrases.contains(joined) {
            return true
        }

        let syntheticSegment = TranscriptSegment(channel: .remoteSystem, text: text)
        return HeuristicSpeechTrigger.isBackchannelOnly(syntheticSegment)
    }

    private func candidate(for channel: AudioChannel) -> ChannelCandidate? {
        switch channel {
        case .localMic:
            return localCandidate
        case .remoteSystem:
            return remoteCandidate
        }
    }

    private func otherCandidate(for channel: AudioChannel) -> ChannelCandidate? {
        switch channel {
        case .localMic:
            return remoteCandidate
        case .remoteSystem:
            return localCandidate
        }
    }

    private mutating func setCandidate(_ candidate: ChannelCandidate, for channel: AudioChannel) {
        switch channel {
        case .localMic:
            localCandidate = candidate
        case .remoteSystem:
            remoteCandidate = candidate
        }
    }
}

/// Tracks per-channel normalized speech tokens so duplicate volatile emissions or punctuation-only
/// artifacts do not falsely refresh speech-activity timestamps.
public struct SpeechTextChangeTracker: Sendable, Equatable {
    private var lastLocalTokens: [String] = []
    private var lastRemoteTokens: [String] = []

    public init() {}

    /// Returns `true` when `TranscriptCleaner.normalizedTokens(text)` is non-empty and differs
    /// from the prior tracked value for `channel`.
    ///
    /// When `isFinal` is `true`, clears the volatile buffer for `channel` after comparing so a
    /// subsequent fresh utterance with identical words (e.g. a later "Yeah") is detected.
    @discardableResult
    public mutating func record(
        channel: AudioChannel,
        text: String,
        isFinal: Bool = false
    ) -> Bool {
        let tokens = TranscriptCleaner.normalizedTokens(text)
        guard !tokens.isEmpty else { return false }

        switch channel {
        case .localMic:
            let changed = tokens != lastLocalTokens
            lastLocalTokens = isFinal ? [] : tokens
            return changed
        case .remoteSystem:
            let changed = tokens != lastRemoteTokens
            lastRemoteTokens = isFinal ? [] : tokens
            return changed
        }
    }

    /// Resets stored tokens for a single channel or all channels when `nil`.
    public mutating func reset(channel: AudioChannel? = nil) {
        switch channel {
        case .localMic:
            lastLocalTokens = []
        case .remoteSystem:
            lastRemoteTokens = []
        case nil:
            lastLocalTokens = []
            lastRemoteTokens = []
        }
    }
}
