import EventKit
import Foundation

public enum CalendarAccessStatus: String, Sendable, Equatable {
    case authorized
    case notDetermined
    case denied
}

public struct CalendarAttendee: Sendable, Equatable, Hashable {
    public let name: String
    public let email: String?
    public let isCurrentUser: Bool
    public let isOrganizer: Bool
    public let status: String

    public init(
        name: String,
        email: String? = nil,
        isCurrentUser: Bool = false,
        isOrganizer: Bool = false,
        status: String = "unknown"
    ) {
        self.name = name
        self.email = email
        self.isCurrentUser = isCurrentUser
        self.isOrganizer = isOrganizer
        self.status = status
    }
}

public struct CalendarMeetingContext: Sendable, Equatable {
    public let title: String
    public let calendarName: String
    public let startDate: Date
    public let endDate: Date
    public let location: String?
    public let url: URL?
    public let notes: String?
    public let attendees: [CalendarAttendee]
    public let otherNearbyTitles: [String]
    public let isAllDay: Bool
    public let hasVideoConferenceLink: Bool
    internal let hasPrimaryVideoConferenceLink: Bool

    public init(
        title: String,
        calendarName: String,
        startDate: Date,
        endDate: Date,
        location: String? = nil,
        url: URL? = nil,
        notes: String? = nil,
        attendees: [CalendarAttendee] = [],
        otherNearbyTitles: [String] = [],
        isAllDay: Bool = false,
        hasVideoConferenceLink: Bool? = nil
    ) {
        self.title = title
        self.calendarName = calendarName
        self.startDate = startDate
        self.endDate = endDate
        self.location = location
        self.url = url
        self.notes = notes
        self.attendees = attendees
        self.otherNearbyTitles = otherNearbyTitles
        self.isAllDay = isAllDay
        self.hasVideoConferenceLink = hasVideoConferenceLink
            ?? Self.detectVideoConferenceLink(url: url, location: location, notes: notes)
        self.hasPrimaryVideoConferenceLink = hasVideoConferenceLink
            ?? Self.detectVideoConferenceLink(url: url, location: location, notes: nil)
    }

    private static let videoConferenceHosts: [String] = [
        "zoom.us",
        "meet.google.com",
        "teams.microsoft",
        "teams.live.com",
        "whereby.com",
        "webex",
        "cal.com",
        "facetime"
    ]

    private static let notesVideoConferenceHosts: [String] = [
        "zoom.us",
        "meet.google.com",
        "teams.microsoft",
        "teams.live.com",
        "whereby.com",
        "webex.com",
        "cal.com",
        "facetime.apple.com"
    ]

    public static func detectVideoConferenceLink(url: URL?, location: String?, notes: String?) -> Bool {
        let primaryCandidates = [
            url?.absoluteString.lowercased(),
            location?.lowercased()
        ].compactMap { $0 }

        for text in primaryCandidates {
            if videoConferenceHosts.contains(where: { containsHostToken($0, in: text) }) {
                return true
            }
        }

        if let normalizedNotes = notes?.lowercased(), !normalizedNotes.isEmpty {
            if notesVideoConferenceHosts.contains(where: { containsHostToken($0, in: normalizedNotes) }) {
                return true
            }
        }

        return false
    }

    /// Matches `host` on a domain/token boundary so `"cal.com"` matches `https://cal.com/alex`
    /// or `app.cal.com/room` without false-positiving on `"medical.com"` or `"local.com"`.
    private static func containsHostToken(_ host: String, in text: String) -> Bool {
        var searchRange = text.startIndex..<text.endIndex
        while let matchRange = text.range(of: host, range: searchRange) {
            let validStart: Bool
            if matchRange.lowerBound == text.startIndex {
                validStart = true
            } else {
                let prev = text[text.index(before: matchRange.lowerBound)]
                validStart = !(prev.isLetter || prev.isNumber || prev == "-")
            }

            let validEnd: Bool
            if matchRange.upperBound == text.endIndex {
                validEnd = true
            } else {
                let next = text[matchRange.upperBound]
                // Allow partial prefix hosts like "teams.microsoft" (followed by ".com") or "webex" / "facetime"
                // when host itself has no TLD, while requiring a non-label char after full domain hosts.
                let hostHasDot = host.contains(".")
                if hostHasDot && !host.hasSuffix("microsoft") {
                    validEnd = !(next.isLetter || next.isNumber || next == "-")
                } else {
                    validEnd = !(next.isLetter || next.isNumber) || next == "."
                }
            }

            if validStart && validEnd {
                return true
            }

            if matchRange.upperBound >= text.endIndex {
                break
            }
            searchRange = matchRange.upperBound..<text.endIndex
        }
        return false
    }

    public var externalAttendees: [CalendarAttendee] {
        attendees.filter { !$0.isCurrentUser }
    }

    public var vocabularyTerms: [String] {
        let maxTerms = 20
        var terms: [String] = []
        var seen: Set<String> = []

        func appendTerm(_ raw: String) {
            guard terms.count < maxTerms else { return }
            let cleaned = Self.cleanVocabularyTerm(raw)
            guard !cleaned.isEmpty,
                  cleaned.count >= 2,
                  !cleaned.contains("@"),
                  !cleaned.contains("://"),
                  cleaned.contains(where: \.isLetter)
            else {
                return
            }
            let key = cleaned.lowercased()
            guard seen.insert(key).inserted else { return }
            terms.append(cleaned)
        }

        // Prioritize non-current-user organizers first, then remaining external attendees.
        let orderedExternal = externalAttendees.filter(\.isOrganizer)
            + externalAttendees.filter { !$0.isOrganizer }

        for attendee in orderedExternal {
            if !attendee.name.contains("@") {
                appendTerm(attendee.name)
            }
        }

        for attendee in orderedExternal {
            let emailCandidate = attendee.email ?? (attendee.name.contains("@") ? attendee.name : nil)
            if let email = emailCandidate,
               let domainStem = Self.informativeDomainStem(from: email)
            {
                appendTerm(domainStem)
            }
        }

        for titleTerm in Self.extractTitleProperTerms(from: title) {
            appendTerm(titleTerm)
        }

        return terms
    }

    public func formattedPromptBlock(now: Date = Date(), timeZone: TimeZone = .current) -> String {
        var lines: [String] = ["<CALENDAR_EVENT>"]

        let displayTitle = title.trimmingCharacters(in: .whitespacesAndNewlines)
        lines.append("Title: \(displayTitle.isEmpty ? "Untitled Event" : displayTitle)")

        let whenString = Self.formatTimeRange(
            start: startDate,
            end: endDate,
            now: now,
            timeZone: timeZone,
            isAllDay: isAllDay
        )
        lines.append("When: \(whenString)")

        let displayCalendar = calendarName.trimmingCharacters(in: .whitespacesAndNewlines)
        lines.append("Calendar: \(displayCalendar.isEmpty ? "Calendar" : displayCalendar)")

        let external = externalAttendees
        if external.isEmpty {
            lines.append("Attendees: (none listed)")
        } else {
            lines.append("Attendees:")
            for attendee in external {
                lines.append("- \(Self.formatAttendee(attendee))")
            }
        }

        if let location = location?.trimmingCharacters(in: .whitespacesAndNewlines),
           !location.isEmpty
        {
            lines.append("Location: \(location)")
        }

        if let urlString = url?.absoluteString.trimmingCharacters(in: .whitespacesAndNewlines),
           !urlString.isEmpty
        {
            lines.append("URL: \(urlString)")
        }

        if let rawNotes = notes,
           let cleanedNotes = Self.sanitizeNotes(rawNotes, maxLength: 600)
        {
            lines.append("Notes: \(cleanedNotes)")
        }

        let nearby = otherNearbyTitles
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
            .prefix(3)
        if !nearby.isEmpty {
            lines.append("Other nearby events: \(nearby.joined(separator: ", "))")
        }

        lines.append("</CALENDAR_EVENT>")
        return lines.joined(separator: "\n")
    }

    // MARK: - Formatting & Extraction Helpers

    private static let personalEmailDomains: Set<String> = [
        "gmail", "googlemail", "icloud", "me", "mac",
        "outlook", "hotmail", "live", "msn",
        "yahoo", "ymail", "aol",
        "proton", "protonmail", "pm",
        "fastmail", "hey",
        "zoho", "gmx", "mail", "inbox", "tutanota", "tuta", "duck",
        "comcast", "verizon", "att", "sbcglobal", "cox",
        "btinternet", "sky", "virginmedia"
    ]

    private static let genericTitleWords: Set<String> = [
        "call", "meeting", "sync", "intro", "introduction", "chat",
        "zoom", "meet", "teams", "webex", "whereby", "facetime",
        "hold", "catch", "catchup", "weekly", "daily", "monthly",
        "biweekly", "quarterly", "review", "check", "checkin",
        "touch", "base", "touchbase", "standup", "followup", "follow",
        "update", "updates", "session", "discussion", "coffee",
        "lunch", "dinner", "prep", "working", "focus", "block",
        "busy", "tentative", "notes", "agenda", "recap", "debrief",
        "kickoff", "with", "and", "for", "the", "from", "about",
        "quick", "brief", "invite", "re", "fw", "fwd"
    ]

    private static let commonSecondLevelTLDs: Set<String> = [
        "co", "com", "org", "net", "gov", "ac", "edu"
    ]

    private static let trimCharacterSet = CharacterSet.whitespacesAndNewlines
        .union(CharacterSet(charactersIn: ".,;:!?()[]{}<>\"'—–-/\\|+"))

    private static func cleanVocabularyTerm(_ raw: String) -> String {
        let trimmed = raw.trimmingCharacters(in: trimCharacterSet)
        let components = trimmed.split(whereSeparator: \.isWhitespace)
        return components.joined(separator: " ")
    }

    private static func informativeDomainStem(from email: String) -> String? {
        let normalized = email.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard let atIndex = normalized.lastIndex(of: "@") else { return nil }
        let domain = String(normalized[normalized.index(after: atIndex)...])
        guard !domain.isEmpty,
              !domain.hasSuffix(".calendar.google.com")
        else {
            return nil
        }

        let labels = domain.split(separator: ".").map(String.init)
        guard labels.count >= 2 else { return nil }

        let stem: String
        if labels.count >= 3,
           labels[labels.count - 1].count == 2,
           commonSecondLevelTLDs.contains(labels[labels.count - 2])
        {
            stem = labels[labels.count - 3]
        } else {
            stem = labels[labels.count - 2]
        }

        guard stem.count >= 2,
              stem.contains(where: \.isLetter),
              !personalEmailDomains.contains(stem)
        else {
            return nil
        }

        let words = stem
            .split { $0 == "-" || $0 == "_" }
            .map { part -> String in
                guard let first = part.first else { return "" }
                return first.uppercased() + part.dropFirst()
            }
            .filter { !$0.isEmpty }
        return words.isEmpty ? nil : words.joined(separator: " ")
    }

    private static func extractTitleProperTerms(from title: String) -> [String] {
        let separators = CharacterSet.whitespacesAndNewlines
            .union(CharacterSet(charactersIn: "/\\,:;|()[]{}<>—–+"))
        let rawTokens = title.components(separatedBy: separators)

        var results: [String] = []
        for rawToken in rawTokens {
            let token = rawToken.trimmingCharacters(in: trimCharacterSet)
            guard let first = token.first,
                  first.isUppercase,
                  token.filter(\.isLetter).count >= 2
            else {
                continue
            }
            let lower = token.lowercased()
            let collapsedHyphens = lower.replacingOccurrences(of: "-", with: "")
            if genericTitleWords.contains(lower) || genericTitleWords.contains(collapsedHyphens) {
                continue
            }
            results.append(token)
        }
        return results
    }

    private static func formatAttendee(_ attendee: CalendarAttendee) -> String {
        let displayName = attendee.name.trimmingCharacters(in: .whitespacesAndNewlines)
        var parts: [String] = [displayName.isEmpty ? "Unknown" : displayName]

        if let email = attendee.email?.trimmingCharacters(in: .whitespacesAndNewlines),
           !email.isEmpty,
           email.lowercased() != displayName.lowercased()
        {
            parts.append("<\(email)>")
        }

        let status = attendee.status.trimmingCharacters(in: .whitespacesAndNewlines)
        if !status.isEmpty {
            parts.append("[\(status)]")
        }

        if attendee.isOrganizer {
            parts.append("(organizer)")
        }

        return parts.joined(separator: " ")
    }

    private static func formatTimeRange(
        start: Date,
        end: Date,
        now: Date,
        timeZone: TimeZone,
        isAllDay: Bool
    ) -> String {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = timeZone

        let fullFormatter = DateFormatter()
        fullFormatter.locale = Locale(identifier: "en_US_POSIX")
        fullFormatter.timeZone = timeZone
        fullFormatter.dateFormat = "MMM d, yyyy h:mm a"

        let timeOnlyFormatter = DateFormatter()
        timeOnlyFormatter.locale = Locale(identifier: "en_US_POSIX")
        timeOnlyFormatter.timeZone = timeZone
        timeOnlyFormatter.dateFormat = "h:mm a"

        let sameDay = calendar.isDate(start, inSameDayAs: end)
        let startString = fullFormatter.string(from: start)
        let endString = sameDay ? timeOnlyFormatter.string(from: end) : fullFormatter.string(from: end)
        let tzAbbr = timeZone.abbreviation(for: start) ?? timeZone.identifier

        let phase: String
        if isAllDay {
            phase = "all day"
        } else if start <= now && end >= now {
            phase = "in progress"
        } else if start > now {
            let mins = max(1, Int(ceil(start.timeIntervalSince(now) / 60.0)))
            phase = "starts in \(mins)m"
        } else {
            let mins = max(1, Int(floor(now.timeIntervalSince(end) / 60.0)))
            phase = "ended \(mins)m ago"
        }

        return "\(startString) – \(endString) (\(tzAbbr)) [\(phase)]"
    }

    private static func sanitizeNotes(_ raw: String, maxLength: Int) -> String? {
        let normalized = raw
            .replacingOccurrences(of: "\r\n", with: "\n")
            .replacingOccurrences(of: "\r", with: "\n")

        let lines = normalized.components(separatedBy: "\n")
        var filtered: [String] = []
        var inGoogleMeetBlock = false
        var previousWasBlank = false

        for line in lines {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            let lower = trimmed.lowercased()

            // Google Meet auto-generated delimiter block
            if trimmed.hasPrefix("-::~:~::") {
                inGoogleMeetBlock.toggle()
                continue
            }
            if inGoogleMeetBlock {
                continue
            }

            // Microsoft Teams footer cutoff
            if lower.hasPrefix("microsoft teams need help?")
                || lower.hasPrefix("microsoft teams meeting")
                || lower == "join the meeting now"
            {
                break
            }

            // Pure separator lines (e.g. "________", "--------", "========")
            if trimmed.count >= 6,
               trimmed.allSatisfy({ $0 == "_" || $0 == "-" || $0 == "=" || $0 == "~" || $0 == "*" })
            {
                continue
            }

            // Common conferencing boilerplate lines
            if lower.hasPrefix("join zoom meeting")
                || lower.hasPrefix("meeting id:")
                || lower.hasPrefix("passcode:")
                || lower.hasPrefix("one tap mobile")
                || lower.hasPrefix("dial by your location")
                || lower.hasPrefix("find your local number:")
                || lower.hasPrefix("please do not edit this section")
                || lower.hasPrefix("join with google meet")
                || lower.hasPrefix("learn more about meet at")
            {
                continue
            }

            if trimmed.isEmpty {
                if !previousWasBlank && !filtered.isEmpty {
                    filtered.append("")
                    previousWasBlank = true
                }
            } else {
                filtered.append(trimmed)
                previousWasBlank = false
            }
        }

        while filtered.last == "" {
            filtered.removeLast()
        }

        let joined = filtered.joined(separator: "\n").trimmingCharacters(in: .whitespacesAndNewlines)
        guard !joined.isEmpty else { return nil }

        guard joined.count > maxLength else {
            return joined
        }

        let cutoff = max(1, maxLength - 1)
        let truncated = String(joined.prefix(cutoff)).trimmingCharacters(in: .whitespacesAndNewlines)
        return truncated + "…"
    }
}

public struct CalendarFetchResult: Sendable, Equatable {
    public let status: CalendarAccessStatus
    public let meeting: CalendarMeetingContext?
    public let candidateCount: Int

    public init(
        status: CalendarAccessStatus,
        meeting: CalendarMeetingContext?,
        candidateCount: Int
    ) {
        self.status = status
        self.meeting = meeting
        self.candidateCount = candidateCount
    }
}

public final class CalendarEventProvider: @unchecked Sendable {
    public init() {}

    public static func authorizationStatus() -> CalendarAccessStatus {
        switch EKEventStore.authorizationStatus(for: .event) {
        case .fullAccess:
            return .authorized
        case .notDetermined:
            return .notDetermined
        default:
            return .denied
        }
    }

    public static func requestAccess() async -> Bool {
        let beforeStatus = authorizationStatus()
        let store = EKEventStore()
        do {
            let granted = try await store.requestFullAccessToEvents()
            let afterStatus = authorizationStatus()
            if granted {
                CueLogger.shared.info(
                    "calendar",
                    "Apple Calendar full access granted (before=\(beforeStatus.rawValue), after=\(afterStatus.rawValue))"
                )
            } else {
                CueLogger.shared.warn(
                    "calendar",
                    "Apple Calendar full access not granted (before=\(beforeStatus.rawValue), after=\(afterStatus.rawValue))"
                )
            }
            return granted
        } catch {
            let afterStatus = authorizationStatus()
            CueLogger.shared.warn(
                "calendar",
                "Apple Calendar access request failed: \(error.localizedDescription) (before=\(beforeStatus.rawValue), after=\(afterStatus.rawValue))"
            )
            return false
        }
    }

    public static func selectBestMeeting(
        from candidates: [CalendarMeetingContext],
        now: Date = Date()
    ) -> CalendarMeetingContext? {
        let earliestEnd = now.addingTimeInterval(-15 * 60)
        let latestStart = now.addingTimeInterval(20 * 60)

        let eligible = candidates.filter { candidate in
            !candidate.isAllDay
                && candidate.endDate >= earliestEnd
                && candidate.startDate <= latestStart
        }

        guard !eligible.isEmpty else { return nil }

        let ranked = eligible
            .map { candidate in
                (
                    candidate: candidate,
                    score: scoreMeeting(candidate, now: now),
                    startDistance: abs(candidate.startDate.timeIntervalSince(now))
                )
            }
            .sorted { lhs, rhs in
                if lhs.score != rhs.score {
                    return lhs.score > rhs.score
                }
                if lhs.startDistance != rhs.startDistance {
                    return lhs.startDistance < rhs.startDistance
                }
                return lhs.candidate.title.localizedCaseInsensitiveCompare(rhs.candidate.title) == .orderedAscending
            }

        let winner = ranked[0].candidate
        let winnerTitleKey = winner.title.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()

        var otherTitles: [String] = []
        var seenTitles: Set<String> = winnerTitleKey.isEmpty ? [] : [winnerTitleKey]

        for entry in ranked.dropFirst() {
            guard otherTitles.count < 3 else { break }
            let trimmedTitle = entry.candidate.title.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmedTitle.isEmpty else { continue }
            let key = trimmedTitle.lowercased()
            guard seenTitles.insert(key).inserted else { continue }
            otherTitles.append(trimmedTitle)
        }

        return CalendarMeetingContext(
            title: winner.title,
            calendarName: winner.calendarName,
            startDate: winner.startDate,
            endDate: winner.endDate,
            location: winner.location,
            url: winner.url,
            notes: winner.notes,
            attendees: winner.attendees,
            otherNearbyTitles: otherTitles,
            isAllDay: winner.isAllDay,
            hasVideoConferenceLink: winner.hasVideoConferenceLink
        )
    }

    public static func fetchCurrentMeetingWithDiagnostics(
        now: Date = Date(),
        requestPermissionIfNeeded: Bool = false
    ) async -> CalendarFetchResult {
        var finalStatus = authorizationStatus()
        if finalStatus == .notDetermined && requestPermissionIfNeeded {
            let granted = await requestAccess()
            finalStatus = granted ? .authorized : authorizationStatus()
        }
        guard finalStatus == .authorized else {
            return CalendarFetchResult(status: finalStatus, meeting: nil, candidateCount: 0)
        }

        let mapped = loadMappedEvents(around: now)
        let selected = selectBestMeeting(from: mapped, now: now)
        return CalendarFetchResult(status: .authorized, meeting: selected, candidateCount: mapped.count)
    }

    public static func fetchCurrentMeeting(
        now: Date = Date(),
        requestPermissionIfNeeded: Bool = false
    ) async -> CalendarMeetingContext? {
        await fetchCurrentMeetingWithDiagnostics(now: now, requestPermissionIfNeeded: requestPermissionIfNeeded).meeting
    }

    // MARK: - Scoring & EventKit Mapping

    private static func scoreMeeting(_ candidate: CalendarMeetingContext, now: Date) -> Int {
        var score = 0

        if candidate.startDate <= now && candidate.endDate >= now {
            score += 40
        } else if candidate.startDate > now && candidate.startDate <= now.addingTimeInterval(15 * 60) {
            score += 30
        } else if candidate.endDate < now && candidate.endDate >= now.addingTimeInterval(-15 * 60) {
            score += 10
        }

        let externalCount = candidate.externalAttendees.count
        if externalCount > 0 {
            score += 35 + min(externalCount - 1, 5) * 2
        }

        if hasVideoConferenceLink(candidate) {
            score += 15
        }

        return score
    }

    private static func hasVideoConferenceLink(_ candidate: CalendarMeetingContext) -> Bool {
        // Preserve `scoreMeeting`'s url/location-only conference link signal (plus explicit test overrides)
        // so description prose or reschedule links in notes do not alter meeting selection for pre-call briefs.
        candidate.hasPrimaryVideoConferenceLink
    }

    private static func loadMappedEvents(around now: Date) -> [CalendarMeetingContext] {
        let store = EKEventStore()
        let windowStart = now.addingTimeInterval(-30 * 60)
        let windowEnd = now.addingTimeInterval(20 * 60)
        let predicate = store.predicateForEvents(withStart: windowStart, end: windowEnd, calendars: nil)
        let events = store.events(matching: predicate)

        var mapped: [CalendarMeetingContext] = []
        mapped.reserveCapacity(events.count)

        for event in events {
            if event.status == .canceled {
                continue
            }
            if let attendees = event.attendees,
               attendees.contains(where: { $0.isCurrentUser && $0.participantStatus == .declined })
            {
                continue
            }

            mapped.append(mapEvent(event, fallbackNow: now))
        }

        return mapped
    }

    private static func mapEvent(_ event: EKEvent, fallbackNow: Date) -> CalendarMeetingContext {
        let rawTitle = (event.title ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let title = rawTitle.isEmpty ? "Untitled Event" : rawTitle

        let rawCalendar = (event.calendar?.title ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let calendarName = rawCalendar.isEmpty ? "Calendar" : rawCalendar

        let startDate = event.startDate ?? fallbackNow
        let endDate = event.endDate ?? startDate

        let trimmedLocation = event.location?.trimmingCharacters(in: .whitespacesAndNewlines)
        let location = (trimmedLocation?.isEmpty == false) ? trimmedLocation : nil

        let trimmedNotes = event.notes?.trimmingCharacters(in: .whitespacesAndNewlines)
        let notes = (trimmedNotes?.isEmpty == false) ? event.notes : nil

        let organizer = event.organizer
        let organizerEmail = organizer.flatMap(extractEmail(from:))
        let organizerURL = organizer?.url.absoluteString.lowercased()
        let organizerNameKey = organizer?.name?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()

        var attendees: [CalendarAttendee] = []
        var organizerIncluded = false

        for participant in event.attendees ?? [] {
            if participant.participantType == .room || participant.participantType == .resource {
                continue
            }

            let email = extractEmail(from: participant)
            let participantURL = participant.url.absoluteString.lowercased()
            let trimmedName = participant.name?.trimmingCharacters(in: .whitespacesAndNewlines)
            let displayName = (trimmedName?.isEmpty == false) ? trimmedName! : (email ?? "Unknown")

            let matchesOrganizer: Bool
            if let organizer {
                if organizer.isCurrentUser && participant.isCurrentUser {
                    matchesOrganizer = true
                } else if let organizerEmail, let email, organizerEmail == email {
                    matchesOrganizer = true
                } else if let organizerURL, !organizerURL.isEmpty, organizerURL == participantURL {
                    matchesOrganizer = true
                } else if let organizerNameKey,
                          !organizerNameKey.isEmpty,
                          let nameKey = trimmedName?.lowercased(),
                          organizerNameKey == nameKey
                {
                    matchesOrganizer = true
                } else {
                    matchesOrganizer = false
                }
            } else {
                matchesOrganizer = false
            }

            if matchesOrganizer {
                organizerIncluded = true
            }

            attendees.append(
                CalendarAttendee(
                    name: displayName,
                    email: email,
                    isCurrentUser: participant.isCurrentUser,
                    isOrganizer: matchesOrganizer,
                    status: mapParticipantStatus(participant.participantStatus)
                )
            )
        }

        if let organizer, !organizerIncluded,
           organizer.participantType != .room,
           organizer.participantType != .resource
        {
            let trimmedName = organizer.name?.trimmingCharacters(in: .whitespacesAndNewlines)
            let displayName = (trimmedName?.isEmpty == false) ? trimmedName! : (organizerEmail ?? "Unknown")
            attendees.append(
                CalendarAttendee(
                    name: displayName,
                    email: organizerEmail,
                    isCurrentUser: organizer.isCurrentUser,
                    isOrganizer: true,
                    status: mapParticipantStatus(organizer.participantStatus)
                )
            )
        }

        return CalendarMeetingContext(
            title: title,
            calendarName: calendarName,
            startDate: startDate,
            endDate: endDate,
            location: location,
            url: event.url,
            notes: notes,
            attendees: attendees,
            otherNearbyTitles: [],
            isAllDay: event.isAllDay
        )
    }

    private static func extractEmail(from participant: EKParticipant) -> String? {
        let raw = participant.url.absoluteString.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !raw.isEmpty else { return nil }

        let stripped: String
        if raw.lowercased().hasPrefix("mailto:") {
            stripped = String(raw.dropFirst("mailto:".count))
        } else {
            stripped = raw
        }

        let decoded = (stripped.removingPercentEncoding ?? stripped)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard decoded.contains("@") else { return nil }
        return decoded.lowercased()
    }

    private static func mapParticipantStatus(_ status: EKParticipantStatus) -> String {
        switch status {
        case .accepted:
            return "accepted"
        case .declined:
            return "declined"
        case .tentative:
            return "tentative"
        case .pending:
            return "pending"
        case .delegated:
            return "delegated"
        case .completed:
            return "completed"
        case .inProcess:
            return "inProcess"
        case .unknown:
            return "unknown"
        @unknown default:
            return "unknown"
        }
    }
}
