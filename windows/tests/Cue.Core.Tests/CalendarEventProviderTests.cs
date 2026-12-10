// Ported from macos/Tests/CueCoreTests/CalendarEventProviderTests.swift @ upstream 3c93cab
// Windows: CalendarEventProvider.selectBestMeeting is CalendarMeetingSelector.SelectBestMeeting (plan 011);
// the macOS app-bundle entitlements test is skipped.

using Cue.Core.Calendar;

namespace Cue.Core.Tests;

public class CalendarEventProviderTests
{
    private static readonly TimeZoneInfo LosAngeles = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    private static DateTimeOffset MakeDate(
        int hour,
        int minute,
        int year = 2026,
        int month = 5,
        int day = 14,
        TimeZoneInfo? timeZone = null)
    {
        var zone = timeZone ?? LosAngeles;
        var local = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    [Fact(DisplayName = "selectBestMeeting ignores all-day and out-of-window events")]
    public void SelectBestMeetingIgnoresAllDayAndOutOfWindowEvents()
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var now = MakeDate(hour: 10, minute: 0, timeZone: tz);

        var allDayConference = new CalendarMeetingContext(
            title: "Northwind Offsite",
            calendarName: "Work",
            startDate: MakeDate(hour: 0, minute: 0, timeZone: tz),
            endDate: MakeDate(day: 15, hour: 0, minute: 0, timeZone: tz),
            url: new Uri("https://zoom.us/j/111111111"),
            attendees:
            [
                new CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io", isOrganizer: true),
            ],
            isAllDay: true);

        // Ended 16 minutes before `now` (outside the -15m grace window)
        var endedTooLongAgo = new CalendarMeetingContext(
            title: "Early Standup",
            calendarName: "Work",
            startDate: now.AddSeconds(-46 * 60),
            endDate: now.AddSeconds(-16 * 60),
            attendees:
            [
                new CalendarAttendee(name: "Bob Chen", email: "bob@acme.example"),
            ]);

        // Starts 21 minutes after `now` (outside the +20m lookahead window)
        var startsTooLate = new CalendarMeetingContext(
            title: "Future Roadmap Sync",
            calendarName: "Work",
            startDate: now.AddSeconds(21 * 60),
            endDate: now.AddSeconds(51 * 60),
            url: new Uri("https://meet.google.com/abc-defg-hij"),
            attendees:
            [
                new CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io"),
            ]);

        var selected = CalendarMeetingSelector.SelectBestMeeting(
            [allDayConference, endedTooLongAgo, startsTooLate],
            now: now);
        Assert.Null(selected);

        // Boundary events inside [-15m, +20m] are eligible
        var startsInTwenty = new CalendarMeetingContext(
            title: "Acme Architecture Review",
            calendarName: "Work",
            startDate: now.AddSeconds(20 * 60),
            endDate: now.AddSeconds(50 * 60),
            attendees:
            [
                new CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io"),
            ]);
        var boundarySelected = CalendarMeetingSelector.SelectBestMeeting(
            [allDayConference, endedTooLongAgo, startsTooLate, startsInTwenty],
            now: now);
        Assert.Equal("Acme Architecture Review", boundarySelected?.Title);
        Assert.True(boundarySelected?.OtherNearbyTitles.IsEmpty == true);
    }

    [Fact(DisplayName = "selectBestMeeting prefers active external meeting with video link over overlapping solo focus hold")]
    public void SelectBestMeetingPrefersExternalMeetingOverFocusHold()
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var now = MakeDate(hour: 10, minute: 10, timeZone: tz);

        var soloFocusHold = new CalendarMeetingContext(
            title: "Focus Block",
            calendarName: "Work",
            startDate: MakeDate(hour: 9, minute: 0, timeZone: tz),
            endDate: MakeDate(hour: 12, minute: 0, timeZone: tz),
            attendees:
            [
                new CalendarAttendee(name: "Morgan Taylor", email: "morgan@acme.example", isCurrentUser: true, isOrganizer: true),
            ]);

        var activeExternalMeeting = new CalendarMeetingContext(
            title: "Northwind Partnership Call",
            calendarName: "Work",
            startDate: MakeDate(hour: 10, minute: 0, timeZone: tz),
            endDate: MakeDate(hour: 10, minute: 30, timeZone: tz),
            url: new Uri("https://zoom.us/j/987654321"),
            attendees:
            [
                new CalendarAttendee(name: "Morgan Taylor", email: "morgan@acme.example", isCurrentUser: true),
                new CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io", isOrganizer: true, status: "accepted"),
            ]);

        var recentlyEndedMeeting = new CalendarMeetingContext(
            title: "Prior Design Sync",
            calendarName: "Work",
            startDate: MakeDate(hour: 9, minute: 30, timeZone: tz),
            endDate: MakeDate(hour: 10, minute: 0, timeZone: tz),
            location: "https://meet.google.com/xyz-uvwx-yzq",
            attendees:
            [
                new CalendarAttendee(name: "Priya Patel", email: "priya@kestrel-bio.com"),
            ]);

        var selected = CalendarMeetingSelector.SelectBestMeeting(
            [soloFocusHold, recentlyEndedMeeting, activeExternalMeeting],
            now: now);
        Assert.Equal("Northwind Partnership Call", selected?.Title);
        Assert.Equal(["Prior Design Sync", "Focus Block"], selected?.OtherNearbyTitles ?? []);
    }

    [Fact(DisplayName = "selectBestMeeting populates up to 3 distinct otherNearbyTitles excluding winner and all-day events")]
    public void SelectBestMeetingPopulatesUpToThreeDistinctOtherNearbyTitles()
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var now = MakeDate(hour: 14, minute: 5, timeZone: tz);

        var winner = new CalendarMeetingContext(
            title: "Acme Q3 Planning",
            calendarName: "Work",
            startDate: MakeDate(hour: 14, minute: 0, timeZone: tz),
            endDate: MakeDate(hour: 14, minute: 45, timeZone: tz),
            url: new Uri("https://meet.google.com/aaa-bbbb-ccc"),
            attendees:
            [
                new CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io", isOrganizer: true),
                new CalendarAttendee(name: "Bob Chen", email: "bob@northwind.io"),
            ]);

        // Duplicate title matching winner (different casing + whitespace) should be excluded
        var duplicateOfWinner = new CalendarMeetingContext(
            title: "  acme q3 planning  ",
            calendarName: "Shared",
            startDate: MakeDate(hour: 14, minute: 0, timeZone: tz),
            endDate: MakeDate(hour: 14, minute: 30, timeZone: tz));

        var allDay = new CalendarMeetingContext(
            title: "Company Holiday",
            calendarName: "Holidays",
            startDate: MakeDate(hour: 0, minute: 0, timeZone: tz),
            endDate: MakeDate(day: 15, hour: 0, minute: 0, timeZone: tz),
            isAllDay: true);

        var nearbyOne = new CalendarMeetingContext(
            title: "Security Review",
            calendarName: "Work",
            startDate: MakeDate(hour: 14, minute: 0, timeZone: tz),
            endDate: MakeDate(hour: 14, minute: 30, timeZone: tz),
            attendees: [new CalendarAttendee(name: "Priya Patel", email: "priya@acme.example")]);

        // Case-insensitive duplicate of nearbyOne (lower-scored mirrored copy)
        var nearbyOneDup = new CalendarMeetingContext(
            title: "security review",
            calendarName: "Backup",
            startDate: MakeDate(hour: 14, minute: 0, timeZone: tz),
            endDate: MakeDate(hour: 14, minute: 30, timeZone: tz));

        var nearbyTwo = new CalendarMeetingContext(
            title: "Product Triage",
            calendarName: "Work",
            startDate: MakeDate(hour: 14, minute: 10, timeZone: tz),
            endDate: MakeDate(hour: 14, minute: 40, timeZone: tz));

        var nearbyThree = new CalendarMeetingContext(
            title: "Design Critique",
            calendarName: "Work",
            startDate: MakeDate(hour: 14, minute: 15, timeZone: tz),
            endDate: MakeDate(hour: 14, minute: 45, timeZone: tz));

        var nearbyFour = new CalendarMeetingContext(
            title: "Overflow Hold",
            calendarName: "Work",
            startDate: MakeDate(hour: 14, minute: 20, timeZone: tz),
            endDate: MakeDate(hour: 14, minute: 50, timeZone: tz));

        var selected = CalendarMeetingSelector.SelectBestMeeting(
            [allDay, duplicateOfWinner, nearbyFour, nearbyTwo, nearbyOneDup, winner, nearbyThree, nearbyOne],
            now: now);

        Assert.Equal("Acme Q3 Planning", selected?.Title);
        var others = selected?.OtherNearbyTitles ?? [];
        Assert.Equal(3, others.Count);
        Assert.Equal(["Security Review", "Product Triage", "Design Critique"], others);
        Assert.DoesNotContain("Company Holiday", others);
        Assert.DoesNotContain("Overflow Hold", others);
        Assert.DoesNotContain(others, title => title.Equals("acme q3 planning", StringComparison.OrdinalIgnoreCase));
    }

    [Fact(DisplayName = "CalendarMeetingContext.vocabularyTerms extracts external names, company stems, and proper title terms while filtering noise")]
    public void VocabularyTermsExtractionAndFiltering()
    {
        var tz = TimeZoneInfo.Utc;
        var start = MakeDate(hour: 15, minute: 0, timeZone: tz);
        var end = MakeDate(hour: 15, minute: 30, timeZone: tz);

        var context = new CalendarMeetingContext(
            title: "Intro Call / Sync: Acme & CloudDB Zoom Meeting",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            attendees:
            [
                // Current user must be excluded (both name and domain stem)
                new CalendarAttendee(
                    name: "Morgan Taylor",
                    email: "morgan@selfcorp.io",
                    isCurrentUser: true,
                    isOrganizer: true),
                // External attendee with personal email domain (name kept, gmail excluded)
                new CalendarAttendee(
                    name: "Jordan Lee",
                    email: "jordan@gmail.com"),
                // External organizer with informative domain stem (prioritized first)
                new CalendarAttendee(
                    name: "Alice Smith",
                    email: "alice@northwind.io",
                    isOrganizer: true),
                // External attendee with personal iCloud email
                new CalendarAttendee(
                    name: "Samira Vance",
                    email: "samira@icloud.com"),
                // External attendee with compound ccTLD domain
                new CalendarAttendee(
                    name: "Bob Chen",
                    email: "bob@kestrel-bio.co.uk"),
                // Email-only attendee name: raw email omitted, informative domain stem still extracted
                new CalendarAttendee(
                    name: "ops@helio-labs.com",
                    email: null),
                // Google Calendar resource address should be ignored for domain stem
                new CalendarAttendee(
                    name: "room@resource.calendar.google.com",
                    email: "room@resource.calendar.google.com"),
            ]);

        var terms = context.VocabularyTerms;

        // Organizer name comes first, followed by remaining external attendee names
        Assert.Equal("Alice Smith", terms.Count > 0 ? terms[0] : null);
        Assert.Contains("Jordan Lee", terms);
        Assert.Contains("Samira Vance", terms);
        Assert.Contains("Bob Chen", terms);

        // Informative company domain stems extracted
        Assert.Contains("Northwind", terms);
        Assert.Contains("Kestrel Bio", terms);
        Assert.Contains("Helio Labs", terms);

        // Capitalized proper title terms extracted
        Assert.Contains("Acme", terms);
        Assert.Contains("CloudDB", terms);

        // Current user and their company excluded
        Assert.DoesNotContain("Morgan Taylor", terms);
        Assert.DoesNotContain("Selfcorp", terms);

        // Personal email domains and calendar resources excluded
        var lowerTerms = terms.Select(term => term.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("gmail", lowerTerms);
        Assert.DoesNotContain("icloud", lowerTerms);
        Assert.DoesNotContain("resource", lowerTerms);
        Assert.DoesNotContain("google", lowerTerms);

        // Generic meeting title words excluded
        foreach (var genericWord in new[] { "call", "meeting", "sync", "zoom", "intro" })
        {
            Assert.DoesNotContain(genericWord, lowerTerms);
        }

        // No raw email addresses or URLs
        Assert.DoesNotContain(terms, term => term.Contains('@', StringComparison.Ordinal));
        Assert.DoesNotContain(terms, term => term.Contains("://", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "CalendarMeetingContext.vocabularyTerms deduplicates case-insensitively and caps at 20 terms")]
    public void VocabularyTermsDeduplicationAndCap()
    {
        var now = DateTimeOffset.Now;
        var attendees = Enumerable.Range(1, 25)
            .Select(idx => new CalendarAttendee(
                name: $"Person {idx}",
                email: $"person{idx}@company{idx}.io"))
            .ToList();
        var duplicateAttendee = new CalendarAttendee(
            name: "person 1",
            email: "alt@COMPANY1.IO");

        var context = new CalendarMeetingContext(
            title: "Acme Northwind Sync",
            calendarName: "Work",
            startDate: now,
            endDate: now.AddSeconds(1800),
            attendees: [.. attendees, duplicateAttendee]);

        var terms = context.VocabularyTerms;
        Assert.Equal(20, terms.Count);
        Assert.Equal(terms.Count, terms.Select(term => term.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal).Count);
    }

    [Fact(DisplayName = "CalendarMeetingContext.formattedPromptBlock emits complete <CALENDAR_EVENT> with capped sanitized notes and nearby events")]
    public void FormattedPromptBlockIncludesAllSectionsAndCapsNotes()
    {
        var tz = TimeZoneInfo.Utc;
        var start = MakeDate(year: 2026, month: 5, day: 14, hour: 15, minute: 0, timeZone: tz);
        var end = MakeDate(year: 2026, month: 5, day: 14, hour: 15, minute: 45, timeZone: tz);
        var now = MakeDate(year: 2026, month: 5, day: 14, hour: 15, minute: 10, timeZone: tz);

        var longAgendaBody = string.Join(
            " ",
            Enumerable.Repeat(
                "Discuss Q3 enterprise rollout milestones and latency benchmarks with Northwind engineering.",
                10));

        // Windows: the Swift literal is LF-delimited; built line by line to avoid the file's CRLF.
        var rawNotes = string.Join(
            "\n",
            "-::~:~::~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~::~:~::-",
            "Please do not edit this section of the description.",
            "Join with Google Meet: https://meet.google.com/abc-defg-hij",
            "-::~:~::~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~::~:~::-",
            "Join Zoom Meeting",
            "Meeting ID: 123 456 7890",
            "Passcode: 999999",
            "________________________________________",
            $"Agenda: {longAgendaBody}",
            "Microsoft Teams Need help?",
            "Join the meeting now");

        var context = new CalendarMeetingContext(
            title: "Northwind Enterprise Demo",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            location: "Conference Room B",
            url: new Uri("https://zoom.us/j/1234567890"),
            notes: rawNotes,
            attendees:
            [
                new CalendarAttendee(
                    name: "Morgan Taylor",
                    email: "morgan@acme.example",
                    isCurrentUser: true,
                    status: "accepted"),
                new CalendarAttendee(
                    name: "Alice Smith",
                    email: "alice@northwind.io",
                    isOrganizer: true,
                    status: "accepted"),
                new CalendarAttendee(
                    name: "Bob Chen",
                    email: "bob@northwind.io",
                    status: "tentative"),
            ],
            otherNearbyTitles: ["Team Standup", "Design Critique", "Vendor Review", "Ignored Fourth"]);

        var block = context.FormattedPromptBlock(now: now, timeZone: tz);

        Assert.StartsWith("<CALENDAR_EVENT>\n", block, StringComparison.Ordinal);
        Assert.EndsWith("\n</CALENDAR_EVENT>", block, StringComparison.Ordinal);
        Has(block, "Title: Northwind Enterprise Demo");
        Has(block, "When: May 14, 2026 3:00 PM – 3:45 PM (GMT) [in progress]");
        Has(block, "Calendar: Work");
        Has(block, "- Alice Smith <alice@northwind.io> [accepted] (organizer)");
        Has(block, "- Bob Chen <bob@northwind.io> [tentative]");
        Lacks(block, "Morgan Taylor");
        Has(block, "Location: Conference Room B");
        Has(block, "URL: https://zoom.us/j/1234567890");
        Has(block, "Other nearby events: Team Standup, Design Critique, Vendor Review");
        Lacks(block, "Ignored Fourth");

        // Notes must strip conferencing boilerplate and cap length to <= 600 chars
        var notesLine = block
            .Split("\n")
            .FirstOrDefault(line => line.StartsWith("Notes: ", StringComparison.Ordinal));
        Assert.NotNull(notesLine);
        var notesValue = notesLine["Notes: ".Length..];
        Assert.True(new System.Globalization.StringInfo(notesValue).LengthInTextElements <= 600);
        Assert.EndsWith("…", notesValue, StringComparison.Ordinal);
        Has(notesValue, "Agenda: Discuss Q3 enterprise rollout milestones");
        Lacks(notesValue, "Join Zoom Meeting");
        Lacks(notesValue, "Meeting ID:");
        Lacks(notesValue, "Microsoft Teams Need help?");
        Lacks(notesValue, "Please do not edit this section");
    }

    [Fact(DisplayName = "CalendarMeetingContext.formattedPromptBlock handles empty attendees and upcoming/ended timing phases")]
    public void FormattedPromptBlockEmptyAttendeesAndTimingPhases()
    {
        var tz = TimeZoneInfo.Utc;
        var start = MakeDate(year: 2026, month: 5, day: 14, hour: 16, minute: 0, timeZone: tz);
        var end = MakeDate(year: 2026, month: 5, day: 14, hour: 16, minute: 30, timeZone: tz);

        var soloMeeting = new CalendarMeetingContext(
            title: "Solo Prep",
            calendarName: "Personal",
            startDate: start,
            endDate: end,
            attendees:
            [
                new CalendarAttendee(name: "Morgan Taylor", email: "morgan@acme.example", isCurrentUser: true),
            ]);

        var beforeStart = start.AddSeconds(-7 * 60);
        var upcomingBlock = soloMeeting.FormattedPromptBlock(now: beforeStart, timeZone: tz);
        Has(upcomingBlock, "[starts in 7m]");
        Has(upcomingBlock, "Attendees: (none listed)");
        Lacks(upcomingBlock, "Location:");
        Lacks(upcomingBlock, "URL:");
        Lacks(upcomingBlock, "Notes:");
        Lacks(upcomingBlock, "Other nearby events:");

        var afterEnd = end.AddSeconds(5 * 60);
        var endedBlock = soloMeeting.FormattedPromptBlock(now: afterEnd, timeZone: tz);
        Has(endedBlock, "[ended 5m ago]");
    }

    [Fact(DisplayName = "CalendarFetchResult preserves status, meeting, candidateCount, and Equatable semantics")]
    public void CalendarFetchResultInitializationAndEquality()
    {
        var tz = TimeZoneInfo.Utc;
        var start = MakeDate(year: 2026, month: 5, day: 14, hour: 17, minute: 0, timeZone: tz);
        var end = MakeDate(year: 2026, month: 5, day: 14, hour: 17, minute: 30, timeZone: tz);

        var meeting = new CalendarMeetingContext(
            title: "Northwind Architecture Review",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            attendees:
            [
                new CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io", isOrganizer: true),
            ]);

        var authorizedMatched = new CalendarFetchResult(
            status: CalendarAccessStatus.Authorized,
            meeting: meeting,
            candidateCount: 3);
        var authorizedMatchedCopy = new CalendarFetchResult(
            status: CalendarAccessStatus.Authorized,
            meeting: meeting,
            candidateCount: 3);
        var authorizedMatchedDifferentCount = new CalendarFetchResult(
            status: CalendarAccessStatus.Authorized,
            meeting: meeting,
            candidateCount: 2);
        var authorizedUnmatched = new CalendarFetchResult(
            status: CalendarAccessStatus.Authorized,
            meeting: null,
            candidateCount: 0);
        var notDetermined = new CalendarFetchResult(
            status: CalendarAccessStatus.NotDetermined,
            meeting: null,
            candidateCount: 0);
        var denied = new CalendarFetchResult(
            status: CalendarAccessStatus.Denied,
            meeting: null,
            candidateCount: 0);

        Assert.Equal(CalendarAccessStatus.Authorized, authorizedMatched.Status);
        Assert.Equal(meeting, authorizedMatched.Meeting);
        Assert.Equal(3, authorizedMatched.CandidateCount);
        Assert.Equal(authorizedMatchedCopy, authorizedMatched);
        Assert.NotEqual(authorizedMatchedDifferentCount, authorizedMatched);

        Assert.Equal(CalendarAccessStatus.Authorized, authorizedUnmatched.Status);
        Assert.Null(authorizedUnmatched.Meeting);
        Assert.Equal(0, authorizedUnmatched.CandidateCount);
        Assert.NotEqual(authorizedMatched, authorizedUnmatched);

        Assert.Equal(CalendarAccessStatus.NotDetermined, notDetermined.Status);
        Assert.Null(notDetermined.Meeting);
        Assert.Equal(0, notDetermined.CandidateCount);
        Assert.Equal(new CalendarFetchResult(status: CalendarAccessStatus.NotDetermined, meeting: null, candidateCount: 0), notDetermined);

        Assert.Equal(CalendarAccessStatus.Denied, denied.Status);
        Assert.Null(denied.Meeting);
        Assert.Equal(0, denied.CandidateCount);
        Assert.Equal(new CalendarFetchResult(status: CalendarAccessStatus.Denied, meeting: null, candidateCount: 0), denied);

        Assert.NotEqual(notDetermined, authorizedUnmatched);
        Assert.NotEqual(denied, authorizedUnmatched);
        Assert.NotEqual(denied, notDetermined);
    }

    [Fact(DisplayName = "CalendarMeetingContext.hasVideoConferenceLink detects links across url, location, and notes without false-positiving plain prose")]
    public void CalendarMeetingHasVideoConferenceLinkDetection()
    {
        var tz = TimeZoneInfo.Utc;
        var start = MakeDate(hour: 10, minute: 0, timeZone: tz);
        var end = MakeDate(hour: 10, minute: 30, timeZone: tz);

        var plainHold = new CalendarMeetingContext(
            title: "Focus Block",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            location: "Home Office",
            notes: "Remember not to mention facetime or webex casually; check medical.com and local.com.");
        Assert.False(plainHold.HasVideoConferenceLink);

        var notesCalLink = new CalendarMeetingContext(
            title: "Intro with Notes Link",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            notes: "Reschedule at https://cal.com/alex/30min");
        Assert.True(notesCalLink.HasVideoConferenceLink);

        // Notes-only link must NOT alter selectBestMeeting scoring vs a plain meeting of equal priority
        var scoredWithUrl = new CalendarMeetingContext(
            title: "Primary URL Meeting",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            url: new Uri("https://meet.google.com/abc-defg-hij"));
        var selectedPrimary = CalendarMeetingSelector.SelectBestMeeting(
            [notesCalLink, scoredWithUrl],
            now: start.AddSeconds(5 * 60));
        Assert.Equal("Primary URL Meeting", selectedPrimary?.Title);

        var urlZoom = new CalendarMeetingContext(
            title: "Product Sync",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            url: new Uri("https://us02web.zoom.us/j/123456789"));
        Assert.True(urlZoom.HasVideoConferenceLink);

        var locationMeet = new CalendarMeetingContext(
            title: "Design Review",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            location: "https://meet.google.com/abc-defg-hij");
        Assert.True(locationMeet.HasVideoConferenceLink);

        var notesTeams = new CalendarMeetingContext(
            title: "Partner Intro",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            notes: "Join here: https://teams.microsoft.com/l/meetup-join/19%3ameeting");
        Assert.True(notesTeams.HasVideoConferenceLink);

        // Explicit override is respected and preserved by selectBestMeeting
        var explicitOverride = new CalendarMeetingContext(
            title: "Custom Video Tool",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            hasVideoConferenceLink: true);
        Assert.True(explicitOverride.HasVideoConferenceLink);

        var selected = CalendarMeetingSelector.SelectBestMeeting(
            [plainHold, explicitOverride],
            now: start.AddSeconds(5 * 60));
        Assert.Equal("Custom Video Tool", selected?.Title);
        Assert.True(selected?.HasVideoConferenceLink == true);
    }

    [Fact(
        DisplayName = "App bundle entitlements and Info.plist declare required Calendar access keys for Hardened Runtime",
        Skip = "macOS bundle entitlements")]
    public void AppBundleDeclaresCalendarEntitlementAndUsageDescription()
    {
    }

    private static void Has(string actual, string expected) =>
        Assert.True(actual.Contains(expected, StringComparison.Ordinal), $"Expected to contain: {expected}");

    private static void Lacks(string actual, string unexpected) =>
        Assert.False(actual.Contains(unexpected, StringComparison.Ordinal), $"Expected not to contain: {unexpected}");
}
