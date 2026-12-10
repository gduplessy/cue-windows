// Ported from macos/Sources/CueApp/HUD/HUDPreemptedQuestionsView.swift @ upstream 3c93cab.

using System.Windows;
using Cue.App.Theme;
using Cue.Core.Models;

namespace Cue.App.Hud;

internal static class HudPreemptedQuestionsView
{
    /// <summary>"Likely Next": only questions that have a prepared answer.</summary>
    public static FrameworkElement? Create(
        IReadOnlyList<PreemptedQuestion> questions,
        bool isPreempting,
        bool isExpanded,
        Action toggle)
    {
        var answered = HudFormat.Answered(questions);
        if (answered.Count == 0)
        {
            return null;
        }
        var lavender = HudTheme.Tint(HudTheme.Lavender);
        var header = HudUi.Button(
            HudUi.Spread(
                HudUi.Row(
                    6,
                    HudUi.Icon(HudIcons.Sparkle, 10.5, lavender),
                    HudUi.Label("Likely next", 9.5),
                    HudUi.Pill(HudUi.Text($"{answered.Count}", 9.5, weight: FontWeights.Bold), HudTheme.Purple, 0.55, 0.65),
                    isPreempting ? HudUi.Spinner(12) : null),
                null,
                HudUi.Icon(isExpanded ? HudIcons.ChevronDown : HudIcons.ChevronRight, 9.5)),
            toggle,
            "Likely next questions",
            padding: new Thickness(2));
        header.HorizontalContentAlignment = HorizontalAlignment.Stretch;

        var column = HudUi.Column(7, header);
        if (!isExpanded)
        {
            return column;
        }
        foreach (var item in answered)
        {
            var facts = HudFormat.NonBlank(item.SupportingFacts);
            column.Children.Add(HudUi.Box(
                HudUi.Column(
                    6,
                    HudUi.Text(item.Question, 12, weight: FontWeights.SemiBold),
                    HudUi.Text(item.PreparedAnswer, 11.5),
                    facts.Count == 0
                        ? null
                        : HudUi.Wrap(5, facts.Select(fact => (FrameworkElement)HudUi.Pill(
                            HudUi.Text(fact, 10, weight: FontWeights.Medium).With(t => t.MaxWidth = 300),
                            HudTheme.Purple,
                            0.24,
                            0.42)))),
                HudTheme.Tint(HudTheme.Purple, 0.14),
                HudTheme.Tint(HudTheme.Lavender, 0.32),
                HudTheme.CardCornerRadius,
                new Thickness(10)).Margins(top: 7));
        }
        return column;
    }
}
