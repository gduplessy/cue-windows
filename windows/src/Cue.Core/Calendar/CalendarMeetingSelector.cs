// Ported from macos/Sources/CueCore/Calendar/CalendarEventProvider.swift @ upstream 3c93cab
// Windows: the static, platform-neutral part of CalendarEventProvider (selectBestMeeting, scoreMeeting,
// hasVideoConferenceLink). EventKit fetching is not ported; plan 023 feeds Google Calendar events in here.

using Cue.Core.Models;

namespace Cue.Core.Calendar;

public static class CalendarMeetingSelector
{
    public static CalendarMeetingContext? SelectBestMeeting(
        IEnumerable<CalendarMeetingContext> candidates,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var nowValue = now ?? DateTimeOffset.Now;
        var earliestEnd = nowValue.AddSeconds(-15 * 60);
        var latestStart = nowValue.AddSeconds(20 * 60);

        var eligible = candidates
            .Where(candidate => !candidate.IsAllDay
                && candidate.EndDate >= earliestEnd
                && candidate.StartDate <= latestStart)
            .ToList();

        if (eligible.Count == 0)
        {
            return null;
        }

        // Windows: Swift breaks the final tie with localizedCaseInsensitiveCompare (current locale);
        // the invariant culture keeps ordering deterministic across machines.
        var ranked = eligible
            .Select(candidate => (
                Candidate: candidate,
                Score: ScoreMeeting(candidate, nowValue),
                StartDistance: Math.Abs((candidate.StartDate - nowValue).TotalSeconds)))
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.StartDistance)
            .ThenBy(entry => entry.Candidate.Title, StringComparer.InvariantCultureIgnoreCase)
            .ToList();

        var winner = ranked[0].Candidate;
        var winnerTitleKey = SwiftText.TrimWhitespaceAndNewlines(winner.Title).ToLowerInvariant();

        var otherTitles = new List<string>();
        var seenTitles = new HashSet<string>(StringComparer.Ordinal);
        if (winnerTitleKey.Length != 0)
        {
            seenTitles.Add(winnerTitleKey);
        }

        foreach (var entry in ranked.Skip(1))
        {
            if (otherTitles.Count >= 3)
            {
                break;
            }
            var trimmedTitle = SwiftText.TrimWhitespaceAndNewlines(entry.Candidate.Title);
            if (trimmedTitle.Length == 0)
            {
                continue;
            }
            var key = trimmedTitle.ToLowerInvariant();
            if (!seenTitles.Add(key))
            {
                continue;
            }
            otherTitles.Add(trimmedTitle);
        }

        return new CalendarMeetingContext(
            title: winner.Title,
            calendarName: winner.CalendarName,
            startDate: winner.StartDate,
            endDate: winner.EndDate,
            location: winner.Location,
            url: winner.Url,
            notes: winner.Notes,
            attendees: winner.Attendees,
            otherNearbyTitles: [.. otherTitles],
            isAllDay: winner.IsAllDay,
            hasVideoConferenceLink: winner.HasVideoConferenceLink);
    }

    // MARK: - Scoring

    private static int ScoreMeeting(CalendarMeetingContext candidate, DateTimeOffset now)
    {
        var score = 0;

        if (candidate.StartDate <= now && candidate.EndDate >= now)
        {
            score += 40;
        }
        else if (candidate.StartDate > now && candidate.StartDate <= now.AddSeconds(15 * 60))
        {
            score += 30;
        }
        else if (candidate.EndDate < now && candidate.EndDate >= now.AddSeconds(-15 * 60))
        {
            score += 10;
        }

        var externalCount = candidate.ExternalAttendees.Count;
        if (externalCount > 0)
        {
            score += 35 + (Math.Min(externalCount - 1, 5) * 2);
        }

        if (HasVideoConferenceLink(candidate))
        {
            score += 15;
        }

        return score;
    }

    private static bool HasVideoConferenceLink(CalendarMeetingContext candidate) =>
        // Preserve `scoreMeeting`'s url/location-only conference link signal (plus explicit test overrides)
        // so description prose or reschedule links in notes do not alter meeting selection for pre-call briefs.
        candidate.HasPrimaryVideoConferenceLink;
}
