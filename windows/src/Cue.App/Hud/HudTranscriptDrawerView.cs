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
    private readonly StackPanel _lines = new() { Margin = new Thickness(HudTheme.HorizontalPadding, 0, HudTheme.HorizontalPadding, 8) };
    private readonly ScrollViewer _scroll;
    private int _segmentCount = -1;
    private Guid? _lastId;

    public HudTranscriptDrawerView()
    {
        _scroll = new ScrollViewer { Height = 132, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _lines };
        var header = HudUi.Spread(HudUi.Label("Live transcript"), null, _count)
            .Margins(HudTheme.HorizontalPadding, 7, HudTheme.HorizontalPadding, 4);
        Background = HudTheme.Tint(HudTheme.Black, 0.22);
        Child = HudUi.Column(0, header, _scroll);
    }

    public void Update(
        IReadOnlyList<TranscriptSegment> segments,
        string volatileLocal,
        string volatileRemote,
        string userDisplayName)
    {
        _count.Text = $"{segments.Count} turns";
        _lines.Children.Clear();
        for (var i = Math.Max(0, segments.Count - VisibleSegments); i < segments.Count; i++)
        {
            var segment = segments[i];
            var color = segment.Channel == AudioChannel.LocalMic ? HudTheme.Cyan : HudTheme.Green;
            var speaker = HudUi.Text(segment.SpeakerLabel, 10.5, HudTheme.Tint(color), FontWeights.SemiBold, wrap: false);
            speaker.Width = 52;
            speaker.TextAlignment = TextAlignment.Right;
            speaker.Margin = new Thickness(0, 0, 7, 0);
            speaker.VerticalAlignment = VerticalAlignment.Top;
            _lines.Children.Add(HudUi.Spread(speaker, HudUi.Text(segment.Text, 11)).Margins(top: 4.5));
        }
        AddVolatile("Remote", volatileRemote, HudTheme.Green);
        AddVolatile(userDisplayName, volatileLocal, HudTheme.Cyan);

        // Follow new turns; leave the user's scroll position alone while only the partial text changes.
        var lastId = segments.Count > 0 ? segments[^1].Id : (Guid?)null;
        if (segments.Count != _segmentCount || lastId != _lastId)
        {
            _segmentCount = segments.Count;
            _lastId = lastId;
            _scroll.ScrollToEnd();
        }
    }

    private void AddVolatile(string speaker, string text, System.Windows.Media.Color color)
    {
        if (text.Length > 0)
        {
            _lines.Children.Add(HudUi.Text($"{speaker}: {text}", 11, HudTheme.Tint(color, 0.75), italic: true)
                .Margins(left: 59, top: 4.5));
        }
    }
}
