using System.IO;
using Cue.App.Settings;
using Cue.Core.Accounts;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Platform.Windows.Calendar;
using Cue.Platform.Windows.Google;

namespace Cue.App.Tests;

public sealed class AccountViewModelTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cue-account-").FullName;
    private readonly FakeAccount _account = new();
    private readonly SettingsStore _settings = new(new InMemorySettingsStorage());
    private readonly IcsFeed _feed;
    private readonly AccountViewModel _viewModel;

    public AccountViewModelTests()
    {
        _feed = new IcsFeed(new DpapiDataStore(Path.Combine(_root, "auth")));
        _settings.Settings = _settings.Settings with { UserDisplayName = "You", UseAppleCalendar = true };
        _viewModel = new AccountViewModel(
            _account, _feed, _settings, new CueLogger(Path.Combine(_root, "logs")), new Inline());
    }

    public void Dispose()
    {
        _viewModel.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task SignInGoesOnToAskForTheCalendarAndTakesTheName()
    {
        Assert.True(_viewModel.ShowSignIn);
        Assert.False(_viewModel.ShowSignOut);

        await _viewModel.SignInCommand.ExecuteAsync(null);

        Assert.Equal(["sign-in", "calendar"], _account.Calls);
        Assert.Equal("Priya", _settings.Settings.UserDisplayName);
        Assert.Equal((false, true, false), (_viewModel.ShowSignIn, _viewModel.ShowSignOut, _viewModel.ShowConnectCalendar));
        Assert.Contains("priya@contoso.example", _viewModel.StatusText, StringComparison.Ordinal);
        Assert.Equal("", _viewModel.Message);
    }

    [Fact]
    public async Task WithCalendarContextOffOnlyTheIdentityIsRequested()
    {
        _settings.Settings = _settings.Settings with { UseAppleCalendar = false };

        await _viewModel.SignInCommand.ExecuteAsync(null);

        Assert.Equal(["sign-in"], _account.Calls);
        Assert.True(_viewModel.ShowConnectCalendar);
        _viewModel.OnCalendarContextEnabled();
        Assert.Equal(["sign-in", "calendar"], _account.Calls);
    }

    [Fact]
    public async Task ARefusalIsExplained()
    {
        _account.Result = new SignInResult(SignInStatus.AccessDenied);

        await _viewModel.SignInCommand.ExecuteAsync(null);

        Assert.Contains("not allowed", _viewModel.Message, StringComparison.Ordinal);
        Assert.False(_viewModel.IsBusy);
        Assert.Equal(["sign-in"], _account.Calls);
    }

    [Fact]
    public async Task CalendarTicksAreSaved()
    {
        await _viewModel.SignInCommand.ExecuteAsync(null);
        await _viewModel.ChooseCalendarsCommand.ExecuteAsync(null);

        Assert.Equal([true, false], _viewModel.Calendars.Select(c => c.IsSelected));
        _viewModel.Calendars[1].IsSelected = true;
        Assert.Equal(["primary", "team"], _account.SelectedCalendarIds);
        Assert.False(_viewModel.ShowChooseCalendars);
    }

    [Fact]
    public async Task SignOutReportsAnUnconfirmedRevocation()
    {
        await _viewModel.SignInCommand.ExecuteAsync(null);
        _account.Revokes = false;

        await _viewModel.SignOutCommand.ExecuteAsync(null);

        Assert.Contains("myaccount.google.com/permissions", _viewModel.Message, StringComparison.Ordinal);
        Assert.True(_viewModel.ShowSignIn);
    }

    [Fact]
    public void TheFeedAddressIsValidatedAndNeverShownAgain()
    {
        var changes = 0;
        _viewModel.Changed += () => changes++;

        Assert.False(_viewModel.SaveFeed("http://calendar.example/a.ics"));
        Assert.True(_viewModel.SaveFeed("https://calendar.example/ical/private-0123456789/basic.ics"));

        Assert.True(_viewModel.HasFeed);
        Assert.Contains("calendar.example", _viewModel.FeedStatus, StringComparison.Ordinal);
        Assert.DoesNotContain("private-0123456789", _viewModel.FeedStatus + _viewModel.Message, StringComparison.Ordinal);
        _viewModel.RemoveFeedCommand.Execute(null);
        Assert.False(_viewModel.HasFeed);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task InFlightCalendarLoadAfterSignOutDoesNotOverwriteMessage()
    {
        await _viewModel.SignInCommand.ExecuteAsync(null);
        await _viewModel.ChooseCalendarsCommand.ExecuteAsync(null);

        var gate = new TaskCompletionSource<IReadOnlyList<CalendarChoice>?>();
        _account.PendingCalendars = gate.Task;

        var load = _viewModel.LoadCalendarsAsync();
        await _viewModel.SignOutCommand.ExecuteAsync(null);
        var signOutMessage = _viewModel.Message;
        Assert.Contains("Signed out", signOutMessage, StringComparison.Ordinal);

        gate.SetResult([new CalendarChoice("primary", "Priya", true)]);
        await load;

        Assert.Equal(signOutMessage, _viewModel.Message);
        Assert.Empty(_viewModel.Calendars);
    }

    private sealed class Inline : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class FakeAccount : ICalendarAccount
    {
        public event Action? StateChanged;

        public List<string> Calls { get; } = [];

        public SignInResult Result { get; set; } = new(SignInStatus.Success);

        public bool Revokes { get; set; } = true;

        public Task<IReadOnlyList<CalendarChoice>?>? PendingCalendars { get; set; }

        public bool IsConfigured => true;

        public AccountInfo CurrentAccount { get; private set; } = AccountInfo.SignedOut;

        public bool HasCalendarAccess { get; private set; }

        public bool CanListCalendars { get; private set; }

        public IReadOnlyList<string> SelectedCalendarIds { get; private set; } = [ICalendarAccount.PrimaryCalendarId];

        public Task<SignInResult> SignInAsync(CancellationToken cancellationToken = default) => Grant("sign-in", () =>
            CurrentAccount = new AccountInfo("Priya Nair", "priya@contoso.example", AccountState.SignedIn));

        public Task<SignInResult> EnsureCalendarScopeAsync(CancellationToken cancellationToken = default) =>
            Grant("calendar", () => HasCalendarAccess = true);

        public Task<SignInResult> EnsureCalendarListScopeAsync(CancellationToken cancellationToken = default) =>
            Grant("calendar-list", () => CanListCalendars = true);

        public Task<IReadOnlyList<CalendarChoice>?> ListCalendarsAsync(CancellationToken cancellationToken = default) =>
            PendingCalendars ?? Task.FromResult<IReadOnlyList<CalendarChoice>?>(
                [new CalendarChoice("primary", "Priya", true), new CalendarChoice("team", "Team", false)]);

        public void SetSelectedCalendarIds(IReadOnlyList<string> ids) => SelectedCalendarIds = ids;

        public void CancelSignIn()
        {
        }

        public Task<bool> SignOutAsync(CancellationToken cancellationToken = default)
        {
            CurrentAccount = AccountInfo.SignedOut;
            HasCalendarAccess = CanListCalendars = false;
            StateChanged?.Invoke();
            return Task.FromResult(Revokes);
        }

        private Task<SignInResult> Grant(string call, Action apply)
        {
            Calls.Add(call);
            if (Result.Succeeded)
            {
                apply();
                StateChanged?.Invoke();
            }
            return Task.FromResult(Result);
        }
    }
}
