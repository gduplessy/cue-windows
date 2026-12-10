// Ported from macos/Sources/CueCore/Agents/Claude/ClaudeCLILaunchSpec.swift @ upstream 3c93cab
// Windows: this file is the faithful, byte-for-byte flag builder. Prompt text is moved off argv
// afterwards by WindowsPromptDelivery (plan 010); launching is plan 018.

using Cue.Core.Models;

namespace Cue.Core.Agents.Claude;

/// <summary>CLI arguments and environment overrides computed for launching <c>claude</c>.</summary>
public sealed record ClaudeCLILaunchSpec
{
    public ClaudeCLILaunchSpec(
        EquatableArray<string> arguments,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        Arguments = arguments;
        EnvironmentOverrides = environmentOverrides ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public EquatableArray<string> Arguments { get; }

    public IReadOnlyDictionary<string, string> EnvironmentOverrides { get; }

    public bool Equals(ClaudeCLILaunchSpec? other) =>
        other is not null
        && Arguments == other.Arguments
        && EnvironmentOverrides.Count == other.EnvironmentOverrides.Count
        && EnvironmentOverrides.All(kv =>
            other.EnvironmentOverrides.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal));

    public override int GetHashCode() => HashCode.Combine(Arguments, EnvironmentOverrides.Count);
}

/// <summary>
/// Swift <c>extension ClaudeCLIBackend</c>. Windows: <c>partial</c> so plan 018 can add the
/// <see cref="IAgentBackend"/> implementation (Swift <c>ClaudeCLIBackend.swift</c>) as another part.
/// </summary>
public sealed partial class ClaudeCLIBackend
{
    /// <summary>
    /// Built-in Claude Code orchestration/cron/worktree/review tools that live-call workers should
    /// never invoke (e.g. <c>ReportFindings</c> causes a redundant +5-6s trailing synthesis turn).
    /// </summary>
    public static readonly EquatableArray<string> DisallowedOrchestrationTools =
    [
        "ReportFindings",
        "Task",
        "TaskOutput",
        "TaskStop",
        "CronCreate",
        "CronDelete",
        "CronList",
        "ScheduleWakeup",
        "EnterWorktree",
        "ExitWorktree",
        "DesignSync",
        "ListAgents",
        "Monitor",
        "PushNotification",
        "RemoteTrigger",
        "SendMessage",
        "Workflow",
    ];

    /// <summary>
    /// Builds deterministic <c>claude</c> CLI arguments and environment overrides for both one-shot and
    /// persistent <c>stream-json</c> sessions.
    /// </summary>
    public static ClaudeCLILaunchSpec BuildLaunchSpec(
        bool persistent,
        string? model,
        string? effort,
        string systemPrompt,
        bool allowTools,
        bool readOnly,
        bool allowWebSearch,
        string? prompt = null,
        int? maxTurns = null,
        bool? disableThinking = null,
        bool includeMCPServers = true,
        bool includeCloudMCPServers = true,
        bool includeUserSkills = true)
    {
        ArgumentNullException.ThrowIfNull(systemPrompt);
        var args = persistent
            ? new List<string>
            {
                "-p",
                "--input-format", "stream-json",
                "--output-format", "stream-json",
                "--verbose",
                "--no-session-persistence",
            }
            : new List<string>
            {
                "-p",
                "--output-format", "stream-json",
                "--verbose",
                "--no-session-persistence",
            };
        var envOverrides = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!string.IsNullOrEmpty(model))
        {
            args.AddRange(["--model", model]);
        }
        if (!string.IsNullOrEmpty(effort))
        {
            args.AddRange(["--effort", effort]);
        }
        if (maxTurns is { } turns && turns > 0)
        {
            args.AddRange(["--max-turns", turns.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        // Disable extended thinking when requested or automatically on pure-reasoning low-effort
        // turns (prevents Haiku 4.5 / Sonnet from burning 400-1400 hidden thinking tokens before
        // emitting tiny JSON). Both the env var AND `--settings` override are needed when a user's
        // settings file has `alwaysThinkingEnabled: true`.
        var effectiveDisableThinking = disableThinking ?? (!allowTools && (effort is null || effort == "low"));
        if (effectiveDisableThinking)
        {
            args.AddRange(["--settings", """{"alwaysThinkingEnabled":false}"""]);
            envOverrides["MAX_THINKING_TOKENS"] = "0";
        }

        if (!allowTools)
        {
            // Pure reasoning mode: strip all built-in tools, MCPs, slash/skill listings, and
            // coding-agent workspace settings while keeping OAuth subscription auth intact.
            args.AddRange(
            [
                "--tools", "",
                "--strict-mcp-config",
                "--permission-mode", "plan",
                "--disable-slash-commands",
                "--setting-sources", "",
            ]);
            if (systemPrompt.Length > 0)
            {
                args.AddRange(["--system-prompt", systemPrompt]);
            }
        }
        else
        {
            if (!includeMCPServers)
            {
                // Fast local CLI + file + web mode: skip MCP startup/schemas and restrict built-ins
                // via `--tools` so `ReportFindings` and deferred `ToolSearch` are never loaded and
                // `WebSearch` executes directly on Turn 1.
                var builtInTools = new List<string> { "Bash", "Read", "Grep", "Glob" };
                if (!readOnly)
                {
                    builtInTools.AddRange(["Edit", "Write"]);
                }
                if (includeUserSkills)
                {
                    builtInTools.Add("Skill");
                }
                if (allowWebSearch)
                {
                    builtInTools.AddRange(["WebSearch", "WebFetch"]);
                }
                var joined = string.Join(",", builtInTools);
                args.AddRange(
                [
                    "--tools", joined,
                    "--strict-mcp-config",
                    "--permission-mode", "dontAsk",
                    "--allowedTools", joined,
                ]);
                if (!includeUserSkills)
                {
                    args.Add("--disable-slash-commands");
                }
            }
            else
            {
                // MCP-preserving mode: do NOT pass `--tools` here because removing `ToolSearch`
                // while MCP servers are connected disables deferred tool loading and dumps every
                // MCP schema eagerly into the prompt. Instead block non-research built-in tools
                // via `--disallowedTools`.
                var allowed = new List<string> { "Bash", "Read", "Grep", "Glob", "ListMcpResourcesTool", "ReadMcpResourceTool", "mcp__*" };
                var disallowed = new List<string>(DisallowedOrchestrationTools);
                if (readOnly)
                {
                    disallowed.AddRange(["Edit", "Write", "NotebookEdit"]);
                }
                else
                {
                    allowed.AddRange(["Edit", "Write"]);
                }
                if (includeUserSkills)
                {
                    allowed.Add("Skill");
                }
                else
                {
                    disallowed.Add("Skill");
                    args.Add("--disable-slash-commands");
                }
                if (allowWebSearch)
                {
                    allowed.AddRange(["WebSearch", "WebFetch"]);
                }
                else
                {
                    disallowed.AddRange(["WebSearch", "WebFetch"]);
                }
                args.AddRange(
                [
                    "--permission-mode", "dontAsk",
                    "--allowedTools", string.Join(",", allowed),
                    "--disallowedTools", string.Join(",", disallowed),
                ]);
                if (!includeCloudMCPServers)
                {
                    envOverrides["ENABLE_CLAUDEAI_MCP_SERVERS"] = "false";
                }
            }

            if (systemPrompt.Length > 0)
            {
                args.AddRange(["--append-system-prompt", systemPrompt]);
            }
        }

        if (!persistent && prompt is not null)
        {
            args.Add("--");
            args.Add(prompt);
        }

        return new ClaudeCLILaunchSpec(args, envOverrides);
    }
}
