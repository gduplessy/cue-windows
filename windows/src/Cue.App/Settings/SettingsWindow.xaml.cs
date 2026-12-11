// Ported from macos/Sources/CueApp/SettingsView.swift @ upstream 3c93cab (view layer; state is in SettingsViewModel).

using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Cue.App.About;
using Cue.App.Services;
using Microsoft.Win32;

namespace Cue.App.Settings;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _model;

    public SettingsWindow(SettingsViewModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        _model = model;
        DataContext = model;
        InitializeComponent();
        Activated += OnActivated;
    }

    public void ShowGeneral() => Tabs.SelectedItem = GeneralTab;

    public void ShowReadiness() => Tabs.SelectedItem = ReadinessTab;

    protected override void OnClosing(CancelEventArgs e)
    {
        // Path and shortcut boxes commit on focus loss, which closing the window does not trigger.
        (Keyboard.FocusedElement as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        _model.FlushPendingEdits();
        base.OnClosing(e);
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        // Upstream re-checks when the app becomes active, e.g. after the user fixed something elsewhere.
        _model.RefreshStartWithWindows();
        _ = _model.RefreshReadinessAsync();
        _ = _model.RefreshMemoryStatsAsync();
        if (_model.Account.Calendars.Count == 0)
        {
            _ = _model.Account.LoadCalendarsAsync();
        }
    }

    // A PasswordBox cannot be bound, and the address must not stay on screen.
    private void OnSaveFeed(object sender, RoutedEventArgs e)
    {
        if (_model.Account.SaveFeed(FeedAddress.Password))
        {
            FeedAddress.Clear();
        }
    }

    private void OnShowReadiness(object sender, RoutedEventArgs e) => ShowReadiness();

    private void OnAddAgentFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog();
        if (dialog.ShowDialog(this) == true)
        {
            _model.AddAgentFolder(dialog.FolderName);
        }
    }

    private void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void OnOpenNotices(object sender, RoutedEventArgs e) =>
        ShellOpener.OpenDocument(Path.Combine(AppContext.BaseDirectory, "THIRD_PARTY_NOTICES.md"));

    private string FolderFor(object sender) => (string)((FrameworkElement)sender).Tag switch
    {
        nameof(SettingsViewModel.ExportDirectory) => _model.ExportDirectory,
        nameof(SettingsViewModel.MemoryDirectory) => _model.MemoryDirectory,
        _ => _model.WorkingDirectory,
    };

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var path = FolderFor(sender);
        if (!string.IsNullOrWhiteSpace(path))
        {
            ShellOpener.OpenFolder(path, createIfMissing: (string)((FrameworkElement)sender).Tag != nameof(SettingsViewModel.WorkingDirectory));
        }
    }

    private void OnChooseFolder(object sender, RoutedEventArgs e)
    {
        var current = FolderFor(sender);
        var dialog = new OpenFolderDialog();
        if (Directory.Exists(current))
        {
            dialog.InitialDirectory = current;
        }
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        switch ((string)((FrameworkElement)sender).Tag)
        {
            case nameof(SettingsViewModel.ExportDirectory):
                _model.ExportDirectory = dialog.FolderName;
                break;
            case nameof(SettingsViewModel.MemoryDirectory):
                _model.MemoryDirectory = dialog.FolderName;
                break;
            default:
                _model.WorkingDirectory = dialog.FolderName;
                break;
        }
    }
}
