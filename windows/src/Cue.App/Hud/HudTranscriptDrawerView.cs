// Ported from macos/Sources/CueApp/HUD/HUDTranscriptDrawerView.swift @ upstream 3c93cab. Windows: lines are not
// selectable (selection needs keyboard focus, which the HUD does not take).

using System.Windows;
using System.Windows.Controls;
using Cue.App.Theme;
using Cue.Core.Audio;
using Cue.Core.Models;

namespace Cue.App.Hud;

internal sealed class HudTranscriptDrawerView : Border
{
    private const int VisibleSegments = 40;

    private readonly TextBlock _count = HudUi.Text("", 9.5, HudTheme.Secondary, FontWeights.Medium, wrap: false);
    private readonly StackPanel _finalLines = new();
    private readonly TextBlock _volatileRemote = HudUi.Text("", 11, HudTheme.Tint(HudTheme.Green, 0.75), italic: true)
        .Margins(left: 59, top: 4.5)
        .With(t => t.Visibility = Visibility.Collapsed);
    private readonly TextBlock _volatileLocal = HudUi.Text("", 11, HudTheme.Tint(HudTheme.Cyan, 0.75), italic: true)
        .Margins(left: 59, top: 4.5)
        .With(t => t.Visibility = Visibility.Collapsed);
    private readonly StackPanel _lines = new() { Margin = new Thickness(HudTheme.HorizontalPadding, 0, HudTheme.HorizontalPadding, 8) };
    private readonly ScrollViewer _scroll;
    private int _segmentCount = -1;
    private Guid? _firstVisibleId;
    private Guid? _lastId;
    private string? _userDisplayName;

    public HudTranscriptDrawerView()
    {
        _lines.Children.Add(_finalLines);
        _lines.Children.Add(_volatileRemote);
        _lines.Children.Add(_volatileLocal);
        _scroll = new ScrollViewer { Height = 132, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _lines };
        var header = HudUi.Spread(HudUi.Label("Live transcript"), null, _count)
            .Margins(HudTheme.HorizontalPadding, 7, HudTheme.HorizontalPadding, 4);
        Background = HudTheme.Tint(HudTheme.Black, 0.22);
        Child = HudUi.Column(0, header, _scroll);
    }

    internal StackPanel FinalLines => _finalLines;

    public void Update(
        IReadOnlyList<TranscriptSegment> segments,
        string volatileLocal,
        string volatileRemote,
        string userDisplayName)
    {
        _count.Text = $"{segments.Count} turns";
        var start = Math.Max(0, segments.Count - VisibleSegments);
        var firstVisibleId = segments.Count > 0 ? segments[start].Id : (Guid?)null;
        var lastId = segments.Count > 0 ? segments[^1].Id : (Guid?)null;
        var segmentsChanged = segments.Count != _segmentCount || firstVisibleId != _firstVisibleId || lastId != _lastId;
        var nameChanged = !string.Equals(userDisplayName, _userDisplayName, StringComparison.Ordinal);

        if (segmentsChanged || nameChanged)
        {
            _finalLines.Children.Clear();
            for (var i = start; i < segments.Count; i++)
            {
                var segment = segments[i];
                var color = segment.Channel == AudioChannel.LocalMic ? HudTheme.Cyan : HudTheme.Green;
                var speaker = HudUi.Text(segment.SpeakerLabel, 10.5, HudTheme.Tint(color), FontWeights.SemiBold, wrap: false);
                speaker.Width = 52;
                speaker.TextAlignment = TextAlignment.Right;
                speaker.Margin = new Thickness(0, 0, 7, 0);
                speaker.VerticalAlignment = VerticalAlignment.Top;
                _finalLines.Children.Add(HudUi.Spread(speaker, HudUi.Text(segment.Text, 11)).Margins(top: 4.5));
            }
            _segmentCount = segments.Count;
            _firstVisibleId = firstVisibleId;
            _lastId = lastId;
            _userDisplayName = userDisplayName;
        }

        UpdateVolatile(_volatileRemote, "Remote", volatileRemote);
        UpdateVolatile(_volatileLocal, userDisplayName, volatileLocal);

        // Follow new turns; leave the user's scroll position alone while only the partial text changes.
        if (segmentsChanged)
        {
            _scroll.ScrollToEnd();
        }
    }

    private static void UpdateVolatile(TextBlock row, string speaker, string text)
    {
        if (text.Length > 0)
        {
            row.Text = $"{speaker}: {text}";
            row.Visibility = Visibility.Visible;
        }
        else
        {
            row.Text = "";
            row.Visibility = Visibility.Collapsed;
        }
    }
}
