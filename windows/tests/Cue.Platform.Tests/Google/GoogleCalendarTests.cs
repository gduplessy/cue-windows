using System.IO;
using System.Net;
using System.Net.Http;
using Cue.Core.Accounts;
using Cue.Core.Calendar;
using Cue.Platform.Windows.Google;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Json;

namespace Cue.Platform.Tests.Google;

internal static class Fixtures
{
    public static string EventsJson => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Google", "fixtures", "events.json"));

    public static Events Events => NewtonsoftJsonSerializer.Instance.Deserialize<Events>(EventsJson);

    public static CalendarMeetingContext? Map(string id)
    {
        var events = Events;
        return GoogleEventMapper.Map(events.Items.Single(e => e.Id == id), events.Summary, isPrimaryCalendar: true, FakeGoogle.Email);
    }
}

public sealed class GoogleEventMapperTests
{
    private static DateTimeOffset Utc(int hour, int minute = 0) => new(2026, 3, 10, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void AllDayEventsAreMarkedSoTheSelectorDropsThem()
    {
        var meeting = Fixtures.Map("all-day")!;
        Assert.True(meeting.IsAllDay);
        Assert.Null(CalendarMeetingSelector.SelectBestMeeting([meeting], meeting.StartDate.AddHours(12)));
    }

    [Fact]
    public void RecurringInstanceKeepsItsTimesAndMapsAttendees()
    {
        var meeting = Fixtures.Map("weekly_20260310T150000Z")!;

        Assert.Equal((Utc(15), Utc(15, 30), false), (meeting.StartDate, meeting.EndDate, meeting.IsAllDay));
        // The primary calendar is titled with the user's address.
        Assert.Equal("Calendar", meeting.CalendarName);
        Assert.Equal(
            [
                new CalendarAttendee("Priya Nair", "priya.nair@contoso.example", status: "pending"),
                new CalendarAttendee("sam.ortiz", "sam.ortiz@contoso.example", status: "tentative"),
            ],
            meeting.Attendees);
    }

    [Fact]
    public void TheUserIsLeftOutOfAttendeeVocabulary()
    {
        var meeting = Fixtures.Map("weekly_20260310T150000Z")!;

        Assert.DoesNotContain(meeting.Attendees, a => a.Email == FakeGoogle.Email);
        Assert.DoesNotContain("Robin Vale", meeting.VocabularyTerms);
        Assert.DoesNotContain("Fabrikam", meeting.VocabularyTerms);
        Assert.Contains("Priya Nair", meeting.VocabularyTerms);
        Assert.Contains("Contoso", meeting.VocabularyTerms);
    }

    [Fact]
    public void DeclinedByTheUserAndCancelledEventsAreExcluded()
    {
        Assert.Null(Fixtures.Map("declined"));
        Assert.Null(Fixtures.Map("cancelled"));
    }

    [Fact]
    public void SelfOnAnotherPersonsCalendarIsNotTheUser()
    {
        var source = Fixtures.Events.Items.Single(e => e.Id == "declined");
        source.Attendees[0].Email = "colleague@fabrikam.example";

        var meeting = GoogleEventMapper.Map(source, "Colleague", isPrimaryCalendar: false, FakeGoogle.Email);

        Assert.Equal("Colleague", meeting!.CalendarName);
        Assert.Equal(2, meeting.Attendees.Count);
    }

    [Fact]
    public void NoAttendeesAndNoTitle()
    {
        var meeting = Fixtures.Map("no-attendees")!;
        Assert.Equal("Untitled Event", meeting.Title);
        Assert.Empty(meeting.Attendees);
        Assert.False(meeting.HasVideoConferenceLink);
    }

    [Fact]
    public void MeetLinkComesFromHangoutLinkAndTheOrganizerIsListed()
    {
        var meeting = Fixtures.Map("meet")!;
        Assert.Equal("https://meet.google.com/abc-defg-hij", meeting.Url!.OriginalString);
        Assert.True(meeting.HasVideoConferenceLink);
        Assert.Equal([new CalendarAttendee("Dana Wu", "dana@contoso.example", isOrganizer: true)], meeting.Attendees);
    }

    [Fact]
    public void VideoEntryPointIsTheFallbackLink() =>
        Assert.Equal("https://acme.webex.com/meet/vendor", Fixtures.Map("conference-data")!.Url!.OriginalString);

    [Fact]
    public void ZoomLinkInTheLocation()
    {
        var meeting = Fixtures.Map("zoom-in-location")!;
        Assert.Equal("https://contoso.zoom.us/j/000000000", meeting.Location);
        Assert.Null(meeting.Url);
        Assert.True(meeting.HasVideoConferenceLink);
    }

    [Fact]
    public void TeamsLinkBehindHtmlInTheDescription()
    {
        var meeting = Fixtures.Map("teams-in-description")!;
        Assert.Contains("Agenda: rollout & dates", meeting.Notes!, StringComparison.Ordinal);
        Assert.Contains("https://teams.microsoft.com/l/meetup-join/", meeting.Notes!, StringComparison.Ordinal);
        Assert.DoesNotContain("<", meeting.Notes!, StringComparison.Ordinal);
        Assert.True(meeting.HasVideoConferenceLink);
    }

    [Fact]
    public void RoomsAndSharedCalendarsAreNotAttendees() =>
        Assert.Equal(
            [new CalendarAttendee("Kim Ode", "kim@contoso.example", status: "declined")],
            Fixtures.Map("room")!.Attendees);
}

public sealed class GoogleCalendarProviderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 3, 10, 15, 5, 0, TimeSpan.Zero);

    private readonly FakeGoogle _google = new();

    public GoogleCalendarProviderTests() => _google.Calendar = _ => FakeHandler.Json(Fixtures.EventsJson);

    public void Dispose() => _google.Dispose();

    private async Task<GoogleAccountProvider> SignedIn()
    {
        var account = _google.Account();
        Assert.True((await account.SignInAsync()).Succeeded);
        Assert.True((await account.EnsureCalendarScopeAsync()).Succeeded);
        return account;
    }

    private List<Request> EventRequests() =>
        [.. _google.Handler.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))];

    [Fact]
    public async Task ReadsTheWindowSelectsAMeetingAndCachesForFiveMinutes()
    {
        using var account = await SignedIn();
        using var provider = new GoogleCalendarProvider(account);

        var result = await provider.FetchCurrentMeetingAsync(Now);

        Assert.Equal(CalendarAccessStatus.Authorized, result.Status);
        Assert.Equal("Design review", result.Meeting!.Title);
        // Ten events, less the declined and the cancelled one.
        Assert.Equal(8, result.CandidateCount);
        var request = EventRequests().Single();
        Assert.Contains("/calendars/primary/events", request.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("Bearer " + FakeGoogle.AccessToken, request.Authorization);
        var query = FakeGoogle.Query(request.Uri);
        Assert.Equal("true", query["singleEvents"], ignoreCase: true);
        Assert.Equal("startTime", query["orderBy"]);
        Assert.Equal(Now.AddHours(-2), DateTimeOffset.Parse(query["timeMin"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(Now.AddHours(12), DateTimeOffset.Parse(query["timeMax"], System.Globalization.CultureInfo.InvariantCulture));

        await provider.FetchCurrentMeetingAsync(Now.AddMinutes(4));
        Assert.Single(EventRequests());
        await provider.FetchCurrentMeetingAsync(Now.AddMinutes(5));
        Assert.Equal(2, EventRequests().Count);
    }

    [Fact]
    public async Task ReadsEachSelectedCalendarOnceAndSurvivesAMissingOne()
    {
        using var account = await SignedIn();
        using var provider = new GoogleCalendarProvider(account);
        account.SetSelectedCalendarIds(["primary", "gone@group.calendar.google.com", "team@group.calendar.google.com"]);
        _google.Calendar = r => r.Uri.AbsolutePath.Contains("gone", StringComparison.Ordinal)
            ? FakeHandler.Json("""{"error":{"code":404}}""", HttpStatusCode.NotFound)
            : FakeHandler.Json(Fixtures.EventsJson);

        var result = await provider.FetchCurrentMeetingAsync(Now);

        Assert.Equal(CalendarAccessStatus.Authorized, result.Status);
        Assert.Equal(3, EventRequests().Count);
        // The same invitations on both calendars count once.
        Assert.Equal(8, result.CandidateCount);
    }

    [Fact]
    public async Task WithoutAGrantThereIsNoRequest()
    {
        using var account = _google.Account();
        using var provider = new GoogleCalendarProvider(account);
        Assert.Equal(CalendarAccessStatus.NotDetermined, (await provider.FetchCurrentMeetingAsync(Now)).Status);

        await account.SignInAsync();
        Assert.Equal(CalendarAccessStatus.NotDetermined, (await provider.FetchCurrentMeetingAsync(Now)).Status);
        Assert.Empty(EventRequests());
    }

    [Fact]
    public async Task InvalidGrantBecomesNeedsReconnectWithoutFailingTheCall()
    {
        using var account = await SignedIn();
        using var provider = new GoogleCalendarProvider(account);
        _google.RefreshIsRevoked = true;
        _google.Calendar = _ => FakeHandler.Json("""{"error":{"code":401}}""", HttpStatusCode.Unauthorized);

        var result = await provider.FetchCurrentMeetingAsync(Now);

        Assert.Equal((CalendarAccessStatus.Denied, null), (result.Status, result.Meeting));
        Assert.Equal(AccountState.NeedsReconnect, account.CurrentAccount.State);
        Assert.Equal(CalendarAccessStatus.Denied, (await provider.FetchCurrentMeetingAsync(Now)).Status);
    }

    [Fact]
    public async Task NetworkTroubleKeepsTheLastEventsOrReportsNone()
    {
        using var account = await SignedIn();
        using var provider = new GoogleCalendarProvider(account, timeout: TimeSpan.FromSeconds(5));
        _google.Calendar = _ => throw new HttpRequestException("offline");
        Assert.Equal(CalendarAccessStatus.Denied, (await provider.FetchCurrentMeetingAsync(Now)).Status);

        _google.Calendar = _ => FakeHandler.Json(Fixtures.EventsJson);
        await provider.FetchCurrentMeetingAsync(Now);
        _google.Calendar = _ => throw new HttpRequestException("offline");

        var stale = await provider.FetchCurrentMeetingAsync(Now.AddMinutes(6));
        Assert.Equal("Design review", stale.Meeting!.Title);
        Assert.Equal(AccountState.SignedIn, account.CurrentAccount.State);
    }

    [Fact]
    public async Task SigningOutDropsTheCache()
    {
        using var account = await SignedIn();
        using var provider = new GoogleCalendarProvider(account);
        await provider.FetchCurrentMeetingAsync(Now);

        await account.SignOutAsync();

        Assert.Null((await provider.FetchCurrentMeetingAsync(Now)).Meeting);
    }

    [Fact]
    public async Task ListsCalendarsOnlyWithItsOwnPermission()
    {
        using var account = await SignedIn();
        Assert.Null(await account.ListCalendarsAsync());

        await account.EnsureCalendarListScopeAsync();
        _google.Calendar = _ => FakeHandler.Json(
            """{"items":[{"id":"t@group.calendar.google.com","summary":"Team"},{"id":"robin@fabrikam.example","summary":"robin@fabrikam.example","primary":true}]}""");

        var choices = await account.ListCalendarsAsync();

        Assert.Equal(["primary", "t@group.calendar.google.com"], choices!.Select(c => c.Id));
    }
}
