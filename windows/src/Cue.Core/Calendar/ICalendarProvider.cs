namespace Cue.Core.Calendar;

/// <summary>
/// Windows: seam for upstream's <c>AppleCalendarProvider</c>. A real provider is plan 023.
/// </summary>
public interface ICalendarProvider
{
    Task<CalendarFetchResult> FetchCurrentMeetingAsync(DateTimeOffset now, CancellationToken cancellationToken = default);
}

/// <summary>Reports that calendar access is not authorized, so briefings run without a meeting.</summary>
public sealed class NullCalendarProvider : ICalendarProvider
{
    public Task<CalendarFetchResult> FetchCurrentMeetingAsync(DateTimeOffset now, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CalendarFetchResult(CalendarAccessStatus.Denied, null, 0));
}
