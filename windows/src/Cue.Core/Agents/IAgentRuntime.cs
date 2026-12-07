using Cue.Core.Agents.Claude;

namespace Cue.Core.Agents;

/// <summary>Constructor arguments for a warm Claude subprocess (Swift calls the initializer directly).</summary>
public sealed record PersistentSessionSpec(
    string CliPathOverride,
    string SystemPrompt,
    string Model,
    string Effort,
    bool AllowTools,
    bool ReadOnly,
    bool AllowWebSearch,
    int MaxTurnsBeforeRecycle,
    string WorkingDirectory,
    int? MaxTurnsPerRequest,
    bool? DisableThinking,
    bool IncludeMCPServers,
    bool IncludeCloudMCPServers,
    bool IncludeUserSkills);

/// <summary>
/// Windows: the seam that builds CLI backends and persistent sessions for <c>CallOrchestrator</c>.
/// Upstream constructs them inline; here process launching and CLI lookup are platform services.
/// </summary>
public interface IAgentRuntime
{
    IAgentBackend CreateClaudeBackend(string cliPathOverride);

    IAgentBackend CreateCodexBackend(string cliPathOverride);

    /// <summary>Returns <c>null</c> when this runtime cannot host a persistent session.</summary>
    ClaudePersistentSession? CreatePersistentSession(PersistentSessionSpec spec);
}

/// <summary>Default runtime over one <see cref="CliHost"/>; the host supplies the launcher and locator.</summary>
public sealed class CliAgentRuntime : IAgentRuntime
{
    private readonly CliHost _host;

    public CliAgentRuntime(CliHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
    }

    public IAgentBackend CreateClaudeBackend(string cliPathOverride) => new ClaudeCLIBackend(_host, cliPathOverride);

    public IAgentBackend CreateCodexBackend(string cliPathOverride) => new CodexCLIBackend(_host, cliPathOverride);

    public ClaudePersistentSession? CreatePersistentSession(PersistentSessionSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new ClaudePersistentSession(
            _host,
            spec.SystemPrompt,
            spec.WorkingDirectory,
            cliPathOverride: spec.CliPathOverride,
            model: spec.Model,
            effort: spec.Effort,
            allowTools: spec.AllowTools,
            readOnly: spec.ReadOnly,
            allowWebSearch: spec.AllowWebSearch,
            maxTurnsBeforeRecycle: spec.MaxTurnsBeforeRecycle,
            maxTurnsPerRequest: spec.MaxTurnsPerRequest,
            disableThinking: spec.DisableThinking,
            includeMCPServers: spec.IncludeMCPServers,
            includeCloudMCPServers: spec.IncludeCloudMCPServers,
            includeUserSkills: spec.IncludeUserSkills);
    }
}

/// <summary>
/// Default when no runtime is injected: Core cannot launch processes, so every run fails with
/// <c>CliNotFound</c> and no persistent session is created. Composition roots must inject a
/// <see cref="CliAgentRuntime"/>.
/// </summary>
public sealed class UnavailableAgentRuntime : IAgentRuntime
{
    public IAgentBackend CreateClaudeBackend(string cliPathOverride) => new Unavailable("claude");

    public IAgentBackend CreateCodexBackend(string cliPathOverride) => new Unavailable("codex");

    public ClaudePersistentSession? CreatePersistentSession(PersistentSessionSpec spec) => null;

    private sealed class Unavailable(string name) : IAgentBackend
    {
        public string Name => name;

        public Task<AgentRunResponse> RunAsync(AgentRunRequest request, Action<string>? onStatus, CancellationToken cancellationToken = default) =>
            Task.FromException<AgentRunResponse>(new AgentBackendError.CliNotFound(name));
    }
}
