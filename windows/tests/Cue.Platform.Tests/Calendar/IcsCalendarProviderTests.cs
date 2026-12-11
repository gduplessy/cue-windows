using System.Globalization;
using System.Net;
using System.Net.Http;
using Cue.Core.Accounts;
using Cue.Core.Calendar;
using Cue.Platform.Tests.Google;
using Cue.Platform.Windows.Calendar;
using Cue.Platform.Windows.Google;

namespace Cue.Platform.Tests.Calendar;

public sealed class IcsCalendarProviderTests : IDisposable
{
    private const string Address = "https://calendar.example/ical/private-0123456789/basic.ics";

    // A weekly Tuesday meeting at 11:00 New York (15:00 UTC after the March 2026 change), with one week cancelled.
    private const string Feed = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Cue tests//EN
        X-WR-CALNAME:Work
        BEGIN:VTIMEZONE
        TZID:America/New_York
        BEGIN:DAYLIGHT
        DTSTART:20070311T020000
        RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU
        TZOFFSETFROM:-0500
        TZOFFSETTO:-0400
        END:DAYLIGHT
        BEGIN:STANDARD
        DTSTART:20071104T020000
        RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU
        TZOFFSETFROM:-0400
        TZOFFSETTO:-0500
        END:STANDARD
        END:VTIMEZONE
        BEGIN:VEVENT
        UID:weekly
        DTSTAMP:20260101T000000Z
        DTSTART;TZID=America/New_York:20260106T110000
        DTEND;TZID=America/New_York:20260106T113000
        RRULE:FREQ=WEEKLY;BYDAY=TU
        EXDATE;TZID=America/New_York:20260317T110000
        SUMMARY:Contoso weekly
        ORGANIZER;CN=Priya Nair:mailto:priya@contoso.example
        ATTENDEE;CN=Robin Vale;PARTSTAT=ACCEPTED:mailto:robin@fabrikam.example
        ATTENDEE;PARTSTAT=NEEDS-ACTION:mailto:sam.ortiz@contoso.example
        ATTENDEE;CUTYPE=ROOM;CN=Room 4:mailto:room4@contoso.example
        X-GOOGLE-CONFERENCE:https://meet.google.com/abc-defg-hij
        END:VEVENT
        BEGIN:VEVENT
        UID:declined
        DTSTAMP:20260101T000000Z
        DTSTART:20260310T150000Z
        DTEND:20260310T160000Z
        SUMMARY:Declined
        ATTENDEE;PARTSTAT=DECLINED:mailto:robin@fabrikam.example
        END:VEVENT
        BEGIN:VEVENT
        UID:cancelled
        DTSTAMP:20260101T000000Z
        DTSTART:20260310T150000Z
        DTEND:20260310T160000Z
        SUMMARY:Cancelled
        STATUS:CANCELLED
        END:VEVENT
        BEGIN:VEVENT
        UID:holiday
        DTSTAMP:20260101T000000Z
        DTSTART;VALUE=DATE:20260310
        DTEND;VALUE=DATE:20260311
        SUMMARY:Holiday
        END:VEVENT
        END:VCALENDAR
        """;

    private static readonly DateTimeOffset Now = new(2026, 3, 10, 15, 5, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();
    private readonly FakeHandler _handler;
    private Func<HttpResponseMessage> _respond = () => new HttpResponseMessage { Content = new StringContent(Feed) };

    public IcsCalendarProviderTests() => _handler = new FakeHandler(_ => _respond());

    public void Dispose()
    {
        _handler.Dispose();
        _folder.Dispose();
    }

    private IcsFeed NewFeed() => new(new DpapiDataStore(_folder.Path));

    private IcsCalendarProvider Provider(IcsFeed feed) => new(feed, () => FakeGoogle.Email, handler: _handler);

    [Fact]
    public async Task ExpandsRecurrenceAndMapsTheOccurrence()
    {
        var feed = NewFeed();
        Assert.True(feed.TrySet(Address));
        using var provider = Provider(feed);

        var result = await provider.FetchCurrentMeetingAsync(Now);

        Assert.Equal(CalendarAccessStatus.Authorized, result.Status);
        var meeting = result.Meeting!;
        Assert.Equal(("Contoso weekly", "Work"), (meeting.Title, meeting.CalendarName));
        Assert.Equal(new DateTimeOffset(2026, 3, 10, 15, 0, 0, TimeSpan.Zero), meeting.StartDate);
        Assert.Equal(TimeSpan.FromMinutes(30), meeting.EndDate - meeting.StartDate);
        Assert.Equal("https://meet.google.com/abc-defg-hij", meeting.Url!.OriginalString);
        Assert.Equal(
            ["sam.ortiz|pending|False", "Priya Nair|unknown|True"],
            meeting.Attendees.Select(a => $"{a.Name}|{a.Status}|{a.IsOrganizer}"));
        // The weekly meeting and the all-day event; not the declined or cancelled ones.
        Assert.Equal(2, result.CandidateCount);

        await provider.FetchCurrentMeetingAsync(Now.AddMinutes(4));
        Assert.Single(_handler.Requests);

        // The excluded week has no meeting.
        Assert.Null((await provider.FetchCurrentMeetingAsync(Now.AddDays(7))).Meeting);
    }

    [Theory]
    [InlineData("http://calendar.example/a.ics")]
    [InlineData("file:///C:/a.ics")]
    [InlineData("not an address")]
    [InlineData("")]
    [InlineData("https://localhost/a.ics")]
    [InlineData("https://cal.localhost/a.ics")]
    [InlineData("https://127.0.0.1/a.ics")]
    [InlineData("https://10.0.0.1/a.ics")]
    [InlineData("https://172.16.0.1/a.ics")]
    [InlineData("https://192.168.1.1/a.ics")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://100.64.0.1/a.ics")]
    [InlineData("https://0.0.0.0/a.ics")]
    [InlineData("https://[::1]/a.ics")]
    [InlineData("https://[fe80::1]/a.ics")]
    [InlineData("https://[fc00::1]/a.ics")]
    [InlineData("https://[::ffff:127.0.0.1]/a.ics")]
    public void OnlyHttpsAddressesAreAccepted(string text)
    {
        var feed = NewFeed();
        Assert.False(feed.TrySet(text));
        Assert.Null(feed.Address);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("192.168.0.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.127.255.255", true)]
    [InlineData("::1", true)]
    [InlineData("::", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("100.128.0.1", false)]
    [InlineData("2607:f8b0:4004:c07::65", false)]
    public void BlockedAddressesCoverPrivateLoopbackLinkLocalAndMappedRanges(string ip, bool expected) =>
        Assert.Equal(expected, IcsCalendarProvider.IsBlockedAddress(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("http://calendar.example/downgraded.ics")]
    [InlineData("https://localhost/secret.ics")]
    [InlineData("https://127.0.0.1/secret.ics")]
    [InlineData("https://10.0.0.1/secret.ics")]
    public async Task UnsafeRedirectsAreRejected(string target)
    {
        var feed = NewFeed();
        Assert.True(feed.TrySet(Address));
        using var handler = new FakeHandler(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri(target);
            return redirect;
        });
        using var provider = new IcsCalendarProvider(feed, () => FakeGoogle.Email, handler: handler);

        var result = await provider.FetchCurrentMeetingAsync(Now);

        Assert.Equal(CalendarAccessStatus.Denied, result.Status);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task FollowsUpToFiveHttpsRedirectsAndRejectsSix()
    {
        var feed = NewFeed();
        Assert.True(feed.TrySet(Address));

        using var fiveHopHandler = new FakeHandler(request =>
        {
            var hop = request.Uri.AbsolutePath.StartsWith("/hop/", StringComparison.Ordinal)
                ? int.Parse(request.Uri.AbsolutePath["/hop/".Length..], CultureInfo.InvariantCulture)
                : 0;
            if (hop < 5)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri($"https://calendar.example/hop/{hop + 1}");
                return redirect;
            }
            return new HttpResponseMessage { Content = new StringContent(Feed) };
        });
        using var okProvider = new IcsCalendarProvider(feed, () => FakeGoogle.Email, handler: fiveHopHandler);

        var okResult = await okProvider.FetchCurrentMeetingAsync(Now);
        Assert.Equal(CalendarAccessStatus.Authorized, okResult.Status);
        Assert.Equal("Contoso weekly", okResult.Meeting!.Title);
        Assert.Equal(6, fiveHopHandler.Requests.Count);

        using var sixHopHandler = new FakeHandler(request =>
        {
            var hop = request.Uri.AbsolutePath.StartsWith("/hop/", StringComparison.Ordinal)
                ? int.Parse(request.Uri.AbsolutePath["/hop/".Length..], CultureInfo.InvariantCulture)
                : 0;
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri($"https://calendar.example/hop/{hop + 1}");
            return redirect;
        });
        using var failProvider = new IcsCalendarProvider(feed, () => FakeGoogle.Email, handler: sixHopHandler);

        var failResult = await failProvider.FetchCurrentMeetingAsync(Now);
        Assert.Equal(CalendarAccessStatus.Denied, failResult.Status);
        Assert.Equal(6, sixHopHandler.Requests.Count);
    }

    [Fact]
    public void TheAddressIsStoredEncryptedAndWebcalMeansHttps()
    {
        Assert.True(NewFeed().TrySet("webcal://calendar.example/ical/private-0123456789/basic.ics"));

        Assert.Equal(Address, NewFeed().Address!.AbsoluteUri);
        Assert.DoesNotContain("private-0123456789", _folder.AllBytesAsText(), StringComparison.Ordinal);

        NewFeed().Remove();
        Assert.Null(NewFeed().Address);
    }

    [Fact]
    public async Task FailuresBecomeAResultWithoutAMeeting()
    {
        var feed = NewFeed();
        using var provider = Provider(feed);
        Assert.Equal(CalendarAccessStatus.NotDetermined, (await provider.FetchCurrentMeetingAsync(Now)).Status);

        feed.TrySet(Address);
        _respond = () => new HttpResponseMessage(HttpStatusCode.NotFound);
        Assert.Equal(CalendarAccessStatus.Denied, (await provider.FetchCurrentMeetingAsync(Now)).Status);

        _respond = () => new HttpResponseMessage { Content = new StringContent("<html>sign in</html>") };
        Assert.Null((await provider.FetchCurrentMeetingAsync(Now)).Meeting);
    }

    [Fact]
    public async Task TheSignedInCalendarWinsAndTheAddressIsTheFallback()
    {
        using var google = new FakeGoogle();
        google.Calendar = _ => FakeHandler.Json(Fixtures.EventsJson);
        using var account = google.Account();
        using var googleCalendar = new GoogleCalendarProvider(account);
        var feed = NewFeed();
        using var ics = Provider(feed);
        var selected = new SelectedCalendarProvider(account, googleCalendar, feed, ics);

        Assert.Equal(CalendarAccessStatus.NotDetermined, (await selected.FetchCurrentMeetingAsync(Now)).Status);
        feed.TrySet(Address);
        Assert.Equal("Work", (await selected.FetchCurrentMeetingAsync(Now)).Meeting!.CalendarName);

        await account.SignInAsync();
        await account.EnsureCalendarScopeAsync();
        Assert.Equal("Calendar", (await selected.FetchCurrentMeetingAsync(Now)).Meeting!.CalendarName);
        Assert.Equal(AccountState.SignedIn, account.CurrentAccount.State);
    }
}
