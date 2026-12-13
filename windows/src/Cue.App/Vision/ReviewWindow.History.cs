using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Cue.Core.Platform;
using Cue.Core.Vision;
using Cue.Platform.Windows.Vision;

namespace Cue.App.Vision;

internal partial class ReviewWindow
{
    private readonly ReviewStore _store = new(Path.Combine(CuePaths.LocalAppData(), "Cue", "Vision", "History"));
    private Guid? _saved;

    private async void SaveReview(object sender, RoutedEventArgs e)
    {
        if (_review.Progress == 0 || _saved is not null) return;
        Pause();
        var name = new TextBox { MaxLength = 120, Text = "Review " + DateTime.Now.ToString("g", CultureInfo.CurrentCulture) };
        var save = new Button { Content = "Save encrypted review", IsDefault = true, Margin = new Thickness(0, 12, 0, 0) };
        var dialog = new Window
        {
            Owner = this,
            Title = "Save review",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 430,
            SizeToContent = SizeToContent.Height,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Children =
                {
                    new TextBlock { Text = "Save the transcript, measured events, audio levels and pitch for this Windows account. No media or source path is copied.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) },
                    name, save,
                },
            },
        };
        save.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(name.Text)) dialog.DialogResult = true; };
        if (dialog.ShowDialog() != true) return;
        SetBusy(true);
        try
        {
            var snapshot = SavedReview.Capture(_review, name.Text.Trim());
            await Task.Run(() => _store.Save(snapshot));
            _saved = snapshot.Id;
            _state = "Saved locally · " + snapshot.Name;
        }
        catch (Exception error) when (IsStorageError(error)) { _state = "Unable to save review. Check storage and Windows account access."; }
        finally { SetBusy(false); Refresh(); }
    }

    private static bool IsStorageError(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or System.Security.Cryptography.CryptographicException;

    private sealed record Row(Guid Id, string Label);

    private async void ShowHistory(object sender, RoutedEventArgs e)
    {
        Pause();
        SetBusy(true);
        try
        {
            var rows = await Task.Run(() => _store.List().Select(id =>
            {
                var entry = _store.Load(id);
                return (Entry: new Row(id, entry?.Label ?? "Unreadable review"), entry?.Saved);
            }).OrderByDescending(x => x.Saved).Select(x => x.Entry).ToList());
            if (!_closed) HistoryDialog(rows);
        }
        catch (Exception ex) when (IsStorageError(ex)) { Status.Text = "Unable to read local history."; }
        finally { SetBusy(false); }
    }

    private void HistoryDialog(List<Row> rows)
    {
        var list = new ListBox { ItemsSource = rows, DisplayMemberPath = nameof(Row.Label), SelectionMode = SelectionMode.Multiple, Height = 205 };
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 12) };
        var open = new Button { Content = "Open review", IsEnabled = false };
        var compare = new Button { Content = "Compare", IsEnabled = false };
        var delete = new Button { Content = "Delete", IsEnabled = false };
        var dialog = new Window
        {
            Owner = this,
            Title = "Saved reviews · Cue",
            Width = 690,
            Height = 570,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Children =
                {
                    new TextBlock { Text = rows.Count == 0 ? "No saved reviews" : "Select one review to open or two to compare.", Margin = new Thickness(0, 0, 0, 10) },
                    list, new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0), Children = { open, compare, delete } },
                    new ScrollViewer { Content = detail, Height = 215 },
                },
            },
        };
        list.SelectionChanged += (_, _) =>
        {
            open.IsEnabled = delete.IsEnabled = list.SelectedItems.Count == 1;
            compare.IsEnabled = list.SelectedItems.Count == 2;
            detail.Text = "";
        };
        open.Click += (_, _) =>
        {
            if (list.SelectedItem is not Row row || _store.Load(row.Id) is not { } snapshot) { detail.Text = "Cannot decrypt this review."; return; }
            dialog.Close();
            Reset(snapshot.Restore());
            _saved = row.Id;
            _state = snapshot.Name;
            Placeholder.Text = "Saved review · select a transcript line or movement to navigate";
            Refresh();
        };
        delete.Click += (_, _) =>
        {
            if (list.SelectedItem is not Row row || MessageBox.Show(dialog, "Delete this saved review permanently?",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try
            {
                _store.Delete(row.Id);
                rows.Remove(row);
                list.Items.Refresh();
                if (_saved == row.Id) { _saved = null; _state = "Deleted from history"; Refresh(); }
            }
            catch (Exception ex) when (IsStorageError(ex)) { detail.Text = "Could not delete this review."; }
        };
        compare.Click += (_, _) =>
        {
            var pair = list.SelectedItems.Cast<Row>().Select(x => _store.Load(x.Id)).ToArray();
            if (pair is not [SavedReview a, SavedReview b]) { detail.Text = "Cannot decrypt both reviews."; return; }
            static string Rate(double? value) => value?.ToString("0.0", CultureInfo.CurrentCulture) ?? "unavailable";
            var labels = a.Moments.Concat(b.Moments).Where(x => !x.Speech).Select(x => x.Text).Distinct().Order();
            detail.Text = $"A · {a.Name}\nB · {b.Name}\n\nWord count per minute    {Rate(a.WordsPerMinute)}  /  {Rate(b.WordsPerMinute)}\n"
                + $"Tracked seconds    {a.TrackedMs / 1000d:0.0}  /  {b.TrackedMs / 1000d:0.0}\n"
                + "Movements per tracked minute · quiet intervals per session minute\n"
                + string.Join("\n", labels.Select(label => $"{label}    {Rate(a.Rate(label))}  /  {Rate(b.Rate(label))}"));
        };
        dialog.ShowDialog();
    }
}
