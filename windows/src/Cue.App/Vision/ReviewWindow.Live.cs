using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Vision;

namespace Cue.App.Vision;

internal partial class ReviewWindow
{
    private sealed record Target(nint Handle, int Pid, string Title);
    private readonly Stopwatch _clock = new();
    private readonly HashSet<Guid> _seen = [];
    private DateTimeOffset _started;
    private int? _quiet;
    private bool _heard;

    private bool CanCapture => _call.State == CallSessionState.Active && _call.PendingAutoEnd is null;

    private static IEnumerable<Target> Windows()
    {
        var targets = new List<Target>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id != Environment.ProcessId && process.MainWindowHandle != 0
                        && process.MainWindowTitle.Length > 0)
                    {
                        targets.Add(new(process.MainWindowHandle, process.Id, $"{process.ProcessName} · {process.MainWindowTitle}"));
                    }
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { /* process exited */ }
            }
        }
        return targets.OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase);
    }

    private async void ChooseWindow(object sender, RoutedEventArgs e)
    {
        if (!CanCapture)
        {
            MessageBox.Show(this, "Start a live call in Cue first. Video stops when the call ends or pauses.", Title);
            return;
        }
        var target = new ComboBox { ItemsSource = Windows(), DisplayMemberPath = nameof(Target.Title), Margin = new Thickness(0, 12, 0, 8) };
        var region = new ComboBox { ItemsSource = new[] { "Whole window", "Top left", "Top right", "Bottom left", "Bottom right" }, SelectedIndex = 0 };
        var start = new Button { Content = "Start window capture", IsEnabled = false, Margin = new Thickness(0, 16, 0, 0) };
        target.SelectionChanged += (_, _) => start.IsEnabled = target.SelectedItem is Target;
        var dialog = new Window
        {
            Owner = this,
            Title = "Choose an authorized window",
            Width = 490,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Children =
                {
                    new TextBlock { Text = "Confirm participant permission. Cue captures this window locally and analyzes the selected area. Use a single speaker or one quadrant of a 2 × 2 grid. Layout changes can change the subject. No video is saved.", TextWrapping = TextWrapping.Wrap },
                    target, region, start,
                },
            },
        };
        start.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true || !CanCapture || target.SelectedItem is not Target selected || _closed) return;
        await CaptureAsync(selected.Handle, selected.Pid, region.SelectedIndex);
    }

    internal async Task CaptureAsync(nint handle, int pid, int regionIndex)
    {
        if (!CanCapture || _job is not null || _closed) return;
        Reset(new Review());
        _live = true;
        _heard = false;
        _quiet = null;
        _seen.Clear();
        Seek.IsEnabled = false;
        _call.PropertyChanged += CallChanged;
        try
        {
            _showHud();
            _setVision("Starting", StopLive);
            Placeholder.Text = "Connecting to the selected window…";
            await AnalyzeAsync(["--window", handle.ToInt64().ToString(CultureInfo.InvariantCulture),
                pid.ToString(CultureInfo.InvariantCulture), regionIndex.ToString(CultureInfo.InvariantCulture)]);
        }
        finally
        {
            _call.PropertyChanged -= CallChanged;
            if (_turn is not null) Question.Text = "";
            _turn?.Cancel();
            _pitch.Enabled = false;
            _clock.Reset();
            _live = false;
            _setVision(null, StopLive);
            Seek.IsEnabled = true;
            Placeholder.Text = "Capture ended · review the timeline below";
            Refresh();
        }
    }

    private void StopLive()
    {
        if (_live) _job?.Cancel();
    }

    private void CallChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!CanCapture) StopLive();
    }

    private void Receive(Observation item)
    {
        if (_job?.IsCancellationRequested != false) return;
        if (item.Kind == "ready" && _live)
        {
            _started = DateTimeOffset.UtcNow;
            _pitch.Enabled = true;
            _clock.Restart();
            Placeholder.Text = "Capturing the selected window locally · no video saved";
        }
        else _review.Add(item);
    }

    private void SampleCall()
    {
        if (!_clock.IsRunning || _job?.IsCancellationRequested != false) return;
        var ms = (int)_clock.ElapsedMilliseconds;
        if (!CanCapture || ms >= Review.Limit) { StopLive(); return; }
        double level = Math.Clamp(_call.RemoteLevel, 0, 1);
        _review.Add(new(ms, "audio", Value: level, Pitch: _pitch.Hertz));
        if (level < .01) _quiet ??= ms;
        else
        {
            if (_heard && _quiet is int start && ms - start >= 1200)
                _review.Add(new(ms, "event", "Quiet interval", (ms - start) / 1000d));
            _heard = true;
            _quiet = null;
        }
        foreach (var segment in _call.Transcript)
        {
            if (segment.Timestamp < _started || !segment.IsFinal || !_seen.Add(segment.Id)) continue;
            var text = $"{segment.SpeakerLabel}: {segment.Text}";
            _review.Add(new(ms, "speech", text[..Math.Min(4096, text.Length)]));
        }
    }
}
