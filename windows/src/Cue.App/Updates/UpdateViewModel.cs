// Ported from macos/Sources/CueApp/SettingsView.swift (Updates section) and CueApp.swift (background check) @ upstream 3c93cab.

using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cue.App.Services;
using Cue.Core.Updates;

namespace Cue.App.Updates;

/// <summary>One instance for the app's lifetime. UI thread only.</summary>
public sealed partial class UpdateViewModel : ObservableObject, IDisposable
{
    private readonly ReleaseUpdater _updater;
    private readonly CancellationTokenSource _lifetime = new();

    public UpdateViewModel(ReleaseUpdater updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        _updater = updater;
        _updater.PropertyChanged += OnUpdaterChanged;
    }

    public bool IsDownloading => _updater.State is UpdateState.Downloading;

    public double DownloadPercent => _updater.State is UpdateState.Downloading d ? d.Progress * 100 : 0;

    public bool HasUpdate => _updater.AvailableRelease is not null;

    public bool CanInstallHere => HasUpdate && _updater.InstallUnavailableReason is null;

    public string InstallLabel => $"Install v{_updater.AvailableRelease?.Version} & Relaunch";

    public string ReleaseNotes => _updater.AvailableRelease?.ReleaseNotes.Trim() ?? "";

    /// <summary>Null unless a newer release is known.</summary>
    public string? AvailableTitle => _updater.AvailableRelease is { } release ? $"Update Available: Cue v{release.Version}…" : null;

    public string StatusText => _updater.State switch
    {
        UpdateState.Checking => "Checking for updates…",
        UpdateState.UpToDate => "Cue is up to date.",
        UpdateState.Available a => $"Version {a.Release.Version} is available. {_updater.InstallUnavailableReason}".Trim(),
        UpdateState.Downloading d => string.Create(CultureInfo.CurrentCulture, $"Downloading… {d.Progress:P0}"),
        UpdateState.Installing => "Verifying and installing…",
        UpdateState.Failed f => f.Message,
        _ => "",
    };

    private bool CanCheck() => !_updater.IsBusy;

    private bool CanInstall() => CanInstallHere && !_updater.IsBusy;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckNowAsync() => _updater.CheckForUpdatesAsync(userInitiated: true, _lifetime.Token);

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private Task InstallAsync() => _updater.AvailableRelease is { } release
        ? _updater.DownloadAndInstallAsync(release, _lifetime.Token)
        : Task.CompletedTask;

    [RelayCommand]
    private void OpenReleasePage() =>
        ShellOpener.OpenAddress(_updater.AvailableRelease?.HtmlURL.AbsoluteUri ?? UpdateIdentity.ReleasesPage);

    /// <summary>A quiet check shortly after start; <paramref name="onAvailable"/> runs only when there is news.</summary>
    public async Task CheckInBackgroundAsync(Func<bool> enabled, Action<string> onAvailable)
    {
        ArgumentNullException.ThrowIfNull(enabled);
        ArgumentNullException.ThrowIfNull(onAvailable);
        if (!enabled())
        {
            return;
        }
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        // A check the user already ran must keep its answer: a quiet one would reset it to nothing.
        if (!enabled() || _updater.State is not UpdateState.Idle)
        {
            return;
        }
        await _updater.CheckForUpdatesAsync(userInitiated: false, _lifetime.Token);
        if (AvailableTitle is { } title)
        {
            onAvailable(title);
        }
    }

    public void Dispose()
    {
        _updater.PropertyChanged -= OnUpdaterChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void OnUpdaterChanged(object? sender, PropertyChangedEventArgs change)
    {
        OnPropertyChanged(string.Empty);
        CheckNowCommand.NotifyCanExecuteChanged();
        InstallCommand.NotifyCanExecuteChanged();
    }
}
