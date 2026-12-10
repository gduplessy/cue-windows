// Windows-only (plan 023): Google Calendar event -> CalendarMeetingContext, with the field semantics of `mapEvent`
// and `mapParticipantStatus` in macos/Sources/CueCore/Calendar/CalendarEventProvider.swift @ upstream 3c93cab.

using System.Globalization;
using Cue.Core.Calendar;
using Cue.Platform.Windows.Calendar;
using Google.Apis.Calendar.v3.Data;

namespace Cue.Platform.Windows.Google;

public static class GoogleEventMapper
{
    /// <summary>Null for events Cue ignores: cancelled, declined by the user, or without usable times.</summary>
    /// <param name="calendarName">The calendar's title. An address (the primary calendar's default) is replaced.</param>
    /// <param name="isPrimaryCalendar">Only there does Google's <c>self</c> flag mean the signed-in user.</param>
    public static CalendarMeetingContext? Map(Event source, string? calendarName, bool isPrimaryCalendar, string userEmail)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(userEmail);
        if (source.Status == "cancelled" || Time(source.Start) is not { } start)
        {
            return null;
        }
        var end = Time(source.End) is { } parsed ? parsed.Value : start.Value;

        bool IsUser(string? email, bool? self) =>
            (userEmail.Length != 0 && string.Equals(email, userEmail, StringComparison.OrdinalIgnoreCase))
            || (isPrimaryCalendar && self == true);

        var invited = source.Attendees ?? [];
        if (invited.Any(a => a.ResponseStatus == "declined" && IsUser(a.Email, a.Self)))
        {
            return null;
        }

        var organizer = source.Organizer;
        var organizerEmail = CalendarText.Email(organizer?.Email);
        var organizerIncluded = false;
        var attendees = new List<CalendarAttendee>();
        foreach (var attendee in invited)
        {
            var email = CalendarText.Email(attendee.Email);
            var isOrganizer = attendee.Organizer == true || (email is not null && email == organizerEmail);
            organizerIncluded |= isOrganizer;
            // The user is not an attendee to brief on, and rooms are not people.
            if (IsUser(attendee.Email, attendee.Self) || attendee.Resource == true || CalendarText.IsMachineAddress(email))
            {
                continue;
            }
            attendees.Add(new CalendarAttendee(
                CalendarText.AttendeeName(attendee.DisplayName, email),
                email,
                isOrganizer: isOrganizer,
                status: Status(attendee.ResponseStatus)));
        }

        if (organizer is not null && !organizerIncluded && organizerEmail is not null
            && !IsUser(organizer.Email, organizer.Self) && !CalendarText.IsMachineAddress(organizerEmail))
        {
            attendees.Add(new CalendarAttendee(
                CalendarText.AttendeeName(organizer.DisplayName, organizerEmail),
                organizerEmail,
                isOrganizer: true,
                status: "unknown"));
        }

        return new CalendarMeetingContext(
            title: CalendarText.NonEmpty(source.Summary) ?? "Untitled Event",
            calendarName: CalendarText.CalendarName(calendarName),
            startDate: start.Value,
            endDate: end,
            location: CalendarText.NonEmpty(source.Location),
            url: CalendarText.Link(source.HangoutLink)
                ?? CalendarText.Link(source.ConferenceData?.EntryPoints?.FirstOrDefault(p => p.EntryPointType == "video")?.Uri),
            notes: CalendarText.PlainText(source.Description),
            attendees: [.. attendees],
            isAllDay: start.AllDay);
    }

    private static string Status(string? responseStatus) => responseStatus switch
    {
        "accepted" => "accepted",
        "declined" => "declined",
        "tentative" => "tentative",
        "needsAction" => "pending",
        _ => "unknown",
    };

    // The raw strings keep the event's offset; all-day events carry a date only.
    private static (DateTimeOffset Value, bool AllDay)? Time(EventDateTime? time)
    {
        if (time?.DateTimeRaw is { Length: > 0 } instant)
        {
            return DateTimeOffset.TryParse(instant, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
                ? (value, false)
                : null;
        }
        return DateTime.TryParseExact(time?.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? (new DateTimeOffset(DateTime.SpecifyKind(day, DateTimeKind.Local)), true)
            : null;
    }
}
