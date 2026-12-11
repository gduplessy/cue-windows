// Ported from macos/Sources/CueCore/Models/SettingsStore.swift @ upstream 3c93cab

using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cue.Core.Models;

/// <summary>
/// Diagnostics sink for <see cref="SettingsStore"/>, the injection seam for the Swift <c>CueLogger.shared</c>
/// calls. <see cref="Logging.CueLogger"/> implements it; pass <c>CueLogger.Shared</c> only for the app's
/// primary store, because Swift toggles LLM tracing only when the store wraps <c>UserDefaults.standard</c>.
/// </summary>
public interface ISettingsStoreLog
{
    void LogWarning(string category, string message);

    void LogError(string category, string message);

    void SetLLMTraceEnabled(bool enabled);
}

/// <summary>
/// Persists <see cref="AppSettings"/> as JSON. Swift <c>@MainActor @Observable</c>: not thread-safe,
/// use it from the UI thread; <see cref="INotifyPropertyChanged"/> stands in for Observation.
/// </summary>
public sealed class SettingsStore : INotifyPropertyChanged
{
    /// <summary>macOS UserDefaults key, kept for parity. Windows stores the same JSON through <see cref="ISettingsStorage"/>.</summary>
    public const string StorageKey = "com.cueapp.Cue.settings.v1";

    /// <summary>macOS UserDefaults key of the corrupted-data backup, kept for parity.</summary>
    public const string CorruptedBackupKey = "com.cueapp.Cue.settings.v1.corrupted_backup";

    private readonly ISettingsStorage _storage;
    private readonly ISettingsStoreLog? _log;
    private AppSettings _settings;

    public SettingsStore(ISettingsStorage storage, ISettingsStoreLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _storage = storage;
        _log = log;
        byte[]? data = null;
        var readFailed = false;
        try
        {
            data = storage.Read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows: survive a locked/unreadable settings file at startup without crashing or overwriting it on disk.
            readFailed = true;
            _log?.LogWarning(
                "settings",
                $"Failed to read persisted settings ({ex.Message}); falling back to defaults without overwriting disk.");
        }

        if (readFailed)
        {
            _settings = AppSettings.Default;
        }
        else if (data is not null)
        {
            try
            {
                var decoded = CueJson.Deserialize<AppSettings>(data);
                var (migrated, didMigrate) = MigrateIfNeeded(decoded);
                _settings = migrated;
                if (didMigrate)
                {
                    Save();
                }
            }
            catch (JsonException error)
            {
                // Windows: CueLogger.shared call goes through the ISettingsStoreLog seam (CueLogger implements it)
                _log?.LogWarning(
                    "settings",
                    $"Corrupted settings JSON ({data.Length} bytes): {error.Message}. Backing up to {CorruptedBackupKey} and resetting to defaults.");
                try
                {
                    storage.WriteCorruptedBackup(data);
                }
                catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException)
                {
                    // Windows: backup write failure must not abort recovery to defaults.
                    _log?.LogWarning(
                        "settings",
                        $"Failed to write corrupted settings backup ({backupError.Message}); continuing reset to defaults.");
                }
                DidRecoverFromCorruption = true;
                _settings = AppSettings.Default;
                Save();
            }
        }
        else if (storage.HasNonDataValue)
        {
            // Windows: CueLogger.shared call goes through the ISettingsStoreLog seam (CueLogger implements it)
            _log?.LogWarning("settings", $"Unexpected non-Data value stored at {StorageKey}; resetting to defaults.");
            DidRecoverFromCorruption = true;
            _settings = AppSettings.Default;
            Save();
        }
        else
        {
            _settings = AppSettings.Default;
        }
        // Windows: CueLogger.shared call goes through the ISettingsStoreLog seam (CueLogger implements it)
        _log?.SetLLMTraceEnabled(_settings.LogLLMPrompts);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Indicates whether the store recovered from corrupted persisted settings on initialization.</summary>
    public bool DidRecoverFromCorruption { get; private set; }

    /// <summary>Assigning a different value persists it (Swift <c>didSet</c>).</summary>
    public AppSettings Settings
    {
        get => _settings;
        set
        {
            if (value == _settings)
            {
                return;
            }
            _settings = value;
            // Windows: CueLogger.shared call goes through the ISettingsStoreLog seam (CueLogger implements it)
            _log?.SetLLMTraceEnabled(value.LogLLMPrompts);
            Save();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Settings)));
        }
    }

    /// <summary>
    /// Migrates legacy settings once per schema bump while strictly preserving user customizations
    /// (prompts, vocabulary, folders, display name, backend choice, and non-default tuning):
    /// v1 → v2 upgrades legacy slow default model/intervals to fast defaults;
    /// v2 → v3 switches the default router from the on-device Tier-0 extractor to warm Claude Haiku
    /// (<c>UseOnDeviceExtractor = false</c>).
    /// </summary>
    public static (AppSettings Settings, bool DidMigrate) MigrateIfNeeded(AppSettings settings)
    {
        if (settings.SettingsVersion >= AppSettings.CurrentSettingsVersion)
        {
            return (settings, false);
        }
        var migrated = settings;
        if (settings.SettingsVersion < 2)
        {
            if (migrated.ClaudeFastModel == "sonnet")
            {
                migrated.ClaudeFastModel = "claude-haiku-4-5";
            }
            if (migrated.CoachIntervalSeconds == 10)
            {
                migrated.CoachIntervalSeconds = 3;
            }
            if (migrated.PreemptIntervalSeconds == 60)
            {
                migrated.PreemptIntervalSeconds = 45;
            }
        }
        if (settings.SettingsVersion < 3)
        {
            migrated.UseOnDeviceExtractor = false;
        }
        migrated.SettingsVersion = AppSettings.CurrentSettingsVersion;
        return (migrated, true);
    }

    public void ResetAdvancedToDefaults()
    {
        var defaults = AppSettings.Default;
        var updated = Settings;
        updated.ClaudeCLIPath = defaults.ClaudeCLIPath;
        updated.CodexCLIPath = defaults.CodexCLIPath;
        updated.ClaudeFastModel = defaults.ClaudeFastModel;
        updated.ClaudeDeepModel = defaults.ClaudeDeepModel;
        updated.CodexModel = defaults.CodexModel;
        updated.UseOnDeviceExtractor = defaults.UseOnDeviceExtractor;
        updated.LogLLMPrompts = defaults.LogLLMPrompts;
        updated.CoachIntervalSeconds = defaults.CoachIntervalSeconds;
        updated.PreemptIntervalSeconds = defaults.PreemptIntervalSeconds;
        updated.MaxConcurrentWorkers = defaults.MaxConcurrentWorkers;
        updated.MemoryCompactionIntervalCalls = defaults.MemoryCompactionIntervalCalls;
        updated.SettingsVersion = AppSettings.CurrentSettingsVersion;
        Settings = updated;
    }

    public void ResetPromptsToDefaults()
    {
        var updated = Settings;
        updated.ResearchInstructions = AppSettings.DefaultResearchInstructions;
        updated.PostCallSyncPrompt = AppSettings.DefaultPostCallSyncPrompt;
        Settings = updated;
    }

    private void Save()
    {
        try
        {
            _storage.Write(CueJson.SerializeToUtf8Bytes(_settings));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Windows: CueLogger.shared call goes through the ISettingsStoreLog seam (CueLogger implements it)
            _log?.LogError("settings", $"Failed to persist settings: {error.Message}");
        }
    }
}

/// <summary>
/// Pure helper for parsing user-configured custom vocabulary and extracting
/// high-signal proper nouns (attendee names, organizations, meeting entities) from a <see cref="CallDossier"/>
/// for live speech recognition biasing and agent spelling hints.
/// </summary>
public static partial class VocabularyHelper
{
    public const int DefaultLimit = 100;

    private static readonly HashSet<string> s_genericAttendeeTokens = new(StringComparer.Ordinal)
    {
        "you", "me", "guest", "guests", "host", "hosts", "remote", "speaker",
        "attendee", "attendees", "unknown", "team", "all", "everyone", "others",
    };

    private static readonly HashSet<string> s_genericRoleWords = new(StringComparer.Ordinal)
    {
        "ceo", "cto", "cfo", "coo", "cmo", "cpo", "cio", "ciso", "vp", "svp", "evp", "avp",
        "founder", "co-founder", "cofounder", "partner", "managing", "general", "director",
        "head", "lead", "senior", "staff", "principal", "chief", "officer", "executive",
        "engineer", "engineering", "developer", "architect", "product", "design", "designer",
        "sales", "marketing", "growth", "operations", "ops", "finance", "legal", "counsel",
        "manager", "pm", "em", "advisor", "investor", "analyst", "associate", "president",
        "chair", "chairman", "board", "member", "recruiter", "people", "hr",
        "guest", "host", "you", "remote", "attendee", "unknown",
        "of", "at", "in", "for", "the", "and", "&",
    };

    private static readonly HashSet<string> s_genericMeetingWords = new(StringComparer.Ordinal)
    {
        "live", "call", "calls", "meeting", "meetings", "sync", "syncs",
        "weekly", "biweekly", "monthly", "daily", "quarterly", "annual",
        "review", "reviews", "check-in", "checkin", "catch-up", "catchup", "catch", "up",
        "intro", "introduction", "debrief", "standup", "stand-up", "1:1", "1-1", "1on1",
        "chat", "with", "and", "for", "of", "on", "in", "to", "about", "the", "a", "an",
        "re", "fw", "fwd", "discussion", "planning", "plan", "update", "updates",
        "session", "follow-up", "followup", "follow", "demo", "product", "team",
        "project", "partnership", "onboarding", "diligence", "kickoff", "kick-off",
        "all-hands", "all", "hands", "retro", "retrospective", "touchpoint", "touchbase",
        "quick", "brief", "briefing", "q1", "q2", "q3", "q4", "h1", "h2", "fy",
        "fy24", "fy25", "fy26", "fy27", "fy28", "x", "vs", "&",
    };

    private static readonly string[] s_attendeeSeparators = [" — ", " – ", " - ", " | ", ", ", " / ", " @ ", " at ", " AT "];

    private static readonly string[] s_titleDelimiters =
        [" / ", "/", " | ", "|", " — ", " – ", " - ", ": ", "<->", "<>", " + ", ", ", "(", ")"];

    private const string EdgePunctuation = "\"'“”‘’•*-–—|:;,.()[]{}<>";

    /// <summary>
    /// Splits comma- or newline-separated terms, normalizes whitespace, drops empty entries,
    /// deduplicates case-insensitively while preserving original casing, and caps at <paramref name="limit"/>.
    /// </summary>
    public static EquatableArray<string> Parse(string raw, int limit = DefaultLimit)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (limit <= 0)
        {
            return [];
        }
        var pieces = SplitOn(raw, c => c == ',' || SwiftText.IsNewline(c));
        return Normalize(pieces, limit);
    }

    /// <summary>Normalizes, deduplicates (case-insensitively, preserving first-seen casing), and caps an array of terms.</summary>
    public static EquatableArray<string> Normalize(IEnumerable<string> terms, int limit = DefaultLimit)
    {
        ArgumentNullException.ThrowIfNull(terms);
        if (limit <= 0)
        {
            return [];
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();

        foreach (var raw in terms)
        {
            var cleaned = CollapseWhitespace(raw);
            if (cleaned.Length == 0)
            {
                continue;
            }
            var key = cleaned.ToLowerInvariant();
            if (seen.Add(key))
            {
                result.Add(cleaned);
                if (result.Count >= limit)
                {
                    break;
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Extracts focused proper-noun candidates (attendee names, organizations, and non-generic
    /// meeting title entities) from an optional <see cref="CallDossier"/> without polluting context with prose filler.
    /// </summary>
    public static EquatableArray<string> ExtractTerms(CallDossier? dossier)
    {
        if (dossier is not { } d)
        {
            return [];
        }
        var candidates = new List<string>();

        foreach (var attendee in d.Attendees)
        {
            candidates.AddRange(ExtractAttendeeTerms(attendee));
        }
        candidates.AddRange(ExtractMeetingTitleTerms(d.MeetingTitle));

        return Normalize(candidates, DefaultLimit);
    }

    /// <summary>
    /// Merges explicit user custom vocabulary (highest priority, preserving user casing) with
    /// extracted terms from an optional <see cref="CallDossier"/>, deduplicated and capped at <paramref name="limit"/>.
    /// </summary>
    public static EquatableArray<string> MergeVocabulary(string custom, CallDossier? dossier, int limit = DefaultLimit)
    {
        if (limit <= 0)
        {
            return [];
        }
        var userTerms = Parse(custom, limit);
        var dossierTerms = ExtractTerms(dossier);
        return Normalize(userTerms.Concat(dossierTerms), limit);
    }

    // MARK: - Private Extraction Helpers

    private static List<string> ExtractAttendeeTerms(string raw)
    {
        // Strip bracketed email addresses like "<user@example.com>"
        var withoutAngleEmails = AngleEmailRegex().Replace(raw, "");
        var trimmed = CollapseWhitespace(withoutAngleEmails);
        if (trimmed.Length == 0)
        {
            return [];
        }

        // Separate parentheticals, e.g. "Priya Nair (VP Product, Acme Corp)"
        var primaryText = trimmed;
        var secondaryChunks = new List<string>();

        var openIdx = trimmed.IndexOf('(', StringComparison.Ordinal);
        var closeIdx = openIdx >= 0 ? trimmed.IndexOf(')', openIdx) : -1;
        if (openIdx >= 0 && closeIdx >= 0)
        {
            primaryText = CollapseWhitespace(trimmed[..openIdx]);
            var inside = trimmed[(openIdx + 1)..closeIdx];
            secondaryChunks.AddRange(SplitAttendeeMetadata(inside));
            var trailing = CollapseWhitespace(trimmed[(closeIdx + 1)..]);
            if (trailing.Length != 0)
            {
                secondaryChunks.AddRange(SplitAttendeeMetadata(trailing));
            }
        }

        // Split primary text if it uses inline separators like "Name - Role at Org" or "Name, Org"
        var primaryParts = SplitAttendeeMetadata(primaryText);
        var results = new List<string>();

        if (primaryParts.Count != 0)
        {
            var cleaned = StripEdgePunctuation(primaryParts[0]);
            if (IsValidAttendeeEntity(cleaned, isPrimaryName: true))
            {
                results.Add(cleaned);
            }
        }
        foreach (var extra in primaryParts.Skip(1).Concat(secondaryChunks))
        {
            var cleaned = StripEdgePunctuation(extra);
            if (IsValidAttendeeEntity(cleaned, isPrimaryName: false))
            {
                results.Add(cleaned);
            }
        }

        return results;
    }

    private static List<string> SplitAttendeeMetadata(string text)
    {
        IEnumerable<string> chunks = [text];
        foreach (var sep in s_attendeeSeparators)
        {
            chunks = chunks.SelectMany(chunk => chunk.Split(sep, StringSplitOptions.None)).ToList();
        }
        return chunks.Select(CollapseWhitespace).Where(c => c.Length != 0).ToList();
    }

    private static bool IsValidAttendeeEntity(string text, bool isPrimaryName)
    {
        if (SwiftText.CharacterCount(text) < 2 || text.Contains('@', StringComparison.Ordinal))
        {
            return false;
        }
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words.Length > 5)
        {
            return false;
        }

        var lowered = text.ToLowerInvariant();
        if (s_genericAttendeeTokens.Contains(lowered))
        {
            return false;
        }

        // Reject pure numbers/punctuation
        if (!text.Any(SwiftText.IsLetter))
        {
            return false;
        }

        if (!isPrimaryName)
        {
            var normalizedWords = words
                .Select(w => SwiftText.Trim(w, SwiftText.IsPunctuation).ToLowerInvariant())
                .Where(w => w.Length != 0)
                .ToList();
            if (normalizedWords.Count == 0 || normalizedWords.All(s_genericRoleWords.Contains))
            {
                return false;
            }
        }
        return true;
    }

    private static List<string> ExtractMeetingTitleTerms(string title)
    {
        var trimmed = CollapseWhitespace(title);
        if (trimmed.Length == 0)
        {
            return [];
        }

        IEnumerable<string> chunks = [trimmed];
        foreach (var delim in s_titleDelimiters)
        {
            chunks = chunks.SelectMany(chunk => chunk.Split(delim, StringSplitOptions.None)).ToList();
        }
        chunks = chunks
            .SelectMany(chunk => ConnectorRegex().Replace(chunk, "\u001F").Split('\u001F'))
            .ToList();

        var results = new List<string>();
        foreach (var rawChunk in chunks)
        {
            var words = CollapseWhitespace(rawChunk)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(StripEdgePunctuation)
                .Where(w => w.Length != 0)
                .ToList();

            var start = 0;
            var end = words.Count;
            while (start < end && s_genericMeetingWords.Contains(words[start].ToLowerInvariant()))
            {
                start++;
            }
            while (end > start && s_genericMeetingWords.Contains(words[end - 1].ToLowerInvariant()))
            {
                end--;
            }
            if (start >= end)
            {
                continue;
            }

            var slice = words.GetRange(start, end - start);
            if (slice.Count > 4)
            {
                continue;
            }

            var phrase = string.Join(' ', slice);
            if (SwiftText.CharacterCount(phrase) < 2
                || !phrase.Any(SwiftText.IsLetter)
                || !phrase.Any(SwiftText.IsUppercaseLetter))
            {
                continue;
            }
            if (!s_genericAttendeeTokens.Contains(phrase.ToLowerInvariant()))
            {
                results.Add(phrase);
            }
        }
        return results;
    }

    private static string CollapseWhitespace(string value) =>
        string.Join(' ', SplitOn(value, SwiftText.IsWhitespaceOrNewline).Where(s => s.Length != 0));

    private static string StripEdgePunctuation(string value) =>
        SwiftText.Trim(value, c => SwiftText.IsWhitespaceOrNewline(c) || EdgePunctuation.Contains(c, StringComparison.Ordinal));

    /// <summary>Swift <c>components(separatedBy: CharacterSet)</c>: keeps empty pieces.</summary>
    private static List<string> SplitOn(string value, Func<char, bool> isSeparator)
    {
        var pieces = new List<string>();
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (isSeparator(value[i]))
            {
                pieces.Add(value[start..i]);
                start = i + 1;
            }
        }
        pieces.Add(value[start..]);
        return pieces;
    }

    [GeneratedRegex(@"<[^<>@]*@[^<>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex AngleEmailRegex();

    [GeneratedRegex(@"(?i)\s+(?:with|about|vs\.?|and|re|for)\s+", RegexOptions.CultureInvariant)]
    private static partial Regex ConnectorRegex();
}

public partial record struct AppSettings
{
    /// <summary>Returns normalized, deduplicated custom vocabulary terms configured by the user.</summary>
    public readonly EquatableArray<string> ParsedVocabularyTerms(int limit = VocabularyHelper.DefaultLimit) =>
        VocabularyHelper.Parse(CustomVocabulary, limit);

    /// <summary>Returns user custom vocabulary merged with proper-noun candidates from an optional <see cref="CallDossier"/>.</summary>
    public readonly EquatableArray<string> MergedVocabularyTerms(CallDossier? dossier, int limit = VocabularyHelper.DefaultLimit) =>
        VocabularyHelper.MergeVocabulary(CustomVocabulary, dossier, limit);
}
