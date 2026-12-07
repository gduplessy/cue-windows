// Windows-only (plan 021, carry-over from 018): the orchestrator never turns a failed turn into card content, so
// an expired Claude login would be silent. This runtime observes one-shot Claude turns and reports it.

using Cue.Core.Agents;
using Cue.Core.Agents.Claude;

namespace Cue.App.Services;

/// <summary>Whether the last observed Claude turn failed to authenticate. Raised on any thread.</summary>
public sealed class ClaudeAuthState
{
    public const string Hint = "Claude is not signed in: open a terminal, run `claude`, then /login.";

    private volatile bool _failed;

    public bool Failed => _failed;

    public event Action? Changed;

    public void Report(bool failed)
    {
        if (_failed != failed)
        {
            _failed = failed;
            Changed?.Invoke();
        }
    }
}

/// <summary>
/// Passes everything through. Persistent sessions are not observed; the pre-call brief and the post-call summary
/// are one-shot turns, so every session still exercises the check.
/// </summary>
public sealed class AuthWatchingAgentRuntime(IAgentRuntime inner, ClaudeAuthState state) : IAgentRuntime
{
    public IAgentBackend CreateClaudeBackend(string cliPathOverride) =>
        new Watched(inner.CreateClaudeBackend(cliPathOverride), state);

    public IAgentBackend CreateCodexBackend(string cliPathOverride) => inner.CreateCodexBackend(cliPathOverride);

    public ClaudePersistentSession? CreatePersistentSession(PersistentSessionSpec spec) =>
        inner.CreatePersistentSession(spec);

    private sealed class Watched(IAgentBackend backend, ClaudeAuthState state) : IAgentBackend
    {
        public string Name => backend.Name;

        public async Task<AgentRunResponse> RunAsync(
            AgentRunRequest request,
            Action<string>? onStatus,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await backend.RunAsync(request, onStatus, cancellationToken).ConfigureAwait(false);
                state.Report(failed: false);
                return response;
            }
            catch (AgentBackendError.TurnFailed error) when (CliEnvironment.IsAuthFailure(error.ResultText))
            {
                state.Report(failed: true);
                throw;
            }
        }
    }
}
