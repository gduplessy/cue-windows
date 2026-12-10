// Ported from macos/Sources/CueApp/HUD/HUDHeaderView.swift @ upstream 3c93cab. Windows: the Stealth button shows what
// Windows reports for the window (the affinity readback), not the setting; no pulse animation.

using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using Cue.App.Theme;
using Cue.Core.Agents.Orchestrator;

namespace Cue.App.Hud;

internal sealed record HudHeaderState(
    CallSessionState State,
    string CallName,
    string? MeetingTitle,
    bool StealthRequested,
    bool StealthConfirmed,
    bool ShowTranscript,
    bool CanClear,
    bool IsPendingAutoEnd);

internal sealed record HudHeaderCommands(
    Action ToggleStealth,
    Action ToggleTranscript,
    Action Clear,
    Action OpenSettings,
    Action StartListening,
    Action StopListening,
    Action Close);

/// <summary>Three bars per channel, mic (cyan) and remote (green), updated in place at audio-meter rate.</summary>
internal sealed class HudLevelMeter : Border
{
    private static readonly double[] Weights = [0.58, 1.0, 0.72];
    private readonly Rectangle[] _mic = new Rectangle[3];
    private readonly Rectangle[] _remote = new Rectangle[3];

    public HudLevelMeter()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Height = 10 };
        Add(row, _mic, HudTheme.Cyan);
        row.Children.Add(new Rectangle
        {
            Width = 1,
            Height = 7,
            Margin = new Thickness(3, 0, 3, 0),
            Fill = HudTheme.Tint(HudTheme.White, 0.16),
        });
        Add(row, _remote, HudTheme.Green);
        Child = row;
        Background = HudTheme.Tint(HudTheme.White, 0.06);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(5.5, 2.5, 5.5, 2.5);
        VerticalAlignment = VerticalAlignment.Center;
        System.Windows.Automation.AutomationProperties.SetName(this, "Live audio levels");
        this.Hint("Live audio — Mic (cyan) · Remote (green)");
        Set(0, 0);
    }

    public void Set(float mic, float remote)
    {
        Apply(_mic, mic);
        Apply(_remote, remote);
    }

    private static void Apply(Rectangle[] bars, float level)
    {
        var clamped = Math.Clamp(level, 0f, 1f);
        for (var i = 0; i < bars.Length; i++)
        {
            bars[i].Height = 2.5 + (clamped * 7.5 * Weights[i]);
            bars[i].Opacity = clamped > 0.04f ? 0.95 : 0.4;
        }
    }

    private static void Add(StackPanel row, Rectangle[] bars, System.Windows.Media.Color color)
    {
        for (var i = 0; i < bars.Length; i++)
        {
            bars[i] = new Rectangle
            {
                Width = 2,
                RadiusX = 1,
                RadiusY = 1,
                Margin = new Thickness(i == 0 ? 0 : 1.5, 0, 0, 0),
                Fill = HudTheme.Tint(color),
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(bars[i]);
        }
    }
}

internal static class HudHeaderView
{
    public static FrameworkElement Create(HudHeaderState state, HudLevelMeter meter, HudHeaderCommands commands)
    {
        var active = state.State == CallSessionState.Active;
        if (meter.Parent is Panel old)
        {
            old.Children.Remove(meter);
        }
        meter.Margin = default;

        var name = HudUi.Text(active ? state.CallName : "Cue", 13.5, weight: FontWeights.SemiBold, wrap: false);
        var title = HudUi.Column(
            0,
            name,
            active && !string.IsNullOrEmpty(state.MeetingTitle)
                ? HudUi.Text(state.MeetingTitle, 9.5, HudTheme.Secondary, wrap: false)
                : null);

        var identity = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };
        var dot = HudUi.Dot(8, HudTheme.StatusBrush(state.State, state.IsPendingAutoEnd)).Margins(right: 8);
        DockPanel.SetDock(dot, Dock.Left);
        identity.Children.Add(dot);
        if (active)
        {
            DockPanel.SetDock(meter, Dock.Right);
            meter.Margin = new Thickness(8, 0, 0, 0);
            identity.Children.Add(meter);
        }
        title.VerticalAlignment = VerticalAlignment.Center;
        identity.Children.Add(title);

        var primary = state.State == CallSessionState.Idle
            ? HudUi.PillButton("Listen", commands.StartListening, HudTheme.Accent, 0.86)
            : HudUi.PillButton(
                state.State == CallSessionState.Finishing ? "Saving…" : "End",
                commands.StopListening,
                HudTheme.Red,
                0.86,
                enabled: state.State != CallSessionState.Finishing);

        return HudUi.Spread(
            null,
            identity,
            Stealth(state, commands.ToggleStealth),
            HudUi.IconButton(
                HudIcons.Transcript,
                commands.ToggleTranscript,
                "Toggle live transcript",
                background: state.ShowTranscript ? HudTheme.Tint(HudTheme.Accent, 0.42) : null),
            state.CanClear ? HudUi.IconButton(HudIcons.Erase, commands.Clear, "Clear HUD") : null,
            HudUi.IconButton(HudIcons.Settings, commands.OpenSettings, "Settings"),
            primary.Margins(left: 5, right: 5),
            HudUi.IconButton(HudIcons.Close, commands.Close, "Hide HUD", 22, 9.5));
    }

    private static Button Stealth(HudHeaderState state, Action toggle)
    {
        var (glyph, color, help) = (state.StealthRequested, state.StealthConfirmed) switch
        {
            (_, true) => (HudIcons.EyeSlash, HudTheme.Green, "Stealth ON (hidden from screen shares)"),
            (true, false) => (HudIcons.Warning, HudTheme.Amber, "Stealth is not working: HUD can be seen in screen shares"),
            _ => (HudIcons.Eye, HudTheme.White, "Stealth OFF (visible in screen shares)"),
        };
        var tinted = state.StealthRequested || state.StealthConfirmed;
        return HudUi.Button(
                HudUi.Icon(glyph, 11, HudTheme.Tint(color)),
                toggle,
                help,
                tinted ? HudTheme.Tint(color, 0.14) : null,
                tinted ? HudTheme.Tint(color, 0.32) : null,
                corner: 12,
                padding: default(Thickness))
            .With(b =>
            {
                b.Width = 26;
                b.Height = 25;
                b.Hint(help);
            });
    }
}
