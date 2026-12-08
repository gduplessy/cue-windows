// Windows-only (plan 023): the no-sign-in fallback, a read-only ICS address (for example Google's "secret address
// in iCal format" or an Outlook published calendar). The address is a password: it is stored DPAPI-encrypted and
// never logged.

using System.Net;
using Cue.Core.Calendar;
using Cue.Core.Logging;
using Cue.Platform.Windows.Google;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;

namespace Cue.Platform.Windows.Calendar;

/// <summary>The stored feed address.</summary>
public sealed class IcsFeed
{
    private const string Key = "ics-address";
    private readonly DpapiDataStore _store;

    public IcsFeed(DpapiDataStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        Address = Parse(store.Get<string>(Key));
    }

    public Uri? Address { get; private set; }

    public event Action? Changed;

    /// <summary>https only; <c>webcal:</c> is the same thing under another name.</summary>
    public static Uri? Parse(string? text)
    {
        var candidate = text?.Trim() ?? "";
        foreach (var prefix in new[] { "webcal://", "webcals://" })
        {
            if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                candidate = "https://" + candidate[prefix.Length..];
            }
        }
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;
    }

    /// <summary>False when the text is not a usable address; nothing changes then.</summary>
    public bool TrySet(string text)
    {
        if (Parse(text) is not { } uri)
        {
            return false;
        }
        _store.Store(Key, uri.AbsoluteUri);
        Address = uri;
        Changed?.Invoke();
        return true;
    }

    public void Remove()
    {
        _store.Delete<string>(Key);
        Address = null;
        Changed?.Invoke();
    }
}

public sealed class IcsCalendarProvider : ICalendarProvider, IDisposable
{
    private static readonly TimeSpan LookBack = TimeSpan.FromHours(2);
    private static readonly TimeSpan LookAhead = TimeSpan.FromHours(12);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);

    // Occurrences are listed from this far back, so a long event that began earlier is still seen.
    private static readonly TimeSpan LongestEvent = TimeSpan.FromDays(2);
    private const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxOccurrences = 2_000;

    private readonly IcsFeed _feed;
    private readonly Func<string> _userEmail;
    private readonly CueLogger? _log;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Cached? _cache;

    /// <param name="userEmail">The signed-in address, or empty; used to leave the user out of the attendees.</param>
    /// <param name="handler">Null uses a real connection; tests supply a fake.</param>
    public IcsCalendarProvider(IcsFeed feed, Func<string>? userEmail = null, CueLogger? log = null, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(feed);
        _feed = feed;
        _userEmail = userEmail ?? (() => "");
        _log = log;
        _client = handler is null
            ? new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
            : new HttpClient(handler, disposeHandler: false);
        _client.Timeout = TimeSpan.FromSeconds(8);
        _client.MaxResponseContentBufferSize = MaxBytes;
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("Cue");
    }

    public async Task<CalendarFetchResult> FetchCurrentMeetingAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (_feed.Address is not { } address)
        {
            return new CalendarFetchResult(CalendarAccessStatus.NotDetermined, null, 0);
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var cache = _cache?.Address == address ? _cache : null;
            if (cache is null || now < cache.At || now - cache.At >= CacheLifetime)
            {
                try
                {
                    var text = await _client.GetStringAsync(address, cancellationToken).ConfigureAwait(false);
                    var calendar = Ical.Net.Calendar.Load(text)
                        ?? throw new FormatException("Not a calendar.");
                    cache = _cache = new Cached(address, now, calendar);
                }
#pragma warning disable CA1031 // Network and parser failures alike; the message can quote the private address.
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    _log?.Warn("calendar", $"ICS calendar could not be read ({error.GetType().Name})");
                    if (cache is null)
                    {
                        return new CalendarFetchResult(CalendarAccessStatus.Denied, null, 0);
                    }
                }
            }

            try
            {
                var meetings = Meetings(cache.Calendar, now, _userEmail());
                return new CalendarFetchResult(
                    CalendarAccessStatus.Authorized, CalendarMeetingSelector.SelectBestMeeting(meetings, now), meetings.Count);
            }
#pragma warning disable CA1031 // Recurrence rules in a feed can make the library throw.
            catch (Exception error)
#pragma warning restore CA1031
            {
                _log?.Warn("calendar", $"ICS events could not be expanded ({error.GetType().Name})");
                return new CalendarFetchResult(CalendarAccessStatus.Denied, null, 0);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _client.Dispose();

    private static List<CalendarMeetingContext> Meetings(Ical.Net.Calendar calendar, DateTimeOffset now, string userEmail)
    {
        var name = CalendarText.CalendarName(calendar.Properties.Get<string>("X-WR-CALNAME"));
        var from = new CalDateTime((now - LookBack - LongestEvent).UtcDateTime, "UTC");
        var meetings = new List<CalendarMeetingContext>();
        var count = 0;
        foreach (var occurrence in calendar.GetOccurrences<CalendarEvent>(from))
        {
            var period = occurrence.Period;
            var start = Instant(period.StartTime);
            if (start > now + LookAhead || ++count > MaxOccurrences)
            {
                break;
            }
            if (occurrence.Source is not CalendarEvent source)
            {
                continue;
            }
            var end = period.EffectiveEndTime is { } last ? Instant(last) : start;
            if (end < now - LookBack || Map(source, name, start, end, userEmail) is not { } meeting)
            {
                continue;
            }
            meetings.Add(meeting);
        }
        return meetings;
    }

    // A time without a zone (and an all-day date) means this PC's clock.
    private static DateTimeOffset Instant(CalDateTime time) =>
        time.IsFloating || !time.HasTime
            ? new DateTimeOffset(DateTime.SpecifyKind(time.Value, DateTimeKind.Local))
            : new DateTimeOffset(time.AsUtc, TimeSpan.Zero);

    private static CalendarMeetingContext? Map(
        CalendarEvent source, string calendarName, DateTimeOffset start, DateTimeOffset end, string userEmail)
    {
        if (string.Equals(source.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        bool IsUser(string? email) => userEmail.Length != 0 && string.Equals(email, userEmail, StringComparison.OrdinalIgnoreCase);

        var organizerEmail = CalendarText.Email(source.Organizer?.Value?.OriginalString);
        var organizerIncluded = false;
        var attendees = new List<CalendarAttendee>();
        foreach (var attendee in source.Attendees)
        {
            var email = CalendarText.Email(attendee.Value?.OriginalString);
            var status = Status(attendee.ParticipationStatus);
            if (IsUser(email))
            {
                if (status == "declined")
                {
                    return null;
                }
                organizerIncluded |= email == organizerEmail;
                continue;
            }
            var isOrganizer = email is not null && email == organizerEmail;
            organizerIncluded |= isOrganizer;
            var type = attendee.Type?.ToUpperInvariant();
            if (type is "ROOM" or "RESOURCE" || CalendarText.IsMachineAddress(email))
            {
                continue;
            }
            attendees.Add(new CalendarAttendee(
                CalendarText.AttendeeName(attendee.CommonName, email), email, isOrganizer: isOrganizer, status: status));
        }
        if (!organizerIncluded && organizerEmail is not null && !IsUser(organizerEmail)
            && !CalendarText.IsMachineAddress(organizerEmail))
        {
            attendees.Add(new CalendarAttendee(
                CalendarText.AttendeeName(source.Organizer?.CommonName, organizerEmail), organizerEmail, isOrganizer: true));
        }

        return new CalendarMeetingContext(
            title: CalendarText.NonEmpty(source.Summary) ?? "Untitled Event",
            calendarName: calendarName,
            startDate: start,
            endDate: end,
            location: CalendarText.NonEmpty(source.Location),
            url: CalendarText.Link(source.Properties.Get<string>("X-GOOGLE-CONFERENCE"))
                ?? CalendarText.Link(source.Url?.OriginalString),
            notes: CalendarText.PlainText(source.Description),
            attendees: [.. attendees],
            isAllDay: source.IsAllDay);
    }

    private static string Status(string? participation) => participation?.ToUpperInvariant() switch
    {
        "ACCEPTED" => "accepted",
        "DECLINED" => "declined",
        "TENTATIVE" => "tentative",
        "NEEDS-ACTION" => "pending",
        "DELEGATED" => "delegated",
        "COMPLETED" => "completed",
        "IN-PROCESS" => "inProcess",
        _ => "unknown",
    };

    private sealed record Cached(Uri Address, DateTimeOffset At, Ical.Net.Calendar Calendar);
}
