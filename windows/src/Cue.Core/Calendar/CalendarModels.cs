// Ported from macos/Sources/CueCore/Calendar/CalendarEventProvider.swift @ upstream 3c93cab
// Windows: only the platform-neutral parts are ported (CalendarAccessStatus, CalendarAttendee,
// CalendarMeetingContext, CalendarFetchResult). The EventKit provider is not ported; plan 023 supplies a
// Google Calendar provider. The static meeting selection lives in CalendarMeetingSelector.cs.

using System.Globalization;
using System.Text.Json.Serialization;
using Cue.Core.Agents;
using Cue.Core.Models;

namespace Cue.Core.Calendar;

[JsonConverter(typeof(RawValueEnumConverter<CalendarAccessStatus>))]
public enum CalendarAccessStatus
{
    [JsonStringEnumMemberName("authorized")] Authorized,
    [JsonStringEnumMemberName("notDetermined")] NotDetermined,
    [JsonStringEnumMemberName("denied")] Denied,
}

public static class CalendarAccessStatusExtensions
{
    extension(CalendarAccessStatus status)
    {
        public string RawValue => RawValueCache<CalendarAccessStatus>.RawValue(status);
    }
}

public sealed record CalendarAttendee
{
    public CalendarAttendee(
        string name,
        string? email = null,
        bool isCurrentUser = false,
        bool isOrganizer = false,
        string status = "unknown")
    {
        Name = name;
        Email = email;
        IsCurrentUser = isCurrentUser;
        IsOrganizer = isOrganizer;
        Status = status;
    }

    public string Name { get; }

    public string? Email { get; }

    public bool IsCurrentUser { get; }

    public bool IsOrganizer { get; }

    public string Status { get; }
}

public sealed record CalendarMeetingContext
{
    public CalendarMeetingContext(
        string title,
        string calendarName,
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        string? location = null,
        Uri? url = null,
        string? notes = null,
        EquatableArray<CalendarAttendee> attendees = default,
        EquatableArray<string> otherNearbyTitles = default,
        bool isAllDay = false,
        bool? hasVideoConferenceLink = null)
    {
        Title = title;
        CalendarName = calendarName;
        StartDate = startDate;
        EndDate = endDate;
        Location = location;
        Url = url;
        Notes = notes;
        Attendees = attendees;
        OtherNearbyTitles = otherNearbyTitles;
        IsAllDay = isAllDay;
        HasVideoConferenceLink = hasVideoConferenceLink
            ?? DetectVideoConferenceLink(url, location, notes);
        HasPrimaryVideoConferenceLink = hasVideoConferenceLink
            ?? DetectVideoConferenceLink(url, location, notes: null);
    }

    public string Title { get; }

    public string CalendarName { get; }

    public DateTimeOffset StartDate { get; }

    public DateTimeOffset EndDate { get; }

    public string? Location { get; }

    public Uri? Url { get; }

    public string? Notes { get; }

    public EquatableArray<CalendarAttendee> Attendees { get; }

    public EquatableArray<string> OtherNearbyTitles { get; }

    public bool IsAllDay { get; }

    public bool HasVideoConferenceLink { get; }

    internal bool HasPrimaryVideoConferenceLink { get; }

    private static readonly string[] VideoConferenceHosts =
    [
        "zoom.us",
        "meet.google.com",
        "teams.microsoft",
        "teams.live.com",
        "whereby.com",
        "webex",
        "cal.com",
        "facetime",
    ];

    private static readonly string[] NotesVideoConferenceHosts =
    [
        "zoom.us",
        "meet.google.com",
        "teams.microsoft",
        "teams.live.com",
        "whereby.com",
        "webex.com",
        "cal.com",
        "facetime.apple.com",
    ];

    public static bool DetectVideoConferenceLink(Uri? url, string? location, string? notes)
    {
        // Windows: Swift URL.absoluteString is the string the URL was created from; Uri.OriginalString matches it.
        var primaryCandidates = new[] { url?.OriginalString.ToLowerInvariant(), location?.ToLowerInvariant() };

        foreach (var text in primaryCandidates)
        {
            if (text is null)
            {
                continue;
            }
            if (VideoConferenceHosts.Any(host => ContainsHostToken(host, text)))
            {
                return true;
            }
        }

        if (notes?.ToLowerInvariant() is { Length: > 0 } normalizedNotes)
        {
            if (NotesVideoConferenceHosts.Any(host => ContainsHostToken(host, normalizedNotes)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Matches <paramref name="host"/> on a domain/token boundary so <c>"cal.com"</c> matches <c>https://cal.com/alex</c>
    /// or <c>app.cal.com/room</c> without false-positiving on <c>"medical.com"</c> or <c>"local.com"</c>.
    /// </summary>
    private static bool ContainsHostToken(string host, string text)
    {
        var searchStart = 0;
        while (searchStart <= text.Length)
        {
            var matchStart = text.IndexOf(host, searchStart, StringComparison.Ordinal);
            if (matchStart < 0)
            {
                break;
            }
            var matchEnd = matchStart + host.Length;

            bool validStart;
            if (matchStart == 0)
            {
                validStart = true;
            }
            else
            {
                var prev = text[matchStart - 1];
                validStart = !(char.IsLetter(prev) || char.IsNumber(prev) || prev == '-');
            }

            bool validEnd;
            if (matchEnd == text.Length)
            {
                validEnd = true;
            }
            else
            {
                var next = text[matchEnd];
                // Allow partial prefix hosts like "teams.microsoft" (followed by ".com") or "webex" / "facetime"
                // when host itself has no TLD, while requiring a non-label char after full domain hosts.
                var hostHasDot = host.Contains('.', StringComparison.Ordinal);
                if (hostHasDot && !host.EndsWith("microsoft", StringComparison.Ordinal))
                {
                    validEnd = !(char.IsLetter(next) || char.IsNumber(next) || next == '-');
                }
                else
                {
                    validEnd = !(char.IsLetter(next) || char.IsNumber(next)) || next == '.';
                }
            }

            if (validStart && validEnd)
            {
                return true;
            }

            if (matchEnd >= text.Length)
            {
                break;
            }
            searchStart = matchEnd;
        }
        return false;
    }

    public EquatableArray<CalendarAttendee> ExternalAttendees => [.. Attendees.Where(attendee => !attendee.IsCurrentUser)];

    public EquatableArray<string> VocabularyTerms
    {
        get
        {
            const int maxTerms = 20;
            var terms = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void AppendTerm(string raw)
            {
                if (terms.Count >= maxTerms)
                {
                    return;
                }
                var cleaned = CleanVocabularyTerm(raw);
                if (cleaned.Length == 0
                    || SwiftText.CharacterCount(cleaned) < 2
                    || cleaned.Contains('@', StringComparison.Ordinal)
                    || cleaned.Contains("://", StringComparison.Ordinal)
                    || !cleaned.Any(char.IsLetter))
                {
                    return;
                }
                var key = cleaned.ToLowerInvariant();
                if (!seen.Add(key))
                {
                    return;
                }
                terms.Add(cleaned);
            }

            // Prioritize non-current-user organizers first, then remaining external attendees.
            var external = ExternalAttendees;
            var orderedExternal = external.Where(attendee => attendee.IsOrganizer)
                .Concat(external.Where(attendee => !attendee.IsOrganizer))
                .ToList();

            foreach (var attendee in orderedExternal)
            {
                if (!attendee.Name.Contains('@', StringComparison.Ordinal))
                {
                    AppendTerm(attendee.Name);
                }
            }

            foreach (var attendee in orderedExternal)
            {
                var emailCandidate = attendee.Email
                    ?? (attendee.Name.Contains('@', StringComparison.Ordinal) ? attendee.Name : null);
                if (emailCandidate is not null && InformativeDomainStem(emailCandidate) is { } domainStem)
                {
                    AppendTerm(domainStem);
                }
            }

            foreach (var titleTerm in ExtractTitleProperTerms(Title))
            {
                AppendTerm(titleTerm);
            }

            return [.. terms];
        }
    }

    public string FormattedPromptBlock(DateTimeOffset? now = null, TimeZoneInfo? timeZone = null)
    {
        // Windows (plan 031): external invite fields pass through EscapePromptDelimiters so literal closing tags
        // cannot break out of <CALENDAR_EVENT>. Benign inputs stay identical to upstream.
        var nowValue = now ?? DateTimeOffset.Now;
        var zone = timeZone ?? TimeZoneInfo.Local;
        var lines = new List<string> { "<CALENDAR_EVENT>" };

        var displayTitle = PromptTemplates.EscapePromptDelimiters(SwiftText.TrimWhitespaceAndNewlines(Title));
        lines.Add($"Title: {(displayTitle.Length == 0 ? "Untitled Event" : displayTitle)}");

        var whenString = FormatTimeRange(StartDate, EndDate, nowValue, zone, IsAllDay);
        lines.Add($"When: {whenString}");

        var displayCalendar = PromptTemplates.EscapePromptDelimiters(SwiftText.TrimWhitespaceAndNewlines(CalendarName));
        lines.Add($"Calendar: {(displayCalendar.Length == 0 ? "Calendar" : displayCalendar)}");

        var external = ExternalAttendees;
        if (external.IsEmpty)
        {
            lines.Add("Attendees: (none listed)");
        }
        else
        {
            lines.Add("Attendees:");
            foreach (var attendee in external)
            {
                lines.Add($"- {PromptTemplates.EscapePromptDelimiters(FormatAttendee(attendee))}");
            }
        }

        if (Location is not null && SwiftText.TrimWhitespaceAndNewlines(Location) is { Length: > 0 } location)
        {
            lines.Add($"Location: {PromptTemplates.EscapePromptDelimiters(location)}");
        }

        if (Url is not null && SwiftText.TrimWhitespaceAndNewlines(Url.OriginalString) is { Length: > 0 } urlString)
        {
            lines.Add($"URL: {PromptTemplates.EscapePromptDelimiters(urlString)}");
        }

        if (Notes is not null && SanitizeNotes(Notes, maxLength: 600) is { } cleanedNotes)
        {
            lines.Add($"Notes: {PromptTemplates.EscapePromptDelimiters(cleanedNotes)}");
        }

        var nearby = OtherNearbyTitles
            .Select(title => PromptTemplates.EscapePromptDelimiters(SwiftText.TrimWhitespaceAndNewlines(title)))
            .Where(nearbyTitle => nearbyTitle.Length != 0)
            .Take(3)
            .ToList();
        if (nearby.Count != 0)
        {
            lines.Add($"Other nearby events: {string.Join(", ", nearby)}");
        }

        lines.Add("</CALENDAR_EVENT>");
        return string.Join("\n", lines);
    }

    // MARK: - Formatting & Extraction Helpers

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

    private static readonly HashSet<string> GenericTitleWords = new(StringComparer.Ordinal)
    {
        "call", "meeting", "sync", "intro", "introduction", "chat",
        "zoom", "meet", "teams", "webex", "whereby", "facetime",
        "hold", "catch", "catchup", "weekly", "daily", "monthly",
        "biweekly", "quarterly", "review", "check", "checkin",
        "touch", "base", "touchbase", "standup", "followup", "follow",
        "update", "updates", "session", "discussion", "coffee",
        "lunch", "dinner", "prep", "working", "focus", "block",
        "busy", "tentative", "notes", "agenda", "recap", "debrief",
        "kickoff", "with", "and", "for", "the", "from", "about",
        "quick", "brief", "invite", "re", "fw", "fwd",
    };

    private static readonly HashSet<string> CommonSecondLevelTLDs = new(StringComparer.Ordinal)
    {
        "co", "com", "org", "net", "gov", "ac", "edu",
    };

    private const string TrimPunctuation = ".,;:!?()[]{}<>\"'—–-/\\|+";

    private const string TitleSeparators = "/\\,:;|()[]{}<>—–+";

    private static bool IsTrimCharacter(char c) =>
        SwiftText.IsWhitespaceOrNewline(c) || TrimPunctuation.Contains(c, StringComparison.Ordinal);

    private static string CleanVocabularyTerm(string raw)
    {
        var trimmed = SwiftText.Trim(raw, IsTrimCharacter);
        var components = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", components);
    }

    private static string? InformativeDomainStem(string email)
    {
        var normalized = SwiftText.TrimWhitespaceAndNewlines(email).ToLowerInvariant();
        var atIndex = normalized.LastIndexOf('@');
        if (atIndex < 0)
        {
            return null;
        }
        var domain = normalized[(atIndex + 1)..];
        if (domain.Length == 0 || domain.EndsWith(".calendar.google.com", StringComparison.Ordinal))
        {
            return null;
        }

        var labels = domain.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2)
        {
            return null;
        }

        string stem;
        if (labels.Length >= 3
            && SwiftText.CharacterCount(labels[^1]) == 2
            && CommonSecondLevelTLDs.Contains(labels[^2]))
        {
            stem = labels[^3];
        }
        else
        {
            stem = labels[^2];
        }

        if (SwiftText.CharacterCount(stem) < 2
            || !stem.Any(char.IsLetter)
            || PersonalEmailDomains.Contains(stem))
        {
            return null;
        }

        var words = stem
            .Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Select(part => char.ToUpperInvariant(part[0]).ToString() + part[1..])
            .Where(part => part.Length != 0)
            .ToList();
        return words.Count == 0 ? null : string.Join(" ", words);
    }

    private static List<string> ExtractTitleProperTerms(string title)
    {
        var rawTokens = new List<string>();
        var tokenStart = 0;
        for (var i = 0; i <= title.Length; i++)
        {
            if (i == title.Length
                || SwiftText.IsWhitespaceOrNewline(title[i])
                || TitleSeparators.Contains(title[i], StringComparison.Ordinal))
            {
                rawTokens.Add(title[tokenStart..i]);
                tokenStart = i + 1;
            }
        }

        var results = new List<string>();
        foreach (var rawToken in rawTokens)
        {
            var token = SwiftText.Trim(rawToken, IsTrimCharacter);
            if (token.Length == 0
                || !char.IsUpper(token[0])
                || token.Count(char.IsLetter) < 2)
            {
                continue;
            }
            var lower = token.ToLowerInvariant();
            var collapsedHyphens = lower.Replace("-", "", StringComparison.Ordinal);
            if (GenericTitleWords.Contains(lower) || GenericTitleWords.Contains(collapsedHyphens))
            {
                continue;
            }
            results.Add(token);
        }
        return results;
    }

    private static string FormatAttendee(CalendarAttendee attendee)
    {
        var displayName = SwiftText.TrimWhitespaceAndNewlines(attendee.Name);
        var parts = new List<string> { displayName.Length == 0 ? "Unknown" : displayName };

        if (attendee.Email is not null
            && SwiftText.TrimWhitespaceAndNewlines(attendee.Email) is { Length: > 0 } email
            && !string.Equals(email, displayName, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"<{email}>");
        }

        var status = SwiftText.TrimWhitespaceAndNewlines(attendee.Status);
        if (status.Length != 0)
        {
            parts.Add($"[{status}]");
        }

        if (attendee.IsOrganizer)
        {
            parts.Add("(organizer)");
        }

        return string.Join(" ", parts);
    }

    private static string FormatTimeRange(
        DateTimeOffset start,
        DateTimeOffset end,
        DateTimeOffset now,
        TimeZoneInfo timeZone,
        bool isAllDay)
    {
        // Windows: DateFormatter "MMM d, yyyy h:mm a" with en_US_POSIX -> invariant culture "MMM d, yyyy h:mm tt".
        const string fullFormat = "MMM d, yyyy h:mm tt";
        const string timeOnlyFormat = "h:mm tt";
        var localStart = TimeZoneInfo.ConvertTime(start, timeZone);
        var localEnd = TimeZoneInfo.ConvertTime(end, timeZone);

        var sameDay = localStart.Date == localEnd.Date;
        var startString = localStart.ToString(fullFormat, CultureInfo.InvariantCulture);
        var endString = localEnd.ToString(sameDay ? timeOnlyFormat : fullFormat, CultureInfo.InvariantCulture);
        var tzAbbr = SwiftTimeZone.Abbreviation(timeZone, start);

        string phase;
        if (isAllDay)
        {
            phase = "all day";
        }
        else if (start <= now && end >= now)
        {
            phase = "in progress";
        }
        else if (start > now)
        {
            var mins = Math.Max(1, (int)Math.Ceiling((start - now).TotalSeconds / 60.0));
            phase = string.Create(CultureInfo.InvariantCulture, $"starts in {mins}m");
        }
        else
        {
            var mins = Math.Max(1, (int)Math.Floor((now - end).TotalSeconds / 60.0));
            phase = string.Create(CultureInfo.InvariantCulture, $"ended {mins}m ago");
        }

        return $"{startString} – {endString} ({tzAbbr}) [{phase}]";
    }

    private static string? SanitizeNotes(string raw, int maxLength)
    {
        var normalized = raw
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);

        var lines = normalized.Split('\n');
        var filtered = new List<string>();
        var inGoogleMeetBlock = false;
        var previousWasBlank = false;

        foreach (var line in lines)
        {
            var trimmed = SwiftText.Trim(line, c => char.IsWhiteSpace(c) && !SwiftText.IsNewline(c));
            var lower = trimmed.ToLowerInvariant();

            // Google Meet auto-generated delimiter block
            if (trimmed.StartsWith("-::~:~::", StringComparison.Ordinal))
            {
                inGoogleMeetBlock = !inGoogleMeetBlock;
                continue;
            }
            if (inGoogleMeetBlock)
            {
                continue;
            }

            // Microsoft Teams footer cutoff
            if (lower.StartsWith("microsoft teams need help?", StringComparison.Ordinal)
                || lower.StartsWith("microsoft teams meeting", StringComparison.Ordinal)
                || lower == "join the meeting now")
            {
                break;
            }

            // Pure separator lines (e.g. "________", "--------", "========")
            if (SwiftText.CharacterCount(trimmed) >= 6
                && trimmed.All(c => c is '_' or '-' or '=' or '~' or '*'))
            {
                continue;
            }

            // Common conferencing boilerplate lines
            if (lower.StartsWith("join zoom meeting", StringComparison.Ordinal)
                || lower.StartsWith("meeting id:", StringComparison.Ordinal)
                || lower.StartsWith("passcode:", StringComparison.Ordinal)
                || lower.StartsWith("one tap mobile", StringComparison.Ordinal)
                || lower.StartsWith("dial by your location", StringComparison.Ordinal)
                || lower.StartsWith("find your local number:", StringComparison.Ordinal)
                || lower.StartsWith("please do not edit this section", StringComparison.Ordinal)
                || lower.StartsWith("join with google meet", StringComparison.Ordinal)
                || lower.StartsWith("learn more about meet at", StringComparison.Ordinal))
            {
                continue;
            }

            if (trimmed.Length == 0)
            {
                if (!previousWasBlank && filtered.Count != 0)
                {
                    filtered.Add("");
                    previousWasBlank = true;
                }
            }
            else
            {
                filtered.Add(trimmed);
                previousWasBlank = false;
            }
        }

        while (filtered.Count != 0 && filtered[^1].Length == 0)
        {
            filtered.RemoveAt(filtered.Count - 1);
        }

        var joined = SwiftText.TrimWhitespaceAndNewlines(string.Join("\n", filtered));
        if (joined.Length == 0)
        {
            return null;
        }

        if (SwiftText.CharacterCount(joined) <= maxLength)
        {
            return joined;
        }

        var cutoff = Math.Max(1, maxLength - 1);
        var truncated = SwiftText.TrimWhitespaceAndNewlines(SwiftText.PrefixCharacters(joined, cutoff));
        return truncated + "…";
    }
}

public sealed record CalendarFetchResult
{
    public CalendarFetchResult(CalendarAccessStatus status, CalendarMeetingContext? meeting, int candidateCount)
    {
        Status = status;
        Meeting = meeting;
        CandidateCount = candidateCount;
    }

    public CalendarAccessStatus Status { get; }

    public CalendarMeetingContext? Meeting { get; }

    public int CandidateCount { get; }
}
