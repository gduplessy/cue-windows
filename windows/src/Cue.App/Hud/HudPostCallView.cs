// Ported from macos/Sources/CueApp/HUD/HUDPostCallView.swift @ upstream 3c93cab.
// Windows (plan 027): Sync Recap asks for confirmation inside the HUD (no popup window).

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Cue.App.Theme;
using Cue.Core.Models;

namespace Cue.App.Hud;

internal sealed record HudPostCallState(
    PostCallReport Report,
    bool IsSyncing,
    bool CanResume,
    bool MemoryEnabled,
    bool IsUpdatingMemory,
    string? MemoryStatus,
    bool ConfirmingSync = false);

internal sealed record HudPostCallCommands(
    Action OpenMarkdown,
    Action SyncRecap,
    Action ConfirmSync,
    Action CancelSync,
    Action Resume,
    Action UpdateMemory,
    Action UndoMemory,
    Action OpenMemoryFolder);

/// <summary>
/// Windows (plan 027, security finding S3): the first Sync Recap of a call report needs a second click.
/// A retry for the same report runs at once.
/// </summary>
internal sealed class SyncRecapGate
{
    private Guid? _pending;
    private Guid? _confirmed;

    public bool IsPending(Guid report) => _pending == report;

    /// <summary>True when the sync may run now; otherwise the confirmation is now pending.</summary>
    public bool Request(Guid report)
    {
        if (_confirmed == report)
        {
            return true;
        }
        _pending = report;
        return false;
    }

    /// <summary>True only for the report whose confirmation is showing.</summary>
    public bool Confirm(Guid report)
    {
        if (_pending != report)
        {
            return false;
        }
        _pending = null;
        _confirmed = report;
        return true;
    }

    public void Cancel() => _pending = null;
}

internal static class HudPostCallView
{
    internal const string SyncConfirmationText =
        "Sync Recap can write through your connectors: your agent may create or change records with your MCP tools and skills, using this call's saved report.";

    public static FrameworkElement Create(HudPostCallState state, HudPostCallCommands commands)
    {
        var report = state.Report;
        var green = HudTheme.Tint(HudTheme.Green);

        var header = HudUi.Spread(
            HudUi.Pill(HudUi.Row(4, HudUi.Icon(HudIcons.Saved, 9.5, green), HudUi.Label("Call saved", 9.5, green)), HudTheme.Green),
            null,
            report.MarkdownPath.Length == 0
                ? null
                : HudUi.PillButton("Open Markdown", commands.OpenMarkdown, HudTheme.White, 0.10));

        var reason = string.IsNullOrEmpty(report.AutoEndReasonLabel)
            ? null
            : HudUi.Pill(
                HudUi.Row(
                    4,
                    HudUi.Dot(5, HudTheme.Tint(HudTheme.Amber, 0.9)),
                    HudUi.Text(report.AutoEndReasonLabel, 9.5, HudTheme.Secondary, FontWeights.SemiBold, wrap: false)),
                HudTheme.White,
                0.055,
                0.09);

        var column = HudUi.Column(
            8,
            header,
            reason,
            HudUi.Text(report.Title, 13, weight: FontWeights.SemiBold),
            report.Summary.Length == 0 ? null : HudUi.Text(report.Summary, 11.5, HudTheme.Secondary),
            ActionItems(report),
            MemoryStatus(state, commands),
            Confirming(state) ? SyncConfirmation(commands) : null,
            Buttons(state, commands),
            !state.IsUpdatingMemory && !report.MemoryUpdated && !report.MemoryUndone
                && !string.IsNullOrWhiteSpace(state.MemoryStatus)
                ? HudUi.Text(state.MemoryStatus.Trim(), 10.5, HudTheme.Secondary)
                : null,
            string.IsNullOrEmpty(report.SyncOutput)
                ? null
                : HudUi.Text(report.SyncOutput, 10.5, HudTheme.Secondary)
                    .With(t =>
                    {
                        t.MaxHeight = 60;
                        t.TextTrimming = TextTrimming.CharacterEllipsis;
                    }));

        return HudUi.Box(
            column,
            HudTheme.Tint(HudTheme.Green, 0.10),
            HudTheme.Tint(HudTheme.Green, 0.24),
            HudTheme.CardCornerRadius,
            new Thickness(11));
    }

    private static Border? ActionItems(PostCallReport report)
    {
        if (report.ActionItems.Count == 0)
        {
            return null;
        }
        var column = HudUi.Column(0, HudUi.Label("Action items"));
        foreach (var item in report.ActionItems)
        {
            var mark = HudUi.Icon(HudIcons.Square, 9.5, HudTheme.Tint(HudTheme.Green)).Margins(right: 5, top: 3);
            mark.VerticalAlignment = VerticalAlignment.Top;
            column.Children.Add(HudUi.Spread(mark, HudUi.Text(item, 11.5)).Margins(top: 3.5));
        }
        return HudUi.Box(column, HudTheme.Tint(HudTheme.White, 0.04), padding: new Thickness(8));
    }

    private static bool Confirming(HudPostCallState state) =>
        state.ConfirmingSync && !state.IsSyncing && !state.Report.SyncedWithAgent;

    private static Border SyncConfirmation(HudPostCallCommands commands) => Strip(
        HudUi.Column(
            6,
            HudUi.Text(SyncConfirmationText, 11),
            HudUi.Row(
                6,
                HudUi.PillButton("Run Sync Recap", commands.ConfirmSync, HudTheme.Accent, 0.86),
                HudUi.PillButton("Cancel", commands.CancelSync, HudTheme.White, 0.10))),
        HudTheme.Amber);

    private static WrapPanel Buttons(HudPostCallState state, HudPostCallCommands commands)
    {
        var report = state.Report;
        var buttons = new List<FrameworkElement>();
        if (report.SyncedWithAgent)
        {
            buttons.Add(HudUi.Row(
                4,
                HudUi.Icon(HudIcons.CheckCircle, 11, HudTheme.Tint(HudTheme.Green)),
                HudUi.Text("Recap Synced", 11, HudTheme.Tint(HudTheme.Green), FontWeights.Medium)));
        }
        else if (!Confirming(state))
        {
            buttons.Add(HudUi.PillButton(
                state.IsSyncing ? "Syncing Recap…" : "Sync Recap",
                commands.SyncRecap,
                HudTheme.Accent,
                0.86,
                enabled: !state.IsSyncing));
        }
        if (state.CanResume)
        {
            buttons.Add(HudUi.PillButton(
                    "Resume",
                    commands.Resume,
                    HudTheme.White,
                    0.10,
                    enabled: !state.IsSyncing && !report.SyncedWithAgent)
                .Hint("Continue listening in this session without losing transcript or notes"));
        }
        if (state.MemoryEnabled && !report.MemoryUpdated && !report.MemoryUndone && !state.IsUpdatingMemory)
        {
            buttons.Add(HudUi.PillButton("Save to Memory", commands.UpdateMemory, HudTheme.White, 0.10));
        }
        return HudUi.Wrap(8, buttons);
    }

    private static Border? MemoryStatus(HudPostCallState state, HudPostCallCommands commands)
    {
        var report = state.Report;
        if (state.IsUpdatingMemory)
        {
            return Strip(
                HudUi.Row(6, HudUi.Spinner(), HudUi.Text("Updating memory…", 11, HudTheme.Secondary, FontWeights.Medium)),
                HudTheme.Cyan);
        }
        if (report.MemoryUndone)
        {
            return Strip(
                HudUi.Spread(
                    HudUi.Icon(HudIcons.Undo, 10.5).Margins(right: 6),
                    HudUi.Text("Memory update reverted", 11, HudTheme.Secondary),
                    state.MemoryEnabled
                        ? HudUi.PillButton("Save to Memory", commands.UpdateMemory, HudTheme.White, 0.10)
                        : null),
                HudTheme.White);
        }
        if (!report.MemoryUpdated)
        {
            return null;
        }
        var title = HudUi.Spread(
            HudUi.Icon(HudIcons.Memory, 10.5, HudTheme.Tint(HudTheme.Cyan)).Margins(right: 6),
            HudUi.Text("Memory updated", 11, weight: FontWeights.SemiBold),
            HudUi.PillButton("Open", commands.OpenMemoryFolder, HudTheme.White, 0.10),
            report.CanUndoMemory
                ? HudUi.PillButton("Undo", commands.UndoMemory, HudTheme.White, 0.10).Margins(left: 6)
                : null);
        return Strip(
            HudUi.Column(
                4,
                title,
                report.MemoryChanges.Count == 0
                    ? null
                    : HudUi.Text(string.Join(" · ", report.MemoryChanges), 10.5, HudTheme.Secondary)),
            HudTheme.Cyan);
    }

    private static Border Strip(UIElement content, Color tint) => HudUi.Box(
        content,
        HudTheme.Tint(tint, 0.09),
        HudTheme.Tint(tint, 0.20),
        padding: new Thickness(8, 6, 8, 6));
}
