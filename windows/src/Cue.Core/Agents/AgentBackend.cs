// Ported from macos/Sources/CueCore/Agents/AgentBackend.swift @ upstream 3c93cab
// Windows: models only. CLIEnvironment is in CliEnvironment.cs; SubprocessResult and SubprocessRunner are in
// SubprocessRunner.cs. ManagedPipeHandle has no counterpart (one blocking reader per pipe).

using System.Text.Json.Serialization;
using Cue.Core.Models;

namespace Cue.Core.Agents;

[JsonConverter(typeof(RawValueEnumConverter<AgentRole>))]
public enum AgentRole
{
    [JsonStringEnumMemberName("preCallBrief")] PreCallBrief,
    [JsonStringEnumMemberName("fastCoach")] FastCoach,
    [JsonStringEnumMemberName("researchWorker")] ResearchWorker,
    [JsonStringEnumMemberName("preemptor")] Preemptor,
    [JsonStringEnumMemberName("postCallSummary")] PostCallSummary,
    [JsonStringEnumMemberName("postCallSync")] PostCallSync,
    [JsonStringEnumMemberName("memoryConsolidation")] MemoryConsolidation,
}

public static class AgentRoleExtensions
{
    extension(AgentRole role)
    {
        public string RawValue => RawValueCache<AgentRole>.RawValue(role);

        public static AgentRole? FromRawValue(string rawValue) => RawValueCache<AgentRole>.FromRawValue(rawValue);
    }
}

public sealed record AgentRunRequest
{
    public AgentRunRequest(
        AgentRole role,
        string prompt,
        string systemPrompt,
        bool allowTools,
        string workingDirectory,
        bool readOnly = true,
        bool allowWebSearch = true,
        string? model = null,
        string? effort = null,
        double timeoutSeconds = 60,
        int? maxTurns = null,
        bool? disableThinking = null,
        bool includeMCPServers = true,
        bool includeCloudMCPServers = true,
        bool includeUserSkills = true)
    {
        Role = role;
        Prompt = prompt;
        SystemPrompt = systemPrompt;
        AllowTools = allowTools;
        ReadOnly = readOnly;
        AllowWebSearch = allowWebSearch;
        Model = model;
        Effort = effort;
        WorkingDirectory = workingDirectory;
        TimeoutSeconds = timeoutSeconds;
        MaxTurns = maxTurns;
        DisableThinking = disableThinking;
        IncludeMCPServers = includeMCPServers;
        IncludeCloudMCPServers = includeCloudMCPServers;
        IncludeUserSkills = includeUserSkills;
    }

    // Windows: sensitive one-off turns must stay out of the optional diagnostic transcript.
    public bool SuppressTrace { get; init; }

    public AgentRole Role { get; }

    public string Prompt { get; }

    public string SystemPrompt { get; }

    public bool AllowTools { get; }

    public bool ReadOnly { get; }

    public bool AllowWebSearch { get; }

    public string? Model { get; }

    public string? Effort { get; }

    public string WorkingDirectory { get; }

    public double TimeoutSeconds { get; }

    /// <summary>Optional hard cap on agentic turns (<c>--max-turns</c>). <c>null</c> leaves the CLI default.</summary>
    public int? MaxTurns { get; }

    /// <summary>
    /// Controls extended thinking (<c>MAX_THINKING_TOKENS=0</c> + <c>alwaysThinkingEnabled=false</c>).
    /// When <c>null</c>, automatically disables thinking for pure-reasoning (<c>!allowTools</c>) low-effort turns.
    /// </summary>
    public bool? DisableThinking { get; }

    /// <summary>
    /// When <c>false</c> on tool-enabled turns, passes <c>--strict-mcp-config</c> and restricts built-in tools
    /// via <c>--tools</c> for minimal startup latency, small prompts, and direct <c>WebSearch</c> (no <c>ToolSearch</c>).
    /// Defaults to <c>true</c> so users who rely on configured MCP servers keep full MCP access.
    /// </summary>
    public bool IncludeMCPServers { get; }

    /// <summary>
    /// When <c>false</c> (and <see cref="IncludeMCPServers"/> is <c>true</c>), sets <c>ENABLE_CLAUDEAI_MCP_SERVERS=false</c>
    /// to skip remote cloud MCP connectors while keeping local user MCP servers connected.
    /// </summary>
    public bool IncludeCloudMCPServers { get; }

    /// <summary>
    /// When <c>false</c> on tool-enabled turns, omits <c>Skill</c> and passes <c>--disable-slash-commands</c>
    /// to avoid injecting installed skill/command listings into the prompt.
    /// </summary>
    public bool IncludeUserSkills { get; }
}

public record struct AgentTelemetry
{
    public AgentTelemetry(
        int? apiMs = null,
        int? ttftMs = null,
        int numTurns = 0,
        int inputTokens = 0,
        int cacheReadTokens = 0,
        int cacheCreationTokens = 0,
        int outputTokens = 0,
        EquatableArray<string> permissionDenials = default,
        EquatableArray<string> toolErrors = default,
        string? modelName = null,
        string? resultSubtype = null)
    {
        ApiMs = apiMs;
        TtftMs = ttftMs;
        NumTurns = numTurns;
        InputTokens = inputTokens;
        CacheReadTokens = cacheReadTokens;
        CacheCreationTokens = cacheCreationTokens;
        OutputTokens = outputTokens;
        PermissionDenials = permissionDenials;
        ToolErrors = toolErrors;
        ModelName = modelName;
        ResultSubtype = resultSubtype;
    }

    public int? ApiMs { get; }

    public int? TtftMs { get; }

    public int NumTurns { get; }

    public int InputTokens { get; }

    public int CacheReadTokens { get; }

    public int CacheCreationTokens { get; }

    public int OutputTokens { get; }

    public EquatableArray<string> PermissionDenials { get; }

    public EquatableArray<string> ToolErrors { get; }

    public string? ModelName { get; }

    public string? ResultSubtype { get; set; }

    public readonly bool HitMaxTurns => ResultSubtype == "error_max_turns";

    public readonly string CompactLogSummary
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(ModelName)) { parts.Add($"model={ModelName}"); }
            if (TtftMs is { } ttft) { parts.Add($"ttft={ttft}ms"); }
            if (ApiMs is { } api) { parts.Add($"api={api}ms"); }
            if (NumTurns > 0) { parts.Add($"turns={NumTurns}"); }
            if (CacheReadTokens > 0 || CacheCreationTokens > 0 || InputTokens > 0)
            {
                parts.Add($"tok(in={InputTokens},cacheR={CacheReadTokens},cacheW={CacheCreationTokens},out={OutputTokens})");
            }
            if (!PermissionDenials.IsEmpty)
            {
                parts.Add($"DENIALS={PermissionDenials.Count}[{string.Join("; ", PermissionDenials.Take(2))}]");
            }
            if (!ToolErrors.IsEmpty)
            {
                parts.Add($"TOOL_ERRS={ToolErrors.Count}");
            }
            if (HitMaxTurns)
            {
                parts.Add("MAX_TURNS");
            }
            return string.Join(" ", parts);
        }
    }
}

public sealed record AgentRunResponse
{
    public AgentRunResponse(
        string text,
        string backendName,
        string? sessionID = null,
        EquatableArray<string> toolActivity = default,
        int durationMs = 0,
        AgentTelemetry telemetry = default)
    {
        Text = text;
        SessionID = sessionID;
        ToolActivity = toolActivity;
        DurationMs = durationMs;
        BackendName = backendName;
        Telemetry = telemetry;
    }

    public string Text { get; }

    public string? SessionID { get; }

    public EquatableArray<string> ToolActivity { get; }

    public int DurationMs { get; }

    public string BackendName { get; }

    public AgentTelemetry Telemetry { get; }
}

/// <summary>
/// Swift <c>enum AgentBackendError: LocalizedError</c>. Windows: an exception hierarchy, one nested
/// sealed type per Swift case; <see cref="Exception.Message"/> is Swift's <c>errorDescription</c>.
/// </summary>
#pragma warning disable CA1032, CA1034, CA1710 // Swift enum cases: 1:1 name, fixed payload constructors, nested by design.
public abstract class AgentBackendError : Exception
{
    private AgentBackendError(string message)
        : base(message)
    {
    }

    public sealed class CliNotFound(string name)
        : AgentBackendError($"Could not find the `{name}` CLI on your PATH. Install `{name}` or set its explicit path in Cue Settings.")
    {
        public string Name { get; } = name;
    }

    public sealed class ProcessLaunchFailed(string detail)
        : AgentBackendError($"Failed to launch CLI process: {detail}")
    {
        public string Detail { get; } = detail;
    }

    public sealed class NonZeroExit(int code, string stderr)
        : AgentBackendError(Describe(code, stderr))
    {
        public int Code { get; } = code;

        public string Stderr { get; } = stderr;

        private static string Describe(int code, string stderr)
        {
            var trimmed = SwiftText.TrimWhitespaceAndNewlines(stderr);
            if (trimmed.Length == 0)
            {
                return $"CLI exited with status {code}. Verify the CLI is signed in and try again.";
            }
            const int maxLen = 400;
            var preview = SwiftText.CharacterCount(trimmed) > maxLen
                ? $"{SwiftText.PrefixCharacters(trimmed, maxLen)}…"
                : trimmed;
            return $"CLI exited with status {code}: {preview}";
        }
    }

    public sealed class TimedOut(double seconds)
        : AgentBackendError($"Agent turn timed out after {(int)seconds}s. Check your connection or select a faster model in Cue Settings.")
    {
        public double Seconds { get; } = seconds;
    }

    public sealed class EmptyOutput()
        : AgentBackendError("Agent returned an empty response. Verify that your CLI is authenticated and try again.");

    /// <summary>Windows addition: the CLI ran and reported that the turn failed (e.g. expired login, unknown model).</summary>
    public sealed class TurnFailed(string resultText)
        : AgentBackendError($"Agent turn failed: {SwiftText.PrefixCharacters(resultText, 400)}")
    {
        public string ResultText { get; } = resultText;
    }
}
#pragma warning restore CA1032, CA1034, CA1710

/// <summary>
/// Swift <c>protocol AgentBackend</c>. Windows: <c>async throws</c> becomes <see cref="Task{T}"/> plus an
/// explicit <see cref="CancellationToken"/> (Swift structured cancellation).
/// </summary>
public interface IAgentBackend
{
    string Name { get; }

    Task<AgentRunResponse> RunAsync(
        AgentRunRequest request,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Snapshot of detected agent CLI binaries on the current machine.</summary>
public sealed record CLIInstallationStatus(string? ClaudePath, string? CodexPath)
{
    public bool HasClaude => ClaudePath is not null;

    public bool HasCodex => CodexPath is not null;

    public bool HasAnyCLI => HasClaude || HasCodex;

    /// <summary>Returns whether all CLIs required by the chosen backend mode are available.</summary>
    public bool IsReady(AgentBackendChoice choice) => choice switch
    {
        AgentBackendChoice.ClaudeOnly => HasClaude,
        AgentBackendChoice.CodexOnly => HasCodex,
        AgentBackendChoice.HybridClaudeCodex => HasClaude && HasCodex,
        _ => throw new ArgumentOutOfRangeException(nameof(choice)),
    };

    /// <summary>Names of missing CLI executables required for the chosen backend mode.</summary>
    public EquatableArray<string> MissingCLIs(AgentBackendChoice choice)
    {
        switch (choice)
        {
            case AgentBackendChoice.ClaudeOnly:
                return HasClaude ? default : ["claude"];
            case AgentBackendChoice.CodexOnly:
                return HasCodex ? default : ["codex"];
            case AgentBackendChoice.HybridClaudeCodex:
                var missing = new List<string>();
                if (!HasClaude) { missing.Add("claude"); }
                if (!HasCodex) { missing.Add("codex"); }
                return missing;
            default:
                throw new ArgumentOutOfRangeException(nameof(choice));
        }
    }
}

// MARK: - Internal Subprocess & Pipe Hygiene Helpers

/// <summary>Windows: public (Swift <c>internal</c>) because the process host in plan 018 lives in another assembly.</summary>
public static class SubprocessLimits
{
    public const int MaxStdoutBytes = 16 * 1024 * 1024;
    public const int MaxStderrBytes = 4 * 1024 * 1024;
    public const int MaxSingleLineBytes = 4 * 1024 * 1024;
}
