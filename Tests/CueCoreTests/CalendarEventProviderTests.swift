import Foundation
import Testing
@testable import CueCore

@Suite("CalendarEventProvider & CalendarMeetingContext")
struct CalendarEventProviderTests {

    private static func makeDate(
        year: Int = 2026,
        month: Int = 5,
        day: Int = 14,
        hour: Int,
        minute: Int,
        timeZone: TimeZone = TimeZone(identifier: "America/Los_Angeles")!
    ) -> Date {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = timeZone
        return calendar.date(
            from: DateComponents(
                timeZone: timeZone,
                year: year,
                month: month,
                day: day,
                hour: hour,
                minute: minute
            )
        )!
    }

    @Test("selectBestMeeting ignores all-day and out-of-window events")
    func selectBestMeetingIgnoresAllDayAndOutOfWindowEvents() {
        let tz = TimeZone(identifier: "America/Los_Angeles")!
        let now = Self.makeDate(hour: 10, minute: 0, timeZone: tz)

        let allDayConference = CalendarMeetingContext(
            title: "Northwind Offsite",
            calendarName: "Work",
            startDate: Self.makeDate(hour: 0, minute: 0, timeZone: tz),
            endDate: Self.makeDate(day: 15, hour: 0, minute: 0, timeZone: tz),
            url: URL(string: "https://zoom.us/j/111111111"),
            attendees: [
                CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io", isOrganizer: true)
            ],
            isAllDay: true
        )

        // Ended 16 minutes before `now` (outside the -15m grace window)
        let endedTooLongAgo = CalendarMeetingContext(
            title: "Early Standup",
            calendarName: "Work",
            startDate: now.addingTimeInterval(-46 * 60),
            endDate: now.addingTimeInterval(-16 * 60),
            attendees: [
                CalendarAttendee(name: "Bob Chen", email: "bob@acme.example")
            ]
        )

        // Starts 21 minutes after `now` (outside the +20m lookahead window)
        let startsTooLate = CalendarMeetingContext(
            title: "Future Roadmap Sync",
            calendarName: "Work",
            startDate: now.addingTimeInterval(21 * 60),
            endDate: now.addingTimeInterval(51 * 60),
            url: URL(string: "https://meet.google.com/abc-defg-hij"),
            attendees: [
                CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io")
            ]
        )

        let selected = CalendarEventProvider.selectBestMeeting(
            from: [allDayConference, endedTooLongAgo, startsTooLate],
            now: now
        )
        #expect(selected == nil)

        // Boundary events inside [-15m, +20m] are eligible
        let startsInTwenty = CalendarMeetingContext(
            title: "Acme Architecture Review",
            calendarName: "Work",
            startDate: now.addingTimeInterval(20 * 60),
            endDate: now.addingTimeInterval(50 * 60),
            attendees: [
                CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io")
            ]
        )
        let boundarySelected = CalendarEventProvider.selectBestMeeting(
            from: [allDayConference, endedTooLongAgo, startsTooLate, startsInTwenty],
            now: now
        )
        #expect(boundarySelected?.title == "Acme Architecture Review")
        #expect(boundarySelected?.otherNearbyTitles.isEmpty == true)
    }

    @Test("selectBestMeeting prefers active external meeting with video link over overlapping solo focus hold")
    func selectBestMeetingPrefersExternalMeetingOverFocusHold() {
        let tz = TimeZone(identifier: "America/Los_Angeles")!
        let now = Self.makeDate(hour: 10, minute: 10, timeZone: tz)

        let soloFocusHold = CalendarMeetingContext(
            title: "Focus Block",
            calendarName: "Work",
            startDate: Self.makeDate(hour: 9, minute: 0, timeZone: tz),
            endDate: Self.makeDate(hour: 12, minute: 0, timeZone: tz),
            attendees: [
                CalendarAttendee(name: "Morgan Taylor", email: "morgan@acme.example", isCurrentUser: true, isOrganizer: true)
            ]
        )

        let activeExternalMeeting = CalendarMeetingContext(
            title: "Northwind Partnership Call",
            calendarName: "Work",
            startDate: Self.makeDate(hour: 10, minute: 0, timeZone: tz),
            endDate: Self.makeDate(hour: 10, minute: 30, timeZone: tz),
            url: URL(string: "https://zoom.us/j/987654321"),
            attendees: [
                CalendarAttendee(name: "Morgan Taylor", email: "morgan@acme.example", isCurrentUser: true),
                CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io", isOrganizer: true, status: "accepted")
            ]
        )

        let recentlyEndedMeeting = CalendarMeetingContext(
            title: "Prior Design Sync",
            calendarName: "Work",
            startDate: Self.makeDate(hour: 9, minute: 30, timeZone: tz),
            endDate: Self.makeDate(hour: 10, minute: 0, timeZone: tz),
            location: "https://meet.google.com/xyz-uvwx-yzq",
            attendees: [
                CalendarAttendee(name: "Priya Patel", email: "priya@kestrel-bio.com")
            ]
        )

        let selected = CalendarEventProvider.selectBestMeeting(
            from: [soloFocusHold, recentlyEndedMeeting, activeExternalMeeting],
            now: now
        )
        #expect(selected?.title == "Northwind Partnership Call")
        #expect(selected?.otherNearbyTitles == ["Prior Design Sync", "Focus Block"])
    }

    @Test("selectBestMeeting populates up to 3 distinct otherNearbyTitles excluding winner and all-day events")
    func selectBestMeetingPopulatesUpToThreeDistinctOtherNearbyTitles() {
        let tz = TimeZone(identifier: "America/Los_Angeles")!
        let now = Self.makeDate(hour: 14, minute: 5, timeZone: tz)

        let winner = CalendarMeetingContext(
            title: "Acme Q3 Planning",
            calendarName: "Work",
            startDate: Self.makeDate(hour: 14, minute: 0, timeZone: tz),
            endDate: Self.makeDate(hour: 14, minute: 45, timeZone: tz),
            url: URL(string: "https://meet.google.com/aaa-bbbb-ccc"),
            attendees: [
                CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io", isOrganizer: true),
                CalendarAttendee(name: "Bob Chen", email: "bob@northwind.io")
            ]
        )

        // Duplicate title matching winner (different casing + whitespace) should be excluded
        let duplicateOfWinner = CalendarMeetingContext(
            title: "  acme q3 planning  ",
            calendarName: "Shared",
            startDate: Self.makeDate(hour: 14, minute: 0, timeZone: tz),
            endDate: Self.makeDate(hour: 14, minute: 30, timeZone: tz)
        )

        let allDay = CalendarMeetingContext(
            title: "Company Holiday",
            calendarName: "Holidays",
            startDate: Self.makeDate(hour: 0, minute: 0, timeZone: tz),
            endDate: Self.makeDate(day: 15, hour: 0, minute: 0, timeZone: tz),
            isAllDay: true
        )

        let nearbyOne = CalendarMeetingContext(
            title: "Security Review",
            calendarName: "Work",
            startDate: Self.makeDate(hour: 14, minute: 0, timeZone: tz),
            endDate: Self.makeDate(hour: 14, minute: 30, timeZone: tz),
            attendees: [CalendarAttendee(name: "Priya Patel", email: "priya@acme.example")]
        )

        // Case-insensitive duplicate of nearbyOne (lower-scored mirrored copy)
        let nearbyOneDup = CalendarMeetingContext(
            title: "security review",
            calendarName: "Backup",
            startDate: Self.makeDate(hour: 14, minute: 0, timeZone: tz),
            endDate: Self.makeDate(hour: 14, minute: 30, timeZone: tz)
        )

        let nearbyTwo = CalendarMeetingContext(
            title: "Product Triage",
            calendarName: "Work",
            startDate: Self.makeDate(hour: 14, minute: 10, timeZone: tz),
            endDate: Self.makeDate(hour: 14, minute: 40, timeZone: tz)
        )

        let nearbyThree = CalendarMeetingContext(
            title: "Design Critique",
            calendarName: "Work",
            startDate: Self.makeDate(hour: 14, minute: 15, timeZone: tz),
            endDate: Self.makeDate(hour: 14, minute: 45, timeZone: tz)
        )

        let nearbyFour = CalendarMeetingContext(
            title: "Overflow Hold",
            calendarName: "Work",
            startDate: Self.makeDate(hour: 14, minute: 20, timeZone: tz),
            endDate: Self.makeDate(hour: 14, minute: 50, timeZone: tz)
        )

        let selected = CalendarEventProvider.selectBestMeeting(
            from: [allDay, duplicateOfWinner, nearbyFour, nearbyTwo, nearbyOneDup, winner, nearbyThree, nearbyOne],
            now: now
        )

        #expect(selected?.title == "Acme Q3 Planning")
        let others = selected?.otherNearbyTitles ?? []
        #expect(others.count == 3)
        #expect(others == ["Security Review", "Product Triage", "Design Critique"])
        #expect(!others.contains("Company Holiday"))
        #expect(!others.contains("Overflow Hold"))
        #expect(!others.contains { $0.lowercased() == "acme q3 planning" })
    }

    @Test("CalendarMeetingContext.vocabularyTerms extracts external names, company stems, and proper title terms while filtering noise")
    func vocabularyTermsExtractionAndFiltering() {
        let tz = TimeZone(identifier: "UTC")!
        let start = Self.makeDate(hour: 15, minute: 0, timeZone: tz)
        let end = Self.makeDate(hour: 15, minute: 30, timeZone: tz)

        let context = CalendarMeetingContext(
            title: "Intro Call / Sync: Acme & CloudDB Zoom Meeting",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            attendees: [
                // Current user must be excluded (both name and domain stem)
                CalendarAttendee(
                    name: "Morgan Taylor",
                    email: "morgan@selfcorp.io",
                    isCurrentUser: true,
                    isOrganizer: true
                ),
                // External attendee with personal email domain (name kept, gmail excluded)
                CalendarAttendee(
                    name: "Jordan Lee",
                    email: "jordan@gmail.com"
                ),
                // External organizer with informative domain stem (prioritized first)
                CalendarAttendee(
                    name: "Alice Smith",
                    email: "alice@northwind.io",
                    isOrganizer: true
                ),
                // External attendee with personal iCloud email
                CalendarAttendee(
                    name: "Samira Vance",
                    email: "samira@icloud.com"
                ),
                // External attendee with compound ccTLD domain
                CalendarAttendee(
                    name: "Bob Chen",
                    email: "bob@kestrel-bio.co.uk"
                ),
                // Email-only attendee name: raw email omitted, informative domain stem still extracted
                CalendarAttendee(
                    name: "ops@helio-labs.com",
                    email: nil
                ),
                // Google Calendar resource address should be ignored for domain stem
                CalendarAttendee(
                    name: "room@resource.calendar.google.com",
                    email: "room@resource.calendar.google.com"
                )
            ]
        )

        let terms = context.vocabularyTerms

        // Organizer name comes first, followed by remaining external attendee names
        #expect(terms.first == "Alice Smith")
        #expect(terms.contains("Jordan Lee"))
        #expect(terms.contains("Samira Vance"))
        #expect(terms.contains("Bob Chen"))

        // Informative company domain stems extracted
        #expect(terms.contains("Northwind"))
        #expect(terms.contains("Kestrel Bio"))
        #expect(terms.contains("Helio Labs"))

        // Capitalized proper title terms extracted
        #expect(terms.contains("Acme"))
        #expect(terms.contains("CloudDB"))

        // Current user and their company excluded
        #expect(!terms.contains("Morgan Taylor"))
        #expect(!terms.contains("Selfcorp"))

        // Personal email domains and calendar resources excluded
        let lowerTerms = Set(terms.map { $0.lowercased() })
        #expect(!lowerTerms.contains("gmail"))
        #expect(!lowerTerms.contains("icloud"))
        #expect(!lowerTerms.contains("resource"))
        #expect(!lowerTerms.contains("google"))

        // Generic meeting title words excluded
        for genericWord in ["call", "meeting", "sync", "zoom", "intro"] {
            #expect(!lowerTerms.contains(genericWord))
        }

        // No raw email addresses or URLs
        #expect(!terms.contains { $0.contains("@") })
        #expect(!terms.contains { $0.contains("://") })
    }

    @Test("CalendarMeetingContext.vocabularyTerms deduplicates case-insensitively and caps at 20 terms")
    func vocabularyTermsDeduplicationAndCap() {
        let now = Date()
        let attendees = (1...25).map { idx in
            CalendarAttendee(
                name: "Person \(idx)",
                email: "person\(idx)@company\(idx).io"
            )
        }
        let duplicateAttendee = CalendarAttendee(
            name: "person 1",
            email: "alt@COMPANY1.IO"
        )

        let context = CalendarMeetingContext(
            title: "Acme Northwind Sync",
            calendarName: "Work",
            startDate: now,
            endDate: now.addingTimeInterval(1800),
            attendees: attendees + [duplicateAttendee]
        )

        let terms = context.vocabularyTerms
        #expect(terms.count == 20)
        #expect(Set(terms.map { $0.lowercased() }).count == terms.count)
    }

    @Test("CalendarMeetingContext.formattedPromptBlock emits complete <CALENDAR_EVENT> with capped sanitized notes and nearby events")
    func formattedPromptBlockIncludesAllSectionsAndCapsNotes() {
        let tz = TimeZone(identifier: "UTC")!
        let start = Self.makeDate(year: 2026, month: 5, day: 14, hour: 15, minute: 0, timeZone: tz)
        let end = Self.makeDate(year: 2026, month: 5, day: 14, hour: 15, minute: 45, timeZone: tz)
        let now = Self.makeDate(year: 2026, month: 5, day: 14, hour: 15, minute: 10, timeZone: tz)

        let longAgendaBody = Array(
            repeating: "Discuss Q3 enterprise rollout milestones and latency benchmarks with Northwind engineering.",
            count: 10
        ).joined(separator: " ")

        let rawNotes = """
        -::~:~::~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~::~:~::-
        Please do not edit this section of the description.
        Join with Google Meet: https://meet.google.com/abc-defg-hij
        -::~:~::~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~:~::~:~::-
        Join Zoom Meeting
        Meeting ID: 123 456 7890
        Passcode: 999999
        ________________________________________
        Agenda: \(longAgendaBody)
        Microsoft Teams Need help?
        Join the meeting now
        """

        let context = CalendarMeetingContext(
            title: "Northwind Enterprise Demo",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            location: "Conference Room B",
            url: URL(string: "https://zoom.us/j/1234567890"),
            notes: rawNotes,
            attendees: [
                CalendarAttendee(
                    name: "Morgan Taylor",
                    email: "morgan@acme.example",
                    isCurrentUser: true,
                    status: "accepted"
                ),
                CalendarAttendee(
                    name: "Alice Smith",
                    email: "alice@northwind.io",
                    isOrganizer: true,
                    status: "accepted"
                ),
                CalendarAttendee(
                    name: "Bob Chen",
                    email: "bob@northwind.io",
                    status: "tentative"
                )
            ],
            otherNearbyTitles: ["Team Standup", "Design Critique", "Vendor Review", "Ignored Fourth"]
        )

        let block = context.formattedPromptBlock(now: now, timeZone: tz)

        #expect(block.hasPrefix("<CALENDAR_EVENT>\n"))
        #expect(block.hasSuffix("\n</CALENDAR_EVENT>"))
        #expect(block.contains("Title: Northwind Enterprise Demo"))
        #expect(block.contains("When: May 14, 2026 3:00 PM – 3:45 PM (GMT) [in progress]"))
        #expect(block.contains("Calendar: Work"))
        #expect(block.contains("- Alice Smith <alice@northwind.io> [accepted] (organizer)"))
        #expect(block.contains("- Bob Chen <bob@northwind.io> [tentative]"))
        #expect(!block.contains("Morgan Taylor"))
        #expect(block.contains("Location: Conference Room B"))
        #expect(block.contains("URL: https://zoom.us/j/1234567890"))
        #expect(block.contains("Other nearby events: Team Standup, Design Critique, Vendor Review"))
        #expect(!block.contains("Ignored Fourth"))

        // Notes must strip conferencing boilerplate and cap length to <= 600 chars
        let notesLine = block
            .components(separatedBy: "\n")
            .first(where: { $0.hasPrefix("Notes: ") })
        #expect(notesLine != nil)
        let notesValue = String(notesLine!.dropFirst("Notes: ".count))
        #expect(notesValue.count <= 600)
        #expect(notesValue.hasSuffix("…"))
        #expect(notesValue.contains("Agenda: Discuss Q3 enterprise rollout milestones"))
        #expect(!notesValue.contains("Join Zoom Meeting"))
        #expect(!notesValue.contains("Meeting ID:"))
        #expect(!notesValue.contains("Microsoft Teams Need help?"))
        #expect(!notesValue.contains("Please do not edit this section"))
    }

    @Test("CalendarMeetingContext.formattedPromptBlock handles empty attendees and upcoming/ended timing phases")
    func formattedPromptBlockEmptyAttendeesAndTimingPhases() {
        let tz = TimeZone(identifier: "UTC")!
        let start = Self.makeDate(year: 2026, month: 5, day: 14, hour: 16, minute: 0, timeZone: tz)
        let end = Self.makeDate(year: 2026, month: 5, day: 14, hour: 16, minute: 30, timeZone: tz)

        let soloMeeting = CalendarMeetingContext(
            title: "Solo Prep",
            calendarName: "Personal",
            startDate: start,
            endDate: end,
            attendees: [
                CalendarAttendee(name: "Morgan Taylor", email: "morgan@acme.example", isCurrentUser: true)
            ]
        )

        let beforeStart = start.addingTimeInterval(-7 * 60)
        let upcomingBlock = soloMeeting.formattedPromptBlock(now: beforeStart, timeZone: tz)
        #expect(upcomingBlock.contains("[starts in 7m]"))
        #expect(upcomingBlock.contains("Attendees: (none listed)"))
        #expect(!upcomingBlock.contains("Location:"))
        #expect(!upcomingBlock.contains("URL:"))
        #expect(!upcomingBlock.contains("Notes:"))
        #expect(!upcomingBlock.contains("Other nearby events:"))

        let afterEnd = end.addingTimeInterval(5 * 60)
        let endedBlock = soloMeeting.formattedPromptBlock(now: afterEnd, timeZone: tz)
        #expect(endedBlock.contains("[ended 5m ago]"))
    }

    @Test("CalendarFetchResult preserves status, meeting, candidateCount, and Equatable semantics")
    func calendarFetchResultInitializationAndEquality() {
        let tz = TimeZone(identifier: "UTC")!
        let start = Self.makeDate(year: 2026, month: 5, day: 14, hour: 17, minute: 0, timeZone: tz)
        let end = Self.makeDate(year: 2026, month: 5, day: 14, hour: 17, minute: 30, timeZone: tz)

        let meeting = CalendarMeetingContext(
            title: "Northwind Architecture Review",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            attendees: [
                CalendarAttendee(name: "Alice Smith", email: "alice@northwind.io", isOrganizer: true)
            ]
        )

        let authorizedMatched = CalendarFetchResult(
            status: .authorized,
            meeting: meeting,
            candidateCount: 3
        )
        let authorizedMatchedCopy = CalendarFetchResult(
            status: .authorized,
            meeting: meeting,
            candidateCount: 3
        )
        let authorizedMatchedDifferentCount = CalendarFetchResult(
            status: .authorized,
            meeting: meeting,
            candidateCount: 2
        )
        let authorizedUnmatched = CalendarFetchResult(
            status: .authorized,
            meeting: nil,
            candidateCount: 0
        )
        let notDetermined = CalendarFetchResult(
            status: .notDetermined,
            meeting: nil,
            candidateCount: 0
        )
        let denied = CalendarFetchResult(
            status: .denied,
            meeting: nil,
            candidateCount: 0
        )

        #expect(authorizedMatched.status == .authorized)
        #expect(authorizedMatched.meeting == meeting)
        #expect(authorizedMatched.candidateCount == 3)
        #expect(authorizedMatched == authorizedMatchedCopy)
        #expect(authorizedMatched != authorizedMatchedDifferentCount)

        #expect(authorizedUnmatched.status == .authorized)
        #expect(authorizedUnmatched.meeting == nil)
        #expect(authorizedUnmatched.candidateCount == 0)
        #expect(authorizedUnmatched != authorizedMatched)

        #expect(notDetermined.status == .notDetermined)
        #expect(notDetermined.meeting == nil)
        #expect(notDetermined.candidateCount == 0)
        #expect(notDetermined == CalendarFetchResult(status: .notDetermined, meeting: nil, candidateCount: 0))

        #expect(denied.status == .denied)
        #expect(denied.meeting == nil)
        #expect(denied.candidateCount == 0)
        #expect(denied == CalendarFetchResult(status: .denied, meeting: nil, candidateCount: 0))

        #expect(authorizedUnmatched != notDetermined)
        #expect(authorizedUnmatched != denied)
        #expect(notDetermined != denied)
    }

    @Test("CalendarMeetingContext.hasVideoConferenceLink detects links across url, location, and notes without false-positiving plain prose")
    func calendarMeetingHasVideoConferenceLinkDetection() {
        let tz = TimeZone(identifier: "UTC")!
        let start = Self.makeDate(hour: 10, minute: 0, timeZone: tz)
        let end = Self.makeDate(hour: 10, minute: 30, timeZone: tz)

        let plainHold = CalendarMeetingContext(
            title: "Focus Block",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            location: "Home Office",
            notes: "Remember not to mention facetime or webex casually; check medical.com and local.com."
        )
        #expect(plainHold.hasVideoConferenceLink == false)

        let notesCalLink = CalendarMeetingContext(
            title: "Intro with Notes Link",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            notes: "Reschedule at https://cal.com/alex/30min"
        )
        #expect(notesCalLink.hasVideoConferenceLink == true)

        // Notes-only link must NOT alter selectBestMeeting scoring vs a plain meeting of equal priority
        let scoredWithUrl = CalendarMeetingContext(
            title: "Primary URL Meeting",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            url: URL(string: "https://meet.google.com/abc-defg-hij")
        )
        let selectedPrimary = CalendarEventProvider.selectBestMeeting(
            from: [notesCalLink, scoredWithUrl],
            now: start.addingTimeInterval(5 * 60)
        )
        #expect(selectedPrimary?.title == "Primary URL Meeting")

        let urlZoom = CalendarMeetingContext(
            title: "Product Sync",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            url: URL(string: "https://us02web.zoom.us/j/123456789")
        )
        #expect(urlZoom.hasVideoConferenceLink == true)

        let locationMeet = CalendarMeetingContext(
            title: "Design Review",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            location: "https://meet.google.com/abc-defg-hij"
        )
        #expect(locationMeet.hasVideoConferenceLink == true)

        let notesTeams = CalendarMeetingContext(
            title: "Partner Intro",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            notes: "Join here: https://teams.microsoft.com/l/meetup-join/19%3ameeting"
        )
        #expect(notesTeams.hasVideoConferenceLink == true)

        // Explicit override is respected and preserved by selectBestMeeting
        let explicitOverride = CalendarMeetingContext(
            title: "Custom Video Tool",
            calendarName: "Work",
            startDate: start,
            endDate: end,
            hasVideoConferenceLink: true
        )
        #expect(explicitOverride.hasVideoConferenceLink == true)

        let selected = CalendarEventProvider.selectBestMeeting(
            from: [plainHold, explicitOverride],
            now: start.addingTimeInterval(5 * 60)
        )
        #expect(selected?.title == "Custom Video Tool")
        #expect(selected?.hasVideoConferenceLink == true)
    }

    @Test("App bundle entitlements and Info.plist declare required Calendar access keys for Hardened Runtime")
    func appBundleDeclaresCalendarEntitlementAndUsageDescription() throws {
        let repoRoot = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent() // CueCoreTests
            .deletingLastPathComponent() // Tests
            .deletingLastPathComponent() // repo root

        let entitlementsURL = repoRoot.appendingPathComponent("Resources/Cue.entitlements")
        let entitlementsData = try Data(contentsOf: entitlementsURL)
        let entitlements = try #require(
            try PropertyListSerialization.propertyList(from: entitlementsData, format: nil) as? [String: Any]
        )
        #expect(entitlements["com.apple.security.personal-information.calendars"] as? Bool == true)
        #expect(entitlements["com.apple.security.device.audio-input"] as? Bool == true)

        let infoPlistURL = repoRoot.appendingPathComponent("Resources/Info.plist")
        let infoPlistData = try Data(contentsOf: infoPlistURL)
        let infoPlist = try #require(
            try PropertyListSerialization.propertyList(from: infoPlistData, format: nil) as? [String: Any]
        )
        let usageDescription = try #require(infoPlist["NSCalendarsFullAccessUsageDescription"] as? String)
        #expect(!usageDescription.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
    }
}
