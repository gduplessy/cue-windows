// Ported from macos/Sources/CueCore/Agents/ContextStore.swift @ upstream 3c93cab
// Windows: the static text helpers (SemanticTokens, ExtractEntityKeys, LevenshteinDistance,
// AreEntityTokensMatching), their word sets and entity extraction live in ContextStore.TextHelpers.cs,
// the other part of this class.
// Windows: the Swift actor is a sealed class; every instance method takes _gate. Bodies never await while
// holding it, and methods that Swift calls from inside the actor have private unlocked versions
// (SemaphoreSlim is not reentrant).

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cue.Core.Models;

namespace Cue.Core.Agents;

[JsonConverter(typeof(ResearchFindingJsonConverter))]
public sealed record ResearchFinding
{
    public ResearchFinding(
        string query,
        string factSummary,
        EquatableArray<string> sources = default,
        DateTimeOffset? timestamp = null,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Query = query;
        FactSummary = factSummary;
        Sources = sources;
        Timestamp = timestamp ?? DateTimeOffset.UtcNow;
    }

    public Guid Id { get; init; }

    public string Query { get; init; }

    public string FactSummary { get; init; }

    public EquatableArray<string> Sources { get; init; }

    public DateTimeOffset Timestamp { get; init; }
}

internal sealed class ResearchFindingJsonConverter : SwiftCodableConverter<ResearchFinding>
{
    protected override ResearchFinding Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new ResearchFinding(
            id: c.Decode<Guid>("id"),
            query: c.Decode<string>("query"),
            factSummary: c.Decode<string>("factSummary"),
            sources: c.DecodeArray<string>("sources"),
            timestamp: c.Decode<DateTimeOffset>("timestamp"));
    }

    protected override void Encode(KeyedEncoder e, ResearchFinding value)
    {
        e.Encode("id", value.Id);
        e.Encode("query", value.Query);
        e.Encode("factSummary", value.FactSummary);
        e.EncodeArray("sources", value.Sources);
        e.Encode("timestamp", value.Timestamp);
    }
}

/// <summary>
/// Shared, thread-safe per-call knowledge store that compounds context over the duration of a call.
/// Tracks finalized transcripts, dossier, in-flight and completed research queries (semantically deduped),
/// research findings, and tip anti-spam cooldowns.
/// </summary>
#pragma warning disable CA1001 // _gate's AvailableWaitHandle is never used, so SemaphoreSlim holds nothing to dispose.
public sealed partial class CallContextStore
#pragma warning restore CA1001
{
    /// <summary>Upper bounds to guarantee bounded memory even on multi-hour calls (5,000 segments is 4+ hours of speech).</summary>
    public const int MaxStoredSegments = 5_000;
    public const int MaxStoredFindings = 200;
    public const int MaxDispatchedQueries = 300;
    public const int MaxReferencedLinks = 200;
    public const int MaxShownTipKeys = 500;
    public const int MaxActiveCards = 40;
    public const int MaxMemoryEntityBlocks = 8;

    public record struct ActiveCardSummary
    {
        public ActiveCardSummary(
            string shortID,
            Guid cardID,
            string topicKey,
            string title,
            EquatableArray<string> bullets,
            string? detail = null,
            EquatableArray<string> sources = default,
            EquatableArray<CardLink> links = default,
            CardVisual? visual = null,
            int revision = 1)
        {
            ShortID = shortID;
            CardID = cardID;
            TopicKey = topicKey;
            Title = title;
            Bullets = bullets;
            Detail = detail;
            Sources = sources;
            Links = links;
            Visual = visual;
            Revision = revision;
        }

        public string ShortID { get; init; }

        public Guid CardID { get; init; }

        public string TopicKey { get; set; }

        public string Title { get; set; }

        public EquatableArray<string> Bullets { get; set; }

        public string? Detail { get; set; }

        public EquatableArray<string> Sources { get; set; }

        public EquatableArray<CardLink> Links { get; set; }

        public CardVisual? Visual { get; set; }

        public int Revision { get; set; }
    }

    public sealed record PersistentCoachCursorSnapshot(
        DateTimeOffset? DossierTimestamp,
        int FindingCount,
        int LinkCount,
        int MemoryRevision = 0);

    private static readonly string[] LeadingTopicStopPrefixes = ["what-is-", "who-is-", "the-", "a-", "an-"];

    private sealed record QuerySignature(
        string Raw,
        IReadOnlySet<string> Tokens,
        IReadOnlyList<QueryEntity> Entities,
        IReadOnlySet<string> SpecificTopics);

    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly List<TranscriptSegment> _finalizedSegments = [];
    private int _localMicSegmentCount;
    private int _remoteSystemSegmentCount;
    private int _droppedSegmentCount;
    private int _totalSegmentsAppended;
    private int _lastCoachedSegmentCount;
    private CallDossier? _dossier;
    private readonly List<ResearchFinding> _findings = [];
    private int _droppedFindingCount;
    private readonly List<QuerySignature> _dispatchedQueries = [];
    private readonly Dictionary<Guid, string> _inFlightQueries = [];
    private readonly List<CardLink> _referencedLinks = [];
    private readonly HashSet<string> _referencedLinkKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _shownTipKeys = new(StringComparer.Ordinal);
    private readonly Queue<string> _shownTipKeyOrder = new();
    private DateTimeOffset? _lastCoachTipAt;
    private DateTimeOffset? _lastSentDossierTimestamp;
    private int _lastSentFindingCount;
    private int _lastSentLinkCount;
    private string _memoryHotContext = "";
    private List<(string Key, string Block)> _memoryEntityBlocks = [];
    private int _memoryRevision;
    private int _lastSentMemoryRevision;
    private readonly List<ActiveCardSummary> _activeCards = [];
    private int _nextCardNumber = 1;

    public Task Reset() => Locked(() =>
    {
        _finalizedSegments.Clear();
        _localMicSegmentCount = 0;
        _remoteSystemSegmentCount = 0;
        _droppedSegmentCount = 0;
        _totalSegmentsAppended = 0;
        _lastCoachedSegmentCount = 0;
        _dossier = null;
        _findings.Clear();
        _droppedFindingCount = 0;
        _dispatchedQueries.Clear();
        _inFlightQueries.Clear();
        _referencedLinks.Clear();
        _referencedLinkKeys.Clear();
        _shownTipKeys.Clear();
        _shownTipKeyOrder.Clear();
        _lastCoachTipAt = null;
        _lastSentDossierTimestamp = null;
        _lastSentFindingCount = 0;
        _lastSentLinkCount = 0;
        _memoryHotContext = "";
        _memoryEntityBlocks = [];
        _memoryRevision = 0;
        _lastSentMemoryRevision = 0;
        _activeCards.Clear();
        _nextCardNumber = 1;
    });

    public Task AppendFinalSegment(TranscriptSegment segment) => Locked(() =>
    {
        _finalizedSegments.Add(segment);
        _totalSegmentsAppended += 1;
        AdjustChannelCount(segment.Channel, 1);
        if (_finalizedSegments.Count > MaxStoredSegments)
        {
            var overflow = _finalizedSegments.Count - MaxStoredSegments;
            _finalizedSegments.RemoveRange(0, overflow);
            _droppedSegmentCount += overflow;
            _lastCoachedSegmentCount = Math.Max(0, _lastCoachedSegmentCount - overflow);
        }
    });

    public Task RemoveSegment(Guid id) => Locked(() =>
    {
        var idx = _finalizedSegments.FindIndex(s => s.Id == id);
        if (idx < 0)
        {
            return;
        }
        var removed = _finalizedSegments[idx];
        _finalizedSegments.RemoveAt(idx);
        AdjustChannelCount(removed.Channel, -1);
        if (idx < _lastCoachedSegmentCount)
        {
            _lastCoachedSegmentCount = Math.Max(0, _lastCoachedSegmentCount - 1);
        }
    });

    /// <summary>
    /// Removes any finalized segments timestamped strictly after <paramref name="after"/> (used when auto-end
    /// clamps <c>effectiveEndedAt</c> so post-hangup audio committed during debounce is never exported
    /// or summarized).
    /// </summary>
    public Task<int> PruneSegments(DateTimeOffset after) => Locked(() =>
    {
        var kept = new List<TranscriptSegment>(_finalizedSegments.Count);
        var removedCount = 0;
        var removedBeforeCoachCursor = 0;

        for (var index = 0; index < _finalizedSegments.Count; index++)
        {
            var segment = _finalizedSegments[index];
            if (segment.Timestamp > after)
            {
                removedCount += 1;
                if (index < _lastCoachedSegmentCount)
                {
                    removedBeforeCoachCursor += 1;
                }
                AdjustChannelCount(segment.Channel, -1);
            }
            else
            {
                kept.Add(segment);
            }
        }

        if (removedCount > 0)
        {
            _finalizedSegments.Clear();
            _finalizedSegments.AddRange(kept);
            _lastCoachedSegmentCount = Math.Max(0, Math.Min(_finalizedSegments.Count, _lastCoachedSegmentCount - removedBeforeCoachCursor));
        }
        return removedCount;
    });

    private void AdjustChannelCount(AudioChannel channel, int delta)
    {
        switch (channel)
        {
            case AudioChannel.LocalMic:
                _localMicSegmentCount = Math.Max(0, _localMicSegmentCount + delta);
                break;
            case AudioChannel.RemoteSystem:
                _remoteSystemSegmentCount = Math.Max(0, _remoteSystemSegmentCount + delta);
                break;
        }
    }

    public Task<EquatableArray<TranscriptSegment>> AllSegments() =>
        Locked<EquatableArray<TranscriptSegment>>(() => _finalizedSegments);

    /// <summary>Returns the monotonic count of finalized transcript segments appended in this session.</summary>
    public Task<int> SubstantiveSegmentCount() => Locked(() => _totalSegmentsAppended);

    /// <summary>
    /// Returns <c>true</c> when at least <paramref name="minimumLocalSegments"/> local-mic segments have been recorded
    /// and zero remote-system segments exist, indicating an in-person or speakerphone room call
    /// where multiple speakers share the microphone channel.
    /// </summary>
    public Task<bool> IsSingleChannelMicOnly(int minimumLocalSegments = 6) => Locked(() =>
    {
        var threshold = Math.Max(1, minimumLocalSegments);
        return _localMicSegmentCount >= threshold && _remoteSystemSegmentCount == 0;
    });

    public Task SetDossier(CallDossier dossier) => Locked(() => { _dossier = dossier; });

    public Task<CallDossier?> CurrentDossier() => Locked(() => _dossier);

    // MARK: - Cross-Call Memory Hydration

    /// <summary>
    /// Hydrates cross-call hot memory and initial matched entity blocks into this call session.
    /// Deduplicates entity blocks by normalized key, caps at <see cref="MaxMemoryEntityBlocks"/>, and increments
    /// the memory revision only when the stored memory content actually changes.
    /// </summary>
    public Task SetMemoryContext(string hotMemory, IReadOnlyList<(string Key, string Block)>? matchedEntities = null)
    {
        ArgumentNullException.ThrowIfNull(hotMemory);
        return Locked(() =>
        {
            var trimmedHot = SwiftText.TrimWhitespaceAndNewlines(hotMemory);
            var dedupedEntities = new List<(string Key, string Block)>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);

            foreach (var entry in matchedEntities ?? [])
            {
                var normalizedKey = NormalizeMemoryEntityKey(entry.Key);
                var trimmedBlock = SwiftText.TrimWhitespaceAndNewlines(entry.Block);
                if (normalizedKey.Length == 0 || trimmedBlock.Length == 0 || !seenKeys.Add(normalizedKey))
                {
                    continue;
                }
                dedupedEntities.Add((normalizedKey, trimmedBlock));
                if (dedupedEntities.Count >= MaxMemoryEntityBlocks)
                {
                    break;
                }
            }

            var hotChanged = !string.Equals(trimmedHot, _memoryHotContext, StringComparison.Ordinal);
            var entitiesChanged = !dedupedEntities.SequenceEqual(_memoryEntityBlocks);

            if (!hotChanged && !entitiesChanged)
            {
                return;
            }
            _memoryHotContext = trimmedHot;
            _memoryEntityBlocks = dedupedEntities;
            _memoryRevision += 1;
        });
    }

    /// <summary>
    /// Lazily appends a mid-call matched entity block if <paramref name="key"/> is not already loaded and under
    /// <see cref="MaxMemoryEntityBlocks"/>. Increments the memory revision and returns <c>true</c> when added.
    /// </summary>
    public Task<bool> AppendMemoryEntityIfNew(string key, string block)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(block);
        return Locked(() =>
        {
            var normalizedKey = NormalizeMemoryEntityKey(key);
            var trimmedBlock = SwiftText.TrimWhitespaceAndNewlines(block);
            if (normalizedKey.Length == 0 || trimmedBlock.Length == 0
                || _memoryEntityBlocks.Count >= MaxMemoryEntityBlocks
                || _memoryEntityBlocks.Exists(e => string.Equals(e.Key, normalizedKey, StringComparison.Ordinal)))
            {
                return false;
            }

            _memoryEntityBlocks.Add((normalizedKey, trimmedBlock));
            _memoryRevision += 1;
            return true;
        });
    }

    /// <summary>Returns the set of normalized memory entity keys currently hydrated in this call session.</summary>
    public Task<IReadOnlySet<string>> LoadedMemoryEntityKeys() =>
        Locked<IReadOnlySet<string>>(() => _memoryEntityBlocks.Select(e => e.Key).ToHashSet(StringComparer.Ordinal));

    /// <summary>Renders hot memory plus hydrated entity blocks bounded cleanly to <paramref name="maxChars"/> (preserving newlines).</summary>
    public Task<string> RenderedMemoryContext(int maxChars = 3_600) => Locked(() => RenderedMemoryContextCore(maxChars));

    private string RenderedMemoryContextCore(int maxChars = 3_600)
    {
        if (maxChars <= 0 || (_memoryHotContext.Length == 0 && _memoryEntityBlocks.Count == 0))
        {
            return "";
        }

        var fullParts = new List<string>();
        if (_memoryHotContext.Length != 0)
        {
            fullParts.Add(_memoryHotContext);
        }
        fullParts.AddRange(_memoryEntityBlocks.Select(e => e.Block));
        var combined = string.Join("\n\n", fullParts);
        if (CharacterCount(combined) <= maxChars)
        {
            return combined;
        }

        if (_memoryHotContext.Length == 0 || _memoryEntityBlocks.Count == 0)
        {
            return TruncatePreservingNewlines(combined, maxChars);
        }

        // Balance budget between hot memory and entity blocks so an oversized hot summary never crowds out matched entities.
        var entityBlocksText = string.Join("\n\n", _memoryEntityBlocks.Select(e => e.Block));
        const int separatorCost = 2;
        var minEntityBudget = Math.Min(CharacterCount(entityBlocksText), Math.Max(0, maxChars * 2 / 5));
        var hotBudget = Math.Max(0, Math.Min(CharacterCount(_memoryHotContext), maxChars - separatorCost - minEntityBudget));
        var boundedHot = TruncatePreservingNewlines(_memoryHotContext, hotBudget);
        var remainingForEntities = Math.Max(0, maxChars - CharacterCount(boundedHot) - separatorCost);

        if (remainingForEntities <= 0)
        {
            return TruncatePreservingNewlines(boundedHot, maxChars);
        }

        var parts = new List<string> { boundedHot };
        var usedEntityChars = 0;
        foreach (var entry in _memoryEntityBlocks)
        {
            var prefixCost = parts.Count == 1 ? 0 : separatorCost;
            var available = remainingForEntities - usedEntityChars - prefixCost;
            if (available <= 16)
            {
                break;
            }
            var boundedBlock = TruncatePreservingNewlines(entry.Block, available);
            parts.Add(boundedBlock);
            usedEntityChars += prefixCost + CharacterCount(boundedBlock);
        }

        return TruncatePreservingNewlines(string.Join("\n\n", parts), maxChars);
    }

    public Task AddFinding(ResearchFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return Locked(() =>
        {
            _findings.Add(finding);
            if (_findings.Count > MaxStoredFindings)
            {
                var overflow = _findings.Count - MaxStoredFindings;
                _findings.RemoveRange(0, overflow);
                _droppedFindingCount += overflow;
                _lastSentFindingCount = Math.Max(0, _lastSentFindingCount - overflow);
            }
        });
    }

    public Task<EquatableArray<ResearchFinding>> AllFindings() =>
        Locked<EquatableArray<ResearchFinding>>(() => _findings);

    public Task MarkQueryInFlight(Guid id, string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Locked(() => { _inFlightQueries[id] = query; });
    }

    public Task MarkQueryFinished(Guid id) => Locked(() => { _inFlightQueries.Remove(id); });

    public Task<EquatableArray<CardLink>> RegisterLinks(IEnumerable<CardLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        return Locked<EquatableArray<CardLink>>(() =>
        {
            var added = new List<CardLink>();
            foreach (var link in links.Where(l => l.SafeURL is not null))
            {
                if (_referencedLinks.Count >= MaxReferencedLinks)
                {
                    break;
                }
                if (_referencedLinkKeys.Add(link.CanonicalKey))
                {
                    _referencedLinks.Add(link);
                    added.Add(link);
                }
            }
            return added;
        });
    }

    public Task<EquatableArray<CardLink>> AllReferencedLinks() =>
        Locked<EquatableArray<CardLink>>(() => _referencedLinks);

    /// <summary>Returns new finalized segments since the last Coach turn (plus a short tail for continuity).</summary>
    public Task<(EquatableArray<TranscriptSegment> Delta, EquatableArray<TranscriptSegment> RecentTail)> ConsumeTranscriptDeltaForCoach() =>
        Locked<(EquatableArray<TranscriptSegment>, EquatableArray<TranscriptSegment>)>(() =>
        {
            if (_finalizedSegments.Count <= _lastCoachedSegmentCount)
            {
                return (default, default);
            }
            EquatableArray<TranscriptSegment> delta = _finalizedSegments[_lastCoachedSegmentCount..];
            var tailStart = Math.Max(0, _lastCoachedSegmentCount - 4);
            EquatableArray<TranscriptSegment> tail = _finalizedSegments[tailStart.._lastCoachedSegmentCount];
            _lastCoachedSegmentCount = _finalizedSegments.Count;
            return (delta, tail);
        });

    /// <summary>
    /// Returns the worker ID of any currently in-flight research query overlapping <paramref name="query"/>,
    /// so callers can wait for the in-flight worker to settle before deciding whether to dedupe
    /// (preventing a failing <c>found: false</c> worker from killing a better follow-up query).
    /// </summary>
    public Task<Guid?> OverlappingInFlightQueryID(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Locked<Guid?>(() =>
        {
            var candidate = SignatureFor(query);
            if (candidate.Tokens.Count == 0)
            {
                return null;
            }
            foreach (var (id, activeRaw) in _inFlightQueries)
            {
                var activeSig = SignatureFor(activeRaw);
                if (activeSig.Tokens.Count != 0 && AreSignaturesOverlapping(candidate, activeSig))
                {
                    return id;
                }
            }
            return null;
        });
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="query"/> semantically or entity-wise overlaps any already-dispatched
    /// or currently in-flight research query in this call.
    /// </summary>
    public Task<bool> HasOverlappingResearchQuery(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Locked(() =>
        {
            var candidate = SignatureFor(query);
            return candidate.Tokens.Count != 0 && HasOverlappingSignature(candidate);
        });
    }

    /// <summary>Prevents spawning duplicate or semantically/entity-overlapping research workers for the same topic.</summary>
    public Task<bool> RegisterResearchQueryIfNew(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Locked(() =>
        {
            var candidate = SignatureFor(query);
            if (candidate.Tokens.Count == 0 || HasOverlappingSignature(candidate))
            {
                return false;
            }
            _dispatchedQueries.Add(candidate);
            if (_dispatchedQueries.Count > MaxDispatchedQueries)
            {
                _dispatchedQueries.RemoveRange(0, _dispatchedQueries.Count - MaxDispatchedQueries);
            }
            return true;
        });
    }

    /// <summary>
    /// Removes a previously registered research query (e.g., when a worker errored or returned <c>found: false</c>)
    /// so the user can retry or clarify the question without being permanently blocked by deduplication.
    /// </summary>
    public Task UnregisterResearchQuery(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Locked(() =>
        {
            var tokens = SemanticTokens(query);
            if (tokens.Count == 0)
            {
                return;
            }
            _dispatchedQueries.RemoveAll(q => string.Equals(q.Raw, query, StringComparison.Ordinal) || q.Tokens.SetEquals(tokens));
        });
    }

    private bool HasOverlappingSignature(QuerySignature candidate)
    {
        if (_dispatchedQueries.Exists(existing => AreSignaturesOverlapping(candidate, existing)))
        {
            return true;
        }
        foreach (var activeRaw in _inFlightQueries.Values)
        {
            var activeSig = SignatureFor(activeRaw);
            if (activeSig.Tokens.Count != 0 && AreSignaturesOverlapping(candidate, activeSig))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Anti-spam and deduplication check for Fast Coach tips.</summary>
    public Task<bool> ShouldAcceptTip(TipCard tip, double minimumCooldownSeconds = 12) => Locked(() =>
    {
        var key = NormalizeKey($"{tip.Kind.RawValue}:{tip.Title}");
        if (_shownTipKeys.Contains(key))
        {
            return false;
        }
        // High-priority answers and contradictions bypass cooldown; lower-priority nudges respect cooldown
        if (tip.Priority < TipPriority.High
            && _lastCoachTipAt is { } last
            && (DateTimeOffset.UtcNow - last).TotalSeconds < minimumCooldownSeconds)
        {
            return false;
        }
        _shownTipKeys.Add(key);
        _shownTipKeyOrder.Enqueue(key);
        if (_shownTipKeyOrder.Count > MaxShownTipKeys)
        {
            _shownTipKeys.Remove(_shownTipKeyOrder.Dequeue());
        }
        _lastCoachTipAt = DateTimeOffset.UtcNow;
        return true;
    });

    // MARK: - Living Topic Card Registry

    /// <summary>
    /// Normalizes a topic label into a clean kebab-case slug (lowercase, hyphen-separated alphanumerics,
    /// leading generic stop prefixes stripped, capped at 48 chars).
    /// </summary>
    public static string NormalizeTopicKey(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var builder = new StringBuilder();
        var lastWasDash = true;

        foreach (var scalar in raw.ToLowerInvariant().EnumerateRunes())
        {
            if (SwiftText.IsAlphanumeric(scalar))
            {
                builder.Append(scalar.ToString());
                lastWasDash = false;
            }
            else if (!lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        var slug = builder.ToString().TrimEnd('-');

        while (Array.Find(LeadingTopicStopPrefixes, p => slug.StartsWith(p, StringComparison.Ordinal)) is { } prefix)
        {
            slug = slug[prefix.Length..];
        }

        if (CharacterCount(slug) > 48)
        {
            slug = SwiftText.PrefixCharacters(slug, 48).TrimEnd('-');
        }

        return slug;
    }

    /// <summary>
    /// Registers a new living topic card or updates an existing entry in place (matching by <c>card.Id</c> first,
    /// then by normalized <c>card.TopicKey</c> when non-empty). Assigns sequential short IDs (<c>"C1"</c>, <c>"C2"</c>, ...),
    /// caps the registry at <see cref="MaxActiveCards"/>, and returns the card's stable short ID.
    /// </summary>
    public Task<string> RegisterOrUpdateActiveCard(TipCard card) => Locked(() =>
    {
        var normalizedExplicitKey = card.TopicKey is { } rawKey ? NormalizeTopicKey(rawKey) : "";

        var existingIndex = _activeCards.FindIndex(c => c.CardID == card.Id);
        if (existingIndex < 0 && normalizedExplicitKey.Length != 0)
        {
            existingIndex = _activeCards.FindIndex(c =>
                c.TopicKey.Length != 0 && string.Equals(c.TopicKey, normalizedExplicitKey, StringComparison.Ordinal));
        }

        string shortID;
        string resolvedTopicKey;
        if (existingIndex >= 0)
        {
            var existing = _activeCards[existingIndex];
            _activeCards.RemoveAt(existingIndex);
            shortID = existing.ShortID;
            resolvedTopicKey = normalizedExplicitKey.Length != 0 ? normalizedExplicitKey
                : existing.TopicKey.Length != 0 ? existing.TopicKey
                : NormalizeTopicKey(card.Title);
        }
        else
        {
            shortID = string.Create(CultureInfo.InvariantCulture, $"C{_nextCardNumber}");
            _nextCardNumber += 1;
            resolvedTopicKey = normalizedExplicitKey.Length == 0 ? NormalizeTopicKey(card.Title) : normalizedExplicitKey;
        }

        _activeCards.Add(new ActiveCardSummary(
            shortID: shortID,
            cardID: card.Id,
            topicKey: resolvedTopicKey,
            title: card.Title,
            bullets: card.Bullets,
            detail: card.Detail,
            sources: card.Sources,
            links: card.Links,
            visual: card.Visual,
            revision: card.Revision));

        if (_activeCards.Count > MaxActiveCards)
        {
            _activeCards.RemoveRange(0, _activeCards.Count - MaxActiveCards);
        }
        return shortID;
    });

    /// <summary>Removes a dismissed or retired card from the living topic registry.</summary>
    public Task RemoveActiveCard(Guid id) => Locked(() => { _activeCards.RemoveAll(c => c.CardID == id); });

    /// <summary>
    /// Resolves an existing active card using strictly deterministic exact matching (never fuzzy
    /// bag-of-words overlap, so the store never overrides the LLM's explicit <c>"target_card_id": null</c>
    /// decision by colliding distinct entities sharing generic words):
    /// 1. Exact short ID match (case-insensitive, e.g. <c>"C2"</c> or <c>"c2"</c>).
    /// 2. Exact normalized topic key match (when non-empty).
    /// 3. Exact normalized title match (when <paramref name="query"/> normalized via <see cref="NormalizeTopicKey"/>
    ///    equals the normalized card title).
    /// </summary>
    public Task<ActiveCardSummary?> ActiveCard(string? matchingShortID, string? topicKey, string? query) =>
        Locked<ActiveCardSummary?>(() =>
        {
            if (_activeCards.Count == 0)
            {
                return null;
            }

            // 1. Exact shortID match (case-insensitive)
            if (matchingShortID is not null)
            {
                var cleaned = SwiftText.Trim(matchingShortID, c => SwiftText.IsWhitespaceOrNewline(c) || c is '[' or ']');
                if (cleaned.Length != 0
                    && !string.Equals(cleaned, "null", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(cleaned, "none", StringComparison.OrdinalIgnoreCase)
                    && LastCard(c => string.Equals(c.ShortID, cleaned, StringComparison.OrdinalIgnoreCase)) is { } byShortID)
                {
                    return byShortID;
                }
            }

            // 2. Exact normalized topicKey match
            var normalizedTopic = topicKey is null ? "" : NormalizeTopicKey(topicKey);
            if (normalizedTopic.Length != 0
                && LastCard(c => c.TopicKey.Length != 0 && string.Equals(c.TopicKey, normalizedTopic, StringComparison.Ordinal)) is { } byTopic)
            {
                return byTopic;
            }

            // 3. Exact normalized title match (catches literal title duplicates without entity collisions).
            // A non-empty normalizedQuery can never equal an empty normalized title.
            var normalizedQuery = query is null ? "" : NormalizeTopicKey(query);
            return normalizedQuery.Length == 0
                ? null
                : LastCard(c => string.Equals(NormalizeTopicKey(c.Title), normalizedQuery, StringComparison.Ordinal));
        });

    private ActiveCardSummary? LastCard(Predicate<ActiveCardSummary> match)
    {
        var index = _activeCards.FindLastIndex(match);
        return index < 0 ? null : _activeCards[index];
    }

    /// <summary>
    /// Renders a compact, token-efficient index of active topic cards for the warm fast router and preemptor.
    /// Includes card revision (<c>vN</c>) and up to 3 bullets (95 chars each) so callers see key facts already
    /// surfaced on each card. Returns an empty string when no active cards exist.
    /// </summary>
    public Task<string> RenderActiveCardsIndex(int maxCards = 18) => Locked(() =>
    {
        if (_activeCards.Count == 0 || maxCards <= 0)
        {
            return "";
        }

        var lines = new List<string>
        {
            "ACTIVE_CARDS (pass target_card_id to expand an existing card instead of creating a duplicate):",
        };
        foreach (var card in _activeCards.TakeLast(maxCards))
        {
            var topic = card.TopicKey.Length == 0 ? NormalizeTopicKey(card.Title) : card.TopicKey;
            var title = CompactLine(card.Title, 60);
            var bulletPreview = string.Join("; ", card.Bullets
                .Take(3)
                .Select(b => CompactLine(b, 95))
                .Where(b => b.Length != 0));
            var line = string.Create(CultureInfo.InvariantCulture, $"[{card.ShortID} v{card.Revision}] topic=\"{topic}\" | \"{title}\"");
            lines.Add(bulletPreview.Length == 0 ? line : $"{line} | {bulletPreview}");
        }
        return string.Join("\n", lines);
    });

    /// <summary>
    /// Renders a compact (~50-token) card directory for research workers when there is no existing card,
    /// enabling the worker to opt into updating an existing card via <c>"update_card_id"</c> only when
    /// its findings belong to that exact entity/topic. Returns an empty string when no active cards exist.
    /// </summary>
    public Task<string> RenderCompactCardDirectory(int maxCards = 12) => Locked(() =>
    {
        if (_activeCards.Count == 0 || maxCards <= 0)
        {
            return "";
        }

        var lines = new List<string>
        {
            "EXISTING_CARDS (set \"update_card_id\" ONLY if your findings are about the exact same entity/topic as one of these cards; distinct companies or topics MUST leave \"update_card_id\": null):",
        };
        foreach (var card in _activeCards.TakeLast(maxCards))
        {
            var topic = card.TopicKey.Length == 0 ? NormalizeTopicKey(card.Title) : card.TopicKey;
            var title = CompactLine(card.Title, 60);
            lines.Add($"[{card.ShortID}] \"{title}\" (topic=\"{topic}\")");
        }
        return string.Join("\n", lines);
    });

    /// <summary>
    /// Renders a compact (&lt;= 6 lines) entity cheat sheet for the Tier 0 on-device extractor:
    /// meeting title, attendees, top 3 key facts, and top 3 known doc labels.
    /// </summary>
    public Task<string> RenderEntityCheatSheet() => Locked(() =>
    {
        var lines = new List<string>();
        var topFacts = new List<string>();

        if (_dossier is { } dossier)
        {
            var title = CompactLine(dossier.MeetingTitle);
            if (title.Length != 0)
            {
                lines.Add($"Meeting: {title}");
            }
            var attendees = CompactNonEmpty(dossier.Attendees);
            if (attendees.Count != 0)
            {
                lines.Add($"Attendees: {string.Join(", ", attendees.Take(6))}");
            }
            topFacts.AddRange(CompactNonEmpty(dossier.KeyFacts));
        }

        if (topFacts.Count < 3)
        {
            foreach (var finding in _findings.TakeLast(3))
            {
                var fact = CompactLine(finding.FactSummary);
                if (fact.Length != 0 && topFacts.Count < 3)
                {
                    topFacts.Add(fact);
                }
            }
        }
        lines.AddRange(topFacts.Take(3).Select(fact => $"Fact: {fact}"));

        var docLabels = _referencedLinks
            .Take(3)
            .Select(l => $"[{l.Kind.BadgeLabel}] {CompactLine(l.Label)}")
            .ToList();
        if (docLabels.Count != 0)
        {
            lines.Add($"Docs: {string.Join(", ", docLabels)}");
        }

        return string.Join("\n", lines.Take(6));
    });

    /// <summary>
    /// Renders a crisp 1-2 line header (<c>Meeting: ...</c> + <c>Attendees: ...</c>, capped ~220 chars) for Tier-0 extraction.
    /// Returns an empty string when no dossier is loaded.
    /// </summary>
    public Task<string> RenderCompactCallHeader() => Locked(() =>
    {
        if (_dossier is not { } dossier)
        {
            return "";
        }

        var lines = new List<string>();
        var title = CompactLine(dossier.MeetingTitle, 90);
        if (title.Length != 0)
        {
            lines.Add($"Meeting: {title}");
        }
        var attendees = CompactNonEmpty(dossier.Attendees, 45);
        if (attendees.Count != 0)
        {
            lines.Add($"Attendees: {string.Join(", ", attendees.Take(5))}");
        }

        return TruncatePreservingNewlines(string.Join("\n", lines), 220);
    });

    /// <summary>Meeting, Attendees and 1-line Summary lines shared by the worker and preemptor digests.</summary>
    private static List<string> CallHeaderLines(CallDossier dossier, int summaryMaxChars)
    {
        var headerLines = new List<string>();
        var title = CompactLine(dossier.MeetingTitle, 100);
        if (title.Length != 0)
        {
            headerLines.Add($"Meeting: {title}");
        }
        var attendees = CompactNonEmpty(dossier.Attendees, 45);
        if (attendees.Count != 0)
        {
            headerLines.Add($"Attendees: {CompactLine(string.Join(", ", attendees.Take(6)), 160)}");
        }
        var summary = CompactLine(dossier.Summary, summaryMaxChars);
        if (summary.Length != 0)
        {
            headerLines.Add($"Summary: {summary}");
        }
        return headerLines;
    }

    /// <summary>
    /// Renders a compact, query-scoped context digest (~1.5-2.5 KB) for deep research workers:
    /// 3-line Call Header, up to <paramref name="maxFindings"/> findings prioritized by token/entity overlap with
    /// <paramref name="forQuery"/> then recency (each &lt;= 180 chars), and the last <paramref name="maxRecentLines"/>
    /// transcript lines.
    /// </summary>
    public Task<string> RenderWorkerContextDigest(string forQuery, int maxRecentLines = 8, int maxFindings = 4)
    {
        ArgumentNullException.ThrowIfNull(forQuery);
        return Locked(() =>
        {
            var sections = new List<string>();

            if (_dossier is { } dossier)
            {
                var headerLines = CallHeaderLines(dossier, 180);
                if (headerLines.Count != 0)
                {
                    sections.Add("## Call Header\n" + string.Join("\n", headerLines));
                }
            }

            if (_findings.Count != 0 && maxFindings > 0)
            {
                var querySig = SignatureFor(forQuery);
                var selected = _findings
                    .Select((finding, offset) => (Finding: finding, Offset: offset, Score: FindingRelevanceScore(finding, querySig)))
                    .OrderByDescending(r => r.Score)
                    .ThenByDescending(r => r.Offset)
                    .Take(maxFindings)
                    .Select(r => "- " + CompactLine($"{r.Finding.Query}: {r.Finding.FactSummary}", 178))
                    .ToList();
                if (selected.Count != 0)
                {
                    sections.Add("## Relevant Prior Findings\n" + string.Join("\n", selected));
                }
            }

            var workerMemory = RenderWorkerMemoryContext(forQuery, 1_150);
            if (workerMemory.Length != 0 && PromptTemplates.CueMemoryBlock(workerMemory, 1_400) is { } wrappedMemory)
            {
                sections.Add("## Cross-Call Memory\n" + wrappedMemory);
            }

            if (_finalizedSegments.Count != 0 && maxRecentLines > 0)
            {
                var recent = _finalizedSegments
                    .TakeLast(maxRecentLines)
                    .Select(s => CompactLine(s.FormattedLine, 220));
                sections.Add("## Recent Transcript\n" + string.Join("\n", recent));
            }

            return string.Join("\n\n", sections);
        });
    }

    /// <summary>
    /// Renders a strictly bounded context digest (~4.2 KB default) for the Preemptor:
    /// compact Call Header + top 3 dossier key facts + bounded cross-call memory (when present)
    /// + up to <paramref name="maxFindings"/> most recent 1-line findings + last <paramref name="maxRecentLines"/>
    /// transcript lines, strictly bounded to <paramref name="maxTotalChars"/>.
    /// </summary>
    public Task<string> RenderPreemptorContextDigest(int maxRecentLines = 18, int maxFindings = 8, int maxTotalChars = 4_200) =>
        Locked(() =>
        {
            if (maxTotalChars <= 0)
            {
                return "";
            }

            var activeHeader = "";
            if (_dossier is { } dossier)
            {
                var headerLines = CallHeaderLines(dossier, 160);
                var topFacts = CompactNonEmpty(dossier.KeyFacts, 130).Take(3).ToList();
                if (topFacts.Count != 0)
                {
                    headerLines.Add("Key facts: " + string.Join(" | ", topFacts));
                }
                if (headerLines.Count != 0)
                {
                    activeHeader = "## Call Header\n" + string.Join("\n", headerLines);
                }
            }

            var memoryRaw = RenderedMemoryContextCore(950);
            var activeMemory = "";
            if (memoryRaw.Length != 0 && PromptTemplates.CueMemoryBlock(memoryRaw, 1_200) is { } wrappedMemory)
            {
                activeMemory = "## Cross-Call Memory\n" + wrappedMemory;
            }

            List<string> activeFindings = maxFindings > 0
                ? _findings.TakeLast(maxFindings).Select(f => "- " + CompactLine($"{f.Query}: {f.FactSummary}", 158)).ToList()
                : [];

            List<string> activeTranscript = maxRecentLines > 0
                ? _finalizedSegments.TakeLast(maxRecentLines).Select(s => CompactLine(s.FormattedLine, 200)).ToList()
                : [];

            string Assemble()
            {
                var parts = new List<string>();
                if (activeHeader.Length != 0)
                {
                    parts.Add(activeHeader);
                }
                if (activeMemory.Length != 0)
                {
                    parts.Add(activeMemory);
                }
                if (activeFindings.Count != 0)
                {
                    parts.Add("## Recent Findings\n" + string.Join("\n", activeFindings));
                }
                if (activeTranscript.Count != 0)
                {
                    parts.Add("## Recent Transcript\n" + string.Join("\n", activeTranscript));
                }
                return string.Join("\n\n", parts);
            }

            var result = Assemble();
            if (CharacterCount(result) <= maxTotalChars)
            {
                return result;
            }

            // First shed oldest findings while keeping memory & recent transcript lines intact
            while (CharacterCount(result) > maxTotalChars && activeFindings.Count != 0)
            {
                activeFindings.RemoveAt(0);
                result = Assemble();
            }

            // Next compact or shed cross-call memory BEFORE shedding recent transcript lines
            if (CharacterCount(result) > maxTotalChars && activeMemory.Length != 0)
            {
                var compactMem = RenderedMemoryContextCore(350);
                if (compactMem.Length != 0 && PromptTemplates.CueMemoryBlock(compactMem, 600) is { } wrappedCompact)
                {
                    activeMemory = "## Cross-Call Memory\n" + wrappedCompact;
                    result = Assemble();
                }
                if (CharacterCount(result) > maxTotalChars)
                {
                    activeMemory = "";
                    result = Assemble();
                }
            }

            // Next shed oldest transcript lines so the newest conversation window stays intact
            while (CharacterCount(result) > maxTotalChars && activeTranscript.Count > 1)
            {
                activeTranscript.RemoveAt(0);
                result = Assemble();
            }

            // Finally, if still over a tight budget, compact the header and hard-truncate
            if (CharacterCount(result) > maxTotalChars)
            {
                activeHeader = TruncatePreservingNewlines(activeHeader, Math.Max(0, maxTotalChars / 3));
                result = Assemble();
            }

            return TruncatePreservingNewlines(result, maxTotalChars);
        });

    /// <summary>
    /// Returns currently in-flight + recently dispatched raw query strings (up to 12)
    /// so Tier 0 avoids emitting duplicate research intents.
    /// </summary>
    public Task<EquatableArray<string>> AllTrackedTopicQueries() => Locked<EquatableArray<string>>(() =>
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var candidates = _inFlightQueries.Values
            .Order(StringComparer.Ordinal)
            .Concat(Enumerable.Reverse(_dispatchedQueries).Select(q => q.Raw));
        foreach (var query in candidates)
        {
            var trimmed = SwiftText.TrimWhitespaceAndNewlines(query);
            if (trimmed.Length == 0 || !seen.Add(trimmed.ToLowerInvariant()))
            {
                continue;
            }
            results.Add(trimmed);
            if (results.Count >= 12)
            {
                break;
            }
        }

        return results;
    });

    /// <summary>
    /// Peeks at newly added memory, dossier, findings, and links WITHOUT advancing cursors until commit,
    /// so failed turns or restarted subprocesses never permanently drop context.
    /// </summary>
    public Task<(string Text, PersistentCoachCursorSnapshot Snapshot)> PeekDeltaContextForPersistentCoach() =>
        Locked(PeekDeltaContextCore);

    private (string Text, PersistentCoachCursorSnapshot Snapshot) PeekDeltaContextCore()
    {
        var sections = new List<string>();
        var nextDossierTs = _lastSentDossierTimestamp;

        if (_memoryRevision != _lastSentMemoryRevision)
        {
            var renderedMemory = RenderedMemoryContextCore();
            if (renderedMemory.Length != 0 && PromptTemplates.CueMemoryBlock(renderedMemory) is { } wrappedMemory)
            {
                sections.Add("## Prior Memory Context\n" + wrappedMemory);
            }
        }

        if (_dossier is { } dossier && _lastSentDossierTimestamp != dossier.GeneratedAt)
        {
            sections.Add("## Call Dossier\n" + FullDossierText(dossier));
            nextDossierTs = dossier.GeneratedAt;
        }

        if (_findings.Count > _lastSentFindingCount)
        {
            var newFindings = _findings.Skip(_lastSentFindingCount).Select(FindingLine);
            sections.Add("## New Research Findings\n" + string.Join("\n", newFindings));
        }

        if (_referencedLinks.Count > _lastSentLinkCount)
        {
            var newLinks = _referencedLinks.Skip(_lastSentLinkCount).Select(LinkLine);
            sections.Add("## New Known Docs & Links\n" + string.Join("\n", newLinks));
        }

        var snapshot = new PersistentCoachCursorSnapshot(
            nextDossierTs,
            _droppedFindingCount + _findings.Count,
            _referencedLinks.Count,
            _memoryRevision);
        return (string.Join("\n\n", sections), snapshot);
    }

    public Task CommitPersistentCoachCursor(PersistentCoachCursorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Locked(() => CommitPersistentCoachCursorCore(snapshot));
    }

    private void CommitPersistentCoachCursorCore(PersistentCoachCursorSnapshot snapshot)
    {
        _lastSentDossierTimestamp = snapshot.DossierTimestamp;
        var relativeFindingCount = Math.Max(0, Math.Min(snapshot.FindingCount - _droppedFindingCount, _findings.Count));
        _lastSentFindingCount = Math.Max(_lastSentFindingCount, relativeFindingCount);
        _lastSentLinkCount = Math.Max(_lastSentLinkCount, Math.Min(snapshot.LinkCount, _referencedLinks.Count));
        _lastSentMemoryRevision = Math.Max(_lastSentMemoryRevision, Math.Min(snapshot.MemoryRevision, _memoryRevision));
    }

    public Task ResetPersistentCoachCursors() => Locked(() =>
    {
        _lastSentDossierTimestamp = null;
        _lastSentFindingCount = 0;
        _lastSentLinkCount = 0;
        _lastSentMemoryRevision = 0;
    });

    /// <summary>
    /// Returns ONLY newly added memory, dossier, newly completed research findings, and newly discovered links
    /// since the last persistent Coach turn, advancing cursors immediately.
    /// </summary>
    // Windows: peek and commit share one gate acquisition, as they do in one synchronous actor job in Swift.
    public Task<string> ConsumeDeltaContextForPersistentCoach() => Locked(() =>
    {
        var (text, snapshot) = PeekDeltaContextCore();
        CommitPersistentCoachCursorCore(snapshot);
        return text;
    });

    /// <summary>Rolls back the transcript cursor if a coach turn fails before delivery.</summary>
    public Task RollbackTranscriptCursor(int to) => Locked(() =>
    {
        var relative = to - _droppedSegmentCount;
        _lastCoachedSegmentCount = Math.Max(0, Math.Min(relative, _finalizedSegments.Count));
    });

    public Task<int> CurrentCoachedSegmentCount() => Locked(() => _droppedSegmentCount + _lastCoachedSegmentCount);

    /// <summary>Renders a compact, token-efficient context digest injected into Fast Coach, Research, and Preemptor prompts.</summary>
    public Task<string> RenderContextDigest(int maxRecentLines = 35) => Locked(() =>
    {
        var sections = new List<string>();

        var memoryRaw = RenderedMemoryContextCore(1_550);
        if (memoryRaw.Length != 0 && PromptTemplates.CueMemoryBlock(memoryRaw, 1_800) is { } wrappedMemory)
        {
            sections.Add("## Cross-Call Memory\n" + wrappedMemory);
        }

        if (_dossier is { } dossier)
        {
            sections.Add("## Call Dossier\n" + FullDossierText(dossier));
        }

        if (_inFlightQueries.Count != 0)
        {
            var active = _inFlightQueries.Values.Order(StringComparer.Ordinal).Select(q => $"- {q}");
            sections.Add("## Research Currently Running (DO NOT re-request these)\n" + string.Join("\n", active));
        }

        if (_findings.Count != 0)
        {
            var recentFindings = _findings.TakeLast(12).Select(FindingLine);
            sections.Add("## Accumulated Research Context (already researched)\n" + string.Join("\n", recentFindings));
        }

        if (_referencedLinks.Count != 0)
        {
            var linkLines = _referencedLinks.TakeLast(12).Select(LinkLine);
            sections.Add("## Known Docs & Links (attach to tips when relevant)\n" + string.Join("\n", linkLines));
        }

        if (_finalizedSegments.Count != 0)
        {
            var recent = _finalizedSegments.TakeLast(maxRecentLines).Select(s => s.FormattedLine);
            sections.Add("## Recent Transcript\n" + string.Join("\n", recent));
        }

        return string.Join("\n\n", sections);
    });

    private static string FullDossierText(CallDossier dossier)
    {
        var lines = new List<string> { $"Meeting: {dossier.MeetingTitle}" };
        if (!dossier.Attendees.IsEmpty)
        {
            lines.Add($"Attendees: {string.Join(", ", dossier.Attendees)}");
        }
        if (dossier.Summary.Length != 0)
        {
            lines.Add($"Background: {dossier.Summary}");
        }
        if (!dossier.KeyFacts.IsEmpty)
        {
            lines.Add("Key facts: " + string.Join(" | ", dossier.KeyFacts));
        }
        if (!dossier.OpenCommitments.IsEmpty)
        {
            lines.Add("Open commitments: " + string.Join(" | ", dossier.OpenCommitments));
        }
        return string.Join("\n", lines);
    }

    private static string FindingLine(ResearchFinding finding)
    {
        var src = finding.Sources.IsEmpty ? "" : $" [sources: {string.Join(", ", finding.Sources)}]";
        return $"- {finding.Query}: {finding.FactSummary}{src}";
    }

    private static string LinkLine(CardLink link) => $"- [{link.Kind.BadgeLabel}] {link.Label}: {link.UrlString}";

    public static bool AreQueriesOverlapping(IReadOnlySet<string> a, IReadOnlySet<string> b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.SetEquals(b))
        {
            return true;
        }
        var overlap = a.Count(b.Contains);
        if (overlap == 0)
        {
            return false;
        }
        var union = a.Count + b.Count - overlap;
        var minSize = Math.Min(a.Count, b.Count);
        var jaccard = (double)overlap / union;
        var containment = (double)overlap / minSize;
        return jaccard >= 0.40 || (overlap >= 2 && containment >= 0.60);
    }

    /// <summary>
    /// Full query-level overlap check combining semantic token Jaccard/containment with
    /// normalized entity extraction and fuzzy/phonetic matching for ASR proper-noun variants.
    /// </summary>
    public static bool AreQueriesOverlapping(string queryA, string queryB)
    {
        ArgumentNullException.ThrowIfNull(queryA);
        ArgumentNullException.ThrowIfNull(queryB);
        var sigA = SignatureFor(queryA);
        var sigB = SignatureFor(queryB);
        return sigA.Tokens.Count != 0 && sigB.Tokens.Count != 0 && AreSignaturesOverlapping(sigA, sigB);
    }

    public static string NormalizeKey(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return string.Join(" ", SplitOnNonAlphanumerics(text.ToLowerInvariant()).Where(t => t.Length != 0).Take(8));
    }

    // MARK: - Entity-Level Deduplication Helpers

    // Windows: Swift querySignature(for:) is SignatureFor (a method cannot share the QuerySignature type name).
    private static QuerySignature SignatureFor(string query)
    {
        var tokens = SemanticTokens(query);
        var entities = ExtractEntities(query);
        var entityTokenSet = entities.SelectMany(e => e.AllTokens).ToHashSet(StringComparer.Ordinal);
        var specificTopics = tokens
            .Where(t => !entityTokenSet.Contains(t) && !GenericEntityLookupTokens.Contains(t))
            .ToHashSet(StringComparer.Ordinal);
        return new QuerySignature(query, tokens, entities, specificTopics);
    }

    private static bool AreSignaturesOverlapping(QuerySignature a, QuerySignature b)
    {
        var bothHaveEntities = a.Entities.Count != 0 && b.Entities.Count != 0;
        var matchedCount = bothHaveEntities ? CountMatchedEntities(a.Entities, b.Entities) : 0;

        // When both queries contain proper-noun entities and one introduces a brand-new unmatched
        // entity (e.g. "Northwind founder Jordan Smith" vs "Jordan Smith background"), treat it as
        // disambiguating new context rather than a duplicate, even if generic tokens overlap.
        if (bothHaveEntities && matchedCount < Math.Max(a.Entities.Count, b.Entities.Count) && matchedCount < 2)
        {
            return false;
        }

        if (AreQueriesOverlapping(a.Tokens, b.Tokens))
        {
            return true;
        }

        // Case 1: Both queries have extracted proper-noun entities
        if (bothHaveEntities)
        {
            if (matchedCount == 0)
            {
                return false;
            }

            // 2+ matching entities target the same pair/group -> always collapse
            if (matchedCount >= 2)
            {
                return true;
            }

            // 1 primary entity matches: collapse unless there is a distinct specific metric/subtopic
            if (a.SpecificTopics.Count == 0 && b.SpecificTopics.Count == 0)
            {
                return true;
            }
            return a.SpecificTopics.Count != 0 && b.SpecificTopics.Count != 0 && a.SpecificTopics.Overlaps(b.SpecificTopics);
        }

        // Case 2: Mixed capitalization (one query has capitalized entities, the other is all-lowercase)
        if (a.Entities.Count != 0)
        {
            return MatchesEntitiesAgainstLowercase(a.Entities, a.SpecificTopics, b.Tokens);
        }
        if (b.Entities.Count != 0)
        {
            return MatchesEntitiesAgainstLowercase(b.Entities, b.SpecificTopics, a.Tokens);
        }

        return false;
    }

    private static bool MatchesEntitiesAgainstLowercase(
        IReadOnlyList<QueryEntity> entities,
        IReadOnlySet<string> entityTopics,
        IReadOnlySet<string> lowercaseTokens)
    {
        var matchedEntities = 0;
        var consumedLowercaseTokens = new HashSet<string>(StringComparer.Ordinal);

        static bool IsDistinctive(string token) => !GenericEntityLookupTokens.Contains(token) && !GenericOrgSuffixes.Contains(token);

        foreach (var entity in entities)
        {
            var matchedCore = 0;
            var entityConsumed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var core in entity.CoreTokens)
            {
                var match = lowercaseTokens.FirstOrDefault(t => !GenericEntityLookupTokens.Contains(t) && AreEntityTokensMatching(core, t));
                if (match is not null)
                {
                    matchedCore += 1;
                    entityConsumed.Add(match);
                }
            }
            var isFullMatch = matchedCore == entity.CoreTokens.Count && matchedCore > 0;
            var isUnambiguousPartialMatch = matchedCore >= 1
                && entity.CoreTokens.Count >= 2
                && !lowercaseTokens.Any(t => !entityConsumed.Contains(t) && IsDistinctive(t));
            if (isFullMatch || isUnambiguousPartialMatch)
            {
                matchedEntities += 1;
                consumedLowercaseTokens.UnionWith(entityConsumed);
                consumedLowercaseTokens.UnionWith(entity.AllTokens.Where(lowercaseTokens.Contains));
            }
        }

        if (matchedEntities == 0)
        {
            return false;
        }
        if (matchedEntities >= 2)
        {
            return true;
        }

        var remainingLowercaseTopics = lowercaseTokens
            .Where(t => !consumedLowercaseTokens.Contains(t) && IsDistinctive(t))
            .ToList();

        if (entityTopics.Count == 0 && remainingLowercaseTopics.Count == 0)
        {
            return true;
        }
        return entityTopics.Count != 0 && remainingLowercaseTopics.Count != 0 && entityTopics.Overlaps(remainingLowercaseTopics);
    }

    private static int CountMatchedEntities(IReadOnlyList<QueryEntity> listA, IReadOnlyList<QueryEntity> listB)
    {
        // Standard 1-to-1 entity matching
        var usedB = new HashSet<int>();
        var matched = 0;

        foreach (var entityA in listA)
        {
            for (var idxB = 0; idxB < listB.Count; idxB++)
            {
                if (!usedB.Contains(idxB) && EntitiesMatch(entityA, listB[idxB]))
                {
                    usedB.Add(idxB);
                    matched += 1;
                    break;
                }
            }
        }

        // If one query separated two entities (e.g. "Acme and Northwind") while the other wrote them
        // adjacently ("Acme Northwind"), count distinct matched core tokens across the separated list.
        if (matched == 1 && Math.Max(listA.Count, listB.Count) >= 2)
        {
            var separated = listA.Count >= listB.Count ? listA : listB;
            var combinedCoreTokens = (listA.Count >= listB.Count ? listB : listA).SelectMany(e => e.CoreTokens).ToList();
            var usedCoreIndices = new HashSet<int>();
            var separatedMatched = 0;
            foreach (var entity in separated)
            {
                var matchedAll = !entity.CoreTokens.IsEmpty;
                var candidateIndices = new List<int>();
                foreach (var core in entity.CoreTokens)
                {
                    var idx = FirstUnusedMatch(core, combinedCoreTokens, usedCoreIndices);
                    if (idx < 0)
                    {
                        matchedAll = false;
                        break;
                    }
                    candidateIndices.Add(idx);
                }
                if (matchedAll)
                {
                    usedCoreIndices.UnionWith(candidateIndices);
                    separatedMatched += 1;
                }
            }
            matched = Math.Max(matched, separatedMatched);
        }

        return matched;
    }

    private static int FirstUnusedMatch(string token, IReadOnlyList<string> candidates, HashSet<int> used)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (!used.Contains(i) && AreEntityTokensMatching(token, candidates[i]))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool EntitiesMatch(QueryEntity e1, QueryEntity e2)
    {
        if (string.Equals(e1.Phrase, e2.Phrase, StringComparison.Ordinal))
        {
            return true;
        }
        if (e1.CoreTokens.IsEmpty || e2.CoreTokens.IsEmpty)
        {
            return false;
        }

        var shorter = e1.CoreTokens.Count <= e2.CoreTokens.Count ? e1.CoreTokens : e2.CoreTokens;
        var longer = e1.CoreTokens.Count <= e2.CoreTokens.Count ? e2.CoreTokens : e1.CoreTokens;

        // Every core token in the shorter entity must match a distinct core token in the longer entity.
        // This lets "Miller" or "Millar" match "Jordan Miller" while keeping "Sam Chen" distinct from "Sam Rivera".
        var usedLongerIndices = new HashSet<int>();
        foreach (var sToken in shorter)
        {
            var matchIdx = FirstUnusedMatch(sToken, longer, usedLongerIndices);
            if (matchIdx < 0)
            {
                return false;
            }
            usedLongerIndices.Add(matchIdx);
        }
        return true;
    }

    private static int FindingRelevanceScore(ResearchFinding finding, QuerySignature querySig)
    {
        if (querySig.Tokens.Count == 0)
        {
            return 0;
        }

        var score = 0;
        var findingQuerySig = SignatureFor(finding.Query);
        if (findingQuerySig.Tokens.Count != 0 && AreSignaturesOverlapping(querySig, findingQuerySig))
        {
            score += 100;
        }

        var findingTextSig = SignatureFor($"{finding.Query} {finding.FactSummary}");
        if (querySig.Entities.Count != 0 && findingTextSig.Entities.Count != 0)
        {
            score += CountMatchedEntities(querySig.Entities, findingTextSig.Entities) * 25;
        }

        var exactOverlap = querySig.Tokens.Where(findingTextSig.Tokens.Contains).ToHashSet(StringComparer.Ordinal);
        score += exactOverlap.Count * 6;

        var unmatchedFindingTokens = findingTextSig.Tokens.Where(t => !exactOverlap.Contains(t)).ToList();
        foreach (var qTok in querySig.Tokens.Where(t => !exactOverlap.Contains(t)))
        {
            if (unmatchedFindingTokens.Exists(t => AreEntityTokensMatching(qTok, t)))
            {
                score += 4;
            }
        }

        return score;
    }

    private static string NormalizeMemoryEntityKey(string raw) =>
        SwiftText.TrimWhitespaceAndNewlines(raw).ToLowerInvariant();

    private string RenderWorkerMemoryContext(string query, int maxChars)
    {
        if (maxChars <= 0 || (_memoryHotContext.Length == 0 && _memoryEntityBlocks.Count == 0))
        {
            return "";
        }

        var querySig = SignatureFor(query);
        var scored = _memoryEntityBlocks
            .Select(entry => (Entry: entry, Score: MemoryEntityRelevanceScore(entry.Key, entry.Block, querySig)))
            .ToList();
        // OrderByDescending is stable, so ties keep hydration order.
        var matched = scored.Where(s => s.Score > 0).OrderByDescending(s => s.Score).Select(s => s.Entry).ToList();
        var unmatched = scored.Where(s => s.Score == 0).Select(s => s.Entry).ToList();

        var parts = new List<string>();
        var usedChars = 0;
        const int separatorCost = 2;

        if (matched.Count != 0)
        {
            var reservedHot = _memoryHotContext.Length == 0
                ? 0
                : Math.Min(CharacterCount(_memoryHotContext), Math.Min(360, maxChars / 3));
            var entityBudget = Math.Max(0, maxChars - (reservedHot > 0 ? reservedHot + separatorCost : 0));

            foreach (var entry in matched)
            {
                var prefixCost = parts.Count == 0 ? 0 : separatorCost;
                var available = entityBudget - usedChars - prefixCost;
                if (available <= 24)
                {
                    break;
                }
                var bounded = TruncatePreservingNewlines(entry.Block, available);
                parts.Add(bounded);
                usedChars += prefixCost + CharacterCount(bounded);
            }

            if (_memoryHotContext.Length != 0)
            {
                var prefixCost = parts.Count == 0 ? 0 : separatorCost;
                var remaining = maxChars - usedChars - prefixCost;
                if (remaining > 24)
                {
                    var boundedHot = TruncatePreservingNewlines(_memoryHotContext, remaining);
                    parts.Add(boundedHot);
                    usedChars += prefixCost + CharacterCount(boundedHot);
                }
            }
        }
        else
        {
            if (_memoryHotContext.Length != 0)
            {
                var hotLimit = unmatched.Count == 0 ? maxChars : Math.Min(CharacterCount(_memoryHotContext), maxChars * 2 / 3);
                var boundedHot = TruncatePreservingNewlines(_memoryHotContext, hotLimit);
                parts.Add(boundedHot);
                usedChars += CharacterCount(boundedHot);
            }

            foreach (var entry in unmatched)
            {
                var prefixCost = parts.Count == 0 ? 0 : separatorCost;
                var available = maxChars - usedChars - prefixCost;
                if (available <= 80)
                {
                    break;
                }
                var bounded = TruncatePreservingNewlines(entry.Block, available);
                parts.Add(bounded);
                usedChars += prefixCost + CharacterCount(bounded);
            }
        }

        return TruncatePreservingNewlines(string.Join("\n\n", parts), maxChars);
    }

    private static int MemoryEntityRelevanceScore(string key, string block, QuerySignature querySig)
    {
        if (querySig.Tokens.Count == 0)
        {
            return 0;
        }

        var score = 0;
        var cleanedKey = key.Replace('/', ' ').Replace('-', ' ').Replace('_', ' ');
        var keySig = SignatureFor(cleanedKey);
        if (keySig.Tokens.Count != 0 && AreSignaturesOverlapping(querySig, keySig))
        {
            score += 100;
        }
        score += querySig.Tokens.Count(keySig.Tokens.Contains) * 15;

        var blockSig = SignatureFor(SwiftText.PrefixCharacters(block, 500));
        if (querySig.Entities.Count != 0 && blockSig.Entities.Count != 0)
        {
            score += CountMatchedEntities(querySig.Entities, blockSig.Entities) * 25;
        }

        var exactOverlap = querySig.Tokens.Where(blockSig.Tokens.Contains).ToHashSet(StringComparer.Ordinal);
        score += exactOverlap.Count * 6;

        var candidateTokens = keySig.Tokens.Union(blockSig.Tokens, StringComparer.Ordinal)
            .Where(t => !exactOverlap.Contains(t))
            .ToList();
        foreach (var qTok in querySig.Tokens.Where(t => !exactOverlap.Contains(t)))
        {
            if (candidateTokens.Exists(t => AreEntityTokensMatching(qTok, t)))
            {
                score += 4;
            }
        }

        return score;
    }

    private static List<string> CompactNonEmpty(EquatableArray<string> items, int maxChars = 140) =>
        items.Select(i => CompactLine(i, maxChars)).Where(i => i.Length != 0).ToList();

    private static string CompactLine(string text, int maxChars = 140)
    {
        var collapsed = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (maxChars <= 1 || CharacterCount(collapsed) <= maxChars)
        {
            return collapsed;
        }
        return SwiftText.PrefixCharacters(collapsed, maxChars - 1) + "…";
    }

    private static string TruncatePreservingNewlines(string text, int maxChars)
    {
        if (maxChars <= 0)
        {
            return "";
        }
        if (CharacterCount(text) <= maxChars)
        {
            return text;
        }
        return maxChars == 1
            ? SwiftText.PrefixCharacters(text, 1)
            : SwiftText.PrefixCharacters(text, maxChars - 1) + "…";
    }

    private static int CharacterCount(string text) => SwiftText.CharacterCount(text);

    private async Task Locked(Action body)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            body();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> Locked<T>(Func<T> body)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return body();
        }
        finally
        {
            _gate.Release();
        }
    }
}
