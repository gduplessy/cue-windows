using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Cue.App.Hud;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Vision;
using Cue.Speech;
using Microsoft.Win32;

namespace Cue.App.Vision;

internal partial class ReviewWindow : Window
{
    private readonly CallOrchestrator _call;
    private readonly RemotePitch _pitch;
    private readonly Action _showHud;
    private readonly Action<string?, Action> _setVision;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(125) };
    private Review _review = new();
    private CancellationTokenSource? _job;
    private bool _playing, _syncing, _closed, _live;
    private int _listed, _position;
    private string _state = "";

    internal ReviewWindow(CallOrchestrator call, HudCoordinator hud, RemotePitch pitch) : this(call, hud.Show, hud.SetVision, pitch) { }

    internal ReviewWindow(CallOrchestrator call, Action showHud, Action<string?, Action> setVision, RemotePitch? pitch = null)
    {
        _pitch = pitch ?? new RemotePitch();
        _call = call;
        _showHud = showHud;
        _setVision = setVision;
        InitializeComponent();
        Player.MediaOpened += (_, _) => Play.IsEnabled = true;
        Player.MediaEnded += (_, _) => { Pause(); Player.Position = TimeSpan.Zero; Refresh(); };
        Player.MediaFailed += (_, _) =>
        {
            Play.IsEnabled = false;
            Player.Close();
            Placeholder.Text = "Windows could not play this file. Try H.264 and AAC in an MP4.";
        };
        Plot.MouseLeftButtonDown += (_, e) => Jump((int)(_review.Duration * e.GetPosition(Plot).X / Math.Max(1, Plot.ActualWidth)));
        Player.SizeChanged += (_, _) => { if (Play.IsEnabled) Refresh(); };
        _timer.Tick += (_, _) => { if (_playing || _job is not null) Refresh(); };
        _timer.Start();
        Closed += (_, _) =>
        {
            _closed = true;
            _turn?.Cancel();
            _timer.Stop();
            _job?.Cancel();
            Player.Close();
        };
        Reset(new Review());
        SetBusy(false);
        Status.Text = VisionWorker.Installed ? "Ready for a local recording up to two hours." :
            "Setup uses uv to download an isolated Python runtime, vision models and libraries. No media is uploaded.";
    }

    private void SetBusy(bool busy)
    {
        Install.Visibility = VisionWorker.Installed ? Visibility.Collapsed : Visibility.Visible;
        Install.IsEnabled = !busy;
        Open.IsEnabled = !busy && VisionWorker.Installed;
        SourceActions.IsEnabled = Open.IsEnabled;
        HistoryActions.IsEnabled = !busy;
        Stop.IsEnabled = busy;
    }

    private void Reset(Review review)
    {
        _turn?.Cancel();
        Question.Text = "";
        Pause();
        Player.Close();
        Player.Source = null;
        Play.IsEnabled = false;
        _saved = null;
        _review = review;
        Plot.Review = review;
        _position = _listed = 0;
        Entries.ItemsSource = null;
        _state = "";
        Refresh();
    }

    private async void Setup(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Download the local vision runtime and models using uv? This requires an internet connection.",
            Title, MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        await ExecuteAsync("Installing local analysis tools…", VisionWorker.InstallAsync, "Ready for local analysis.",
            "Setup failed. Install uv, restart Cue and check internet access.");
    }

    private async void Import(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "Video files|*.mp4;*.mov;*.m4v;*.avi;*.mkv;*.wmv;*.webm" };
        if (picker.ShowDialog(this) != true) return;
        if (new Uri(picker.FileName).IsUnc)
        {
            Status.Text = "Choose a local copy of the recording.";
            return;
        }
        await LoadRecordingAsync(picker.FileName);
    }

    internal async Task LoadRecordingAsync(string path)
    {
        Reset(new Review());
        Placeholder.Text = "";
        Player.Source = new Uri(path);
        Player.Pause();
        await AnalyzeAsync([path]);
    }

    private void Cancel(object sender, RoutedEventArgs e) => _job?.Cancel();

    private Task AnalyzeAsync(string[] args) =>
        ExecuteAsync(_live ? "Window capture" : "Analyzing locally", token =>
            VisionWorker.AnalyzeAsync(args, Receive, token),
            "Review ready", "Analysis stopped. Check the source, two-hour limit and local models.");

    private async Task ExecuteAsync(string state, Func<CancellationToken, Task> action, string success, string failure)
    {
        if (_job is not null || _closed) return;
        using var job = new CancellationTokenSource();
        _job = job;
        _state = state;
        SetBusy(true);
        try
        {
            await action(job.Token);
            _state = success;
        }
        catch (OperationCanceledException) { _state = "Stopped"; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException
            or System.Text.Json.JsonException or InvalidOperationException)
        {
            _state = failure;
        }
        finally
        {
            _job = null;
            if (!_closed)
            {
                SetBusy(false);
                Refresh();
            }
        }
    }

    private void TogglePlay(object sender, RoutedEventArgs e)
    {
        if (_playing) Pause();
        else { _playing = true; Player.Play(); Play.Content = "Pause"; }
    }

    private void Pause()
    {
        if (_playing) Player.Pause();
        _playing = false;
        Play.Content = "Play";
    }

    private void Navigate(object sender, SelectionChangedEventArgs e)
    {
        if (Entries.SelectedItem is Observation item)
        {
            Entries.SelectedIndex = -1;
            Jump(item.Ms);
        }
    }

    private void SeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_syncing) Jump((int)e.NewValue);
    }

    private void Jump(int ms)
    {
        if (_live) return;
        _position = Math.Clamp(ms, 0, _review.Duration);
        if (Play.IsEnabled) Player.Position = TimeSpan.FromMilliseconds(_position);
        Refresh();
    }

    private static string At(int ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture);

    private void Refresh()
    {
        if (_live) SampleCall();
        if (_live) _position = _review.Progress;
        else if (_playing) _position = (int)Player.Position.TotalMilliseconds;
        var data = _review;
        Save.IsEnabled = _saved is null && data.Progress > 0;
        _syncing = true;
        Seek.Maximum = Math.Max(1, data.Duration);
        Seek.Value = _position;
        _syncing = false;
        Clock.Text = $"{At(_position)} / {At(data.Duration)}";
        Plot.Position = _position;
        Plot.InvalidateVisual();
        if (_listed != data.Entries.Count)
        {
            _listed = data.Entries.Count;
            Entries.ItemsSource = data.Entries.ToArray();
            if (_live && _listed > 0) Entries.ScrollIntoView(data.Entries[^1]);
        }
        var point = data.FrameAt(_position);
        var movement = data.Recent(_position, "event", 1800);
        Marker.Visibility = Bubble.Visibility = Leader.Visibility = Visibility.Collapsed;
        if (point?.Kind == "face" && Play.IsEnabled && Player.NaturalVideoWidth > 0 && Player.NaturalVideoHeight > 0)
        {
            double scale = Math.Min(Player.ActualWidth / Player.NaturalVideoWidth, Player.ActualHeight / Player.NaturalVideoHeight);
            var offset = Player.TranslatePoint(new Point(0, 0), Overlay);
            double x = offset.X + Player.ActualWidth / 2 + (point.X - .5) * Player.NaturalVideoWidth * scale;
            double y = offset.Y + Player.ActualHeight / 2 + (point.Y - .5) * Player.NaturalVideoHeight * scale;
            Canvas.SetLeft(Marker, x - 8);
            Canvas.SetTop(Marker, y - 8);
            if (movement is { Text: not "Quiet interval" } && Overlay.ActualHeight > 70)
            {
                Movement.Text = movement.Label;
                Leader.X1 = x;
                Leader.Y1 = y;
                bool left = x > Overlay.ActualWidth / 2;
                Leader.X2 = left ? x - 70 : x + 70;
                Leader.Y2 = Math.Clamp(y - 35, 24, Overlay.ActualHeight - 24);
                Bubble.Visibility = Leader.Visibility = Visibility.Visible;
                Bubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(Bubble, Leader.X2 - (left ? Bubble.DesiredSize.Width : 0));
                Canvas.SetTop(Bubble, Leader.Y2 - Bubble.DesiredSize.Height / 2);
            }
            Marker.Visibility = Visibility.Visible;
        }
        var speech = data.Recent(_position, "speech", 10000);
        Caption.Text = speech is not null && (speech.End > 0 ? speech.End + 700 : speech.Ms + 3000) >= _position ? speech.Text : "";
        Caption.Parent.SetCurrentValue(VisibilityProperty, Caption.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        Signal.Text = point?.Kind == "gap" ? point.Text : movement?.Label
            ?? (point is null ? "Tracking unavailable" : "Face tracked");
        if (_live)
        {
            var suggestion = movement is not null && speech is not null && point?.Kind == "face" ? CoachMoment.Suggestion(movement.Text) : null;
            _setVision(suggestion is null ? Signal.Text : $"{Signal.Text} · {suggestion}", StopLive);
        }
        var pitch = data.AudioAt(_position)?.Pitch ?? 0;
        var pace = data.WordsPerMinute(_position);
        Readout.Text = (pitch > 0 ? $"{pitch} Hz   " : "") + (pace > 0 ? $"~{pace} wpm   " : "") + $"{data.Entries.Count} moments";
        Status.Text = $"{_state}  {(_job is not null ? At(data.Progress) : "")}  {data.Notice}";
    }
}
