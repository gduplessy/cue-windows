// Ported from macos/Sources/CueApp/HUD/HUDTheme.swift @ upstream 3c93cab (tokens and color rules). The values live in
// HudTheme.xaml.

using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Models;

namespace Cue.App.Theme;

internal static class HudTheme
{
    private static readonly ConcurrentDictionary<(Color Color, byte Alpha), SolidColorBrush> Tints = new();
    private static ResourceDictionary? _resources;

    /// <summary>UI thread of the first caller; the brushes handed out are frozen.</summary>
    public static ResourceDictionary Resources => _resources ??= (ResourceDictionary)Application.LoadComponent(
        new Uri("/Cue.App;component/Theme/HudTheme.xaml", UriKind.Relative));

    public static CornerRadius PanelCornerRadius => (CornerRadius)Resources["PanelCornerRadius"];

    public static CornerRadius CardCornerRadius => (CornerRadius)Resources["CardCornerRadius"];

    public static CornerRadius InnerCornerRadius => (CornerRadius)Resources["InnerCornerRadius"];

    public static double HorizontalPadding => (double)Resources["HorizontalPadding"];

    public static double SectionSpacing => (double)Resources["SectionSpacing"];

    public static FontFamily Font => (FontFamily)Resources["HudFont"];

    public static FontFamily IconFont => (FontFamily)Resources["IconFont"];

    public static Brush Primary => (Brush)Resources["Primary"];

    public static Brush Secondary => (Brush)Resources["Secondary"];

    public static Brush PanelFill => (Brush)Resources["PanelFill"];

    public static Brush PanelBorder => (Brush)Resources["PanelBorder"];

    public static Style Button => (Style)Resources["HudButton"];

    public static Style TextBox => (Style)Resources["HudTextBox"];

    public static Color Amber => Color("Amber");

    public static Color Accent => Color("Accent");

    public static Color Cyan => Color("Cyan");

    public static Color Yellow => Color("Yellow");

    public static Color Orange => Color("Orange");

    public static Color Green => Color("Green");

    public static Color Purple => Color("Purple");

    public static Color Blue => Color("Blue");

    public static Color Red => Color("Red");

    public static Color Mint => Color("Mint");

    public static Color Teal => Color("Teal");

    public static Color Indigo => Color("Indigo");

    public static Color Pink => Color("Pink");

    public static Color Lavender => Color("Lavender");

    public static Color White => Color("White");

    public static Color Black => Color("Black");

    /// <summary>A frozen brush of <paramref name="color"/> at <paramref name="opacity"/>.</summary>
    public static SolidColorBrush Tint(Color color, double opacity = 1)
    {
        var alpha = (byte)Math.Round(Math.Clamp(opacity, 0, 1) * 255);
        return Tints.GetOrAdd((color, alpha), static key =>
        {
            var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(key.Alpha, key.Color.R, key.Color.G, key.Color.B));
            brush.Freeze();
            return brush;
        });
    }

    public static readonly SolidColorBrush Hairline = Tint(Colors.White, 0.08);

    public static readonly SolidColorBrush SubtleSurface = Tint(Colors.White, 0.055);

    public static readonly SolidColorBrush SubtleBorder = Tint(Colors.White, 0.09);

    public static Color AccentFor(TipKind kind) => kind switch
    {
        TipKind.Answer => Cyan,
        TipKind.Nudge => Yellow,
        TipKind.Contradiction => Orange,
        TipKind.Research => Green,
        TipKind.Preempt => Purple,
        TipKind.Dossier => Blue,
        _ => Cyan,
    };

    public static Brush StatusBrush(CallSessionState state, bool isPendingAutoEnd)
    {
        if (state == CallSessionState.Active && isPendingAutoEnd)
        {
            return Tint(Amber);
        }
        return state switch
        {
            CallSessionState.Starting or CallSessionState.Finishing => Tint(Orange),
            CallSessionState.Active => Tint(Green),
            _ => Tint(White, 0.35),
        };
    }

    /// <summary>Card, metric and chart accents named by the model.</summary>
    public static Color FromName(string? name) => name?.ToUpperInvariant() switch
    {
        "GREEN" => Green,
        "BLUE" => Blue,
        "PURPLE" => Purple,
        "ORANGE" => Orange,
        "RED" => Red,
        "YELLOW" => Yellow,
        _ => Cyan,
    };

    private static Color Color(string key) => (Color)Resources[key];
}
