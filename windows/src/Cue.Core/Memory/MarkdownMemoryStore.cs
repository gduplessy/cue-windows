// Ported from Sources/CueCore/Memory/MarkdownMemoryStore.swift @ upstream 3c93cab
// Split into partial files by Swift MARK sections: this file holds the public API in Swift order; see
// MarkdownMemoryStore.PathSecurity.cs (validatedFileURL + Windows guard rules), MarkdownMemoryStore.Markdown.cs
// (rendering, parsing, merging, matching, low-level utilities) and MarkdownMemoryStore.Persistence.cs
// (file I/O, metadata/undo JSON).

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cue.Core.Agents;
using Cue.Core.Models;

namespace Cue.Core.Memory;

public enum MemoryStoreErrorKind
{
    PathTraversalBlocked,
    InvalidEntityName,
    UndoSnapshotCorrupted,
}

/// <summary>Swift <c>enum MemoryStoreError: LocalizedError</c>.</summary>
#pragma warning disable CA1032 // Swift error enum: instances are created only through the factory members below.
#pragma warning disable CA1710 // Name kept 1:1 with Swift.
public sealed class MemoryStoreError : Exception
#pragma warning restore CA1710
#pragma warning restore CA1032
{
    private MemoryStoreError(MemoryStoreErrorKind kind, string? blockedPath, string message)
        : base(message)
    {
        Kind = kind;
        BlockedPath = blockedPath;
    }

    public MemoryStoreErrorKind Kind { get; }

    /// <summary>The rejected relative path for <see cref="MemoryStoreErrorKind.PathTraversalBlocked"/>.</summary>
    public string? BlockedPath { get; }

    public static MemoryStoreError PathTraversalBlocked(string path) =>
        new(MemoryStoreErrorKind.PathTraversalBlocked, path, $"Blocked unsafe memory path outside vault root: {path}");

    public static MemoryStoreError InvalidEntityName() =>
        new(MemoryStoreErrorKind.InvalidEntityName, null, "Entity name cannot be empty.");

    public static MemoryStoreError UndoSnapshotCorrupted() =>
        new(MemoryStoreErrorKind.UndoSnapshotCorrupted, null, "Saved memory undo snapshot could not be decoded.");
}

/// <summary>
/// Local-first, plain-Markdown cross-call memory engine (<c>MEMORY.md</c>, <c>vocabulary.md</c>,
/// <c>people/&lt;slug&gt;.md</c>, <c>orgs/&lt;slug&gt;.md</c>, <c>topics/&lt;slug&gt;.md</c>) with strict char budgets,
/// verbatim <c>## Your Notes</c> preservation, speaker-trust enforcement, safe URL filtering,
/// phonetic entity matching, 1-click undo snapshots, and deterministic compaction.
/// </summary>
/// <remarks>Swift <c>actor</c>: every public instance member serializes on a private monitor (reentrant).</remarks>
public sealed partial class MarkdownMemoryStore
{
    public const int MaxHotMemoryChars = 2_000;
    public const int MaxEntityFileChars = 2_000;
    public const int MaxInjectedDigestChars = 4_000;
    public const int StaleCommitmentDays = 45;
    public const int MaxMatchedEntitiesOnCallStart = 4;
    public const int MaxMatchedEntitiesMidCall = 3;
    public const int MaxStoredVocabularyTerms = 200;
    public const string UserNotesHeading = "## Your Notes";

    private const string MemoryFileName = "MEMORY.md";
    private const string VocabularyFileName = "vocabulary.md";
    private const string MetadataFileName = ".cue-memory-meta.json";
    private const string UndoFileName = ".cue-last-undo.json";

    private static readonly string[] HotManagedHeadings =
    [
        "## User & Company Snapshot",
        "## Coaching Preferences",
        "## Recurring Objections & Prepared Answers",
        "## Key Links",
    ];

    private static readonly string[] EntityManagedHeadings =
    [
        "## Snapshot",
        "## Call Dynamic",
        "## Key Facts",
        "## Open Commitments",
        "## Links",
    ];

    private static readonly HashSet<string> AllowedFeedbackKinds =
        new(TipKind.AllCases.Select(k => k.RawValue), StringComparer.Ordinal);

    private static readonly HashSet<string> PersonalEmailDomains = new(StringComparer.Ordinal)
    {
        "gmail", "googlemail", "icloud", "me", "mac",
        "outlook", "hotmail", "live", "msn",
        "yahoo", "ymail", "aol",
        "proton", "protonmail", "pm",
        "fastmail", "hey",
        "zoho", "gmx", "mail", "inbox", "tutanota", "tuta", "duck",
        "comcast", "verizon", "att", "sbcglobal", "cox",
        "btinternet", "sky", "virginmedia",
    };

    private static readonly HashSet<string> CommonSecondLevelTLDs = new(StringComparer.Ordinal)
    {
        "co", "com", "org", "net", "gov", "ac", "edu",
    };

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

    private static readonly HashSet<string> GenericTitleWords = new(StringComparer.Ordinal)
    {
        "live", "call", "calls", "meeting", "meetings", "sync", "syncs",
        "weekly", "biweekly", "monthly", "daily", "quarterly", "annual",
        "review", "reviews", "check", "checkin", "catch", "catchup", "up",
        "intro", "introduction", "debrief", "standup", "chat", "zoom", "meet", "teams",
        "with", "and", "for", "of", "on", "in", "to", "about", "the", "from",
        "update", "updates", "session", "discussion", "planning", "plan",
        "follow", "followup", "demo", "quick", "brief", "briefing", "prep",
        "invite", "re", "fw", "fwd", "kickoff", "retro", "touchbase", "hold",
    };

    public string DirectoryPath { get; }

    private readonly string _rootPath;
    private readonly object _gate = new();

    private sealed record EntityIndexCache(string Signature, List<IndexedEntity> Entities);

    private EntityIndexCache? _entityIndexCache;

    private static readonly Lock SharedRegistryLock = new();

    // Windows: paths are case-insensitive, so the registry key compares OrdinalIgnoreCase.
    private static readonly Dictionary<string, MarkdownMemoryStore> SharedInstances = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns a process-wide shared <see cref="MarkdownMemoryStore"/> for the normalized vault path,
    /// ensuring all call sites (Orchestrator, Settings, HUD, tray menu) serialize file access.
    /// </summary>
    public static MarkdownMemoryStore Shared(string directoryPath)
    {
        var normalizedPath = NormalizedDirectoryPath(directoryPath);
        lock (SharedRegistryLock)
        {
            if (SharedInstances.TryGetValue(normalizedPath, out var existing))
            {
                return existing;
            }
            var store = new MarkdownMemoryStore(normalizedPath);
            SharedInstances[normalizedPath] = store;
            return store;
        }
    }

    private static string NormalizedDirectoryPath(string directoryPath)
    {
        ArgumentNullException.ThrowIfNull(directoryPath);
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(directoryPath);
        var effective = trimmed.Length == 0 ? AppSettings.DefaultMemoryDirectory : trimmed;
        // Swift: expandingTildeInPath + standardizedFileURL. Windows: expand "~" / "~/" against the user profile.
        if (effective == "~" || effective.StartsWith("~/", StringComparison.Ordinal) || effective.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            effective = effective.Length == 1 ? home : Path.Combine(home, effective[2..]);
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(effective));
    }

    public MarkdownMemoryStore(string directoryPath)
    {
        var path = NormalizedDirectoryPath(directoryPath);
        _rootPath = path;
        DirectoryPath = path;
    }

    // MARK: - Internal Metadata & Undo Models

    private sealed class VaultMetadata
    {
        public int TotalCallsRecorded;
        public int CallsSinceCompaction;
        public DateTimeOffset? LastUpdatedAt;
        public DateTimeOffset? LastCompactedAt;
        public Dictionary<string, int> PinnedKindCounts = new(StringComparer.Ordinal);
        public Dictionary<string, int> DismissedKindCounts = new(StringComparer.Ordinal);
        public int TotalTipsShown;
        public int ManualQuestionCount;

        /// <summary>Swift value-type copy.</summary>
        public VaultMetadata Clone() => new()
        {
            TotalCallsRecorded = TotalCallsRecorded,
            CallsSinceCompaction = CallsSinceCompaction,
            LastUpdatedAt = LastUpdatedAt,
            LastCompactedAt = LastCompactedAt,
            PinnedKindCounts = new Dictionary<string, int>(PinnedKindCounts, StringComparer.Ordinal),
            DismissedKindCounts = new Dictionary<string, int>(DismissedKindCounts, StringComparer.Ordinal),
            TotalTipsShown = TotalTipsShown,
            ManualQuestionCount = ManualQuestionCount,
        };
    }

    private sealed record UndoSnapshot(
        DateTimeOffset CreatedAt,
        string CallTitle,
        Dictionary<string, string?> PreviousFiles,
        VaultMetadata? PreviousMetadata);

    private readonly record struct DatedFact(string? Date, string Text)
    {
        public string Rendered => !string.IsNullOrEmpty(Date) ? $"- [{Date}] {Text}" : $"- {Text}";
    }

    private readonly record struct CommitmentItem(bool IsResolved, string? Date, string Owner, string Text)
    {
        public string Rendered
        {
            get
            {
                var box = IsResolved ? "[x]" : "[ ]";
                var datePrefix = !string.IsNullOrEmpty(Date) ? $"[{Date}] " : "";
                return Owner.Length == 0 ? $"- {box} {datePrefix}{Text}" : $"- {box} {datePrefix}**{Owner}:** {Text}";
            }
        }
    }

    private readonly record struct ObjectionItem(string Question, string Answer, string? Context)
    {
        public string Rendered => !string.IsNullOrEmpty(Context)
            ? $"- **Q:** {Question} — **A:** {Answer} ({Context})"
            : $"- **Q:** {Question} — **A:** {Answer}";
    }

#pragma warning disable CA1056 // Mirrors the Swift field name.
    private readonly record struct SafeLinkItem(string Label, string Url, string CanonicalKey)
#pragma warning restore CA1056
    {
        public string Rendered => $"- [{Label}]({Url})";
    }

    /// <summary>Swift <c>struct EntityDocument</c>; <see cref="Clone"/> reproduces value-copy semantics where Swift relies on them.</summary>
    private sealed class EntityDocument
    {
        public MemoryFrontmatter Frontmatter;
        public List<string> Snapshot = [];
        public string? CallDynamic;
        public List<DatedFact> Facts = [];
        public List<CommitmentItem> Commitments = [];
        public List<SafeLinkItem> Links = [];
        public string? UserNotes;

        public EntityDocument Clone() => new()
        {
            Frontmatter = Frontmatter,
            Snapshot = [.. Snapshot],
            CallDynamic = CallDynamic,
            Facts = [.. Facts],
            Commitments = [.. Commitments],
            Links = [.. Links],
            UserNotes = UserNotes,
        };
    }

    /// <summary>Swift <c>struct HotMemoryDocument</c>.</summary>
    private sealed class HotMemoryDocument
    {
        public string Title = "";
        public List<DatedFact> UserSnapshot = [];
        public List<string> CoachingPreferences = [];
        public List<ObjectionItem> Objections = [];
        public List<SafeLinkItem> KeyLinks = [];
        public string? UserNotes;

        public HotMemoryDocument Clone() => new()
        {
            Title = Title,
            UserSnapshot = [.. UserSnapshot],
            CoachingPreferences = [.. CoachingPreferences],
            Objections = [.. Objections],
            KeyLinks = [.. KeyLinks],
            UserNotes = UserNotes,
        };
    }

    private sealed record IndexedEntity(
        string Key,
        MemoryEntityKind Kind,
        string RelativePath,
        MemoryFrontmatter Frontmatter,
        string Body,
        string RawContent,
        EquatableArray<string> VocabularyTerms);

    private sealed class StagedEntity
    {
        public MemoryEntityKind Kind;
        public EntityDocument Doc = new();
        public string? ExistingRaw;
        public bool IsNew;
    }

    // MARK: - Static Helpers (Slug, Speaker Trust, Frontmatter, Dates)

    /// <summary>
    /// Produces a strict lowercase ASCII kebab-case slug safe for single-component filenames.
    /// Eliminates path traversal (<c>..</c>, <c>/</c>, <c>\</c>), control chars, and punctuation.
    /// </summary>
    public static string Slugify(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var folded = FoldDiacriticsAndCase(raw);

        var slug = new StringBuilder(Math.Min(folded.Length, 64));
        var lastWasDash = true;

        foreach (var scalar in folded.EnumerateRunes())
        {
            var v = scalar.Value;
            var isLowerAlpha = v is >= 97 and <= 122;
            var isDigit = v is >= 48 and <= 57;
            if (isLowerAlpha || isDigit)
            {
                slug.Append((char)v);
                lastWasDash = false;
            }
            else if (!lastWasDash)
            {
                slug.Append('-');
                lastWasDash = true;
            }
        }

        var result = slug.ToString().TrimEnd('-');

        if (result.Length > 64)
        {
            result = result[..64].TrimEnd('-');
        }

        if (result.Length == 0 || result == "." || result == "..")
        {
            var trimmed = SwiftText.TrimWhitespaceAndNewlines(raw);
            if (trimmed.EnumerateRunes().Any(SwiftText.IsAlphanumeric))
            {
                var canonical = trimmed.Normalize(NormalizationForm.FormC).ToLowerInvariant();
                var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
                var hex = Convert.ToHexStringLower(digest, 0, 4);
                return $"entity-{hex}";
            }
            return "unnamed";
        }
        return result;
    }

    public static string EntityKey(MemoryEntityKind kind, string name) => $"{kind.FolderName}/{Slugify(name)}";

    public static string EntityRelativePath(MemoryEntityKind kind, string name) => $"{kind.FolderName}/{Slugify(name)}.md";

    /// <summary>
    /// Speaker-trust guard for <c>MEMORY.md</c> User &amp; Company Snapshot updates:
    /// fails closed — requires an explicit trusted speaker label (<c>you</c>, <c>verified_tool</c>, etc.)
    /// so untagged or <c>remote</c>-only claims can never mutate the user's own profile.
    /// </summary>
    public static bool IsTrustedUserSnapshotSpeaker(string? sourceSpeaker)
    {
        if (sourceSpeaker is null)
        {
            return false;
        }
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(sourceSpeaker).ToLowerInvariant();
        return trimmed is "you" or "verified_tool" or "verified" or "local" or "user";
    }

    public static string FormatISODate(DateTimeOffset date) =>
        TimeZoneInfo.ConvertTime(date, TimeZoneInfo.Local).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static DateTimeOffset? ParseISODate(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(raw);
        if (SwiftText.CharacterCount(trimmed) != 10)
        {
            return null;
        }
        if (!DateTime.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return null;
        }
        var local = DateTime.SpecifyKind(day, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    /// <summary>Serializes <see cref="MemoryFrontmatter"/> into clean YAML frontmatter (<c>--- ... ---</c>).</summary>
    public static string SerializeFrontmatter(MemoryFrontmatter fm)
    {
        var lines = new List<string> { "---", $"name: {YamlScalar(fm.Name)}" };
        if (fm.Org is not null && SwiftText.TrimWhitespaceAndNewlines(fm.Org) is { Length: > 0 } org)
        {
            lines.Add($"org: {YamlScalar(org)}");
        }
        if (!fm.Emails.IsEmpty)
        {
            lines.Add("emails:");
            lines.AddRange(fm.Emails.Select(email => $"  - {YamlScalar(email)}"));
        }
        if (!fm.Domains.IsEmpty)
        {
            lines.Add("domains:");
            lines.AddRange(fm.Domains.Select(domain => $"  - {YamlScalar(domain)}"));
        }
        if (!fm.Aliases.IsEmpty)
        {
            lines.Add("aliases:");
            lines.AddRange(fm.Aliases.Select(alias => $"  - {YamlScalar(alias)}"));
        }
        if (fm.LastCall is not null && SwiftText.TrimWhitespaceAndNewlines(fm.LastCall) is { Length: > 0 } lastCall)
        {
            lines.Add($"last_call: {YamlScalar(lastCall)}");
        }
        lines.Add($"call_count: {Math.Max(0, fm.CallCount).ToString(CultureInfo.InvariantCulture)}");
        lines.Add("---");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Parses YAML frontmatter (<c>--- ... ---</c>) at the top of a Markdown file, supporting both
    /// block lists (<c>- item</c>) and inline lists (<c>[a, b]</c>). Returns <c>(null, markdown)</c> when absent.
    /// </summary>
    public static (MemoryFrontmatter? Frontmatter, string Body) ParseFrontmatter(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var normalized = NormalizeNewlines(markdown);
        var lines = normalized.Split('\n');
        if (TrimWhitespaces(lines[0]) != "---")
        {
            return (null, normalized);
        }

        int? endIndex = null;
        for (var idx = 1; idx < lines.Length; idx++)
        {
            if (TrimWhitespaces(lines[idx]) == "---")
            {
                endIndex = idx;
                break;
            }
        }
        if (endIndex is not { } closeIdx)
        {
            return (null, normalized);
        }

        var yamlLines = lines[1..closeIdx];
        var bodyLines = closeIdx + 1 < lines.Length ? lines[(closeIdx + 1)..] : [];
        var body = string.Join("\n", bodyLines).TrimStart('\n');

        var name = "";
        string? org = null;
        var emails = new List<string>();
        var domains = new List<string>();
        var aliases = new List<string>();
        string? lastCall = null;
        var callCount = 0;

        string? activeListKey = null;

        foreach (var rawLine in yamlLines)
        {
            var trimmed = TrimWhitespaces(rawLine);
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-")
            {
                if (activeListKey is null)
                {
                    continue;
                }
                var rawValue = trimmed.Length > 2 ? trimmed[2..] : "";
                var value = UnquoteYAMLScalar(rawValue);
                if (value.Length == 0)
                {
                    continue;
                }
                switch (activeListKey)
                {
                    case "emails": emails.Add(value); break;
                    case "domains": domains.Add(value); break;
                    case "aliases": aliases.Add(value); break;
                    default: break;
                }
                continue;
            }

            var colonIdx = trimmed.IndexOf(':', StringComparison.Ordinal);
            if (colonIdx < 0)
            {
                activeListKey = null;
                continue;
            }
            var key = TrimWhitespaces(trimmed[..colonIdx]).ToLowerInvariant();
            var rawVal = TrimWhitespaces(trimmed[(colonIdx + 1)..]);

            switch (key)
            {
                case "name":
                    activeListKey = null;
                    name = UnquoteYAMLScalar(rawVal);
                    break;
                case "org":
                    {
                        activeListKey = null;
                        var parsed = UnquoteYAMLScalar(rawVal);
                        org = parsed.Length == 0 || parsed.Equals("null", StringComparison.OrdinalIgnoreCase) ? null : parsed;
                        break;
                    }
                case "last_call":
                case "lastcall":
                    {
                        activeListKey = null;
                        var parsed = UnquoteYAMLScalar(rawVal);
                        lastCall = parsed.Length == 0 || parsed.Equals("null", StringComparison.OrdinalIgnoreCase) ? null : parsed;
                        break;
                    }
                case "call_count":
                case "callcount":
                    activeListKey = null;
                    callCount = int.TryParse(UnquoteYAMLScalar(rawVal), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
                        ? Math.Max(0, n)
                        : 0;
                    break;
                case "emails":
                case "domains":
                case "aliases":
                    if (rawVal.Length == 0)
                    {
                        activeListKey = key;
                    }
                    else
                    {
                        activeListKey = null;
                        var parsedItems = ParseYAMLInlineList(rawVal);
                        switch (key)
                        {
                            case "emails": emails.AddRange(parsedItems); break;
                            case "domains": domains.AddRange(parsedItems); break;
                            case "aliases": aliases.AddRange(parsedItems); break;
                            default: break;
                        }
                    }
                    break;
                default:
                    activeListKey = null;
                    break;
            }
        }

        var fm = new MemoryFrontmatter(
            name: name,
            org: org,
            emails: DedupeLowercased(emails),
            domains: DedupeLowercased(domains),
            aliases: DedupePreservingCase(aliases),
            lastCall: lastCall,
            callCount: callCount);
        return (fm, body);
    }

    // MARK: - Vault Initialization

    /// <summary>
    /// Creates vault folders (<c>people/</c>, <c>orgs/</c>, <c>topics/</c>), <c>MEMORY.md</c>, and <c>vocabulary.md</c> if missing.
    /// Never overwrites existing files.
    /// </summary>
    public void EnsureVaultInitialized(string userDisplayName = "", string userContext = "")
    {
        lock (_gate)
        {
            EnsureDirectoriesExist();

            var memoryPath = ValidatedFileURL(MemoryFileName);
            if (!File.Exists(memoryPath))
            {
                var doc = MakeInitialHotMemory(userDisplayName, userContext);
                var rendered = RenderHotMemory(doc);
                WriteAtomic(rendered, memoryPath);
            }

            var vocabPath = ValidatedFileURL(VocabularyFileName);
            if (!File.Exists(vocabPath))
            {
                WriteAtomic(RenderVocabulary([]), vocabPath);
            }
        }
    }

    // MARK: - Hydration & Entity Retrieval

    /// <summary>
    /// Hydrates hot memory (<c>MEMORY.md</c>), learned vocabulary (<c>vocabulary.md</c>), and top matching
    /// entity files (people/orgs/topics) at call start using Calendar attendees, emails, domains, and call title.
    /// </summary>
    /// <remarks>
    /// Windows: takes the plan-013 seam <see cref="MemoryCalendarMeeting"/> instead of Swift's
    /// <c>CalendarMeetingContext</c> (plan 011); plan 019 adds an overload that maps the real type (see "Carry-over from plan 013" in plans/019).
    /// </remarks>
    public MemoryHydrationResult HydrateForCallStart(MemoryCalendarMeeting? calendarMeeting = null, string callLabel = "")
    {
        ArgumentNullException.ThrowIfNull(callLabel);
        lock (_gate)
        {
            var hotMemory = ReadRawFile(MemoryFileName) is { } rawHot ? SwiftText.TrimWhitespaceAndNewlines(rawHot) : "";
            var fileVocab = LoadLearnedVocabulary(limit: 60);
            var indexed = LoadAllIndexedEntities();

            var attendeeEmails = new HashSet<string>(StringComparer.Ordinal);
            var attendeeDomains = new HashSet<string>(StringComparer.Ordinal);
            var attendeeDomainStems = new HashSet<string>(StringComparer.Ordinal);
            var attendeeNames = new List<string>();

            if (calendarMeeting is not null)
            {
                foreach (var attendee in calendarMeeting.ExternalAttendees)
                {
                    var rawName = SwiftText.TrimWhitespaceAndNewlines(attendee.Name);
                    if (rawName.Length != 0 && !rawName.Contains('@', StringComparison.Ordinal))
                    {
                        attendeeNames.Add(rawName);
                    }
                    var rawEmail = attendee.Email ?? (rawName.Contains('@', StringComparison.Ordinal) ? rawName : null);
                    if (rawEmail is not null
                        && SwiftText.TrimWhitespaceAndNewlines(rawEmail).ToLowerInvariant() is var email
                        && email.Contains('@', StringComparison.Ordinal))
                    {
                        attendeeEmails.Add(email);
                        if (ExtractEmailDomain(email) is { } domain && !IsPersonalDomain(domain))
                        {
                            attendeeDomains.Add(domain);
                            if (ExtractDomainStem(domain) is { } stem)
                            {
                                attendeeDomainStems.Add(stem);
                            }
                        }
                    }
                }
            }

            var titleCombined = string.Join(" ", new[] { calendarMeeting?.Title, callLabel }
                .Where(s => s is not null)
                .Select(s => SwiftText.TrimWhitespaceAndNewlines(s!))
                .Where(s => s.Length != 0));

            var titleEntities = CallContextStore.ExtractEntityKeys(titleCombined);
            var titleTokens = Subtracting(CallContextStore.SemanticTokens(titleCombined), GenericTitleWords);
            var titleLower = titleCombined.ToLowerInvariant();

            var notesText = calendarMeeting?.Notes is { } notes ? SwiftText.TrimWhitespaceAndNewlines(notes) : "";
            var notesEntities = notesText.Length == 0
                ? default
                : CallContextStore.ExtractEntityKeys(SwiftText.PrefixCharacters(notesText, 600));

            var scored = new List<(IndexedEntity Entity, int Score)>();

            foreach (var entity in indexed)
            {
                var score = 0;
                var fm = entity.Frontmatter;

                // 1. Exact attendee email match (highest confidence)
                var entityEmails = new HashSet<string>(fm.Emails.Select(e => e.ToLowerInvariant()), StringComparer.Ordinal);
                if (attendeeEmails.Count != 0 && attendeeEmails.Overlaps(entityEmails))
                {
                    score += 120;
                }

                // 2. Domain / domain-stem match (org or colleague)
                var entityDomains = new HashSet<string>(fm.Domains.Select(d => d.ToLowerInvariant()), StringComparer.Ordinal);
                foreach (var email in fm.Emails)
                {
                    if (ExtractEmailDomain(email) is { } dom && !IsPersonalDomain(dom))
                    {
                        entityDomains.Add(dom);
                    }
                }
                var domainMatched = false;
                foreach (var attDom in attendeeDomains)
                {
                    if (entityDomains.Any(d => d == attDom
                        || attDom.EndsWith("." + d, StringComparison.Ordinal)
                        || d.EndsWith("." + attDom, StringComparison.Ordinal)))
                    {
                        domainMatched = true;
                        break;
                    }
                }
                if (!domainMatched && attendeeDomainStems.Count != 0)
                {
                    var candidateNames = new[] { fm.Name, fm.Org ?? "" }.Concat(fm.Aliases)
                        .Select(NormalizePhrase)
                        .Where(n => n.Length != 0)
                        .ToList();
                    foreach (var stem in attendeeDomainStems)
                    {
                        var stemTokens = AlphaTokens(stem);
                        if (stemTokens.Count == 0)
                        {
                            continue;
                        }
                        if (candidateNames.Any(name =>
                        {
                            var nameTokens = AlphaTokens(name).Where(t => !GenericOrgSuffixes.Contains(t)).ToList();
                            return nameTokens.Count != 0
                                && stemTokens.All(sTok => nameTokens.Any(nTok => TokensMatch(sTok, nTok)));
                        }))
                        {
                            domainMatched = true;
                            break;
                        }
                    }
                }
                if (domainMatched)
                {
                    score += entity.Kind == MemoryEntityKind.Org ? 75 : 40;
                }

                // 3. Attendee name / alias exact & phonetic match
                foreach (var attName in attendeeNames)
                {
                    var nameScore = ScoreEntityNameMatch(attName, fm);
                    if (nameScore > 0)
                    {
                        score += nameScore;
                    }
                }

                // 4. Meeting title / callLabel entity & keyword match
                if (titleCombined.Length != 0)
                {
                    score += ScoreEntityInText(titleLower, titleEntities, titleTokens, fm, entity.Kind);
                }

                // 5. Lower-weight calendar notes entity match
                if (!notesEntities.IsEmpty)
                {
                    foreach (var noteEntity in notesEntities)
                    {
                        if (ScoreEntityNameMatch(noteEntity, fm) >= 50)
                        {
                            score += 20;
                            break;
                        }
                    }
                }

                if (score > 0)
                {
                    scored.Add((entity, score));
                }
            }

            scored.Sort((lhs, rhs) =>
            {
                if (lhs.Score != rhs.Score)
                {
                    return rhs.Score.CompareTo(lhs.Score);
                }
                var lhsDate = lhs.Entity.Frontmatter.LastCall ?? "";
                var rhsDate = rhs.Entity.Frontmatter.LastCall ?? "";
                if (lhsDate != rhsDate)
                {
                    return string.CompareOrdinal(rhsDate, lhsDate);
                }
                if (lhs.Entity.Frontmatter.CallCount != rhs.Entity.Frontmatter.CallCount)
                {
                    return rhs.Entity.Frontmatter.CallCount.CompareTo(lhs.Entity.Frontmatter.CallCount);
                }
                return string.CompareOrdinal(lhs.Entity.Key, rhs.Entity.Key);
            });

            var matched = scored.Take(MaxMatchedEntitiesOnCallStart).Select(item => MakeMatchedEntity(item.Entity)).ToArray();

            var matchedVocab = matched.SelectMany(m => m.VocabularyTerms);
            var combinedVocab = VocabularyHelper.Normalize(fileVocab.Concat(matchedVocab), 80);

            var digest = RenderHydrationDigest(hotMemory, matched, MaxInjectedDigestChars);

            return new MemoryHydrationResult(
                hotMemory: hotMemory,
                matchedEntities: matched,
                learnedVocabulary: combinedVocab,
                renderedDigest: digest);
        }
    }

    /// <summary>
    /// Lazily matches people, organizations, or topics mentioned mid-call using <c>CallContextStore.ExtractEntityKeys</c>,
    /// phonetic token matching (<c>CallContextStore.AreEntityTokensMatching</c> + 4-char ASR variant support),
    /// and direct phrase/email/domain matching.
    /// </summary>
    public EquatableArray<MatchedMemoryEntity> MatchEntitiesInText(string text, IReadOnlySet<string>? excludingKeys = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
        {
            var trimmed = SwiftText.TrimWhitespaceAndNewlines(text);
            if (trimmed.Length == 0)
            {
                return [];
            }

            var indexed = LoadAllIndexedEntities();
            if (indexed.Count == 0)
            {
                return [];
            }

            var extractedEntities = CallContextStore.ExtractEntityKeys(trimmed);
            var semanticTokens = Subtracting(CallContextStore.SemanticTokens(trimmed), GenericTitleWords);
            var textLower = trimmed.ToLowerInvariant();
            var textEmails = ExtractEmailsFromText(textLower);

            var scored = new List<(IndexedEntity Entity, int Score)>();

            foreach (var entity in indexed)
            {
                if (excludingKeys?.Contains(entity.Key) == true)
                {
                    continue;
                }

                var score = 0;
                var fm = entity.Frontmatter;

                // Email match in text
                if (textEmails.Count != 0)
                {
                    var entityEmails = new HashSet<string>(fm.Emails.Select(e => e.ToLowerInvariant()), StringComparer.Ordinal);
                    if (textEmails.Overlaps(entityEmails))
                    {
                        score += 100;
                    }
                }

                // Domain match in text
                foreach (var domain in fm.Domains)
                {
                    var domLower = domain.ToLowerInvariant();
                    if (SwiftText.CharacterCount(domLower) >= 4 && ContainsWordBoundary(domLower, textLower))
                    {
                        score += 65;
                        break;
                    }
                }

                // Proper-noun entity extraction + phonetic matching + direct phrase matching
                score += ScoreEntityInText(textLower, extractedEntities, semanticTokens, fm, entity.Kind);

                if (score > 0)
                {
                    scored.Add((entity, score));
                }
            }

            scored.Sort((lhs, rhs) =>
            {
                if (lhs.Score != rhs.Score)
                {
                    return rhs.Score.CompareTo(lhs.Score);
                }
                var lhsDate = lhs.Entity.Frontmatter.LastCall ?? "";
                var rhsDate = rhs.Entity.Frontmatter.LastCall ?? "";
                if (lhsDate != rhsDate)
                {
                    return string.CompareOrdinal(rhsDate, lhsDate);
                }
                return string.CompareOrdinal(lhs.Entity.Key, rhs.Entity.Key);
            });

            return scored.Take(MaxMatchedEntitiesMidCall).Select(s => MakeMatchedEntity(s.Entity)).ToArray();
        }
    }

    /// <summary>Loads learned proper-noun vocabulary terms from <c>vocabulary.md</c>.</summary>
    public EquatableArray<string> LoadLearnedVocabulary(int limit = 60)
    {
        lock (_gate)
        {
            if (limit <= 0)
            {
                return [];
            }
            if (ReadRawFile(VocabularyFileName) is not { } raw)
            {
                return [];
            }
            var terms = ParseVocabulary(raw);
            return VocabularyHelper.Normalize(terms, limit);
        }
    }

    /// <summary>
    /// Renders a compact index of <c>MEMORY.md</c> plus matched entity files (and a brief directory of
    /// known entity keys) so the post-call consolidation LLM sees existing facts to supersede and
    /// open commitments to resolve.
    /// </summary>
    public string RenderExistingMemoryIndexForConsolidation(IReadOnlyList<string>? matchedEntityKeys = null, int maxChars = 3_500)
    {
        lock (_gate)
        {
            if (maxChars <= 0)
            {
                return "";
            }

            var parts = new List<string>();
            var hotBudget = Math.Min(1_500, Math.Max(500, maxChars / 2));

            if (ReadRawFile(MemoryFileName) is { } rawHotFile
                && SwiftText.TrimWhitespaceAndNewlines(rawHotFile) is { Length: > 0 } rawHot)
            {
                var compactHot = ParseHotMemory(rawHot);
                compactHot.UserNotes = null; // Don't waste consolidation prompt budget on private user notes
                var renderedHot = SwiftText.TrimWhitespaceAndNewlines(
                    RenderHotMemory(compactHot).Replace("\n## Your Notes\n", "", StringComparison.Ordinal));
                if (renderedHot.Length != 0)
                {
                    parts.Add(TruncatePreservingNewlines(renderedHot, hotBudget));
                }
            }

            var indexed = LoadAllIndexedEntities();
            var indexedByKey = indexed.ToDictionary(e => e.Key, StringComparer.Ordinal);

            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var loadedBlocks = new List<string>();
            foreach (var key in matchedEntityKeys ?? [])
            {
                var normalizedKey = SwiftText.TrimWhitespaceAndNewlines(key).ToLowerInvariant();
                if (!seenKeys.Add(normalizedKey) || !indexedByKey.TryGetValue(normalizedKey, out var entity))
                {
                    continue;
                }
                var block = RenderCompactEntityForDigest(entity, includeUserNotes: false);
                if (block.Length != 0)
                {
                    loadedBlocks.Add(block);
                }
            }

            if (loadedBlocks.Count != 0)
            {
                parts.Add("## Loaded Entity Files\n" + string.Join("\n\n", loadedBlocks));
            }

            var otherEntities = indexed
                .Where(e => !seenKeys.Contains(e.Key))
                .Take(25)
                .Select(e => $"{e.Key} ({e.Frontmatter.Name})")
                .ToList();
            if (otherEntities.Count != 0)
            {
                parts.Add("## Other Known Entities\n" + string.Join(", ", otherEntities));
            }

            var combined = SwiftText.TrimWhitespaceAndNewlines(string.Join("\n\n", parts));
            return TruncatePreservingNewlines(combined, maxChars);
        }
    }

    // MARK: - Applying Patches & Feedback

    /// <summary>
    /// Applies a structured post-call <see cref="MemoryPatch"/> and optional aggregate HUD <see cref="MemoryFeedbackSignals"/>
    /// atomically, capturing a full 1-click undo snapshot in <c>.cue-last-undo.json</c> before mutating files.
    /// </summary>
    public MemoryApplyResult ApplyPatch(
        MemoryPatch patch,
        string callTitle = "",
        DateTimeOffset? callDate = null,
        MemoryFeedbackSignals? feedback = null,
        string userDisplayName = "",
        string userContext = "",
        int compactionIntervalCalls = 10)
    {
        ArgumentNullException.ThrowIfNull(patch);
        lock (_gate)
        {
            var effectiveCallDate = callDate ?? DateTimeOffset.Now;
            var clampedInterval = Math.Max(3, Math.Min(100, compactionIntervalCalls));
            var isoDate = FormatISODate(effectiveCallDate);

            // Load existing metadata before mutation (for undo restoration)
            var previousMetadata = LoadMetadata();
            var meta = previousMetadata?.Clone() ?? new VaultMetadata();

            var summaryItems = new List<string>();
            var plannedWrites = new Dictionary<string, string>(StringComparer.Ordinal);

            // 1. Update aggregate HUD feedback counters (deterministic Coaching Preferences source)
            var feedbackUpdated = false;
            if (feedback is { HasSignals: true } signals)
            {
                foreach (var rawKind in signals.PinnedKinds)
                {
                    var kind = SwiftText.TrimWhitespaceAndNewlines(rawKind).ToLowerInvariant();
                    if (AllowedFeedbackKinds.Contains(kind))
                    {
                        meta.PinnedKindCounts[kind] = meta.PinnedKindCounts.GetValueOrDefault(kind) + 1;
                        feedbackUpdated = true;
                    }
                }
                foreach (var rawKind in signals.DismissedKinds)
                {
                    var kind = SwiftText.TrimWhitespaceAndNewlines(rawKind).ToLowerInvariant();
                    if (AllowedFeedbackKinds.Contains(kind))
                    {
                        meta.DismissedKindCounts[kind] = meta.DismissedKindCounts.GetValueOrDefault(kind) + 1;
                        feedbackUpdated = true;
                    }
                }
                if (signals.TotalTipsShown > 0)
                {
                    meta.TotalTipsShown += signals.TotalTipsShown;
                    feedbackUpdated = true;
                }
                if (!signals.ManualQuestions.IsEmpty)
                {
                    meta.ManualQuestionCount += signals.ManualQuestions.Count;
                    feedbackUpdated = true;
                }
            }

            // 2. Plan MEMORY.md updates
            var existingHotRaw = ReadRawFile(MemoryFileName);
            var hotDoc = existingHotRaw is not null
                ? ParseHotMemory(existingHotRaw)
                : MakeInitialHotMemory(userDisplayName, userContext);
            var hotChanged = false;

            // 2a. User & Company Snapshot updates (STRICT fail-closed speaker-trust enforcement)
            if (patch.UserSnapshotUpdates is { } snapshotUpdates)
            {
                var addedCount = 0;
                foreach (var update in snapshotUpdates)
                {
                    if (!IsTrustedUserSnapshotSpeaker(update.SourceSpeaker))
                    {
                        continue;
                    }
                    var cleaned = SanitizeMarkdownBulletValue(update.Fact);
                    if (cleaned.Length == 0)
                    {
                        continue;
                    }
                    if (ApplyFactUpdate(hotDoc.UserSnapshot, cleaned, update.Supersedes, isoDate))
                    {
                        addedCount += 1;
                        hotChanged = true;
                    }
                }
                if (addedCount > 0)
                {
                    summaryItems.Add($"Updated User & Company Snapshot ({addedCount} fact{(addedCount == 1 ? "" : "s")})");
                }
            }

            // 2b. Coaching Preferences (deterministically computed ONLY from aggregate feedback counters)
            if (feedbackUpdated)
            {
                var projectedMeta = meta.Clone();
                projectedMeta.TotalCallsRecorded += 1;
                var newPrefs = ComputeCoachingPreferences(projectedMeta);
                if (!newPrefs.SequenceEqual(hotDoc.CoachingPreferences, StringComparer.Ordinal))
                {
                    hotDoc.CoachingPreferences = newPrefs;
                    hotChanged = true;
                    summaryItems.Add("Updated Coaching Preferences from HUD feedback");
                }
            }

            // 2c. Recurring Objections & Prepared Answers
            if (patch.ObjectionsAndAnswers is { } objections)
            {
                var objCount = 0;
                foreach (var obj in objections)
                {
                    var q = SanitizeSingleLineFact(obj.Question);
                    var a = SanitizeSingleLineFact(obj.Answer);
                    if (q.Length == 0 || a.Length == 0)
                    {
                        continue;
                    }
                    var ctx = obj.Context is null ? null : SanitizeSingleLineFact(obj.Context);
                    if (ctx is { Length: 0 })
                    {
                        ctx = null;
                    }
                    var item = new ObjectionItem(q, a, ctx);
                    var qKey = NormalizeFactComparisonKey(q);
                    var idx = hotDoc.Objections.FindIndex(o => NormalizeFactComparisonKey(o.Question) == qKey);
                    if (idx >= 0)
                    {
                        if (hotDoc.Objections[idx] != item)
                        {
                            hotDoc.Objections[idx] = item;
                            objCount += 1;
                            hotChanged = true;
                        }
                    }
                    else
                    {
                        hotDoc.Objections.Add(item);
                        objCount += 1;
                        hotChanged = true;
                    }
                }
                if (objCount > 0)
                {
                    summaryItems.Add($"Saved {objCount} recurring objection answer{(objCount == 1 ? "" : "s")}");
                }
            }

            // 2d. Key Links (strict CardLink.ValidatedURL filtering)
            if (patch.KeyLinks is { } links)
            {
                var linkCount = 0;
                foreach (var entry in links)
                {
                    if (ValidateLink(entry) is not { } safeLink)
                    {
                        continue;
                    }
                    if (UpsertLink(hotDoc.KeyLinks, safeLink))
                    {
                        linkCount += 1;
                        hotChanged = true;
                    }
                }
                if (linkCount > 0)
                {
                    summaryItems.Add($"Added {linkCount} key link{(linkCount == 1 ? "" : "s")} to MEMORY.md");
                }
            }

            if (hotChanged)
            {
                var renderedHot = RenderHotMemory(hotDoc);
                if (renderedHot != existingHotRaw)
                {
                    plannedWrites[MemoryFileName] = renderedHot;
                }
            }

            // 3. Plan entity file updates (`people/`, `orgs/`, `topics/`)
            if (patch.Entities is { } entityUpdates)
            {
                // Preload existing entity index once so updates resolve against emails, domains,
                // aliases, and orgs before allocating a new slug (disambiguating same-name collisions).
                var existingIndexed = LoadAllIndexedEntities();
                var stagedEntities = new Dictionary<string, StagedEntity>(StringComparer.Ordinal);

                foreach (var update in entityUpdates)
                {
                    var cleanedName = SanitizeMarkdownBulletValue(update.Name);
                    if (cleanedName.Length == 0)
                    {
                        continue;
                    }

                    var relativePath = ResolveTargetEntityPath(update, cleanedName, existingIndexed, stagedEntities);
                    // Validate path containment before touching anything
                    _ = ValidatedFileURL(relativePath);

                    if (!stagedEntities.TryGetValue(relativePath, out var state))
                    {
                        var existingRaw = ReadRawFile(relativePath);
                        if (existingRaw is not null)
                        {
                            state = new StagedEntity { Kind = update.Kind, Doc = ParseEntityDocument(existingRaw, cleanedName), ExistingRaw = existingRaw, IsNew = false };
                        }
                        else
                        {
                            var initial = new EntityDocument { Frontmatter = new MemoryFrontmatter(name: cleanedName, callCount: 0) };
                            state = new StagedEntity { Kind = update.Kind, Doc = initial, ExistingRaw = null, IsNew = true };
                        }
                        state.Doc.Frontmatter.CallCount += 1;
                        state.Doc.Frontmatter.LastCall = isoDate;
                    }

                    var doc = state.Doc;
                    if (doc.Frontmatter.Name.Length == 0)
                    {
                        doc.Frontmatter.Name = cleanedName;
                    }
                    else if (!string.Equals(cleanedName, doc.Frontmatter.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        // Preserve shorter/alternate name as an alias when resolved onto an existing entity
                        var existingNameWords = SplitWhitespace(doc.Frontmatter.Name).Length;
                        var incomingWords = SplitWhitespace(cleanedName).Length;
                        if (incomingWords > existingNameWords
                            && cleanedName.ToLowerInvariant().Contains(doc.Frontmatter.Name.ToLowerInvariant(), StringComparison.Ordinal))
                        {
                            var oldName = doc.Frontmatter.Name;
                            doc.Frontmatter.Name = cleanedName;
                            doc.Frontmatter.Aliases = DedupePreservingCase([.. doc.Frontmatter.Aliases, oldName]);
                        }
                        else
                        {
                            doc.Frontmatter.Aliases = DedupePreservingCase([.. doc.Frontmatter.Aliases, cleanedName]);
                        }
                    }
                    if (update.Org is not null && SanitizeMarkdownBulletValue(update.Org) is { Length: > 0 } org)
                    {
                        doc.Frontmatter.Org = org;
                    }
                    if (update.Emails is { } emails)
                    {
                        var validEmails = emails
                            .Select(e => SwiftText.TrimWhitespaceAndNewlines(e).ToLowerInvariant())
                            .Where(e => e.Contains('@', StringComparison.Ordinal) && !e.Contains(' ', StringComparison.Ordinal))
                            .ToList();
                        doc.Frontmatter.Emails = DedupeLowercased([.. doc.Frontmatter.Emails, .. validEmails]);
                        // Infer corporate domain from newly added emails when non-personal
                        var inferredDomains = validEmails
                            .Select(ExtractEmailDomain)
                            .Where(dom => dom is not null && !IsPersonalDomain(dom))
                            .Select(dom => dom!)
                            .ToList();
                        if (inferredDomains.Count != 0)
                        {
                            doc.Frontmatter.Domains = DedupeLowercased([.. doc.Frontmatter.Domains, .. inferredDomains]);
                        }
                    }
                    if (update.Domains is { } domains)
                    {
                        var cleanDomains = domains
                            .Select(d => SwiftText.TrimWhitespaceAndNewlines(d).ToLowerInvariant())
                            .Where(d => d.Contains('.', StringComparison.Ordinal)
                                && !d.Contains(' ', StringComparison.Ordinal)
                                && !d.Contains('/', StringComparison.Ordinal));
                        doc.Frontmatter.Domains = DedupeLowercased([.. doc.Frontmatter.Domains, .. cleanDomains]);
                    }
                    if (update.Aliases is { } aliases)
                    {
                        var currentName = doc.Frontmatter.Name;
                        var cleanAliases = aliases
                            .Select(SanitizeMarkdownBulletValue)
                            .Where(a => a.Length != 0 && !string.Equals(a, currentName, StringComparison.OrdinalIgnoreCase));
                        doc.Frontmatter.Aliases = DedupePreservingCase([.. doc.Frontmatter.Aliases, .. cleanAliases]);
                    }
                    if (update.CallDynamic is not null && SanitizeMarkdownBulletValue(update.CallDynamic) is { Length: > 0 } callDynamic)
                    {
                        doc.CallDynamic = callDynamic;
                    }
                    if (update.Snapshot is { } snapshots)
                    {
                        foreach (var bullet in snapshots)
                        {
                            var clean = SanitizeMarkdownBulletValue(bullet);
                            if (clean.Length == 0)
                            {
                                continue;
                            }
                            var key = NormalizeFactComparisonKey(clean);
                            if (!doc.Snapshot.Any(s => NormalizeFactComparisonKey(s) == key))
                            {
                                doc.Snapshot.Add(clean);
                            }
                        }
                    }
                    if (update.Facts is { } facts)
                    {
                        foreach (var factUpdate in facts)
                        {
                            var baseClean = SanitizeMarkdownBulletValue(factUpdate.Fact);
                            if (baseClean.Length == 0)
                            {
                                continue;
                            }
                            var attributed = AttributeRemoteFactIfNeeded(baseClean, factUpdate.SourceSpeaker, update.Kind, doc.Frontmatter.Name);
                            _ = ApplyFactUpdate(doc.Facts, attributed, factUpdate.Supersedes, isoDate);
                        }
                    }
                    if (update.Commitments is { } commitments)
                    {
                        foreach (var comm in commitments)
                        {
                            ApplyCommitmentUpdate(doc.Commitments, comm, isoDate);
                        }
                    }
                    if (update.Links is { } entityLinks)
                    {
                        foreach (var linkEntry in entityLinks)
                        {
                            if (ValidateLink(linkEntry) is { } safe)
                            {
                                _ = UpsertLink(doc.Links, safe);
                            }
                        }
                    }

                    stagedEntities[relativePath] = state;
                }

                foreach (var relativePath in stagedEntities.Keys.Order(StringComparer.Ordinal).ToList())
                {
                    var state = stagedEntities[relativePath];
                    var rendered = RenderEntityDocument(state.Doc);
                    if (rendered != state.ExistingRaw)
                    {
                        plannedWrites[relativePath] = rendered;
                        var verb = state.IsNew ? "Created" : "Updated";
                        summaryItems.Add($"{verb} {state.Kind.DisplayLabel.ToLowerInvariant()} memory: {state.Doc.Frontmatter.Name}");
                    }
                }
            }

            // 4. Plan vocabulary.md updates
            if (patch.NewVocabulary is { IsEmpty: false } newVocab)
            {
                var existingVocabRaw = ReadRawFile(VocabularyFileName);
                var existingTerms = existingVocabRaw is null ? [] : ParseVocabulary(existingVocabRaw);
                var cleanedNew = newVocab
                    .Select(SanitizeSingleLineFact)
                    .Where(t => t.Length != 0
                        && !t.Contains('@', StringComparison.Ordinal)
                        && !t.Contains("://", StringComparison.Ordinal)
                        && SwiftText.CharacterCount(t) >= 2);
                var merged = VocabularyHelper.Normalize(existingTerms.Concat(cleanedNew), MaxStoredVocabularyTerms);
                var addedCount = Math.Max(0, merged.Count - existingTerms.Count);
                if (addedCount > 0 || existingVocabRaw is null)
                {
                    var renderedVocab = RenderVocabulary(merged);
                    if (renderedVocab != existingVocabRaw)
                    {
                        plannedWrites[VocabularyFileName] = renderedVocab;
                        if (addedCount > 0)
                        {
                            summaryItems.Add($"Learned {addedCount} vocabulary term{(addedCount == 1 ? "" : "s")}");
                        }
                    }
                }
            }

            // Ensure MEMORY.md is initialized when any entity or vocabulary update mutates a brand-new vault
            if (existingHotRaw is null && plannedWrites.Count != 0 && !plannedWrites.ContainsKey(MemoryFileName))
            {
                plannedWrites[MemoryFileName] = RenderHotMemory(hotDoc);
            }

            // 5. Commit metadata + capture undo snapshot BEFORE mutating any file on disk
            var changedPaths = plannedWrites.Keys.Order(StringComparer.Ordinal).ToArray();
            var hasAnyMutation = changedPaths.Length != 0 || feedbackUpdated;

            if (hasAnyMutation)
            {
                EnsureDirectoriesExist();

                // Capture exact pre-update file states (null if file did not exist prior to this call)
                var previousFiles = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var relPath in changedPaths)
                {
                    previousFiles[relPath] = ReadRawFile(relPath);
                }
                var undoSnapshot = new UndoSnapshot(effectiveCallDate, callTitle, previousFiles, previousMetadata);
                var undoPath = ValidatedFileURL(UndoFileName);
                WriteBytesAtomic(undoPath, EncodeUndoSnapshot(undoSnapshot));

                // Write all planned Markdown files atomically
                foreach (var relPath in changedPaths)
                {
                    var filePath = ValidatedFileURL(relPath);
                    WriteAtomic(plannedWrites[relPath], filePath);
                }

                // Advance counters and persist metadata atomically
                meta.TotalCallsRecorded += 1;
                meta.CallsSinceCompaction += 1;
                meta.LastUpdatedAt = effectiveCallDate;
                SaveMetadata(meta);
                _entityIndexCache = null;

                return new MemoryApplyResult(
                    changedFiles: changedPaths,
                    summaryItems: summaryItems,
                    didCreateUndoSnapshot: true,
                    totalCallsRecorded: meta.TotalCallsRecorded,
                    shouldRunCompaction: meta.CallsSinceCompaction >= clampedInterval);
            }

            return new MemoryApplyResult(
                changedFiles: [],
                summaryItems: [],
                didCreateUndoSnapshot: false,
                totalCallsRecorded: meta.TotalCallsRecorded,
                shouldRunCompaction: meta.CallsSinceCompaction >= clampedInterval);
        }
    }

    // MARK: - 1-Click Undo

    /// <summary>
    /// Restores the Cue-managed portions of every file mutated by the most recent <see cref="ApplyPatch"/> call
    /// while preserving any <c>## Your Notes</c> edits made after the update. Newly created files are deleted
    /// only if they contain no user notes; otherwise their user notes are retained in a clean stub.
    /// </summary>
    public EquatableArray<string> UndoLastUpdate()
    {
        lock (_gate)
        {
            var undoPath = ValidatedFileURL(UndoFileName);
            if (!File.Exists(undoPath))
            {
                return [];
            }

            var data = File.ReadAllBytes(undoPath);
            var snapshot = DecodeUndoSnapshot(data) ?? throw MemoryStoreError.UndoSnapshotCorrupted();

            var affectedPaths = new List<string>();

            foreach (var relPath in snapshot.PreviousFiles.Keys.Order(StringComparer.Ordinal).ToList())
            {
                var targetPath = ValidatedFileURL(relPath);
                var previousContent = snapshot.PreviousFiles[relPath];
                var currentRaw = ReadRawFile(relPath);

                if (previousContent is { } content)
                {
                    string restoredContent;
                    if (relPath == MemoryFileName && currentRaw is not null)
                    {
                        var currentNotes = ParseHotMemory(currentRaw).UserNotes;
                        var prevDoc = ParseHotMemory(content);
                        if (currentNotes != prevDoc.UserNotes)
                        {
                            prevDoc.UserNotes = currentNotes;
                            restoredContent = RenderHotMemory(prevDoc);
                        }
                        else
                        {
                            restoredContent = content;
                        }
                    }
                    else if (IsEntityRelativePath(relPath) && currentRaw is not null)
                    {
                        var fallback = FallbackName(relPath);
                        var currentNotes = ParseEntityDocument(currentRaw, fallback).UserNotes;
                        var prevDoc = ParseEntityDocument(content, fallback);
                        if (currentNotes != prevDoc.UserNotes)
                        {
                            prevDoc.UserNotes = currentNotes;
                            restoredContent = RenderEntityDocument(prevDoc);
                        }
                        else
                        {
                            restoredContent = content;
                        }
                    }
                    else
                    {
                        restoredContent = content;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    WriteAtomic(restoredContent, targetPath);
                }
                else if (File.Exists(targetPath))
                {
                    // Newly created file: preserve if the user wrote notes inside `## Your Notes` after the update
                    if (relPath == MemoryFileName
                        && currentRaw is not null
                        && ParseHotMemory(currentRaw).UserNotes is { } currentHotNotes
                        && SwiftText.TrimWhitespaceAndNewlines(currentHotNotes).Length != 0)
                    {
                        var stub = new HotMemoryDocument { Title = ParseHotMemory(currentRaw).Title, UserNotes = currentHotNotes };
                        WriteAtomic(RenderHotMemory(stub), targetPath);
                    }
                    else if (IsEntityRelativePath(relPath) && currentRaw is not null)
                    {
                        var fallback = FallbackName(relPath);
                        var currentDoc = ParseEntityDocument(currentRaw, fallback);
                        if (currentDoc.UserNotes is { } currentNotes && SwiftText.TrimWhitespaceAndNewlines(currentNotes).Length != 0)
                        {
                            var stub = new EntityDocument
                            {
                                Frontmatter = new MemoryFrontmatter(name: currentDoc.Frontmatter.Name, callCount: 0),
                                UserNotes = currentNotes,
                            };
                            WriteAtomic(RenderEntityDocument(stub), targetPath);
                        }
                        else
                        {
                            File.Delete(targetPath);
                        }
                    }
                    else
                    {
                        File.Delete(targetPath);
                    }
                }
                affectedPaths.Add(relPath);
            }

            var metaPath = ValidatedFileURL(MetadataFileName);
            if (snapshot.PreviousMetadata is { } prevMeta)
            {
                SaveMetadata(prevMeta);
            }
            else if (File.Exists(metaPath))
            {
                File.Delete(metaPath);
            }

            if (File.Exists(undoPath))
            {
                File.Delete(undoPath);
            }

            _entityIndexCache = null;
            return affectedPaths;
        }
    }

    // MARK: - Deterministic Compaction

    /// <summary>
    /// Deterministically compacts the vault: prunes resolved commitments and open commitments older than
    /// <see cref="StaleCommitmentDays"/> (45d), removes duplicate facts/links, drops invalid URLs, enforces managed-section
    /// char budgets while preserving <c>## Your Notes</c> verbatim, and resets <c>callsSinceCompaction</c> to 0.
    /// </summary>
    public MemoryCompactionResult CompactDeterministic(DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            var effectiveNow = now ?? DateTimeOffset.Now;
            var filesCompacted = 0;
            var staleCommitmentsPruned = 0;
            var duplicateFactsRemoved = 0;
            var bytesSaved = 0;

            // Swift: Calendar(identifier: .gregorian).date(byAdding: .day, value: -45, to: now) in the current time zone.
            var localNow = TimeZoneInfo.ConvertTime(effectiveNow, TimeZoneInfo.Local).DateTime;
            var cutoffLocal = DateTime.SpecifyKind(localNow.AddDays(-StaleCommitmentDays), DateTimeKind.Unspecified);
            var cutoffDate = new DateTimeOffset(cutoffLocal, TimeZoneInfo.Local.GetUtcOffset(cutoffLocal));

            var meta = LoadMetadata() ?? new VaultMetadata();

            // 1. Compact MEMORY.md
            if (ReadRawFile(MemoryFileName) is { } rawHot)
            {
                var beforeBytes = Encoding.UTF8.GetByteCount(rawHot);
                var doc = ParseHotMemory(rawHot);

                var beforeFacts = doc.UserSnapshot.Count;
                doc.UserSnapshot = DeduplicateFacts(doc.UserSnapshot);
                duplicateFactsRemoved += Math.Max(0, beforeFacts - doc.UserSnapshot.Count);

                doc.Objections = DeduplicateObjections(doc.Objections);
                doc.KeyLinks = DeduplicateLinks(doc.KeyLinks);

                if (meta.TotalTipsShown > 0 || meta.PinnedKindCounts.Count != 0 || meta.DismissedKindCounts.Count != 0 || meta.ManualQuestionCount > 0)
                {
                    doc.CoachingPreferences = ComputeCoachingPreferences(meta);
                }

                var compacted = RenderHotMemory(doc);
                if (compacted != rawHot)
                {
                    var path = ValidatedFileURL(MemoryFileName);
                    WriteAtomic(compacted, path);
                    filesCompacted += 1;
                    bytesSaved += Math.Max(0, beforeBytes - Encoding.UTF8.GetByteCount(compacted));
                }
            }

            // 2. Compact all entity files
            foreach (var kind in MemoryEntityKind.AllCases)
            {
                foreach (var relPath in ListMarkdownRelativePaths(kind.FolderName))
                {
                    if (ReadRawFile(relPath) is not { } raw)
                    {
                        continue;
                    }
                    var beforeBytes = Encoding.UTF8.GetByteCount(raw);
                    var doc = ParseEntityDocument(raw, FallbackName(relPath));

                    // Deduplicate snapshot bullets
                    var seenSnapshot = new HashSet<string>(StringComparer.Ordinal);
                    doc.Snapshot = doc.Snapshot.Where(s => seenSnapshot.Add(NormalizeFactComparisonKey(s))).ToList();

                    // Deduplicate facts
                    var beforeFacts = doc.Facts.Count;
                    doc.Facts = DeduplicateFacts(doc.Facts);
                    duplicateFactsRemoved += Math.Max(0, beforeFacts - doc.Facts.Count);

                    // Prune resolved commitments and stale open commitments (> staleCommitmentDays)
                    var keptCommitments = new List<CommitmentItem>();
                    var seenCommitments = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var item in doc.Commitments)
                    {
                        if (item.IsResolved)
                        {
                            staleCommitmentsPruned += 1;
                            continue;
                        }
                        if (item.Date is { } dateStr && ParseISODate(dateStr) is { } parsedDate && parsedDate < cutoffDate)
                        {
                            staleCommitmentsPruned += 1;
                            continue;
                        }
                        var dedupeKey = NormalizeFactComparisonKey($"{item.Owner}:{item.Text}");
                        if (seenCommitments.Add(dedupeKey))
                        {
                            keptCommitments.Add(item);
                        }
                        else
                        {
                            duplicateFactsRemoved += 1;
                        }
                    }
                    doc.Commitments = keptCommitments;

                    // Deduplicate and sanitize links
                    doc.Links = DeduplicateLinks(doc.Links);

                    // Deduplicate frontmatter lists
                    doc.Frontmatter.Emails = DedupeLowercased(doc.Frontmatter.Emails);
                    doc.Frontmatter.Domains = DedupeLowercased(doc.Frontmatter.Domains);
                    doc.Frontmatter.Aliases = DedupePreservingCase(doc.Frontmatter.Aliases);

                    var compacted = RenderEntityDocument(doc);
                    if (compacted != raw)
                    {
                        var path = ValidatedFileURL(relPath);
                        WriteAtomic(compacted, path);
                        filesCompacted += 1;
                        bytesSaved += Math.Max(0, beforeBytes - Encoding.UTF8.GetByteCount(compacted));
                    }
                }
            }

            // 3. Compact vocabulary.md
            if (ReadRawFile(VocabularyFileName) is { } rawVocab)
            {
                var beforeBytes = Encoding.UTF8.GetByteCount(rawVocab);
                var terms = VocabularyHelper.Normalize(ParseVocabulary(rawVocab), MaxStoredVocabularyTerms);
                var compacted = RenderVocabulary(terms);
                if (compacted != rawVocab)
                {
                    var path = ValidatedFileURL(VocabularyFileName);
                    WriteAtomic(compacted, path);
                    filesCompacted += 1;
                    bytesSaved += Math.Max(0, beforeBytes - Encoding.UTF8.GetByteCount(compacted));
                }
            }

            // 4. Reset compaction counter
            if (Directory.Exists(_rootPath))
            {
                meta.CallsSinceCompaction = 0;
                meta.LastCompactedAt = effectiveNow;
                SaveMetadata(meta);
            }

            _entityIndexCache = null;

            return new MemoryCompactionResult(
                filesCompacted: filesCompacted,
                staleCommitmentsPruned: staleCommitmentsPruned,
                duplicateFactsRemoved: duplicateFactsRemoved,
                bytesSaved: bytesSaved);
        }
    }

    // MARK: - Vault Stats

    public MemoryVaultStats VaultStats()
    {
        lock (_gate)
        {
            var memoryPath = Path.Combine(_rootPath, MemoryFileName);
            var vocabPath = Path.Combine(_rootPath, VocabularyFileName);
            var undoPath = Path.Combine(_rootPath, UndoFileName);

            var peoplePaths = ListMarkdownRelativePaths(MemoryEntityKind.Person.FolderName);
            var orgsPaths = ListMarkdownRelativePaths(MemoryEntityKind.Org.FolderName);
            var topicsPaths = ListMarkdownRelativePaths(MemoryEntityKind.Topic.FolderName);

            var memoryExists = File.Exists(memoryPath);
            var exists = memoryExists || peoplePaths.Count != 0 || orgsPaths.Count != 0 || topicsPaths.Count != 0;

            var totalBytes = 0;
            void AddFileSize(string path)
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists)
                    {
                        totalBytes += (int)info.Length;
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
            AddFileSize(memoryPath);
            AddFileSize(vocabPath);
            foreach (var rel in peoplePaths.Concat(orgsPaths).Concat(topicsPaths))
            {
                AddFileSize(Path.Combine(_rootPath, rel));
            }

            var vocabCount = LoadLearnedVocabulary(MaxStoredVocabularyTerms).Count;
            var meta = LoadMetadata();

            var lastUpdated = meta?.LastUpdatedAt;
            if (lastUpdated is null && memoryExists)
            {
                try
                {
                    lastUpdated = new DateTimeOffset(File.GetLastWriteTimeUtc(memoryPath));
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            return new MemoryVaultStats(
                directoryPath: DirectoryPath,
                memoryFilePath: memoryPath,
                exists: exists,
                peopleCount: peoplePaths.Count,
                orgsCount: orgsPaths.Count,
                topicsCount: topicsPaths.Count,
                vocabularyCount: vocabCount,
                totalCallsRecorded: meta?.TotalCallsRecorded ?? 0,
                callsSinceCompaction: meta?.CallsSinceCompaction ?? 0,
                totalBytes: totalBytes,
                lastUpdatedAt: lastUpdated,
                canUndoLastUpdate: File.Exists(undoPath));
        }
    }

    // MARK: - Entity Identity Resolution & Attribution

    // Windows: case-insensitive, since "People/x.md" and "people/x.md" name the same file on NTFS.
    private static bool IsEntityRelativePath(string relativePath) =>
        MemoryEntityKind.AllCases.Any(k => relativePath.StartsWith(k.FolderName + "/", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Resolves an incoming <see cref="MemoryEntityUpdate"/> against existing vault entities and staged updates
    /// by email, domain, exact name/alias, or unambiguous first name, and disambiguates same-name
    /// collisions across different organizations via <c>&lt;name&gt;-&lt;org&gt;.md</c>.
    /// </summary>
    private static string ResolveTargetEntityPath(
        MemoryEntityUpdate update,
        string cleanedName,
        List<IndexedEntity> existingIndexed,
        Dictionary<string, StagedEntity> stagedEntities)
    {
        var incomingEmails = new HashSet<string>(
            (update.Emails ?? default)
                .Select(e => SwiftText.TrimWhitespaceAndNewlines(e).ToLowerInvariant())
                .Where(e => e.Contains('@', StringComparison.Ordinal) && !e.Contains(' ', StringComparison.Ordinal)),
            StringComparer.Ordinal);
        var incomingDomains = new HashSet<string>(
            (update.Domains ?? default)
                .Select(d => SwiftText.TrimWhitespaceAndNewlines(d).ToLowerInvariant())
                .Where(d => d.Contains('.', StringComparison.Ordinal) && !d.Contains(' ', StringComparison.Ordinal) && !d.Contains('/', StringComparison.Ordinal)),
            StringComparer.Ordinal);
        var incomingOrg = update.Org is null ? "" : NormalizePhrase(update.Org);
        var incomingNameNorm = NormalizePhrase(cleanedName);
        var incomingAliasesNorm = new HashSet<string>(
            (update.Aliases ?? default).Select(NormalizePhrase).Where(a => a.Length != 0),
            StringComparer.Ordinal);

        // Build unified candidate list (existing + already staged in this patch) for the same kind
        var candidates = new List<(string RelativePath, MemoryFrontmatter Fm)>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, staged) in stagedEntities)
        {
            if (staged.Kind != update.Kind)
            {
                continue;
            }
            seenPaths.Add(path);
            candidates.Add((path, staged.Doc.Frontmatter));
        }
        foreach (var indexed in existingIndexed)
        {
            if (indexed.Kind == update.Kind && !seenPaths.Contains(indexed.RelativePath))
            {
                candidates.Add((indexed.RelativePath, indexed.Frontmatter));
            }
        }

        bool OrgsConflict(string? existingOrgRaw)
        {
            if (incomingOrg.Length == 0 || existingOrgRaw is null || SwiftText.TrimWhitespaceAndNewlines(existingOrgRaw).Length == 0)
            {
                return false;
            }
            var existingNorm = NormalizePhrase(existingOrgRaw);
            if (existingNorm.Length == 0)
            {
                return false;
            }
            if (existingNorm == incomingOrg)
            {
                return false;
            }
            if (existingNorm.Contains(incomingOrg, StringComparison.Ordinal) || incomingOrg.Contains(existingNorm, StringComparison.Ordinal))
            {
                return false;
            }
            return true;
        }

        // 1. Exact email match (strongest person identifier)
        if (incomingEmails.Count != 0)
        {
            foreach (var cand in candidates)
            {
                if (incomingEmails.Overlaps(cand.Fm.Emails.Select(e => e.ToLowerInvariant())))
                {
                    return cand.RelativePath;
                }
            }
        }

        // 2. Exact domain match (strongest org identifier)
        if (update.Kind == MemoryEntityKind.Org && incomingDomains.Count != 0)
        {
            foreach (var cand in candidates)
            {
                if (incomingDomains.Overlaps(cand.Fm.Domains.Select(d => d.ToLowerInvariant())))
                {
                    return cand.RelativePath;
                }
            }
        }

        // 3. Exact name or alias match (respecting org collision disambiguation)
        var hadOrgCollisionOnCanonicalName = false;
        foreach (var cand in candidates)
        {
            var candNameNorm = NormalizePhrase(cand.Fm.Name);
            var candAliasesNorm = new HashSet<string>(cand.Fm.Aliases.Select(NormalizePhrase).Where(a => a.Length != 0), StringComparer.Ordinal);
            var nameMatches = (incomingNameNorm.Length != 0 && (candNameNorm == incomingNameNorm || candAliasesNorm.Contains(incomingNameNorm)))
                || (candNameNorm.Length != 0 && incomingAliasesNorm.Contains(candNameNorm));
            if (!nameMatches)
            {
                continue;
            }

            if (OrgsConflict(cand.Fm.Org))
            {
                hadOrgCollisionOnCanonicalName = true;
                continue;
            }
            return cand.RelativePath;
        }

        // 4. Unambiguous single-word first-name match (e.g. "Priya" -> existing "Priya Nair")
        if (update.Kind == MemoryEntityKind.Person)
        {
            var incomingTokens = AlphaTokens(incomingNameNorm);
            if (incomingTokens.Count == 1 && SwiftText.CharacterCount(incomingTokens[0]) >= 3)
            {
                var single = incomingTokens[0];
                var firstNameMatches = candidates.Where(cand =>
                {
                    if (OrgsConflict(cand.Fm.Org))
                    {
                        return false;
                    }
                    var candTokens = AlphaTokens(NormalizePhrase(cand.Fm.Name));
                    return candTokens.Count != 0 && candTokens[0] == single;
                }).ToList();
                if (firstNameMatches.Count == 1)
                {
                    return firstNameMatches[0].RelativePath;
                }
            }
        }

        // 5. Default slug — disambiguate with org if canonical slug collides with another person/org
        var defaultPath = EntityRelativePath(update.Kind, cleanedName);
        if (hadOrgCollisionOnCanonicalName
            && update.Org is not null
            && SanitizeMarkdownBulletValue(update.Org) is { Length: > 0 } rawOrg)
        {
            return $"{update.Kind.FolderName}/{Slugify($"{cleanedName} {rawOrg}")}.md";
        }
        return defaultPath;
    }

    private static string AttributeRemoteFactIfNeeded(string fact, string? sourceSpeaker, MemoryEntityKind entityKind, string entityName)
    {
        if (sourceSpeaker is null || !string.Equals(SwiftText.TrimWhitespaceAndNewlines(sourceSpeaker), "remote", StringComparison.OrdinalIgnoreCase))
        {
            return fact;
        }
        var lowered = fact.ToLowerInvariant();
        if (lowered.Contains("(per ", StringComparison.Ordinal) || lowered.StartsWith("per ", StringComparison.Ordinal))
        {
            return fact;
        }
        var label = entityKind == MemoryEntityKind.Person && entityName.Length != 0 ? entityName : "Remote";
        return $"{fact} (per {label})";
    }
}

/// <summary>
/// Windows: plan-013 seam for Swift's <c>CalendarMeetingContext</c> (plan 011). Carries only the members
/// <see cref="MarkdownMemoryStore.HydrateForCallStart"/> reads: title, notes, and the external (non-current-user) attendees.
/// </summary>
public sealed record MemoryCalendarMeeting
{
    public MemoryCalendarMeeting(string title, string? notes = null, EquatableArray<MemoryCalendarAttendee> externalAttendees = default)
    {
        ArgumentNullException.ThrowIfNull(title);
        Title = title;
        Notes = notes;
        ExternalAttendees = externalAttendees;
    }

    public string Title { get; init; }

    public string? Notes { get; init; }

    /// <summary>Swift <c>CalendarMeetingContext.externalAttendees</c>: attendees where <c>isCurrentUser == false</c>.</summary>
    public EquatableArray<MemoryCalendarAttendee> ExternalAttendees { get; init; }
}

/// <summary>Windows: plan-013 seam for the two <c>CalendarAttendee</c> fields the memory store reads.</summary>
public sealed record MemoryCalendarAttendee(string Name, string? Email = null);
