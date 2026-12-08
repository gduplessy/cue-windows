// Windows-only (plan 023): ICalendarProvider over the Google Calendar API. A calendar problem never fails a call:
// every error becomes a CalendarFetchResult without a meeting.

using System.Net;
using Cue.Core.Accounts;
using Cue.Core.Calendar;
using Cue.Core.Logging;
using Google;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Calendar.v3;

namespace Cue.Platform.Windows.Google;

public sealed class GoogleCalendarProvider : ICalendarProvider, IDisposable
{
    private static readonly TimeSpan LookBack = TimeSpan.FromHours(2);
    private static readonly TimeSpan LookAhead = TimeSpan.FromHours(12);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    private const int MaxPagesPerCalendar = 4;

    private readonly GoogleAccountProvider _account;
    private readonly CueLogger? _log;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Cached? _cache;

    /// <param name="timeout">The whole lookup: the pre-call brief waits for it.</param>
    public GoogleCalendarProvider(GoogleAccountProvider account, CueLogger? log = null, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        _account = account;
        _log = log;
        _timeout = timeout ?? TimeSpan.FromSeconds(8);
        _account.StateChanged += Invalidate;
    }

    public async Task<CalendarFetchResult> FetchCurrentMeetingAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (_account.CurrentAccount.State == AccountState.SignedIn && !_account.HasCalendarAccess)
        {
            return NoMeeting(CalendarAccessStatus.NotDetermined);
        }
        if (!_account.HasCalendarAccess)
        {
            return NoMeeting(_account.CurrentAccount.State == AccountState.SignedOut
                ? CalendarAccessStatus.NotDetermined
                : CalendarAccessStatus.Denied);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ids = _account.SelectedCalendarIds;
            var key = _account.CurrentAccount.Email + "\n" + string.Join("\n", ids);
            var cache = _cache?.Key == key ? _cache : null;
            if (cache is not null && now >= cache.At && now - cache.At < CacheLifetime)
            {
                return Result(cache.Meetings, now);
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(_timeout);
            try
            {
                var meetings = await LoadAsync(ids, now, limit.Token).ConfigureAwait(false);
                if (meetings is null)
                {
                    return NoMeeting(CalendarAccessStatus.Denied);
                }
                _cache = new Cached(key, now, meetings);
                return Result(meetings, now);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested
                && error is GoogleApiException or HttpRequestException or TokenResponseException
                    or OperationCanceledException or IOException or UnauthorizedAccessException
                    or Newtonsoft.Json.JsonException)
            {
                _log?.Warn("calendar", $"Google Calendar lookup failed ({Describe(error)})");
                // Events from a few minutes ago still name the meeting.
                return cache is not null ? Result(cache.Meetings, now) : NoMeeting(CalendarAccessStatus.Denied);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _account.StateChanged -= Invalidate;

    private static CalendarFetchResult NoMeeting(CalendarAccessStatus status) => new(status, null, 0);

    private static CalendarFetchResult Result(IReadOnlyList<CalendarMeetingContext> meetings, DateTimeOffset now) =>
        new(CalendarAccessStatus.Authorized, CalendarMeetingSelector.SelectBestMeeting(meetings, now), meetings.Count);

    private static string Describe(Exception error) => error switch
    {
        GoogleApiException api => $"HTTP {(int)api.HttpStatusCode}",
        OperationCanceledException => "timed out",
        _ => error.GetType().Name,
    };

    private void Invalidate() => _cache = null;

    /// <summary>Null when there is no usable grant.</summary>
    private async Task<IReadOnlyList<CalendarMeetingContext>?> LoadAsync(
        IReadOnlyList<string> ids, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var token = await _account.GetAccessTokenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return null;
        }
        try
        {
            return await LoadWithAsync(token, ids, now, cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleApiException error) when (error.HttpStatusCode == HttpStatusCode.Unauthorized)
        {
            // The token may have been revoked since it was issued; a refresh tells.
            token = await _account.GetAccessTokenAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
            return token is null ? null : await LoadWithAsync(token, ids, now, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<CalendarMeetingContext>> LoadWithAsync(
        string token, IReadOnlyList<string> ids, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var service = _account.CreateCalendarService(token);
        var email = _account.CurrentAccount.Email;
        var meetings = new List<CalendarMeetingContext>();
        var seen = new HashSet<(string, DateTimeOffset)>();
        GoogleApiException? missing = null;
        var read = 0;

        foreach (var id in ids)
        {
            var primary = id == ICalendarAccount.PrimaryCalendarId || string.Equals(id, email, StringComparison.OrdinalIgnoreCase);
            try
            {
                string? page = null;
                var pages = 0;
                do
                {
                    var request = service.Events.List(id);
                    request.TimeMinDateTimeOffset = now - LookBack;
                    request.TimeMaxDateTimeOffset = now + LookAhead;
                    request.SingleEvents = true;
                    request.OrderBy = EventsResource.ListRequest.OrderByEnum.StartTime;
                    request.MaxResults = 250;
                    request.PageToken = page;
                    var events = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
                    foreach (var item in events.Items ?? [])
                    {
                        // An invitation appears once on every calendar it was sent to.
                        if (GoogleEventMapper.Map(item, events.Summary, primary, email) is { } meeting
                            && seen.Add((item.ICalUID ?? item.Id ?? meeting.Title, meeting.StartDate)))
                        {
                            meetings.Add(meeting);
                        }
                    }
                    page = events.NextPageToken;
                }
                while (!string.IsNullOrEmpty(page) && ++pages < MaxPagesPerCalendar);
                read++;
            }
            catch (GoogleApiException error) when (error.HttpStatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                // A calendar that was deleted or unshared must not hide the others.
                _log?.Warn("calendar", $"A selected calendar could not be read (HTTP {(int)error.HttpStatusCode})");
                missing = error;
            }
        }

        if (read == 0 && missing is not null)
        {
            throw missing;
        }
        return meetings;
    }

    private sealed record Cached(string Key, DateTimeOffset At, IReadOnlyList<CalendarMeetingContext> Meetings);
}
