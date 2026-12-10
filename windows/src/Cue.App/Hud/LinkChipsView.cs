// Ported from macos/Sources/CueApp/LinkChipsView.swift @ upstream 3c93cab. Windows: what a click does is decided by
// LinkLauncher (open web and mail, reveal local files, copy everything else); there is no Option-click.

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Cue.App.Theme;
using Cue.Core.Models;

namespace Cue.App.Hud;

internal static class LinkChipsView
{
    public static FrameworkElement? Create(
        IEnumerable<CardLink> links,
        Action<CardLink> open,
        Action<CardLink> copy,
        bool horizontalScroll = false)
    {
        var chips = HudFormat.Validated(links).Select(link => Chip(link, open, copy)).ToList();
        if (chips.Count == 0)
        {
            return null;
        }
        if (!horizontalScroll)
        {
            return HudUi.Wrap(6, chips);
        }
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = HudUi.Row(6, [.. chips]),
        };
    }

    private static Color TintFor(LinkKind kind) => kind switch
    {
        LinkKind.GoogleDoc => HudTheme.Blue,
        LinkKind.GoogleSheet => HudTheme.Green,
        LinkKind.GoogleSlides => HudTheme.Orange,
        LinkKind.GoogleDrive => HudTheme.Teal,
        LinkKind.Gmail => HudTheme.Red,
        LinkKind.Github => HudTheme.Purple,
        LinkKind.Granola => HudTheme.Mint,
        LinkKind.Linear => HudTheme.Indigo,
        LinkKind.Figma => HudTheme.Pink,
        LinkKind.LocalFile => HudTheme.Cyan,
        _ => HudTheme.White,
    };

    private static string GlyphFor(LinkKind kind) => kind switch
    {
        LinkKind.GoogleDoc or LinkKind.Notion => HudIcons.Document,
        LinkKind.GoogleSheet => HudIcons.Table,
        LinkKind.GoogleSlides => HudIcons.Slides,
        LinkKind.GoogleDrive => HudIcons.Folder,
        LinkKind.Gmail => HudIcons.Mail,
        LinkKind.Github => HudIcons.Code,
        LinkKind.Linear => HudIcons.Checklist,
        LinkKind.Figma => HudIcons.Brush,
        LinkKind.Granola => HudIcons.Audio,
        LinkKind.LocalFile => HudIcons.File,
        _ => HudIcons.Globe,
    };

    private static Border Chip(CardLink link, Action<CardLink> open, Action<CardLink> copy)
    {
        var tint = TintFor(link.Kind);
        var label = HudUi.Text(link.Label, 10.5, weight: FontWeights.Medium, wrap: false);
        label.MaxWidth = 165;

        // The address itself is shown on hover: the label is model-provided and proves nothing.
        var openButton = HudUi.Button(
                HudUi.Row(4.5, HudUi.Icon(GlyphFor(link.Kind), 10, HudTheme.Tint(tint)), label),
                () => open(link),
                link.Label,
                padding: new Thickness(8, 3, 6, 3))
            .Hint(link.UrlString);
        var copyButton = HudUi.Button(
                HudUi.Icon(HudIcons.Copy, 9),
                () => copy(link),
                $"Copy {link.Label}",
                padding: new Thickness(6, 3, 7, 3))
            .Hint("Copy link to clipboard");

        var divider = new Border { Width = 1, Height = 11, Background = HudTheme.Tint(HudTheme.White, 0.12) };
        return HudUi.Box(
            HudUi.Row(0, openButton, divider, copyButton),
            HudTheme.Tint(tint, 0.12),
            HudTheme.Tint(tint, 0.26),
            new CornerRadius(11));
    }
}
