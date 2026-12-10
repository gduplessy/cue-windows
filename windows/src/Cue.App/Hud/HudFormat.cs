// Ported from macos/Sources/CueApp/{HUD/HUDTheme.swift,HUD/HUDTipCardView.swift,HUD/HUDDossierCardView.swift,
// VisualCardView.swift} @ upstream 3c93cab: the pure text rules of the views.

using System.Globalization;
using Cue.Core.Audio;
using Cue.Core.Models;

namespace Cue.App.Hud;

internal static class HudFormat
{
    public static string RelativeTime(DateTimeOffset date, DateTimeOffset now)
    {
        var elapsed = Math.Max(0, (int)(now - date).TotalSeconds);
        if (elapsed < 45)
        {
            return "now";
        }
        var minutes = elapsed / 60;
        return minutes < 60 ? $"{Math.Max(1, minutes)}m" : $"{minutes / 60}h";
    }

    public static string CountdownSubtitle(PendingAutoEnd pending)
    {
        var seconds = Math.Max(0, pending.SecondsRemaining);
        return pending.Reason is CallEndReason.SwitchedToNewCall ? $"Switching in {seconds}s" : $"Saving in {seconds}s";
    }

    public static string ChartValue(double value, string? unit)
    {
        if (!double.IsFinite(value))
        {
            return "—";
        }
        string formatted;
        if (Math.Round(value) == value && Math.Abs(value) < long.MaxValue / 2.0)
        {
            formatted = ((long)value).ToString(CultureInfo.InvariantCulture);
        }
        else if (Math.Abs(value) >= 1_000_000)
        {
            formatted = (value / 1_000_000).ToString("0.0", CultureInfo.InvariantCulture) + "M";
        }
        else
        {
            formatted = value.ToString("0.0", CultureInfo.InvariantCulture);
        }
        if (string.IsNullOrEmpty(unit))
        {
            return formatted;
        }
        return unit.StartsWith('$') ? unit + formatted : formatted + unit;
    }

    public static IReadOnlyList<string> NonBlank(IEnumerable<string> values) =>
        [.. values.Select(v => v.Trim()).Where(v => v.Length > 0)];

    public static bool HasExpandableContent(TipCard card, CallDossier? dossier = null) =>
        !string.IsNullOrWhiteSpace(card.Detail)
        || (card.Kind == TipKind.Dossier && dossier is { } brief && NonBlank(brief.LikelyTopics).Count > 0)
        || (card.Sources.Count > 0 && card.Links.Count == 0);

    public static IReadOnlyList<PreemptedQuestion> Answered(IEnumerable<PreemptedQuestion> questions) =>
        [.. questions.Where(q => !string.IsNullOrWhiteSpace(q.PreparedAnswer))];

    public static IReadOnlyList<CardLink> Validated(IEnumerable<CardLink> links) =>
        [.. links.Where(l => l.ValidatedURL is not null)];
}
