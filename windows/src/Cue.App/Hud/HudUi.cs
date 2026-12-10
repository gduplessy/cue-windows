// Windows-only (plan 022): the few building blocks the ported views share (the HUD chrome primitives of
// macos/Sources/CueApp/HUD/HUDTheme.swift @ upstream 3c93cab).
//
// No tooltips, context menus or other popups anywhere in the HUD or banners: a popup is a separate window that the
// display affinity does not cover, so it would show in screen shares. Help text appears inside the window instead.

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Cue.App.Theme;

namespace Cue.App.Hud;

/// <summary>Segoe Fluent Icons / MDL2 glyphs standing in for the SF Symbols of the Swift views.</summary>
internal static class HudIcons
{
    public const string Close = "";
    public const string Pin = "";
    public const string Pinned = "";
    public const string ChevronDown = "";
    public const string ChevronUp = "";
    public const string ChevronRight = "";
    public const string Settings = "";
    public const string Eye = "";
    public const string EyeSlash = "";
    public const string Search = "";
    public const string Return = "";
    public const string Transcript = "";
    public const string Erase = "";
    public const string Warning = "";
    public const string Person = "";
    public const string Check = "";
    public const string CheckCircle = "";
    public const string Circle = "";
    public const string ErrorCircle = "";
    public const string Square = "";
    public const string Copy = "";
    public const string Document = "";
    public const string Table = "";
    public const string Slides = "";
    public const string Folder = "";
    public const string Mail = "";
    public const string Code = "";
    public const string Checklist = "";
    public const string Brush = "";
    public const string Audio = "";
    public const string File = "";
    public const string Globe = "";
    public const string Video = "";
    public const string Lightning = "";
    public const string Lightbulb = "";
    public const string Research = "";
    public const string Sparkle = "";
    public const string Sync = "";
    public const string Play = "";
    public const string Memory = "";
    public const string Undo = "";
    public const string Saved = "";
    public const string Headset = "";
}

internal static class HudUi
{
    public static readonly DependencyProperty HintProperty = DependencyProperty.RegisterAttached(
        "Hint", typeof(string), typeof(HudUi), new PropertyMetadata(null));

    public static string? GetHint(DependencyObject element) => (string?)element.GetValue(HintProperty);

    /// <summary>Help shown inside the window on hover, and to screen readers. Never a tooltip.</summary>
    public static T Hint<T>(this T element, string text)
        where T : UIElement
    {
        element.SetValue(HintProperty, text);
        AutomationProperties.SetHelpText(element, text);
        return element;
    }

    public static T With<T>(this T element, Action<T> configure)
    {
        configure(element);
        return element;
    }

    public static T Margins<T>(this T element, double left = 0, double top = 0, double right = 0, double bottom = 0)
        where T : FrameworkElement
    {
        element.Margin = new Thickness(left, top, right, bottom);
        return element;
    }

    public static TextBlock Text(
        string text,
        double size = 12,
        Brush? brush = null,
        FontWeight? weight = null,
        bool wrap = true,
        bool italic = false) => new()
        {
            Text = text,
            FontFamily = HudTheme.Font,
            FontSize = size,
            Foreground = brush ?? HudTheme.Primary,
            FontWeight = weight ?? FontWeights.Normal,
            FontStyle = italic ? FontStyles.Italic : FontStyles.Normal,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

    /// <summary>Small capitals used for section labels.</summary>
    public static TextBlock Label(string text, double size = 9, Brush? brush = null) =>
        Text(text.ToUpperInvariant(), size, brush ?? HudTheme.Secondary, FontWeights.Bold, wrap: false);

    public static TextBlock Icon(string glyph, double size = 11, Brush? brush = null) => new()
    {
        Text = glyph,
        FontFamily = HudTheme.IconFont,
        FontSize = size,
        Foreground = brush ?? HudTheme.Secondary,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    public static Border Box(
        UIElement? child,
        Brush? background = null,
        Brush? border = null,
        CornerRadius? corner = null,
        Thickness? padding = null,
        double borderThickness = 0.75) => new()
        {
            Child = child,
            Background = background,
            BorderBrush = border,
            BorderThickness = new Thickness(border is null ? 0 : borderThickness),
            CornerRadius = corner ?? HudTheme.InnerCornerRadius,
            Padding = padding ?? default,
        };

    /// <summary>A tinted capsule label.</summary>
    public static Border Pill(UIElement content, Color tint, double fill = 0.14, double stroke = 0.24) => new()
    {
        Child = content,
        Background = HudTheme.Tint(tint, fill),
        BorderBrush = HudTheme.Tint(tint, stroke),
        BorderThickness = new Thickness(0.75),
        CornerRadius = new CornerRadius(9),
        Padding = new Thickness(7, 2, 7, 2),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static StackPanel Row(double spacing, params UIElement?[] children) =>
        Stack(Orientation.Horizontal, spacing, children);

    public static StackPanel Column(double spacing, params UIElement?[] children) =>
        Stack(Orientation.Vertical, spacing, children);

    /// <summary>Leading items on the left, trailing on the right, the middle one takes the rest.</summary>
    public static DockPanel Spread(UIElement? leading, UIElement? fill, params UIElement?[] trailing)
    {
        var panel = new DockPanel { LastChildFill = true };
        if (leading is not null)
        {
            DockPanel.SetDock(leading, Dock.Left);
            panel.Children.Add(leading);
        }
        foreach (var item in trailing.Reverse())
        {
            if (item is not null)
            {
                DockPanel.SetDock(item, Dock.Right);
                panel.Children.Add(item);
            }
        }
        panel.Children.Add(fill ?? new Border());
        return panel;
    }

    public static WrapPanel Wrap(double spacing, IEnumerable<FrameworkElement> children)
    {
        var panel = new WrapPanel { Margin = new Thickness(0, 0, -spacing, -spacing) };
        foreach (var child in children)
        {
            child.Margin = new Thickness(0, 0, spacing, spacing);
            panel.Children.Add(child);
        }
        return panel;
    }

    public static Ellipse Dot(double size, Brush brush) => new()
    {
        Width = size,
        Height = size,
        Fill = brush,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static Border Hairline() => new() { Height = 1, Background = HudTheme.Hairline };

    public static Button Button(
        object content,
        Action action,
        string name,
        Brush? background = null,
        Brush? border = null,
        double corner = 10,
        Thickness? padding = null,
        bool enabled = true)
    {
        var button = new Button
        {
            Style = HudTheme.Button,
            Content = content,
            Tag = new CornerRadius(corner),
            IsEnabled = enabled,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (background is not null)
        {
            button.Background = background;
        }
        if (border is not null)
        {
            button.BorderBrush = border;
        }
        if (padding is { } p)
        {
            button.Padding = p;
        }
        AutomationProperties.SetName(button, name);
        button.Click += (_, e) =>
        {
            // A button inside a card must not also toggle the card.
            e.Handled = true;
            action();
        };
        return button;
    }

    /// <summary>A text capsule button.</summary>
    public static Button PillButton(string title, Action action, Color tint, double fill, bool enabled = true, Brush? foreground = null) =>
        Button(
            Text(title, 11, foreground ?? HudTheme.Primary, FontWeights.SemiBold, wrap: false),
            action,
            title,
            HudTheme.Tint(tint, fill),
            HudTheme.Tint(tint, Math.Min(1, fill + 0.2)),
            corner: 11,
            padding: new Thickness(10, 3, 10, 3),
            enabled: enabled);

    public static Button IconButton(
        string glyph,
        Action action,
        string name,
        double size = 25,
        double iconSize = 11,
        Brush? brush = null,
        Brush? background = null) =>
        Button(Icon(glyph, iconSize, brush), action, name, background, corner: size / 2, padding: default(Thickness))
            .With(b =>
            {
                b.Width = size;
                b.Height = size;
                b.Hint(name);
            });

    public static ProgressBar Spinner(double width = 14) => new()
    {
        IsIndeterminate = true,
        Width = width,
        Height = 3,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static StackPanel Stack(Orientation orientation, double spacing, UIElement?[] children)
    {
        var panel = new StackPanel { Orientation = orientation };
        foreach (var child in children)
        {
            if (child is null)
            {
                continue;
            }
            if (panel.Children.Count > 0 && child is FrameworkElement element)
            {
                var margin = element.Margin;
                if (orientation == Orientation.Horizontal)
                {
                    margin.Left += spacing;
                }
                else
                {
                    margin.Top += spacing;
                }
                element.Margin = margin;
            }
            panel.Children.Add(child);
        }
        return panel;
    }
}
