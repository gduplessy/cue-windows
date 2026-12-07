using System.Collections.Concurrent;
using System.Threading.Channels;
using Cue.Core.Agents;
using Cue.Core.Agents.Claude;
using Cue.Core.Audio;
using Cue.Core.Models;
using Cue.Core.Transcription;

namespace Cue.Harness;

/// <summary>The console's stand-in for a UI thread: the main thread drains a FIFO queue.</summary>
internal sealed class ConsoleLoop : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

    public override void Post(SendOrPostCallback d, object? state)
    {
        try
        {
            _queue.Add((d, state));
        }
        catch (InvalidOperationException)
        {
            // Posted after the run finished.
        }
    }

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    public int Run(Func<Task<int>> body)
    {
        SetSynchronizationContext(this);
        var result = body();
        _ = result.ContinueWith(_ => _queue.CompleteAdding(), TaskScheduler.Default);
        foreach (var (callback, state) in _queue.GetConsumingEnumerable())
        {
            callback(state);
        }
        return result.GetAwaiter().GetResult();
    }

    public void Dispose() => _queue.Dispose();
}

/// <summary>The harness replays text, so nothing is captured or transcribed.</summary>
internal sealed class SilentAudioCapture : IDualAudioCapture
{
    public Task<DualAudioStreams> StartAsync(
        bool captureMic = true,
        bool captureSystemAudio = true,
        Action<float>? onMicLevel = null,
        Action<float>? onRemoteLevel = null,
        Action<bool>? onRemoteSilentWarning = null,
        Action? onAudioRouteOrConfigChanged = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new DualAudioStreams(
            AudioFrameChannel.CreateBounded().Reader,
            AudioFrameChannel.CreateBounded().Reader));

    public void Stop()
    {
    }
}

internal sealed class ReplayTranscriptionEngine : ITranscriptionEngine
{
    public string Name => "Transcript replay";

    public Task StartChannelAsync(
        AudioChannel channel,
        ChannelReader<AudioFrame> audioStream,
        Action<TranscriptionUpdate> onUpdate,
        CancellationToken ct = default) => Task.CompletedTask;

    public Task UpdateVocabularyAsync(IReadOnlyList<string> terms) => Task.CompletedTask;

    public Task StopAllAsync() => Task.CompletedTask;
}

/// <summary>Canned JSON per role, so the whole pipeline runs offline and in CI.</summary>
internal sealed class StubBackend : IAgentBackend
{
    private int _coachTurns;

    public string Name => "Stub";

    public async Task<AgentRunResponse> RunAsync(
        AgentRunRequest request,
        Action<string>? onStatus,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(50, cancellationToken);
        var text = request.Role switch
        {
            AgentRole.PreCallBrief => """
                {"meeting_title":"Northwind Health pilot","attendees":["Dana (Northwind Health)"],
                 "summary":"Follow-up on a clinical analytics pilot.","key_facts":["Two clinics in scope"],
                 "open_commitments":["Send the security summary"],"likely_topics":["pricing","SOC 2"],"links":[]}
                """,
            AgentRole.FastCoach => Interlocked.Increment(ref _coachTurns) == 1
                ? """
                  {"should_speak":true,"tip":{"kind":"answer","title":"Pilot pricing","priority":"high",
                   "bullets":["Pilot is a flat fee for two clinics","Credit it against year one"]},
                   "research_requests":[{"query":"Northwind Health EHR integration timeline","reason":"Asked on the call"}]}
                  """
                : """{"should_speak":false,"tip":null,"research_requests":[]}""",
            AgentRole.ResearchWorker => """
                {"found":true,"title":"EHR integration timeline",
                 "bullets":["Sandbox access first","About four weeks after IT approval"],"sources":["stub"]}
                """,
            AgentRole.Preemptor => """
                {"questions":[{"question":"Is a BAA available?","prepared_answer":"Yes, on the standard template.",
                 "supporting_facts":["Stub fact"]}],"prefetch_queries":[]}
                """,
            AgentRole.PostCallSummary => """
                {"title":"Northwind Health pilot follow-up","summary":"Agreed next steps for a two-clinic pilot.",
                 "key_decisions":["Run the pilot in two clinics"],"action_items":["Send the security summary"]}
                """,
            AgentRole.MemoryConsolidation => """{"new_vocabulary":["Northwind Health"]}""",
            _ => "{}",
        };
        return new AgentRunResponse(text, Name);
    }
}

/// <summary>
/// Real CLIs with tools, MCP servers and user skills switched off, so a replayed fictional call
/// cannot read the operator's mail, files or connectors. <c>--allow-tools</c> bypasses this wrapper.
/// </summary>
internal sealed class NoToolsRuntime(IAgentRuntime inner) : IAgentRuntime
{
    // Without this, tool-using prompts make the model narrate pretend tool calls instead of answering in JSON.
    private const string NoToolsNote =
        "\n\nHARNESS RUN: no tools, files, calendar, MCP servers or web access exist in this session. " +
        "This is not a coding or planning task; ignore plan mode. Do not attempt or describe tool calls. " +
        "Output only the required JSON object, with no text before or after it, using only the text provided.";

    public IAgentBackend CreateClaudeBackend(string cliPathOverride) => new Restricted(inner.CreateClaudeBackend(cliPathOverride));

    public IAgentBackend CreateCodexBackend(string cliPathOverride) => new Restricted(inner.CreateCodexBackend(cliPathOverride));

    public ClaudePersistentSession? CreatePersistentSession(PersistentSessionSpec spec) =>
        inner.CreatePersistentSession(spec with
        {
            SystemPrompt = spec.AllowTools ? spec.SystemPrompt + NoToolsNote : spec.SystemPrompt,
            AllowTools = false,
            AllowWebSearch = false,
            IncludeMCPServers = false,
            IncludeCloudMCPServers = false,
            IncludeUserSkills = false,
        });

    private sealed class Restricted(IAgentBackend backend) : IAgentBackend
    {
        public string Name => backend.Name;

        public Task<AgentRunResponse> RunAsync(
            AgentRunRequest request,
            Action<string>? onStatus,
            CancellationToken cancellationToken = default) =>
            backend.RunAsync(
                new AgentRunRequest(
                    request.Role,
                    request.Prompt,
                    request.AllowTools ? request.SystemPrompt + NoToolsNote : request.SystemPrompt,
                    allowTools: false,
                    request.WorkingDirectory,
                    readOnly: true,
                    allowWebSearch: false,
                    model: request.Model,
                    effort: request.Effort,
                    timeoutSeconds: request.TimeoutSeconds,
                    maxTurns: request.MaxTurns,
                    disableThinking: request.DisableThinking,
                    includeMCPServers: false,
                    includeCloudMCPServers: false,
                    includeUserSkills: false),
                onStatus,
                cancellationToken);
    }
}
