// Ported from macos/Sources/CueApp/VisualCardView.swift @ upstream 3c93cab. Charts: LiveCharts2 instead of Swift Charts
// (no area fill under single points, no gradients on bars). Chart tooltips are off: popups escape Stealth.

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Cue.App.Theme;
using Cue.Core.Models;
using LiveChartsCore;
using LiveChartsCore.Kernel.Events;
using LiveChartsCore.Measure;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.WPF;
using SkiaSharp;

namespace Cue.App.Hud;

internal static class VisualCardView
{
    private const int MaxCompactRows = 5;

    public static FrameworkElement? Create(
        CardVisual visual,
        bool showAllRows,
        Action toggleRows,
        Action<Guid> toggleChecklistItem) => visual switch
        {
            CardVisual.Metrics metrics => Metrics(metrics.Items),
            CardVisual.Table table => Table(table.Value, showAllRows, toggleRows),
            CardVisual.Chart chart => Chart(chart.Value),
            CardVisual.Quote quote => Quote(quote.Value),
            CardVisual.Person person => Person(person.Value),
            CardVisual.Checklist checklist => Checklist(checklist.Items, toggleChecklistItem),
            _ => null,
        };

    private static UniformGrid? Metrics(EquatableArray<MetricItem> items)
    {
        if (items.Count == 0)
        {
            return null;
        }
        var columns = Math.Max(1, Math.Min(items.Count, 3));
        var grid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Columns = columns,
            Margin = new Thickness(0, 0, -7, -7),
        };
        foreach (var item in items)
        {
            var tint = HudTheme.FromName(item.Accent);
            var value = new Viewbox
            {
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = HudUi.Text(item.Value, 16, HudTheme.Tint(tint), FontWeights.Bold, wrap: false),
            };
            grid.Children.Add(HudUi.Box(
                HudUi.Column(
                    3,
                    HudUi.Label(item.Label, 8.5),
                    value,
                    string.IsNullOrEmpty(item.Note)
                        ? null
                        : HudUi.Text(item.Note, 9.5, HudTheme.Secondary, FontWeights.Medium, wrap: false)),
                HudTheme.Tint(tint, 0.10),
                HudTheme.Tint(tint, 0.26),
                padding: new Thickness(9, 8, 9, 8)).Margins(right: 7, bottom: 7));
        }
        return grid;
    }

    private static FrameworkElement? Table(TableVisual table, bool showAll, Action toggle)
    {
        if (table.Headers.Count == 0 || table.Rows.Count == 0)
        {
            return null;
        }
        var rows = showAll ? table.Rows.ToList() : [.. table.Rows.Take(MaxCompactRows)];
        var body = new StackPanel();
        body.Children.Add(HudUi.Box(
            TableRow([.. table.Headers.Select(h => h.ToUpperInvariant())], table.Headers.Count, header: true),
            HudTheme.Tint(HudTheme.White, 0.07),
            corner: new CornerRadius(7, 7, 0, 0),
            padding: new Thickness(9, 6, 9, 6)));
        for (var i = 0; i < rows.Count; i++)
        {
            body.Children.Add(HudUi.Box(
                TableRow([.. rows[i]], table.Headers.Count, header: false),
                i % 2 == 0 ? null : HudTheme.Tint(HudTheme.White, 0.028),
                corner: default(CornerRadius),
                padding: new Thickness(9, 5, 9, 5)));
        }
        var grid = HudUi.Box(body, HudTheme.Tint(HudTheme.White, 0.03), HudTheme.Tint(HudTheme.White, 0.10));

        var hasMore = table.Rows.Count > MaxCompactRows;
        if (!hasMore && string.IsNullOrEmpty(table.Caption))
        {
            return grid;
        }
        var title = showAll ? "Show less" : $"Show all {table.Rows.Count} rows";
        var footer = HudUi.Spread(
            null,
            HudUi.Text(table.Caption ?? "", 9.5, HudTheme.Secondary),
            hasMore
                ? HudUi.Button(HudUi.Text(title, 10, HudTheme.Tint(HudTheme.Accent), FontWeights.Medium, wrap: false), toggle, title)
                : null);
        return HudUi.Column(5, grid, footer);
    }

    private static Grid TableRow(IReadOnlyList<string> cells, int columns, bool header)
    {
        var grid = new Grid();
        for (var column = 0; column < columns; column++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var cell = column < cells.Count ? cells[column] : "";
            var text = header
                ? HudUi.Label(cell, 8.5)
                : HudUi.Text(cell, 11, column == 0 ? HudTheme.Primary : HudTheme.Secondary, column == 0 ? FontWeights.Medium : null);
            text.TextAlignment = column == 0 ? TextAlignment.Left : TextAlignment.Right;
            text.Margin = new Thickness(column == 0 ? 0 : 8, 0, 0, 0);
            Grid.SetColumn(text, column);
            grid.Children.Add(text);
        }
        return grid;
    }

    private static FrameworkElement? Chart(ChartVisual chart)
    {
        var points = chart.Points.Where(p => double.IsFinite(p.Value)).ToList();
        if (points.Count == 0)
        {
            return null;
        }
        var horizontal = chart.Style == ChartStyle.HorizontalBar;
        if (horizontal)
        {
            // LiveCharts draws the first row at the bottom; Swift Charts at the top.
            points.Reverse();
        }

        double[] values = [.. points.Select(p => p.Value)];
        SolidColorPaint[] barPaints = chart.Style == ChartStyle.Line
            ? []
            : [.. points.Select(p => new SolidColorPaint(Sk(HudTheme.FromName(p.Accent))))];
        var ink = Sk(HudTheme.White, 0.85);
        var muted = Sk(HudTheme.White, 0.55);
        string Format(double value) => HudFormat.ChartValue(value, chart.Unit);

        var labels = new Axis
        {
            Labels = [.. points.Select(p => p.Label)],
            LabelsPaint = new SolidColorPaint(horizontal ? ink : muted),
            TextSize = 10,
            SeparatorsPaint = null,
            MinStep = 1,
            ForceStepToMin = true,
        };
        var scale = new Axis
        {
            IsVisible = chart.Style == ChartStyle.Line,
            LabelsPaint = new SolidColorPaint(muted),
            TextSize = 9.5,
            SeparatorsPaint = new SolidColorPaint(Sk(HudTheme.White, 0.07)),
            Labeler = Format,
        };
        if (chart.Style != ChartStyle.Line)
        {
            // Bars start at zero, with room for the value written beyond the longest one.
            scale.MinLimit = Math.Min(0, values.Min() * 1.25);
            scale.MaxLimit = values.Max() <= 0 ? 0 : values.Max() * (horizontal ? 1.3 : 1.18);
        }

        ISeries series;
        switch (chart.Style)
        {
            case ChartStyle.Line:
                var cyan = Sk(HudTheme.Cyan);
                series = new LineSeries<double>
                {
                    Values = values,
                    Stroke = points.Count >= 2 ? new SolidColorPaint(cyan, 2) : null,
                    Fill = points.Count >= 2 ? new SolidColorPaint(Sk(HudTheme.Cyan, 0.12)) : null,
                    GeometrySize = 6,
                    GeometryFill = new SolidColorPaint(cyan),
                    GeometryStroke = new SolidColorPaint(cyan, 1),
                };
                break;
            case ChartStyle.HorizontalBar:
                series = new RowSeries<double>
                {
                    Values = values,
                    Rx = 4,
                    Ry = 4,
                    DataLabelsPaint = new SolidColorPaint(ink),
                    DataLabelsSize = 9.5,
                    DataLabelsPosition = DataLabelsPosition.End,
                    DataLabelsFormatter = point => Format(point.Model),
                }.OnPointMeasured(point =>
                {
                    if (point.Visual is not null && (uint)point.Index < (uint)barPaints.Length)
                    {
                        point.Visual.Fill = barPaints[point.Index];
                    }
                });
                break;
            case ChartStyle.Bar:
            default:
                series = new ColumnSeries<double>
                {
                    Values = values,
                    Rx = 4,
                    Ry = 4,
                    DataLabelsPaint = new SolidColorPaint(ink),
                    DataLabelsSize = 9.5,
                    DataLabelsPosition = DataLabelsPosition.Top,
                    DataLabelsFormatter = point => Format(point.Model),
                }.OnPointMeasured(point =>
                {
                    if (point.Visual is not null && (uint)point.Index < (uint)barPaints.Length)
                    {
                        point.Visual.Fill = barPaints[point.Index];
                    }
                });
                break;
        }

        var view = new CartesianChart
        {
            Series = new[] { series },
            XAxes = new[] { horizontal ? scale : labels },
            YAxes = new[] { horizontal ? labels : scale },
            Height = horizontal ? Math.Min(280, Math.Max(92, points.Count * 28)) : 118,
            TooltipPosition = TooltipPosition.Hidden,
            LegendPosition = LegendPosition.Hidden,
            ZoomMode = ZoomAndPanMode.None,
            AnimationsSpeed = TimeSpan.Zero,
            // Keeps the mouse wheel scrolling the HUD.
            IsHitTestVisible = false,
            // The default theme paints a white box behind the chart.
            Background = System.Windows.Media.Brushes.Transparent,
        };
        System.Windows.Automation.AutomationProperties.SetName(
            view,
            "Chart: " + string.Join(", ", chart.Points.Select(p => $"{p.Label} {Format(p.Value)}")));
        var box = HudUi.Box(view, HudTheme.Tint(HudTheme.White, 0.035), HudTheme.SubtleBorder, padding: new Thickness(10));
        return string.IsNullOrEmpty(chart.Caption)
            ? box
            : HudUi.Column(5, box, HudUi.Text(chart.Caption, 9.5, HudTheme.Secondary));
    }

    private static Border? Quote(QuoteVisual quote)
    {
        var text = quote.Text.Trim();
        if (text.Length == 0)
        {
            return null;
        }
        var meta = string.Join(" · ", new[] { quote.Speaker, quote.Timestamp }.Where(s => !string.IsNullOrEmpty(s)));
        var bar = new Border
        {
            Width = 2.5,
            CornerRadius = new CornerRadius(1.25),
            Background = HudTheme.Tint(HudTheme.Cyan, 0.75),
            Margin = new Thickness(0, 0, 9, 0),
        };
        var column = HudUi.Column(
            4,
            HudUi.Text($"“{text}”", 11.5, italic: true),
            meta.Length == 0 ? null : HudUi.Text($"— {meta}", 10, HudTheme.Secondary, FontWeights.Medium));
        return HudUi.Box(
            HudUi.Spread(bar, column),
            HudTheme.Tint(HudTheme.Cyan, 0.075),
            HudTheme.Tint(HudTheme.Cyan, 0.18),
            padding: new Thickness(10, 8, 10, 8));
    }

    private static Border Person(PersonVisual person)
    {
        var name = person.Name.Trim();
        var avatar = HudUi.Box(
            HudUi.Text(name.Length == 0 ? "?" : name[..1].ToUpperInvariant(), 12, HudTheme.Tint(HudTheme.Blue), FontWeights.Bold)
                .With(t => t.HorizontalAlignment = HorizontalAlignment.Center),
            HudTheme.Tint(HudTheme.Blue, 0.25),
            HudTheme.Tint(HudTheme.Blue, 0.38),
            new CornerRadius(14));
        avatar.Width = 28;
        avatar.Height = 28;
        avatar.Margin = new Thickness(0, 0, 9, 0);
        var sub = string.Join(" · ", new[] { person.Role, person.Org }.Where(s => !string.IsNullOrEmpty(s)));
        var header = HudUi.Spread(
            avatar,
            HudUi.Column(
                1.5,
                HudUi.Text(name.Length == 0 ? "Unknown" : name, 12.5, weight: FontWeights.SemiBold),
                sub.Length == 0 ? null : HudUi.Text(sub, 10.5, HudTheme.Secondary, wrap: false)),
            string.IsNullOrEmpty(person.LastInteraction)
                ? null
                : HudUi.Pill(HudUi.Text(person.LastInteraction, 9.5, HudTheme.Secondary, wrap: false), HudTheme.White, 0.07, 0.09)
                    .With(p => p.MaxWidth = 130));

        var column = new StackPanel();
        column.Children.Add(header);
        foreach (var fact in person.Facts.Take(3))
        {
            column.Children.Add(HudUi.Spread(
                HudUi.Text("•", 11, HudTheme.Tint(HudTheme.Blue), FontWeights.Bold)
                    .Margins(right: 5)
                    .With(t => t.VerticalAlignment = VerticalAlignment.Top),
                HudUi.Text(fact, 11)).Margins(top: 4));
        }
        return HudUi.Box(
            column,
            HudTheme.Tint(HudTheme.Blue, 0.08),
            HudTheme.Tint(HudTheme.Blue, 0.20),
            padding: new Thickness(9));
    }

    private static Border? Checklist(EquatableArray<ChecklistItem> items, Action<Guid> toggle)
    {
        if (items.Count == 0)
        {
            return null;
        }
        var column = new StackPanel();
        foreach (var item in items)
        {
            var text = HudUi.Text(item.Text, 11.5, item.IsChecked ? HudTheme.Secondary : HudTheme.Primary);
            if (item.IsChecked)
            {
                text.TextDecorations = TextDecorations.Strikethrough;
            }
            var mark = HudUi.Icon(
                    item.IsChecked ? HudIcons.CheckCircle : HudIcons.Circle,
                    13,
                    HudTheme.Tint(item.IsChecked ? HudTheme.Green : HudTheme.Yellow))
                .Margins(right: 8, top: 1)
                .With(t => t.VerticalAlignment = VerticalAlignment.Top);
            var row = HudUi.Button(
                HudUi.Spread(mark, text),
                () => toggle(item.Id),
                item.Text,
                corner: 6,
                padding: new Thickness(6, 4, 6, 4));
            row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            column.Children.Add(row);
        }
        return HudUi.Box(
            column,
            HudTheme.Tint(HudTheme.Yellow, 0.07),
            HudTheme.Tint(HudTheme.Yellow, 0.18),
            padding: new Thickness(6));
    }

    private static SKColor Sk(Color color, double opacity = 1) =>
        new(color.R, color.G, color.B, (byte)Math.Round(opacity * 255));
}
