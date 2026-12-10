// Ported from macos/Sources/CueCore/Audio/FarewellDetector.swift @ upstream 3c93cab

using Cue.Core.Agents;
using Cue.Core.Models;
using Cue.Core.Transcription;

namespace Cue.Core.Audio;

/// <summary>Cases of <see cref="FarewellState"/>.</summary>
public enum FarewellStateKind
{
    None,
    Unilateral,
    Bilateral,
}

/// <summary>
/// Reciprocity state of conversational farewells observed across <c>.localMic</c> and <c>.remoteSystem</c>.
/// Windows: the Swift enum with payloads is a small value type; build it with <see cref="None"/>,
/// <see cref="Unilateral"/> and <see cref="Bilateral"/>. <c>default</c> is <see cref="None"/>.
/// </summary>
public readonly record struct FarewellState
{
    private FarewellState(FarewellStateKind kind, AudioChannel? channel, DateTimeOffset? at)
    {
        Kind = kind;
        Channel = channel;
        DetectedAt = at;
    }

    public static FarewellState None => default;

    public FarewellStateKind Kind { get; }

    /// <summary>The channel of a <see cref="FarewellStateKind.Unilateral"/> farewell; otherwise <c>null</c>.</summary>
    public AudioChannel? Channel { get; }

    /// <summary>Timestamp when the active farewell state was detected, or <c>null</c> when <c>.none</c>.</summary>
    public DateTimeOffset? DetectedAt { get; }

    public static FarewellState Unilateral(AudioChannel channel, DateTimeOffset at) =>
        new(FarewellStateKind.Unilateral, channel, at);

    public static FarewellState Bilateral(DateTimeOffset at) => new(FarewellStateKind.Bilateral, null, at);

    public override string ToString() => Kind switch
    {
        FarewellStateKind.Unilateral => $"unilateral(channel: {Channel}, at: {DetectedAt:O})",
        FarewellStateKind.Bilateral => $"bilateral(at: {DetectedAt:O})",
        _ => "none",
    };
}

/// <summary>Classification of a single utterance against the deterministic farewell lexicon.</summary>
public enum FarewellUtteranceKind
{
    None,
    SoftWrapUp,
    StrongFarewell,
}

/// <summary>
/// Pure, deterministic, zero-IO farewell detector operating on live dual-channel speech segments.
/// Tracks a two-tier lexicon (strong farewells + soft wrap-ups) with token-length, tail-position,
/// and quoted/subordinate-clause guards, promotes opposite-channel matches within <c>20s</c> to
/// <c>.bilateral</c>, and instantly invalidates back to <c>.none</c> on any subsequent substantive non-farewell
/// utterance on either channel.
/// Swift value type with <c>mutating</c> methods: keep it in a variable and call the methods on it.
/// </summary>
public record struct FarewellDetector
{
    private readonly record struct ChannelCandidate(FarewellUtteranceKind Kind, DateTimeOffset At);

    public const double DefaultBilateralWindowSeconds = 20.0;
    public const int StrongMaxTokenCount = 10;
    public const int StrongTailTokenWindow = 4;
    public const int SoftMaxTokenCount = 14;
    public const int SoftTailTokenWindow = 6;

    /// <summary>Strong farewell phrases normalized via <see cref="TranscriptCleaner.NormalizedTokens"/>.</summary>
    public static IReadOnlyList<EquatableArray<string>> StrongFarewellPhrases { get; } = new[]
    {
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
        "got to run",
    }.Select(TranscriptCleaner.NormalizedTokens).ToArray();

    /// <summary>Soft wrap-up phrases normalized via <see cref="TranscriptCleaner.NormalizedTokens"/>.</summary>
    public static IReadOnlyList<EquatableArray<string>> SoftWrapUpPhrases { get; } = new[]
    {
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
        "thats all from me",
    }.Select(TranscriptCleaner.NormalizedTokens).ToArray();

    /// <summary>
    /// Short conversational closing acknowledgments (&lt;= 3 tokens) that should not invalidate
    /// an active farewell state.
    /// </summary>
    private static readonly HashSet<string> ClosingBackchannelPhrases = new(StringComparer.Ordinal)
    {
        "you too",
        "same to you",
        "thanks so much",
        "my pleasure",
        "anytime",
        "all set",
    };

    /// <summary>
    /// Subordinate or negation words that reject a farewell/wrap-up when they precede the match
    /// (e.g. "before we say goodbye to v1", "don't say goodbye yet", "before we wrap up").
    /// </summary>
    private static readonly HashSet<string> SubordinateOrNegationPrefixes = new(StringComparer.Ordinal)
    {
        "before", "until", "unless", "if", "when", "not", "never", "dont", "don",
    };

    /// <summary>Reported-speech verbs immediately preceding a farewell phrase (e.g. "he said goodbye").</summary>
    private static readonly HashSet<string> ReportedSpeechVerbs = new(StringComparer.Ordinal)
    {
        "said", "says", "saying", "told", "telling", "kiss", "kissed", "kissing", "bid", "bidding", "wave", "waved", "waving",
    };

    private ChannelCandidate? _localCandidate;
    private ChannelCandidate? _remoteCandidate;

    public FarewellDetector()
        : this(DefaultBilateralWindowSeconds)
    {
    }

    public FarewellDetector(double bilateralWindowSeconds)
    {
        BilateralWindowSeconds = Math.Max(1.0, bilateralWindowSeconds);
    }

    public double BilateralWindowSeconds { get; }

    public FarewellState State { get; private set; }

    /// <summary>Resets all tracked farewell state and per-channel candidates.</summary>
    public void Reset()
    {
        State = FarewellState.None;
        _localCandidate = null;
        _remoteCandidate = null;
    }

    /// <summary>Records a speech segment on <paramref name="channel"/> at <paramref name="timestamp"/> and returns the updated <see cref="FarewellState"/>.</summary>
    public FarewellState Record(AudioChannel channel, string text, DateTimeOffset timestamp)
    {
        var tokens = TranscriptCleaner.NormalizedTokens(text);
        if (tokens.IsEmpty)
        {
            return State;
        }

        var matchKind = Classify(tokens);

        switch (matchKind)
        {
            case FarewellUtteranceKind.StrongFarewell:
                {
                    var other = OtherCandidate(channel);
                    if (other is { } o && Math.Abs((timestamp - o.At).TotalSeconds) <= BilateralWindowSeconds)
                    {
                        State = FarewellState.Bilateral(timestamp);
                    }
                    else if (State.Kind == FarewellStateKind.Bilateral)
                    {
                        State = FarewellState.Bilateral(timestamp);
                    }
                    else
                    {
                        State = FarewellState.Unilateral(channel, timestamp);
                    }
                    SetCandidate(new ChannelCandidate(FarewellUtteranceKind.StrongFarewell, timestamp), channel);
                    return State;
                }

            case FarewellUtteranceKind.SoftWrapUp:
                {
                    var other = OtherCandidate(channel);
                    if (other is { } o
                        && o.Kind == FarewellUtteranceKind.StrongFarewell
                        && Math.Abs((timestamp - o.At).TotalSeconds) <= BilateralWindowSeconds)
                    {
                        State = FarewellState.Bilateral(timestamp);
                    }
                    else if (State.Kind == FarewellStateKind.Bilateral)
                    {
                        State = FarewellState.Bilateral(timestamp);
                    }
                    else if (State.Kind == FarewellStateKind.Unilateral && State.Channel == channel)
                    {
                        State = FarewellState.Unilateral(channel, timestamp);
                    }

                    // Preserve a recent strong farewell on the same channel rather than downgrading it to soft.
                    if (Candidate(channel) is { } existing
                        && existing.Kind == FarewellUtteranceKind.StrongFarewell
                        && Math.Abs((timestamp - existing.At).TotalSeconds) <= BilateralWindowSeconds)
                    {
                        SetCandidate(new ChannelCandidate(FarewellUtteranceKind.StrongFarewell, timestamp), channel);
                    }
                    else
                    {
                        SetCandidate(new ChannelCandidate(FarewellUtteranceKind.SoftWrapUp, timestamp), channel);
                    }
                    return State;
                }

            default:
                if (IsNonInvalidatingBackchannel(text, tokens))
                {
                    return State;
                }
                // Instant invalidation on any subsequent substantive non-farewell segment on either channel.
                Reset();
                return State;
        }
    }

    /// <summary>Classifies a single utterance into <c>.strongFarewell</c>, <c>.softWrapUp</c>, or <c>.none</c>.</summary>
    public static FarewellUtteranceKind Classify(string text) => Classify(TranscriptCleaner.NormalizedTokens(text));

    private static FarewellUtteranceKind Classify(EquatableArray<string> tokens)
    {
        if (tokens.IsEmpty)
        {
            return FarewellUtteranceKind.None;
        }

        if (MatchesAnyPhrase(
            StrongFarewellPhrases,
            tokens,
            maxTokensWithoutTailGuard: StrongMaxTokenCount,
            tailWindow: StrongTailTokenWindow,
            rejectPrepositionObject: true))
        {
            return FarewellUtteranceKind.StrongFarewell;
        }

        if (MatchesAnyPhrase(
            SoftWrapUpPhrases,
            tokens,
            maxTokensWithoutTailGuard: SoftMaxTokenCount,
            tailWindow: SoftTailTokenWindow,
            rejectPrepositionObject: false))
        {
            return FarewellUtteranceKind.SoftWrapUp;
        }

        return FarewellUtteranceKind.None;
    }

    private static bool MatchesAnyPhrase(
        IReadOnlyList<EquatableArray<string>> phrases,
        EquatableArray<string> tokens,
        int maxTokensWithoutTailGuard,
        int tailWindow,
        bool rejectPrepositionObject)
    {
        foreach (var phrase in phrases)
        {
            if (phrase.IsEmpty || phrase.Count > tokens.Count)
            {
                continue;
            }
            var lastStart = tokens.Count - phrase.Count;
            for (var start = 0; start <= lastStart; start++)
            {
                if (!Matches(phrase, tokens, start))
                {
                    continue;
                }
                var end = start + phrase.Count;

                // Length / tail-position guard: allow anywhere in short utterances, otherwise
                // require the matched phrase to sit within the final `tailWindow` tokens.
                if (tokens.Count > maxTokensWithoutTailGuard)
                {
                    var tailFloor = Math.Max(0, tokens.Count - Math.Max(tailWindow, phrase.Count));
                    if (start < tailFloor)
                    {
                        continue;
                    }
                }

                // Reject subordinate/negated uses such as "before we say goodbye to v1" or "before we wrap up".
                var lookbackStart = Math.Max(0, start - 3);
                if (lookbackStart < start)
                {
                    var rejected = false;
                    for (var i = lookbackStart; i < start; i++)
                    {
                        if (SubordinateOrNegationPrefixes.Contains(tokens[i]))
                        {
                            rejected = true;
                            break;
                        }
                    }
                    if (rejected)
                    {
                        continue;
                    }
                }

                // Reject reported speech immediately preceding the farewell (e.g. "he said goodbye").
                if (start > 0 && ReportedSpeechVerbs.Contains(tokens[start - 1]))
                {
                    continue;
                }

                // Reject metaphorical or third-person targets like "say goodbye to v1" / "bye to legacy".
                if (rejectPrepositionObject
                    && end < tokens.Count
                    && tokens[end] == "to"
                    && end + 1 < tokens.Count)
                {
                    continue;
                }

                return true;
            }
        }
        return false;
    }

    private static bool Matches(EquatableArray<string> phrase, EquatableArray<string> tokens, int start)
    {
        for (var offset = 0; offset < phrase.Count; offset++)
        {
            if (!string.Equals(tokens[start + offset], phrase[offset], StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsNonInvalidatingBackchannel(string text, EquatableArray<string> tokens)
    {
        if (tokens.Count > 3)
        {
            return false;
        }
        if (text.Contains('?', StringComparison.Ordinal))
        {
            return false;
        }

        var joined = string.Join(' ', tokens);
        if (ClosingBackchannelPhrases.Contains(joined))
        {
            return true;
        }

        var syntheticSegment = new TranscriptSegment(AudioChannel.RemoteSystem, text);
        return HeuristicSpeechTrigger.IsBackchannelOnly(syntheticSegment);
    }

    private readonly ChannelCandidate? Candidate(AudioChannel channel) =>
        channel == AudioChannel.LocalMic ? _localCandidate : _remoteCandidate;

    private readonly ChannelCandidate? OtherCandidate(AudioChannel channel) =>
        channel == AudioChannel.LocalMic ? _remoteCandidate : _localCandidate;

    private void SetCandidate(ChannelCandidate candidate, AudioChannel channel)
    {
        if (channel == AudioChannel.LocalMic)
        {
            _localCandidate = candidate;
        }
        else
        {
            _remoteCandidate = candidate;
        }
    }
}

/// <summary>
/// Tracks per-channel normalized speech tokens so duplicate volatile emissions or punctuation-only
/// artifacts do not falsely refresh speech-activity timestamps.
/// Swift value type with <c>mutating</c> methods: keep it in a variable and call the methods on it.
/// </summary>
public record struct SpeechTextChangeTracker
{
    private EquatableArray<string> _lastLocalTokens;
    private EquatableArray<string> _lastRemoteTokens;

    public SpeechTextChangeTracker()
    {
    }

    /// <summary>
    /// Returns <c>true</c> when <c>TranscriptCleaner.NormalizedTokens(text)</c> is non-empty and differs
    /// from the prior tracked value for <paramref name="channel"/>.
    /// When <paramref name="isFinal"/> is <c>true</c>, clears the volatile buffer for the channel after comparing so a
    /// subsequent fresh utterance with identical words (e.g. a later "Yeah") is detected.
    /// </summary>
    public bool Record(AudioChannel channel, string text, bool isFinal = false)
    {
        var tokens = TranscriptCleaner.NormalizedTokens(text);
        if (tokens.IsEmpty)
        {
            return false;
        }

        if (channel == AudioChannel.LocalMic)
        {
            var changed = tokens != _lastLocalTokens;
            _lastLocalTokens = isFinal ? [] : tokens;
            return changed;
        }
        else
        {
            var changed = tokens != _lastRemoteTokens;
            _lastRemoteTokens = isFinal ? [] : tokens;
            return changed;
        }
    }

    /// <summary>Resets stored tokens for a single channel or all channels when <c>null</c>.</summary>
    public void Reset(AudioChannel? channel = null)
    {
        switch (channel)
        {
            case AudioChannel.LocalMic:
                _lastLocalTokens = [];
                break;
            case AudioChannel.RemoteSystem:
                _lastRemoteTokens = [];
                break;
            default:
                _lastLocalTokens = [];
                _lastRemoteTokens = [];
                break;
        }
    }
}
