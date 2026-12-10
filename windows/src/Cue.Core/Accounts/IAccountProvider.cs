// Windows-only (plan 023): the signed-in identity and calendar access that replace upstream's system Calendar
// permission (design doc section 3.1). Google implements these in Cue.Platform.Windows.

using Cue.Core.Models;

namespace Cue.Core.Accounts;

public enum AccountState
{
    SignedOut,
    SignedIn,

    /// <summary>The stored grant no longer works (revoked or expired); the user has to sign in again.</summary>
    NeedsReconnect,
}

public sealed record AccountInfo(string Name, string Email, AccountState State)
{
    public static AccountInfo SignedOut { get; } = new("", "", AccountState.SignedOut);

    // The record default would print the name and email.
    public override string ToString() => $"AccountInfo({State})";
}

public enum SignInStatus
{
    Success,

    /// <summary>No OAuth client is configured.</summary>
    NotConfigured,
    AccessDenied,

    /// <summary>The browser reply did not carry the value this attempt sent.</summary>
    StateMismatch,
    TimedOut,

    /// <summary>The loopback port could not be opened.</summary>
    ListenerFailed,
    Cancelled,

    /// <summary>The user signed in but did not allow the calendar permission.</summary>
    CalendarNotGranted,
    Failed,
}

public sealed record SignInResult(SignInStatus Status, string? Detail = null)
{
    public bool Succeeded => Status == SignInStatus.Success;
}

public interface IAccountProvider
{
    /// <summary>False when no OAuth client is configured, so signing in is not possible.</summary>
    bool IsConfigured { get; }

    AccountInfo CurrentAccount { get; }

    /// <summary>Raised on any thread after <see cref="CurrentAccount"/> or the granted access changed.</summary>
    event Action? StateChanged;

    Task<SignInResult> SignInAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes the grant and deletes the local tokens. Returns false when the tokens were deleted but the
    /// revocation request did not succeed.
    /// </summary>
    Task<bool> SignOutAsync(CancellationToken cancellationToken = default);
}

public sealed record CalendarChoice(string Id, string Name, bool IsPrimary);

/// <summary>An account that can also grant access to its calendars.</summary>
public interface ICalendarAccount : IAccountProvider
{
    /// <summary>The id that stands for the account's own calendar.</summary>
    const string PrimaryCalendarId = "primary";

    bool HasCalendarAccess { get; }

    /// <summary>Whether the separate permission to list calendars was granted.</summary>
    bool CanListCalendars { get; }

    /// <summary>Asks for read-only access to events. Returns at once when it is already granted.</summary>
    Task<SignInResult> EnsureCalendarScopeAsync(CancellationToken cancellationToken = default);

    /// <summary>Asks, in addition, for read-only access to the list of calendars.</summary>
    Task<SignInResult> EnsureCalendarListScopeAsync(CancellationToken cancellationToken = default);

    /// <summary>Null when the list cannot be read.</summary>
    Task<IReadOnlyList<CalendarChoice>?> ListCalendarsAsync(CancellationToken cancellationToken = default);

    /// <summary>Never empty: no selection means the primary calendar.</summary>
    IReadOnlyList<string> SelectedCalendarIds { get; }

    void SetSelectedCalendarIds(IReadOnlyList<string> ids);

    /// <summary>Abandons a sign-in that is waiting for the browser.</summary>
    void CancelSignIn();
}

public static class AccountIdentity
{
    /// <summary>
    /// Uses the account's first name as the display name, unless the user changed it from the default (which is the
    /// first name of the Windows account).
    /// </summary>
    public static AppSettings WithDisplayNameFrom(AppSettings settings, AccountInfo account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.State != AccountState.SignedIn)
        {
            return settings;
        }
        var current = settings.UserDisplayName.Trim();
        if (current.Length != 0 && current != "You" && current != AppSettings.Default.UserDisplayName)
        {
            return settings;
        }
        var first = account.Name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is null || first == current ? settings : settings with { UserDisplayName = first };
    }
}
