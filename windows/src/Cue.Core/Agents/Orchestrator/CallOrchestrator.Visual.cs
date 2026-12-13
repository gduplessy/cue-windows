using Cue.Core.Vision;

namespace Cue.Core.Agents.Orchestrator;

public sealed partial class CallOrchestrator
{
    // Windows: one isolated turn. Do not inject video context into persistent sessions, memory or research.
    public async Task<string> VisualQuestionAsync(CoachMoment moment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(moment);
        cancellationToken.ThrowIfCancellationRequested();
        var settings = _settingsStore.Settings;
        var backend = MakeBackend(AgentRole.FastCoach, settings);
        var request = moment.Request(settings.WorkingDirectory, ModelForRole(AgentRole.FastCoach, settings));
        var reply = await backend.RunAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        string text = reply.Text.Trim();
        return text.Length is > 1 and <= 300 && text.EndsWith('?') && !text.Contains('\n') ? text : moment.LocalQuestion;
    }
}
