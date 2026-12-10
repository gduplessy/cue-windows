// Ported from macos/Sources/CueApp/HUD/{HUDTheme.swift (HUDWarningStrip), HUDView.swift (HUDAutoEndStrip),
// HUDTipCardView.swift (workers strip, docs tray)} @ upstream 3c93cab.

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Cue.App.Theme;
using Cue.Core.Audio;
using Cue.Core.Models;

namespace Cue.App.Hud;

internal static class HudStrips
{
    /// <summary>A warning below the header. Without <paramref name="dismiss"/> it stays until the cause is gone.</summary>
    public static FrameworkElement Warning(string text, Color color, Action? dismiss, string glyph = HudIcons.Warning) =>
        HudUi.Box(
            HudUi.Spread(
                HudUi.Icon(glyph, 11, HudTheme.Tint(color)).Margins(right: 8),
                HudUi.Text(text, 11),
                dismiss is null ? null : HudUi.IconButton(HudIcons.Close, dismiss, "Dismiss", 20, 8.5)),
            HudTheme.Tint(color, 0.16),
            corner: default(CornerRadius),
            padding: new Thickness(HudTheme.HorizontalPadding, 7, HudTheme.HorizontalPadding, 7));

    public static FrameworkElement AutoEnd(PendingAutoEnd pending, Action keepListening, Action endNow)
    {
        var amber = HudTheme.Amber;
        var title = HudUi.Row(
            7,
            HudUi.Dot(7, HudTheme.Tint(amber)),
            HudUi.Text(pending.Reason.CountdownTitle, 11.5, weight: FontWeights.SemiBold, wrap: false)
                .With(t => t.MaxWidth = 220),
            HudUi.Text("· " + HudFormat.CountdownSubtitle(pending), 11, HudTheme.Tint(amber), FontWeights.Medium, wrap: false));
        var buttons = HudUi.Row(
            6,
            HudUi.PillButton("Keep Listening", keepListening, HudTheme.White, 0.10),
            HudUi.PillButton("End Now", endNow, amber, 0.18, foreground: HudTheme.Tint(amber)));
        return HudUi.Box(
            HudUi.Column(7, title, buttons),
            HudTheme.Tint(amber, 0.13),
            corner: default(CornerRadius),
            padding: new Thickness(HudTheme.HorizontalPadding, 8, HudTheme.HorizontalPadding, 8));
    }

    public static FrameworkElement Workers(IReadOnlyList<ResearchWorkerStatus> workers, bool isBriefingLoading)
    {
        var pills = new List<UIElement>();
        if (isBriefingLoading)
        {
            pills.Add(Worker(WorkerState.Running, "Preparing call brief…"));
        }
        pills.AddRange(workers.Take(4).Select(w => Worker(
            w.State,
            w.State == WorkerState.Running && w.SourceHint.Length > 0 ? $"{w.Query} · {w.SourceHint}" : w.Query)));
        return HudUi.Box(
            new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = HudUi.Row(6, [.. pills]),
            },
            HudTheme.Tint(HudTheme.White, 0.025),
            corner: default(CornerRadius),
            padding: new Thickness(HudTheme.HorizontalPadding, 7, HudTheme.HorizontalPadding, 7));
    }

    public static FrameworkElement Docs(IReadOnlyList<CardLink> links, Action<CardLink> open, Action<CardLink> copy) =>
        HudUi.Box(
            HudUi.Spread(
                HudUi.Row(
                    4,
                    HudUi.Icon(HudIcons.Document, 10, HudTheme.Tint(HudTheme.Blue)),
                    HudUi.Label("Docs", 8.5)).Margins(right: 8),
                LinkChipsView.Create(links, open, copy, horizontalScroll: true)),
            HudTheme.Tint(HudTheme.Blue, 0.055),
            corner: default(CornerRadius),
            padding: new Thickness(HudTheme.HorizontalPadding, 6, HudTheme.HorizontalPadding, 6));

    private static Border Worker(WorkerState state, string text)
    {
        var tint = state switch
        {
            WorkerState.Running => HudTheme.Accent,
            WorkerState.Completed => HudTheme.Green,
            _ => HudTheme.Orange,
        };
        FrameworkElement mark = state switch
        {
            WorkerState.Running => HudUi.Spinner(11),
            WorkerState.Completed => HudUi.Icon(HudIcons.CheckCircle, 10.5, HudTheme.Tint(tint)),
            _ => HudUi.Icon(HudIcons.ErrorCircle, 10.5, HudTheme.Tint(tint)),
        };
        var label = HudUi.Text(
            text, 10, state == WorkerState.Completed ? HudTheme.Secondary : null, FontWeights.Medium, wrap: false);
        label.MaxWidth = 195;
        var running = state == WorkerState.Running;
        return HudUi.Pill(
            HudUi.Row(5.5, mark, label),
            running ? tint : HudTheme.White,
            running ? 0.18 : 0.06,
            running ? 0.32 : 0.09);
    }
}
