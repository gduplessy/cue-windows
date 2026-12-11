// Ported from macos/Sources/CueApp/HUD/{HUDTipCardView,HUDDossierCardView}.swift @ upstream 3c93cab (one shared card
// layout; the dossier adds attendees and likely topics). Windows: no hover-dependent opacity or glow animation.

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Cue.App.Theme;
using Cue.Core.Models;

namespace Cue.App.Hud;

/// <summary>Everything a card's rendering depends on: an equal value means the built card is still current.</summary>
internal sealed record HudCardState(
    TipCard Card,
    CallDossier? Dossier,
    bool IsExpanded,
    bool ShowAllRows,
    bool JustUpdated);

internal sealed record HudCardCommands(
    Action ToggleExpand,
    Action TogglePin,
    Action Dismiss,
    Action ToggleRows,
    Action<Guid> ToggleChecklistItem,
    Action<CardLink> OpenLink,
    Action<CardLink> CopyLink);

internal static class HudTipCardView
{
    public static FrameworkElement Create(HudCardState state, string timeLabel, HudCardCommands commands) =>
        Create(state, timeLabel, commands, out _);

    public static FrameworkElement Create(
        HudCardState state,
        string timeLabel,
        HudCardCommands commands,
        out TextBlock timeBlock)
    {
        var card = state.Card;
        var isDossier = card.Kind == TipKind.Dossier;
        var accent = HudTheme.AccentFor(card.Kind);
        var expandable = HudFormat.HasExpandableContent(card, state.Dossier);

        var column = HudUi.Column(
            7,
            Header(state, timeLabel, commands, accent, expandable, out timeBlock),
            HudUi.Text(card.Title, 13, weight: FontWeights.SemiBold),
            isDossier ? Attendees(state.Dossier, accent) : null,
            card.Visual is { } visual
                ? VisualCardView.Create(visual, state.ShowAllRows, commands.ToggleRows, commands.ToggleChecklistItem)
                : null,
            Bullets(card, accent),
            LinkChipsView.Create(card.Links, commands.OpenLink, commands.CopyLink),
            state.IsExpanded && !string.IsNullOrWhiteSpace(card.Detail)
                ? HudUi.Column(6, HudUi.Hairline(), HudUi.Text(card.Detail, 11.5, HudTheme.Secondary))
                : null,
            state.IsExpanded && isDossier ? LikelyTopics(state.Dossier) : null,
            card.Sources.Count > 0 && card.Links.Count == 0
                ? HudUi.Text(string.Join(" · ", card.Sources), 10, HudTheme.Secondary, wrap: state.IsExpanded)
                : null);
        column.Margin = new Thickness(11);

        var stripe = new Border
        {
            Width = 2.5,
            Background = HudTheme.Tint(accent, state.JustUpdated ? 1.0 : 0.85),
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 6, 0, 6),
        };
        var border = card.IsPinned
            ? HudTheme.Tint(HudTheme.Yellow, 0.32)
            : state.JustUpdated ? HudTheme.Tint(accent, 0.55)
            : isDossier ? HudTheme.Tint(accent, 0.20) : HudTheme.SubtleBorder;
        var box = HudUi.Box(
            HudUi.Spread(stripe, column),
            isDossier ? HudTheme.Tint(accent, 0.075) : HudTheme.SubtleSurface,
            border,
            HudTheme.CardCornerRadius);
        if (expandable)
        {
            box.Cursor = Cursors.Hand;
            box.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                commands.ToggleExpand();
            };
        }
        return box;
    }

    private static DockPanel Header(
        HudCardState state,
        string timeLabel,
        HudCardCommands commands,
        Color accent,
        bool expandable,
        out TextBlock timeBlock)
    {
        var card = state.Card;
        var isDossier = card.Kind == TipKind.Dossier;
        var kind = HudUi.Pill(
            HudUi.Row(
                4,
                HudUi.Icon(GlyphFor(card.Kind), 9, HudTheme.Tint(accent)),
                HudUi.Label(isDossier ? "Call brief" : card.Kind.DisplayName, 9, HudTheme.Tint(accent))),
            accent);

        FrameworkElement? status = null;
        if (card.IsUpdating)
        {
            status = HudUi.Pill(
                HudUi.Row(4, HudUi.Spinner(10), HudUi.Text("Updating…", 9, weight: FontWeights.SemiBold, wrap: false)),
                accent,
                0.32,
                0.55);
        }
        else if (!isDossier && card.Revision > 1)
        {
            status = state.JustUpdated
                ? HudUi.Pill(HudUi.Text("Updated", 9, weight: FontWeights.SemiBold, wrap: false), HudTheme.Mint, 0.30, 0.55)
                : HudUi.Pill(HudUi.Text($"v{card.Revision}", 9, weight: FontWeights.SemiBold, wrap: false), HudTheme.White, 0.08, 0.14);
        }

        var noun = isDossier ? "brief" : "card";
        timeBlock = HudUi.Text(timeLabel, 9.5, HudTheme.Secondary, wrap: false);
        return HudUi.Spread(
            HudUi.Row(6, kind, status, timeBlock),
            null,
            expandable
                ? HudUi.IconButton(
                    state.IsExpanded ? HudIcons.ChevronUp : HudIcons.ChevronDown,
                    commands.ToggleExpand,
                    state.IsExpanded ? "Show less" : "Show more",
                    21,
                    9)
                : null,
            HudUi.IconButton(
                card.IsPinned ? HudIcons.Pinned : HudIcons.Pin,
                commands.TogglePin,
                card.IsPinned ? "Unpin" : $"Pin {noun}",
                21,
                10,
                card.IsPinned ? HudTheme.Tint(HudTheme.Yellow) : null),
            HudUi.IconButton(HudIcons.Close, commands.Dismiss, $"Dismiss {noun}", 21, 9));
    }

    private static StackPanel? Bullets(TipCard card, Color accent)
    {
        if (card.Bullets.Count == 0)
        {
            return null;
        }
        var column = new StackPanel();
        foreach (var bullet in card.Bullets)
        {
            var dot = HudUi.Dot(4, HudTheme.Tint(accent, 0.85)).Margins(top: 6, right: 6);
            dot.VerticalAlignment = VerticalAlignment.Top;
            column.Children.Add(HudUi.Spread(dot, HudUi.Text(bullet, 12)).Margins(top: column.Children.Count == 0 ? 0 : 4));
        }
        return column;
    }

    private static WrapPanel? Attendees(CallDossier? dossier, Color accent)
    {
        var attendees = HudFormat.NonBlank(dossier is { } brief ? brief.Attendees : []);
        if (attendees.Count == 0)
        {
            return null;
        }
        return HudUi.Wrap(
            5,
            attendees.Take(6).Select(name => (FrameworkElement)HudUi.Pill(
                HudUi.Row(
                    3.5,
                    HudUi.Icon(HudIcons.Person, 8.5, HudTheme.Tint(accent)),
                    HudUi.Text(name, 10, weight: FontWeights.Medium, wrap: false).With(t => t.MaxWidth = 240)),
                accent,
                0.12,
                0.22)));
    }

    private static StackPanel? LikelyTopics(CallDossier? dossier)
    {
        var topics = HudFormat.NonBlank(dossier is { } brief ? brief.LikelyTopics : []);
        return topics.Count == 0
            ? null
            : HudUi.Column(4, HudUi.Label("Likely topics", 8.5), HudUi.Text(string.Join(" · ", topics), 11));
    }

    private static string GlyphFor(TipKind kind) => kind switch
    {
        TipKind.Answer => HudIcons.Lightning,
        TipKind.Nudge => HudIcons.Lightbulb,
        TipKind.Contradiction => HudIcons.Warning,
        TipKind.Research => HudIcons.Research,
        TipKind.Preempt => HudIcons.Sparkle,
        _ => HudIcons.Person,
    };
}
