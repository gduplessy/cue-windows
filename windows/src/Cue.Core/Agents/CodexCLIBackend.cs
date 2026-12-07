// Ported from Sources/CueCore/Agents/CodexCLIBackend.swift @ upstream 3c93cab
// Windows: partial port. The pure parts (argument builder extracted from `run`, JSONL parser, status
// extraction) live here; the IAgentBackend implementation (`run`) is plan 018, as another partial part.
// OPEN (spike 004): `--search` is not listed in `codex exec --help` for codex-cli 0.156.0; ported as-is.

using Cue.Core.Agents.Claude;
using Cue.Core.Models;

namespace Cue.Core.Agents;

/// <summary>
/// Runs OpenAI Codex CLI (<c>codex exec --json</c>) using the user's existing logged-in Codex subscription.
/// Enforces <c>--sandbox read-only</c> during live calls and supports <c>--search</c> for live web lookup.
/// </summary>
public sealed partial class CodexCLIBackend
{
    /// <summary>
    /// Windows: extracted verbatim from Swift <c>run</c>. <c>Arguments</c> ends with the combined prompt as the
    /// positional, exactly as upstream builds it; <see cref="WindowsPromptDelivery.ApplyCodex"/> then moves it to stdin.
    /// </summary>
    public static (EquatableArray<string> Arguments, string CombinedPrompt) BuildArguments(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var args = new List<string> { "exec", "--json", "--skip-git-repo-check" };

        if (request.ReadOnly)
        {
            args.AddRange(["--sandbox", "read-only"]);
        }
        else
        {
            args.AddRange(["--sandbox", "workspace-write"]);
        }

        if (!string.IsNullOrEmpty(request.Model))
        {
            args.AddRange(["-m", request.Model]);
        }

        if (request.AllowTools && request.AllowWebSearch)
        {
            args.Add("--search");
        }

        string combinedPrompt;
        if (request.SystemPrompt.Length == 0)
        {
            combinedPrompt = request.Prompt;
        }
        else
        {
            combinedPrompt =
                $"<SYSTEM_INSTRUCTIONS>\n{request.SystemPrompt}\n</SYSTEM_INSTRUCTIONS>\n\n{request.Prompt}";
        }
        args.Add(combinedPrompt);

        return (args, combinedPrompt);
    }

    /// <summary>Parses <c>codex exec --json</c> JSONL events into final agent message text, thread ID, and tool activity.</summary>
    public static (string FinalText, string? ThreadID, EquatableArray<string> ToolActivity) ParseCodexJSONL(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        string? threadID = null;
        var messages = new List<string>();
        var tools = new List<string>();

        foreach (var line in lines)
        {
            if (ClaudeStreamParser.DecodeJSONLine(line) is not var (obj, type))
            {
                continue;
            }

            if (type == "thread.started" && JsonLookup.String(obj, "thread_id") is { } tid)
            {
                threadID = tid;
            }
            else if (type == "item.completed" && JsonLookup.Object(obj, "item") is { } item)
            {
                var itemType = JsonLookup.String(item, "type") ?? "";
                if (itemType == "agent_message" && JsonLookup.String(item, "text") is { Length: > 0 } text)
                {
                    messages.Add(text);
                }
                else if (itemType == "command_execution" && JsonLookup.String(item, "command") is { } cmd)
                {
                    tools.Add($"cmd: {SwiftText.PrefixCharacters(cmd, 40)}");
                }
                else if (itemType == "mcp_tool_call" && JsonLookup.String(item, "tool") is { } tool)
                {
                    tools.Add(tool);
                }
            }
        }

        var finalText = SwiftText.TrimWhitespaceAndNewlines(messages.Count > 0 ? messages[^1] : "");
        return (finalText, threadID, tools);
    }

    /// <summary>Swift <c>private static func extractStatus(from:)</c>; used by plan 018's <c>RunAsync</c>.</summary>
    internal static string? ExtractStatus(string line)
    {
        if (ClaudeStreamParser.DecodeJSONLine(line) is not var (obj, type)
            || type != "item.started"
            || JsonLookup.Object(obj, "item") is not { } item)
        {
            return null;
        }

        var itemType = JsonLookup.String(item, "type") ?? "";
        if (itemType == "command_execution")
        {
            return "Searching local tools…";
        }
        else if (itemType == "web_search")
        {
            return "Searching web…";
        }
        else if (itemType == "mcp_tool_call" && JsonLookup.String(item, "tool") is { } tool)
        {
            return $"Using {tool}…";
        }
        return null;
    }
}
