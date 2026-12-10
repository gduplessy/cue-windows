// Ported from macos/Sources/CueCore/Memory/MemoryModels.swift @ upstream 3c93cab

using System.Text.Json;
using System.Text.Json.Serialization;
using Cue.Core.Models;

namespace Cue.Core.Memory;

// MARK: - Entity Kinds & Frontmatter

[JsonConverter(typeof(MemoryEntityKindJsonConverter))]
public enum MemoryEntityKind
{
    [JsonStringEnumMemberName("person")] Person,
    [JsonStringEnumMemberName("org")] Org,
    [JsonStringEnumMemberName("topic")] Topic,
}

public static class MemoryEntityKindExtensions
{
    extension(MemoryEntityKind kind)
    {
        public string RawValue => RawValueCache<MemoryEntityKind>.RawValue(kind);

        public string FolderName => kind switch
        {
            MemoryEntityKind.Person => "people",
            MemoryEntityKind.Org => "orgs",
            MemoryEntityKind.Topic => "topics",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        public string DisplayLabel => kind switch
        {
            MemoryEntityKind.Person => "Person",
            MemoryEntityKind.Org => "Organization",
            MemoryEntityKind.Topic => "Topic",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        public static IReadOnlyList<MemoryEntityKind> AllCases => RawValueCache<MemoryEntityKind>.AllCases;

        public static MemoryEntityKind? FromRawValue(string rawValue) => RawValueCache<MemoryEntityKind>.FromRawValue(rawValue);

        /// <summary>
        /// Leniently maps common LLM/case variants (e.g. <c>"organization"</c>, <c>"Company"</c>, <c>"People"</c>)
        /// onto one of the three canonical vault folders, falling back to <see cref="MemoryEntityKind.Topic"/> for unknown kinds.
        /// </summary>
        public static MemoryEntityKind ParseLenient(string? raw)
        {
            var normalized = SwiftText.TrimWhitespaceAndNewlines(raw ?? "").ToLowerInvariant();
            return normalized switch
            {
                "person" or "people" or "individual" or "contact" or "attendee" or "human" or "stakeholder"
                    => MemoryEntityKind.Person,
                "org" or "orgs" or "organization" or "organisation" or "company" or "firm" or "fund"
                    or "account" or "vendor" or "client" or "partner" or "team" or "enterprise"
                    => MemoryEntityKind.Org,
                "topic" or "topics" or "project" or "product" or "deal" or "initiative" or "concept" or "theme"
                    => MemoryEntityKind.Topic,
                _ => MemoryEntityKind.Topic,
            };
        }
    }
}

/// <summary>Decodes any string leniently via <c>ParseLenient</c>; encodes the raw value.</summary>
internal sealed class MemoryEntityKindJsonConverter : JsonConverter<MemoryEntityKind>
{
    public override MemoryEntityKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected a string for MemoryEntityKind.");
        }
        return MemoryEntityKind.ParseLenient(reader.GetString());
    }

    public override void Write(Utf8JsonWriter writer, MemoryEntityKind value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.RawValue);
}

[JsonConverter(typeof(MemoryFrontmatterJsonConverter))]
public record struct MemoryFrontmatter
{
    public MemoryFrontmatter(
        string name,
        string? org = null,
        EquatableArray<string> emails = default,
        EquatableArray<string> domains = default,
        EquatableArray<string> aliases = default,
        string? lastCall = null,
        int callCount = 0)
    {
        Name = name;
        Org = org;
        Emails = emails;
        Domains = domains;
        Aliases = aliases;
        LastCall = lastCall;
        CallCount = Math.Max(0, callCount);
    }

    public string Name { get; set; }

    public string? Org { get; set; }

    public EquatableArray<string> Emails { get; set; }

    public EquatableArray<string> Domains { get; set; }

    public EquatableArray<string> Aliases { get; set; }

    public string? LastCall { get; set; }

    public int CallCount { get; set; }

    internal static string? CleanOptional(string? value)
    {
        if (value is null)
        {
            return null;
        }
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(value);
        if (trimmed.Length == 0 || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return trimmed;
    }
}

internal sealed class MemoryFrontmatterJsonConverter : SwiftCodableConverter<MemoryFrontmatter>
{
    protected override MemoryFrontmatter Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new MemoryFrontmatter(
            name: c.TryDecodeIfPresent<string>("name") ?? "",
            org: MemoryFrontmatter.CleanOptional(c.TryDecodeIfPresent<string>("org")),
            emails: c.TryDecodeArrayIfPresent<string>("emails") ?? default,
            domains: c.TryDecodeArrayIfPresent<string>("domains") ?? default,
            aliases: c.TryDecodeArrayIfPresent<string>("aliases") ?? default,
            lastCall: MemoryFrontmatter.CleanOptional(c.TryDecodeIfPresent<string>("last_call")),
            callCount: Math.Max(0, c.TryDecodeIfPresentValue<int>("call_count") ?? 0));
    }

    protected override void Encode(KeyedEncoder e, MemoryFrontmatter value)
    {
        e.Encode("name", value.Name);
        e.EncodeIfPresent("org", value.Org);
        e.EncodeArray("emails", value.Emails);
        e.EncodeArray("domains", value.Domains);
        e.EncodeArray("aliases", value.Aliases);
        e.EncodeIfPresent("last_call", value.LastCall);
        e.Encode("call_count", value.CallCount);
    }
}

// MARK: - Post-Call Structured Memory Patch Models

/// <summary>Swift's file-private <c>LossyDecodable</c> helpers.</summary>
internal static class LossyDecoding
{
    /// <summary>
    /// Missing or null key → null. An array decodes element-by-element, dropping elements that fail.
    /// A non-array value is tried as a single element. Anything else → null.
    /// </summary>
    public static EquatableArray<T>? DecodeLossyArray<T>(KeyedDecoder c, string key)
    {
        if (!c.TryGetRaw(key, out var raw) || raw.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (raw.ValueKind == JsonValueKind.Array)
        {
            var items = new List<T>();
            foreach (var item in raw.EnumerateArray())
            {
                try
                {
                    items.Add(SwiftJson.Value<T>(item, c.Options));
                }
                catch (JsonException)
                {
                    // Dropped, like LossyDecodable's `try?`.
                }
            }
            return items;
        }
        try
        {
            return new[] { SwiftJson.Value<T>(raw, c.Options) };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Missing or null key → null. An array keeps its string elements (others are dropped).
    /// A single string becomes a one-element array after trimming (empty → empty array). Anything else → null.
    /// </summary>
    public static EquatableArray<string>? DecodeLossyStringArray(KeyedDecoder c, string key)
    {
        if (!c.TryGetRaw(key, out var raw) || raw.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (raw.ValueKind == JsonValueKind.Array)
        {
            return raw.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .ToArray();
        }
        if (raw.ValueKind == JsonValueKind.String)
        {
            var trimmed = SwiftText.TrimWhitespaceAndNewlines(raw.GetString()!);
            return trimmed.Length == 0 ? Array.Empty<string>() : new[] { trimmed };
        }
        return null;
    }

    public static string? NormalizeOptionalString(string? value)
    {
        if (value is null)
        {
            return null;
        }
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(value);
        var lowered = trimmed.ToLowerInvariant();
        if (trimmed.Length == 0 || lowered == "null" || lowered == "none")
        {
            return null;
        }
        return trimmed;
    }
}

[JsonConverter(typeof(MemoryFactUpdateJsonConverter))]
public sealed record MemoryFactUpdate
{
    public MemoryFactUpdate(string fact, string? supersedes = null, string? sourceSpeaker = null)
    {
        ArgumentNullException.ThrowIfNull(fact);
        Fact = SwiftText.TrimWhitespaceAndNewlines(fact);
        Supersedes = LossyDecoding.NormalizeOptionalString(supersedes);
        SourceSpeaker = LossyDecoding.NormalizeOptionalString(sourceSpeaker);
    }

    public string Fact { get; init; }

    public string? Supersedes { get; init; }

    public string? SourceSpeaker { get; init; }
}

internal sealed class MemoryFactUpdateJsonConverter : SwiftCodableConverter<MemoryFactUpdate>
{
    protected override MemoryFactUpdate Decode(JsonElement element, JsonSerializerOptions options)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return new MemoryFactUpdate(element.GetString()!);
        }
        var c = new KeyedDecoder(element, options);
        return new MemoryFactUpdate(
            fact: c.TryDecodeIfPresent<string>("fact") ?? "",
            supersedes: c.TryDecodeIfPresent<string>("supersedes"),
            sourceSpeaker: c.TryDecodeIfPresent<string>("source_speaker"));
    }

    protected override void Encode(KeyedEncoder e, MemoryFactUpdate value)
    {
        e.Encode("fact", value.Fact);
        e.EncodeIfPresent("supersedes", value.Supersedes);
        e.EncodeIfPresent("source_speaker", value.SourceSpeaker);
    }
}

[JsonConverter(typeof(MemoryCommitmentUpdateJsonConverter))]
public sealed record MemoryCommitmentUpdate
{
    public MemoryCommitmentUpdate(string owner, string text, string? status = "open")
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(text);
        Owner = SwiftText.TrimWhitespaceAndNewlines(owner);
        Text = SwiftText.TrimWhitespaceAndNewlines(text);
        Status = NormalizeStatus(status);
    }

    public string Owner { get; init; }

    public string Text { get; init; }

    public string? Status { get; init; }

    /// <summary>
    /// Parses an explicit owner marker (<c>**Alex:** ...</c>, <c>@Alex: ...</c>) or a strict 1–2 capitalized-word
    /// person name prefix (<c>Alex: ...</c>, <c>Priya Nair: ...</c>) without fabricating owners from colons inside
    /// ownerless commitments such as <c>"Send deck: v2 by Friday"</c>.
    /// </summary>
    internal static (string Owner, string Text)? ParseExplicitOwnerPrefix(string raw)
    {
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(raw);

        // 1. Explicit Markdown bold marker: **Owner:** text
        if (trimmed.StartsWith("**", StringComparison.Ordinal))
        {
            var close = trimmed.IndexOf(":**", 2, StringComparison.Ordinal);
            if (close >= 0)
            {
                var ownerPart = SwiftText.TrimWhitespaceAndNewlines(trimmed[2..close]);
                var textPart = SwiftText.TrimWhitespaceAndNewlines(trimmed[(close + 3)..]);
                if (ownerPart.Length != 0 && textPart.Length != 0 && SwiftText.CharacterCount(ownerPart) <= 40)
                {
                    return (ownerPart, textPart);
                }
            }
        }

        // 2. Explicit @Owner: text
        if (trimmed.StartsWith('@'))
        {
            var colon = trimmed.IndexOf(':', StringComparison.Ordinal);
            if (colon >= 0)
            {
                var ownerPart = SwiftText.TrimWhitespaceAndNewlines(trimmed[1..colon]);
                var textPart = SwiftText.TrimWhitespaceAndNewlines(trimmed[(colon + 1)..]);
                if (ownerPart.Length != 0 && textPart.Length != 0 && SwiftText.CharacterCount(ownerPart) <= 40)
                {
                    return (ownerPart, textPart);
                }
            }
        }

        // 3. Conservative legacy Name: text (only 1–2 Title-Cased words, never "Send deck: v2")
        {
            var colon = trimmed.IndexOf(':', StringComparison.Ordinal);
            if (colon >= 0)
            {
                var ownerPart = SwiftText.TrimWhitespaceAndNewlines(trimmed[..colon]);
                var textPart = SwiftText.TrimWhitespaceAndNewlines(trimmed[(colon + 1)..]);
                var words = ownerPart.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var looksLikeName = words.Length != 0
                    && words.Length <= 2
                    && SwiftText.CharacterCount(ownerPart) <= 32
                    && words.All(word =>
                        char.IsUpper(word[0])
                        && word.All(ch => char.IsLetter(ch) || ch is '-' or '\'' or '.'));
                if (looksLikeName && textPart.Length != 0)
                {
                    return (ownerPart, textPart);
                }
            }
        }

        return null;
    }

    private static string? NormalizeStatus(string? raw)
    {
        var cleaned = LossyDecoding.NormalizeOptionalString(raw)?.ToLowerInvariant();
        if (cleaned is null)
        {
            return null;
        }
        return cleaned switch
        {
            "resolved" or "done" or "completed" or "complete" or "closed" => "resolved",
            "open" or "pending" or "active" or "todo" or "in_progress" => "open",
            _ => cleaned,
        };
    }
}

internal sealed class MemoryCommitmentUpdateJsonConverter : SwiftCodableConverter<MemoryCommitmentUpdate>
{
    protected override MemoryCommitmentUpdate Decode(JsonElement element, JsonSerializerOptions options)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var trimmed = SwiftText.TrimWhitespaceAndNewlines(element.GetString()!);
            if (MemoryCommitmentUpdate.ParseExplicitOwnerPrefix(trimmed) is { } parsed)
            {
                return new MemoryCommitmentUpdate(parsed.Owner, parsed.Text, "open");
            }
            return new MemoryCommitmentUpdate("", trimmed, "open");
        }
        var c = new KeyedDecoder(element, options);
        return new MemoryCommitmentUpdate(
            owner: c.TryDecodeIfPresent<string>("owner") ?? "",
            text: c.TryDecodeIfPresent<string>("text") ?? "",
            status: c.TryDecodeIfPresent<string>("status"));
    }

    protected override void Encode(KeyedEncoder e, MemoryCommitmentUpdate value)
    {
        e.Encode("owner", value.Owner);
        e.Encode("text", value.Text);
        e.EncodeIfPresent("status", value.Status);
    }
}

[JsonConverter(typeof(MemoryLinkEntryJsonConverter))]
public sealed record MemoryLinkEntry
{
    public MemoryLinkEntry(string label, string url)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(url);
        Label = SwiftText.TrimWhitespaceAndNewlines(label);
        Url = SwiftText.TrimWhitespaceAndNewlines(url);
    }

    public string Label { get; init; }

#pragma warning disable CA1056 // Swift name kept 1:1; validated by CardLink before use.
    public string Url { get; init; }
#pragma warning restore CA1056
}

internal sealed class MemoryLinkEntryJsonConverter : SwiftCodableConverter<MemoryLinkEntry>
{
    protected override MemoryLinkEntry Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new MemoryLinkEntry(
            label: c.TryDecodeIfPresent<string>("label") ?? "",
            url: c.TryDecodeIfPresent<string>("url") ?? "");
    }

    protected override void Encode(KeyedEncoder e, MemoryLinkEntry value)
    {
        e.Encode("label", value.Label);
        e.Encode("url", value.Url);
    }
}

[JsonConverter(typeof(MemoryEntityUpdateJsonConverter))]
public sealed record MemoryEntityUpdate
{
    public MemoryEntityUpdate(
        MemoryEntityKind kind,
        string name,
        string? org = null,
        EquatableArray<string>? emails = null,
        EquatableArray<string>? domains = null,
        EquatableArray<string>? aliases = null,
        string? callDynamic = null,
        EquatableArray<string>? snapshot = null,
        EquatableArray<MemoryFactUpdate>? facts = null,
        EquatableArray<MemoryCommitmentUpdate>? commitments = null,
        EquatableArray<MemoryLinkEntry>? links = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        Kind = kind;
        Name = SwiftText.TrimWhitespaceAndNewlines(name);
        Org = LossyDecoding.NormalizeOptionalString(org);
        Emails = emails;
        Domains = domains;
        Aliases = aliases;
        CallDynamic = LossyDecoding.NormalizeOptionalString(callDynamic);
        Snapshot = snapshot;
        Facts = facts;
        Commitments = commitments;
        Links = links;
    }

    public MemoryEntityKind Kind { get; init; }

    public string Name { get; init; }

    public string? Org { get; init; }

    public EquatableArray<string>? Emails { get; init; }

    public EquatableArray<string>? Domains { get; init; }

    public EquatableArray<string>? Aliases { get; init; }

    public string? CallDynamic { get; init; }

    public EquatableArray<string>? Snapshot { get; init; }

    public EquatableArray<MemoryFactUpdate>? Facts { get; init; }

    public EquatableArray<MemoryCommitmentUpdate>? Commitments { get; init; }

    public EquatableArray<MemoryLinkEntry>? Links { get; init; }
}

internal sealed class MemoryEntityUpdateJsonConverter : SwiftCodableConverter<MemoryEntityUpdate>
{
    protected override MemoryEntityUpdate Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new MemoryEntityUpdate(
            kind: MemoryEntityKind.ParseLenient(c.TryDecodeIfPresent<string>("kind")),
            name: c.TryDecodeIfPresent<string>("name") ?? "",
            org: c.TryDecodeIfPresent<string>("org"),
            emails: LossyDecoding.DecodeLossyStringArray(c, "emails"),
            domains: LossyDecoding.DecodeLossyStringArray(c, "domains"),
            aliases: LossyDecoding.DecodeLossyStringArray(c, "aliases"),
            callDynamic: c.TryDecodeIfPresent<string>("call_dynamic"),
            snapshot: LossyDecoding.DecodeLossyStringArray(c, "snapshot"),
            facts: LossyDecoding.DecodeLossyArray<MemoryFactUpdate>(c, "facts"),
            commitments: LossyDecoding.DecodeLossyArray<MemoryCommitmentUpdate>(c, "commitments"),
            links: LossyDecoding.DecodeLossyArray<MemoryLinkEntry>(c, "links"));
    }

    protected override void Encode(KeyedEncoder e, MemoryEntityUpdate value)
    {
        e.Encode("kind", value.Kind);
        e.Encode("name", value.Name);
        e.EncodeIfPresent("org", value.Org);
        e.EncodeArrayIfPresent("emails", value.Emails);
        e.EncodeArrayIfPresent("domains", value.Domains);
        e.EncodeArrayIfPresent("aliases", value.Aliases);
        e.EncodeIfPresent("call_dynamic", value.CallDynamic);
        e.EncodeArrayIfPresent("snapshot", value.Snapshot);
        e.EncodeArrayIfPresent("facts", value.Facts);
        e.EncodeArrayIfPresent("commitments", value.Commitments);
        e.EncodeArrayIfPresent("links", value.Links);
    }
}

[JsonConverter(typeof(MemoryObjectionAnswerJsonConverter))]
public sealed record MemoryObjectionAnswer
{
    public MemoryObjectionAnswer(string question, string answer, string? context = null)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(answer);
        Question = SwiftText.TrimWhitespaceAndNewlines(question);
        Answer = SwiftText.TrimWhitespaceAndNewlines(answer);
        Context = LossyDecoding.NormalizeOptionalString(context);
    }

    public string Question { get; init; }

    public string Answer { get; init; }

    public string? Context { get; init; }
}

internal sealed class MemoryObjectionAnswerJsonConverter : SwiftCodableConverter<MemoryObjectionAnswer>
{
    protected override MemoryObjectionAnswer Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new MemoryObjectionAnswer(
            question: c.TryDecodeIfPresent<string>("question") ?? "",
            answer: c.TryDecodeIfPresent<string>("answer") ?? "",
            context: c.TryDecodeIfPresent<string>("context"));
    }

    protected override void Encode(KeyedEncoder e, MemoryObjectionAnswer value)
    {
        e.Encode("question", value.Question);
        e.Encode("answer", value.Answer);
        e.EncodeIfPresent("context", value.Context);
    }
}

[JsonConverter(typeof(MemoryPatchJsonConverter))]
public sealed record MemoryPatch
{
    public MemoryPatch(
        EquatableArray<MemoryFactUpdate>? userSnapshotUpdates = null,
        EquatableArray<MemoryEntityUpdate>? entities = null,
        EquatableArray<MemoryObjectionAnswer>? objectionsAndAnswers = null,
        EquatableArray<string>? newVocabulary = null,
        EquatableArray<MemoryLinkEntry>? keyLinks = null)
    {
        UserSnapshotUpdates = userSnapshotUpdates;
        Entities = entities;
        ObjectionsAndAnswers = objectionsAndAnswers;
        NewVocabulary = newVocabulary;
        KeyLinks = keyLinks;
    }

    public EquatableArray<MemoryFactUpdate>? UserSnapshotUpdates { get; init; }

    public EquatableArray<MemoryEntityUpdate>? Entities { get; init; }

    public EquatableArray<MemoryObjectionAnswer>? ObjectionsAndAnswers { get; init; }

    public EquatableArray<string>? NewVocabulary { get; init; }

    public EquatableArray<MemoryLinkEntry>? KeyLinks { get; init; }

    public bool IsEmpty =>
        (UserSnapshotUpdates?.IsEmpty ?? true)
        && (Entities?.IsEmpty ?? true)
        && (ObjectionsAndAnswers?.IsEmpty ?? true)
        && (NewVocabulary?.IsEmpty ?? true)
        && (KeyLinks?.IsEmpty ?? true);
}

internal sealed class MemoryPatchJsonConverter : SwiftCodableConverter<MemoryPatch>
{
    protected override MemoryPatch Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new MemoryPatch(
            userSnapshotUpdates: LossyDecoding.DecodeLossyArray<MemoryFactUpdate>(c, "user_snapshot_updates"),
            entities: LossyDecoding.DecodeLossyArray<MemoryEntityUpdate>(c, "entities"),
            objectionsAndAnswers: LossyDecoding.DecodeLossyArray<MemoryObjectionAnswer>(c, "objections_and_answers"),
            newVocabulary: LossyDecoding.DecodeLossyStringArray(c, "new_vocabulary"),
            keyLinks: LossyDecoding.DecodeLossyArray<MemoryLinkEntry>(c, "key_links"));
    }

    protected override void Encode(KeyedEncoder e, MemoryPatch value)
    {
        e.EncodeArrayIfPresent("user_snapshot_updates", value.UserSnapshotUpdates);
        e.EncodeArrayIfPresent("entities", value.Entities);
        e.EncodeArrayIfPresent("objections_and_answers", value.ObjectionsAndAnswers);
        e.EncodeArrayIfPresent("new_vocabulary", value.NewVocabulary);
        e.EncodeArrayIfPresent("key_links", value.KeyLinks);
    }
}

// MARK: - HUD Feedback Signals

[JsonConverter(typeof(MemoryFeedbackSignalsJsonConverter))]
public record struct MemoryFeedbackSignals
{
    public MemoryFeedbackSignals(
        EquatableArray<string> pinnedKinds = default,
        EquatableArray<string> dismissedKinds = default,
        EquatableArray<string> pinnedTitles = default,
        EquatableArray<string> dismissedTitles = default,
        EquatableArray<string> manualQuestions = default,
        int totalTipsShown = 0)
    {
        PinnedKinds = pinnedKinds;
        DismissedKinds = dismissedKinds;
        PinnedTitles = pinnedTitles;
        DismissedTitles = dismissedTitles;
        ManualQuestions = manualQuestions;
        TotalTipsShown = Math.Max(0, totalTipsShown);
    }

    public EquatableArray<string> PinnedKinds { get; set; }

    public EquatableArray<string> DismissedKinds { get; set; }

    public EquatableArray<string> PinnedTitles { get; set; }

    public EquatableArray<string> DismissedTitles { get; set; }

    public EquatableArray<string> ManualQuestions { get; set; }

    public int TotalTipsShown { get; set; }

    public readonly bool HasSignals =>
        !PinnedKinds.IsEmpty || !DismissedKinds.IsEmpty || !ManualQuestions.IsEmpty || TotalTipsShown > 0;
}

internal sealed class MemoryFeedbackSignalsJsonConverter : SwiftCodableConverter<MemoryFeedbackSignals>
{
    // Swift's synthesized init(from:) does not go through the memberwise init, so no clamp here.
    protected override MemoryFeedbackSignals Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new MemoryFeedbackSignals
        {
            PinnedKinds = c.DecodeArray<string>("pinnedKinds"),
            DismissedKinds = c.DecodeArray<string>("dismissedKinds"),
            PinnedTitles = c.DecodeArray<string>("pinnedTitles"),
            DismissedTitles = c.DecodeArray<string>("dismissedTitles"),
            ManualQuestions = c.DecodeArray<string>("manualQuestions"),
            TotalTipsShown = c.Decode<int>("totalTipsShown"),
        };
    }

    protected override void Encode(KeyedEncoder e, MemoryFeedbackSignals value)
    {
        e.EncodeArray("pinnedKinds", value.PinnedKinds);
        e.EncodeArray("dismissedKinds", value.DismissedKinds);
        e.EncodeArray("pinnedTitles", value.PinnedTitles);
        e.EncodeArray("dismissedTitles", value.DismissedTitles);
        e.EncodeArray("manualQuestions", value.ManualQuestions);
        e.Encode("totalTipsShown", value.TotalTipsShown);
    }
}

// MARK: - Store Query, Apply, Stats, & Compaction Results

public sealed record MatchedMemoryEntity
{
    public MatchedMemoryEntity(
        string key,
        MemoryEntityKind kind,
        string name,
        string relativePath,
        string content,
        EquatableArray<string> vocabularyTerms = default)
    {
        Key = key;
        Kind = kind;
        Name = name;
        RelativePath = relativePath;
        Content = content;
        VocabularyTerms = vocabularyTerms;
    }

    public string Key { get; init; }

    public MemoryEntityKind Kind { get; init; }

    public string Name { get; init; }

    public string RelativePath { get; init; }

    public string Content { get; init; }

    public EquatableArray<string> VocabularyTerms { get; init; }
}

public sealed record MemoryHydrationResult
{
    public static MemoryHydrationResult Empty { get; } = new(hotMemory: "", matchedEntities: [], learnedVocabulary: [], renderedDigest: "");

    public MemoryHydrationResult(
        string hotMemory,
        EquatableArray<MatchedMemoryEntity> matchedEntities = default,
        EquatableArray<string> learnedVocabulary = default,
        string renderedDigest = "")
    {
        HotMemory = hotMemory;
        MatchedEntities = matchedEntities;
        LearnedVocabulary = learnedVocabulary;
        RenderedDigest = renderedDigest;
    }

    public string HotMemory { get; init; }

    public EquatableArray<MatchedMemoryEntity> MatchedEntities { get; init; }

    public EquatableArray<string> LearnedVocabulary { get; init; }

    public string RenderedDigest { get; init; }
}

public sealed record MemoryApplyResult
{
    public MemoryApplyResult(
        EquatableArray<string> changedFiles,
        EquatableArray<string> summaryItems,
        bool didCreateUndoSnapshot,
        int totalCallsRecorded,
        bool shouldRunCompaction)
    {
        ChangedFiles = changedFiles;
        SummaryItems = summaryItems;
        DidCreateUndoSnapshot = didCreateUndoSnapshot;
        TotalCallsRecorded = totalCallsRecorded;
        ShouldRunCompaction = shouldRunCompaction;
    }

    public EquatableArray<string> ChangedFiles { get; init; }

    public EquatableArray<string> SummaryItems { get; init; }

    public bool DidCreateUndoSnapshot { get; init; }

    public int TotalCallsRecorded { get; init; }

    public bool ShouldRunCompaction { get; init; }
}

public sealed record MemoryVaultStats
{
    public MemoryVaultStats(
        string directoryPath,
        string memoryFilePath,
        bool exists,
        int peopleCount,
        int orgsCount,
        int topicsCount,
        int vocabularyCount,
        int totalCallsRecorded,
        int callsSinceCompaction,
        int totalBytes,
        DateTimeOffset? lastUpdatedAt,
        bool canUndoLastUpdate)
    {
        DirectoryPath = directoryPath;
        MemoryFilePath = memoryFilePath;
        Exists = exists;
        PeopleCount = peopleCount;
        OrgsCount = orgsCount;
        TopicsCount = topicsCount;
        VocabularyCount = vocabularyCount;
        TotalCallsRecorded = totalCallsRecorded;
        CallsSinceCompaction = callsSinceCompaction;
        TotalBytes = totalBytes;
        LastUpdatedAt = lastUpdatedAt;
        CanUndoLastUpdate = canUndoLastUpdate;
    }

    public string DirectoryPath { get; init; }

    public string MemoryFilePath { get; init; }

    public bool Exists { get; init; }

    public int PeopleCount { get; init; }

    public int OrgsCount { get; init; }

    public int TopicsCount { get; init; }

    public int VocabularyCount { get; init; }

    public int TotalCallsRecorded { get; init; }

    public int CallsSinceCompaction { get; init; }

    public int TotalBytes { get; init; }

    public DateTimeOffset? LastUpdatedAt { get; init; }

    public bool CanUndoLastUpdate { get; init; }
}

public sealed record MemoryCompactionResult
{
    public MemoryCompactionResult(int filesCompacted, int staleCommitmentsPruned, int duplicateFactsRemoved, int bytesSaved)
    {
        FilesCompacted = filesCompacted;
        StaleCommitmentsPruned = staleCommitmentsPruned;
        DuplicateFactsRemoved = duplicateFactsRemoved;
        BytesSaved = bytesSaved;
    }

    public int FilesCompacted { get; init; }

    public int StaleCommitmentsPruned { get; init; }

    public int DuplicateFactsRemoved { get; init; }

    public int BytesSaved { get; init; }
}
