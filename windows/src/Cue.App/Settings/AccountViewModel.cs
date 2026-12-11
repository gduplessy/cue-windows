// Windows-only (plan 023): the "Account & Calendar" section of Settings, in place of upstream's calendar permission.

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cue.App.Readiness;
using Cue.Core.Accounts;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Platform.Windows.Calendar;

namespace Cue.App.Settings;

/// <summary>One calendar of the signed-in account, with its tick.</summary>
public sealed partial class CalendarItem(string id, string name, bool selected, Action changed) : ObservableObject
{
    private bool _isSelected = selected;

    public string Id { get; } = id;

    public string Name { get; } = name;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                changed();
            }
        }
    }
}

/// <summary>UI thread only; account events from other threads are posted to the captured context.</summary>
public sealed partial class AccountViewModel : ObservableObject, IDisposable
{
    private readonly ICalendarAccount _account;
    private readonly IcsFeed _feed;
    private readonly SettingsStore _settings;
    private readonly CueLogger _log;
    private readonly SynchronizationContext _ui;
    private readonly CancellationTokenSource _lifetime = new();
    private int _calendarLoadGeneration;

    public AccountViewModel(
        ICalendarAccount account, IcsFeed feed, SettingsStore settings, CueLogger log, SynchronizationContext ui)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(feed);
        _account = account;
        _feed = feed;
        _settings = settings;
        _log = log;
        _ui = ui;
        _account.StateChanged += OnStateChanged;
        _feed.Changed += OnStateChanged;
        ApplyIdentity();
    }

    /// <summary>Raised after the account or the feed changed, on the UI thread.</summary>
    public event Action? Changed;

    public bool IsConfigured => _account.IsConfigured;

    internal CalendarSetup Setup => new(
        _account.IsConfigured,
        _account.CurrentAccount.State,
        _account.HasCalendarAccess,
        _feed.Address is not null);

    private AccountState State => _account.CurrentAccount.State;

    public bool ShowSignIn => IsConfigured && State != AccountState.SignedIn;

    public string SignInLabel => State == AccountState.NeedsReconnect ? "Reconnect Google" : "Sign in with Google";

    public bool ShowSignOut => State != AccountState.SignedOut;

    public bool ShowConnectCalendar => State == AccountState.SignedIn && !_account.HasCalendarAccess;

    public bool ShowChooseCalendars => State == AccountState.SignedIn && _account.HasCalendarAccess && Calendars.Count == 0;

    public string StatusText
    {
        get
        {
            var account = _account.CurrentAccount;
            return account.State switch
            {
                AccountState.NeedsReconnect => $"{account.Email}: access was revoked or expired. Reconnect to use your calendar.",
                AccountState.SignedIn => _account.HasCalendarAccess
                    ? $"Signed in as {account.Email}."
                    : $"Signed in as {account.Email}. Calendar access is not allowed yet.",
                _ => IsConfigured
                    ? "Not signed in. Cue reads your calendar from this PC; your tokens stay here, encrypted."
                    : "Google sign-in is not set up in this build (no OAuth client). You can use a calendar address below.",
            };
        }
    }

    public ObservableCollection<CalendarItem> Calendars { get; } = [];

    public bool HasFeed => _feed.Address is not null;

    // The address itself is a password and is not shown again.
    public string FeedStatus => _feed.Address is { } address
        ? _account.HasCalendarAccess
            ? $"Saved ({address.Host}). Not used while Google Calendar is connected."
            : $"Using the calendar address on {address.Host}."
        : "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand), nameof(ConnectCalendarCommand), nameof(ChooseCalendarsCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelSignInCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string Message { get; private set; } = "";

    private bool Idle() => !IsBusy;

    private bool Busy() => IsBusy;

    [RelayCommand(CanExecute = nameof(Idle))]
    private Task SignInAsync() => RunAsync(async token =>
    {
        var result = await _account.SignInAsync(token);
        // Calendar context is on by default, so go on to ask for it; a refusal leaves the sign-in in place.
        if (result.Succeeded && _settings.Settings.UseAppleCalendar)
        {
            result = await _account.EnsureCalendarScopeAsync(token);
        }
        return result;
    });

    [RelayCommand(CanExecute = nameof(Idle))]
    private Task ConnectCalendarAsync() => RunAsync(_account.EnsureCalendarScopeAsync);

    [RelayCommand(CanExecute = nameof(Idle))]
    private async Task ChooseCalendarsAsync()
    {
        await RunAsync(_account.EnsureCalendarListScopeAsync);
        await LoadCalendarsAsync();
    }

    [RelayCommand(CanExecute = nameof(Busy))]
    private void CancelSignIn() => _account.CancelSignIn();

    [RelayCommand]
    private async Task SignOutAsync()
    {
        _calendarLoadGeneration++;
        _account.CancelSignIn();
        try
        {
            var revoked = await _account.SignOutAsync(_lifetime.Token);
            Message = revoked
                ? "Signed out. Cue's access was revoked and the tokens were deleted from this PC."
                : "Signed out and deleted the tokens, but Google did not confirm the revocation. "
                    + "Remove Cue at myaccount.google.com/permissions.";
        }
#pragma warning disable CA1031 // Surfaced in the section.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("account", $"Sign-out failed ({error.GetType().Name})");
            Message = "Sign-out failed.";
        }
    }

    /// <summary>Called when calendar context is switched on.</summary>
    public void OnCalendarContextEnabled()
    {
        if (ShowConnectCalendar && ConnectCalendarCommand.CanExecute(null))
        {
            ConnectCalendarCommand.Execute(null);
        }
    }

    /// <summary>False when the text is not an https calendar address.</summary>
    public bool SaveFeed(string text)
    {
        if (!_feed.TrySet(text))
        {
            Message = "Enter an https or webcal calendar address.";
            return false;
        }
        Message = "Calendar address saved.";
        return true;
    }

    [RelayCommand]
    private void RemoveFeed()
    {
        _feed.Remove();
        Message = "Calendar address removed.";
    }

    /// <summary>Fills the calendar list when the permission for it is already there.</summary>
    public async Task LoadCalendarsAsync()
    {
        if (!_account.CanListCalendars)
        {
            return;
        }
        var generation = ++_calendarLoadGeneration;
        IReadOnlyList<CalendarChoice>? choices;
        try
        {
            choices = await _account.ListCalendarsAsync(_lifetime.Token);
        }
#pragma warning disable CA1031 // The list is optional; the primary calendar still works.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("account", $"Could not list calendars ({error.GetType().Name})");
            choices = null;
        }
        if (generation != _calendarLoadGeneration || _lifetime.IsCancellationRequested || !_account.CanListCalendars)
        {
            return;
        }
        if (choices is null)
        {
            Message = "Could not load your calendars; Cue keeps using the current selection.";
            return;
        }
        var selected = _account.SelectedCalendarIds;
        Calendars.Clear();
        foreach (var choice in choices)
        {
            Calendars.Add(new CalendarItem(choice.Id, choice.Name, selected.Contains(choice.Id), SaveSelection));
        }
        OnPropertyChanged(nameof(ShowChooseCalendars));
    }

    public void Dispose()
    {
        _account.StateChanged -= OnStateChanged;
        _feed.Changed -= OnStateChanged;
        _account.CancelSignIn();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void SaveSelection() => _account.SetSelectedCalendarIds([.. Calendars.Where(c => c.IsSelected).Select(c => c.Id)]);

    private async Task RunAsync(Func<CancellationToken, Task<SignInResult>> action)
    {
        IsBusy = true;
        Message = "Finish in your browser…";
        try
        {
            Message = Describe(await action(_lifetime.Token));
        }
        catch (OperationCanceledException)
        {
            Message = "";
        }
#pragma warning disable CA1031 // Sign-in must never take down the tray app.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("account", $"Sign-in failed ({error.GetType().Name})");
            Message = "Sign-in failed.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string Describe(SignInResult result) => result.Status switch
    {
        SignInStatus.Success or SignInStatus.Cancelled => "",
        SignInStatus.NotConfigured => "Google sign-in is not set up in this build.",
        SignInStatus.AccessDenied => "Google reported that access was not allowed.",
        SignInStatus.StateMismatch => "The browser reply did not match this attempt. Try again.",
        SignInStatus.TimedOut => "No reply from the browser. Try again.",
        SignInStatus.ListenerFailed => "Cue could not open a local port for the reply. Try again.",
        SignInStatus.CalendarNotGranted => "Signed in, but the calendar permission was not ticked.",
        _ => $"Sign-in failed ({result.Detail}).",
    };

    private void OnStateChanged() => _ui.Post(_ => Refresh(), null);

    private void Refresh()
    {
        if (_lifetime.IsCancellationRequested)
        {
            return;
        }
        if (!_account.CanListCalendars)
        {
            _calendarLoadGeneration++;
            Calendars.Clear();
        }
        ApplyIdentity();
        OnPropertyChanged(string.Empty);
        Changed?.Invoke();
    }

    private void ApplyIdentity()
    {
        var updated = AccountIdentity.WithDisplayNameFrom(_settings.Settings, _account.CurrentAccount);
        if (updated.UserDisplayName != _settings.Settings.UserDisplayName)
        {
            _settings.Settings = updated;
        }
    }
}
