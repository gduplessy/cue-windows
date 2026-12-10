// Ported from macos/Tests/CueCoreTests/LaunchSpecAndBackendsTests.swift @ upstream 3c93cab
// Plan 010: Swift tests at lines 8, 31, 47 and 60 (stream parsers and launch specs). Kept in a separate
// partial file so the CueLogger tests (plan 008) and process-registry test (plan 018) merge cleanly.

using Cue.Core.Agents;
using Cue.Core.Agents.Claude;

namespace Cue.Core.Tests;

public partial class LaunchSpecAndBackendsTests
{
    [Fact(DisplayName = "Claude stream-json parser extracts result, session ID, tools, and speed telemetry")]
    public void ClaudeStreamParser()
    {
        string[] lines =
        [
            """{"type":"system","subtype":"init","session_id":"sess-123"}""",
            """{"type":"assistant","session_id":"sess-123","message":{"model":"claude-haiku-4-5","content":[{"type":"tool_use","id":"t1","name":"Read"},{"type":"text","text":"Working..."}]}}""",
            """{"type":"user","session_id":"sess-123","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","is_error":true,"content":"exitCode 4: missing db"}]}}""",
            """{"type":"result","session_id":"sess-123","duration_api_ms":1120,"ttft_ms":430,"num_turns":2,"usage":{"input_tokens":12,"cache_read_input_tokens":8100,"cache_creation_input_tokens":200,"output_tokens":45},"permission_denials":[{"tool_name":"Bash","tool_input":{"command":"cal-cli list"}}],"result":"{\"should_speak\":false,\"tip\":null,\"research_requests\":[]}"}""",
        ];
        var parsed = ClaudeCLIBackend.ParseStreamJSONLines(lines);
        Assert.Equal("sess-123", parsed.SessionID);
        Assert.Equal(["Read"], parsed.ToolActivity);
        Assert.Contains("should_speak", parsed.FinalText, StringComparison.Ordinal);
        Assert.Equal(1120, parsed.Telemetry.ApiMs);
        Assert.Equal(430, parsed.Telemetry.TtftMs);
        Assert.Equal(2, parsed.Telemetry.NumTurns);
        Assert.Equal(8100, parsed.Telemetry.CacheReadTokens);
        Assert.Single(parsed.Telemetry.ToolErrors);
        Assert.Single(parsed.Telemetry.PermissionDenials);
        Assert.Null(parsed.Telemetry.ResultSubtype);
        Assert.False(parsed.Telemetry.HitMaxTurns);
        Assert.DoesNotContain("MAX_TURNS", parsed.Telemetry.CompactLogSummary, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Claude stream-json parser detects error_max_turns subtype and flags MAX_TURNS in compactLogSummary")]
    public void ClaudeStreamParserMaxTurnsSubtype()
    {
        string[] lines =
        [
            """{"type":"system","subtype":"init","session_id":"sess-max-1"}""",
            """{"type":"assistant","session_id":"sess-max-1","message":{"model":"claude-sonnet-4-5","content":[{"type":"tool_use","id":"t1","name":"Read"}]}}""",
            """{"type":"result","subtype":"error_max_turns","session_id":"sess-max-1","duration_api_ms":3420,"ttft_ms":510,"num_turns":10,"usage":{"input_tokens":20,"cache_read_input_tokens":12400,"cache_creation_input_tokens":150,"output_tokens":90}}""",
        ];
        var parsed = ClaudeCLIBackend.ParseStreamJSONLines(lines);
        Assert.Equal("sess-max-1", parsed.SessionID);
        Assert.Equal(10, parsed.Telemetry.NumTurns);
        Assert.Equal("error_max_turns", parsed.Telemetry.ResultSubtype);
        Assert.True(parsed.Telemetry.HitMaxTurns);
        Assert.Contains("MAX_TURNS", parsed.Telemetry.CompactLogSummary, StringComparison.Ordinal);
        Assert.EndsWith(" MAX_TURNS", parsed.Telemetry.CompactLogSummary, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Codex JSONL parser extracts thread ID, tool activity, and final agent message")]
    public void CodexJSONLParser()
    {
        string[] lines =
        [
            """{"type":"thread.started","thread_id":"thread-abc"}""",
            """{"type":"item.completed","item":{"id":"item_1","type":"command_execution","command":"rg pricing docs/"}}""",
            """{"type":"item.completed","item":{"id":"item_2","type":"agent_message","text":"{\"found\":true,\"title\":\"Pricing\",\"bullets\":[\"$49/mo\"],\"context_fact\":\"Standard tier is $49/mo\"}"}}""",
        ];
        var parsed = CodexCLIBackend.ParseCodexJSONL(lines);
        Assert.Equal("thread-abc", parsed.ThreadID);
        Assert.Single(parsed.ToolActivity);
        Assert.Contains("$49/mo", parsed.FinalText, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "ClaudeCLIBackend.buildLaunchSpec configures fast no-tools coach/preemptor, MCP-preserving worker, strict no-MCP worker, and post-call sync")]
    public void ClaudeCLILaunchSpecs()
    {
        static string? FlagValue(string flag, IReadOnlyList<string> args)
        {
            var idx = args.ToList().IndexOf(flag);
            return idx < 0 || idx + 1 >= args.Count ? null : args[idx + 1];
        }

        // (a) No-tools fast persistent coach / one-shot preemptor
        var coachSpec = ClaudeCLIBackend.BuildLaunchSpec(
            persistent: true,
            model: "claude-haiku-4-5",
            effort: "low",
            systemPrompt: "Fast coach system",
            allowTools: false,
            readOnly: true,
            allowWebSearch: false,
            maxTurns: 1,
            disableThinking: true,
            includeMCPServers: false,
            includeCloudMCPServers: false,
            includeUserSkills: false);
        Assert.Equal("0", coachSpec.EnvironmentOverrides.GetValueOrDefault("MAX_THINKING_TOKENS"));
        Assert.Equal("""{"alwaysThinkingEnabled":false}""", FlagValue("--settings", coachSpec.Arguments));
        Assert.Equal("Fast coach system", FlagValue("--system-prompt", coachSpec.Arguments));
        Assert.DoesNotContain("--append-system-prompt", coachSpec.Arguments);
        Assert.Contains("--disable-slash-commands", coachSpec.Arguments);
        Assert.Equal("", FlagValue("--setting-sources", coachSpec.Arguments));
        Assert.Equal("1", FlagValue("--max-turns", coachSpec.Arguments));
        Assert.Equal("", FlagValue("--tools", coachSpec.Arguments));
        Assert.Contains("--strict-mcp-config", coachSpec.Arguments);
        Assert.Equal("stream-json", FlagValue("--input-format", coachSpec.Arguments));
        Assert.DoesNotContain("--", coachSpec.Arguments);

        var preemptorSpec = ClaudeCLIBackend.BuildLaunchSpec(
            persistent: false,
            model: "claude-haiku-4-5",
            effort: "low",
            systemPrompt: "Preemptor system",
            prompt: "Predict next questions",
            allowTools: false,
            readOnly: true,
            allowWebSearch: false,
            maxTurns: 1,
            disableThinking: true,
            includeMCPServers: false,
            includeCloudMCPServers: false,
            includeUserSkills: false);
        Assert.Equal("0", preemptorSpec.EnvironmentOverrides.GetValueOrDefault("MAX_THINKING_TOKENS"));
        Assert.Equal("1", FlagValue("--max-turns", preemptorSpec.Arguments));
        Assert.Equal(["--", "Predict next questions"], preemptorSpec.Arguments.TakeLast(2));

        // (b) MCP-preserving research worker (local MCPs kept, cloud MCPs disabled, ReportFindings blocked, NO --tools)
        var mcpWorkerSpec = ClaudeCLIBackend.BuildLaunchSpec(
            persistent: false,
            model: "sonnet",
            effort: "low",
            systemPrompt: "Research system",
            prompt: "Look up Northwind pricing",
            allowTools: true,
            readOnly: true,
            allowWebSearch: true,
            maxTurns: 6,
            disableThinking: true,
            includeMCPServers: true,
            includeCloudMCPServers: false,
            includeUserSkills: true);
        Assert.Equal("false", mcpWorkerSpec.EnvironmentOverrides.GetValueOrDefault("ENABLE_CLAUDEAI_MCP_SERVERS"));
        Assert.Equal("0", mcpWorkerSpec.EnvironmentOverrides.GetValueOrDefault("MAX_THINKING_TOKENS"));
        Assert.DoesNotContain("--tools", mcpWorkerSpec.Arguments);
        Assert.DoesNotContain("--strict-mcp-config", mcpWorkerSpec.Arguments);
        Assert.Equal("6", FlagValue("--max-turns", mcpWorkerSpec.Arguments));
        Assert.Equal("Research system", FlagValue("--append-system-prompt", mcpWorkerSpec.Arguments));
        var disallowed = FlagValue("--disallowedTools", mcpWorkerSpec.Arguments) ?? "";
        Assert.Contains("ReportFindings", disallowed, StringComparison.Ordinal);
        Assert.Contains("Edit", disallowed, StringComparison.Ordinal);
        Assert.Contains("Write", disallowed, StringComparison.Ordinal);
        var allowed = FlagValue("--allowedTools", mcpWorkerSpec.Arguments) ?? "";
        Assert.Contains("mcp__*", allowed, StringComparison.Ordinal);
        Assert.Contains("Skill", allowed, StringComparison.Ordinal);
        Assert.Contains("WebSearch", allowed, StringComparison.Ordinal);

        // (c) Strict no-MCP research worker
        var strictNoMCPSpec = ClaudeCLIBackend.BuildLaunchSpec(
            persistent: false,
            model: "sonnet",
            effort: "low",
            systemPrompt: "Fast local worker",
            prompt: "Search repo",
            allowTools: true,
            readOnly: true,
            allowWebSearch: true,
            maxTurns: 6,
            disableThinking: true,
            includeMCPServers: false,
            includeCloudMCPServers: false,
            includeUserSkills: false);
        Assert.Contains("--strict-mcp-config", strictNoMCPSpec.Arguments);
        Assert.Contains("--disable-slash-commands", strictNoMCPSpec.Arguments);
        Assert.Null(strictNoMCPSpec.EnvironmentOverrides.GetValueOrDefault("ENABLE_CLAUDEAI_MCP_SERVERS"));
        var strictTools = FlagValue("--tools", strictNoMCPSpec.Arguments) ?? "";
        Assert.Equal("Bash,Read,Grep,Glob,WebSearch,WebFetch", strictTools);
        Assert.DoesNotContain("ReportFindings", strictTools, StringComparison.Ordinal);

        // (d) Post-call sync preserves full tools, skills, cloud/local MCPs, and thinking
        var postCallSyncSpec = ClaudeCLIBackend.BuildLaunchSpec(
            persistent: false,
            model: "sonnet",
            effort: "medium",
            systemPrompt: "Sync system",
            prompt: "Sync notes",
            allowTools: true,
            readOnly: false,
            allowWebSearch: false,
            disableThinking: false,
            includeMCPServers: true,
            includeCloudMCPServers: true,
            includeUserSkills: true);
        Assert.Empty(postCallSyncSpec.EnvironmentOverrides);
        Assert.DoesNotContain("--settings", postCallSyncSpec.Arguments);
        var syncAllowed = FlagValue("--allowedTools", postCallSyncSpec.Arguments) ?? "";
        Assert.Contains("Edit", syncAllowed, StringComparison.Ordinal);
        Assert.Contains("Write", syncAllowed, StringComparison.Ordinal);
        Assert.Contains("Skill", syncAllowed, StringComparison.Ordinal);
        var syncDisallowed = FlagValue("--disallowedTools", postCallSyncSpec.Arguments) ?? "";
        Assert.Contains("WebSearch", syncDisallowed, StringComparison.Ordinal);
    }
}
