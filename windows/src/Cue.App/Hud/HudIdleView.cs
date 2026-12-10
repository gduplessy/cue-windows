// Ported from macos/Sources/CueApp/HUD/HUDIdleView.swift @ upstream 3c93cab. Windows: setup problems come from System
// Readiness (plan 021); there is no speech-recognition permission.

using System.Windows;
using System.Windows.Controls;
using Cue.App.Theme;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Models;

namespace Cue.App.Hud;

/// <summary>What System Readiness found that stops a session from working.</summary>
internal sealed record HudSetupState(EquatableArray<string> Problems, bool MicrophoneDenied)
{
    public static HudSetupState Ready { get; } = new(default, false);
}

internal static class HudIdleView
{
    public static FrameworkElement Create(
        CallSessionState state,
        DetectedCall? detected,
        HudSetupState setup,
        Action<DetectedCall> startDetected,
        Action dismissDetected,
        Action openSettings,
        Action openMicrophonePrivacy)
    {
        var idle = state == CallSessionState.Idle;
        var active = state == CallSessionState.Active;
        var prompt = idle && detected is not null ? DetectedPrompt(detected, startDetected, dismissDetected) : null;
        var warning = idle && setup.Problems.Count > 0
            ? SetupCard(setup, openSettings, openMicrophonePrivacy)
            : null;

        var badge = HudUi.Box(
            HudUi.Icon(active ? HudIcons.Audio : HudIcons.Sparkle, 17, active ? HudTheme.Tint(HudTheme.Green) : null),
            HudTheme.Tint(active ? HudTheme.Green : HudTheme.White, 0.08),
            HudTheme.Tint(active ? HudTheme.Green : HudTheme.White, 0.18),
            new CornerRadius(22));
        badge.Width = 44;
        badge.Height = 44;

        var title = HudUi.Text(active ? "Listening quietly" : "Ready for your call", 13, weight: FontWeights.SemiBold);
        var subtitle = HudUi.Text(
            active
                ? "High-signal answers and research will appear here."
                : "Click Listen to start, or ask anything below.",
            11.5,
            HudTheme.Secondary);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        subtitle.HorizontalAlignment = HorizontalAlignment.Center;
        subtitle.TextAlignment = TextAlignment.Center;

        var vertical = prompt is not null || warning is not null ? 26 : 52;
        var center = HudUi.Column(11, badge, HudUi.Column(4, title, subtitle));
        center.Margin = new Thickness(24, vertical, 24, vertical);
        return HudUi.Column(12, prompt, warning, center);
    }

    private static Border DetectedPrompt(DetectedCall call, Action<DetectedCall> start, Action dismiss)
    {
        var icon = HudUi.Box(
            HudUi.Icon(call.CameraActive ? HudIcons.Video : HudIcons.Audio, 12, HudTheme.Tint(HudTheme.Green)),
            HudTheme.Tint(HudTheme.Green, 0.16),
            HudTheme.Tint(HudTheme.Green, 0.32));
        icon.Width = 28;
        icon.Height = 28;
        icon.Margin = new Thickness(0, 0, 10, 0);
        return HudUi.Box(
            HudUi.Spread(
                icon,
                HudUi.Column(
                    2,
                    HudUi.Text($"{call.AppName} call detected", 12, weight: FontWeights.SemiBold, wrap: false),
                    HudUi.Text("Start live call assist?", 10.5, HudTheme.Secondary)),
                HudUi.PillButton("Listen", () => start(call), HudTheme.Accent, 0.86),
                HudUi.IconButton(HudIcons.Close, dismiss, "Dismiss", 20, 8.5).Margins(left: 4)),
            HudTheme.Tint(HudTheme.Green, 0.10),
            HudTheme.Tint(HudTheme.Green, 0.26),
            HudTheme.CardCornerRadius,
            new Thickness(10));
    }

    private static Border SetupCard(HudSetupState setup, Action openSettings, Action openMicrophonePrivacy)
    {
        var orange = HudTheme.Tint(HudTheme.Orange);
        var column = HudUi.Column(7, HudUi.Row(6, HudUi.Icon(HudIcons.Warning, 10.5, orange), HudUi.Label("Setup needed", 9, orange)));
        foreach (var problem in setup.Problems)
        {
            column.Children.Add(HudUi.Text("• " + problem, 11).Margins(top: 3));
        }
        column.Children.Add(HudUi.Row(
            8,
            setup.MicrophoneDenied
                ? HudUi.PillButton("Open Privacy Settings", openMicrophonePrivacy, HudTheme.White, 0.10)
                : null,
            HudUi.PillButton("Open Settings", openSettings, HudTheme.White, 0.10)).Margins(top: 7));
        return HudUi.Box(
            column,
            HudTheme.Tint(HudTheme.Orange, 0.11),
            HudTheme.Tint(HudTheme.Orange, 0.26),
            HudTheme.CardCornerRadius,
            new Thickness(10));
    }
}
