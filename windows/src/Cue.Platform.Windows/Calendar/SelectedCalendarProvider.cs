// Windows-only (plan 023): which calendar source a lookup uses. The signed-in account wins; the ICS address is the
// fallback when there is no calendar grant.

using Cue.Core.Accounts;
using Cue.Core.Calendar;

namespace Cue.Platform.Windows.Calendar;

public sealed class SelectedCalendarProvider(
    ICalendarAccount account,
    ICalendarProvider accountCalendar,
    IcsFeed feed,
    ICalendarProvider feedCalendar) : ICalendarProvider
{
    public Task<CalendarFetchResult> FetchCurrentMeetingAsync(DateTimeOffset now, CancellationToken cancellationToken = default) =>
        !account.HasCalendarAccess && feed.Address is not null
            ? feedCalendar.FetchCurrentMeetingAsync(now, cancellationToken)
            : accountCalendar.FetchCurrentMeetingAsync(now, cancellationToken);
}
