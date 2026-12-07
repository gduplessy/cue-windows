// Windows-only placeholder (plan 021, carry-over from 019): shows session state until the stealth HUD of plan 022
// replaces it. It has no capture protection, so it only opens when the user asks for it.

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Cue.Core.Agents.Orchestrator;

namespace Cue.App.Shell;

public sealed class SessionStatusWindow : Window
{
    private readonly CallOrchestrator _orchestrator;
    private readonly TextBlock _text = new() { Margin = new Thickness(16), TextWrapping = TextWrapping.Wrap };

    public SessionStatusWindow(CallOrchestrator orchestrator)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        _orchestrator = orchestrator;
        Title = "Cue status";
        Width = 420;
        Height = 360;
        Content = new ScrollViewer { Content = _text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _orchestrator.PropertyChanged += OnChanged;
        Render();
    }

    protected override void OnClosed(EventArgs e)
    {
        _orchestrator.PropertyChanged -= OnChanged;
        base.OnClosed(e);
    }

    public static IReadOnlyList<string> Describe(CallOrchestrator orchestrator)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        var lines = new List<string>
        {
            "This window is visible in screen shares. The hidden HUD is not available yet.",
            "",
            $"State: {orchestrator.State}",
        };
        if (orchestrator.State != CallSessionState.Idle)
        {
            lines.Add($"Call: {orchestrator.ActiveCallName}");
            lines.Add($"Transcript lines: {orchestrator.Transcript.Count}");
            lines.Add($"Coach cards: {orchestrator.VisibleTips.Count}");
        }
        if (orchestrator.RemoteSilentWarning)
        {
            lines.Add("No system audio is arriving from the call.");
        }
        if (orchestrator.ErrorMessage is { } error)
        {
            lines.Add($"Error: {error}");
        }
        if (orchestrator.LastMemoryStatusMessage is { } memory)
        {
            lines.Add($"Memory: {memory}");
        }
        // A lookup that finds nothing is removed from Workers, so only listed ones are shown.
        lines.AddRange(orchestrator.Workers.Select(w => $"Research {w.State}: {w.Query}"));
        return lines;
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(CallOrchestrator.MicLevel) or nameof(CallOrchestrator.RemoteLevel)))
        {
            Render();
        }
    }

    private void Render() => _text.Text = string.Join(Environment.NewLine, Describe(_orchestrator));
}
