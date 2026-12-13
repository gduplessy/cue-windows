using System.Windows;
using System.Windows.Media;
using Cue.Core.Vision;

namespace Cue.App.Vision;

internal sealed class SignalPlot : FrameworkElement
{
    public Review? Review { get; set; }
    public int Position { get; set; }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(14, 24, 36)), null, new Rect(RenderSize), 7, 7);
        if (Review is not { Duration: > 0 } data || width < 1) return;
        double X(int ms) => width * ms / data.Duration;
        var wave = new Pen(Brushes.SkyBlue, 1);
        var trace = new Pen(Brushes.Turquoise, 2);
        var markers = new Pen(Brushes.Goldenrod, 1);
        var peaks = new double[(int)width + 1];
        foreach (var sample in data.Audio)
        {
            int x = (int)X(sample.Ms);
            peaks[x] = Math.Max(peaks[x], sample.Value * 17);
        }
        for (int i = 0; i < peaks.Length; i++)
        {
            if (peaks[i] > 0) dc.DrawLine(wave, new(i, 51 - peaks[i]), new(i, 51 + peaks[i]));
        }
        Point? last = null;
        int previous = 0;
        foreach (var frame in data.Frames)
        {
            if (frame.Kind == "gap") { last = null; continue; }
            var p = new Point(X(frame.Ms), 30 - frame.Value * 24);
            if (last is { } start && frame.Ms - previous <= 550)
            {
                if (p.X - start.X < .8) continue;
                dc.DrawLine(trace, start, p);
            }
            last = p;
            previous = frame.Ms;
        }
        foreach (var entry in data.Entries)
        {
            if (entry.Kind == "event") dc.DrawLine(markers, new(X(entry.Ms), 1), new(X(entry.Ms), 8));
        }
        dc.DrawLine(new Pen(Brushes.White, 2), new(X(Position), 0), new(X(Position), ActualHeight));
    }
}
