// Ported from macos/Sources/CueCore/Agents/CodexCLIBackend.swift @ upstream 3c93cab
// Windows: the prompt goes to stdin (WindowsPromptDelivery.ApplyCodex) and the environment is not scrubbed.
// `turn.failed` / top-level `error` events raise AgentBackendError.TurnFailed so their text reaches the user
// (upstream reports only exit status and stderr, where Codex does not print them).
// OPEN (spike 004): `--search` is not listed in `codex exec --help` for codex-cli 0.156.0; ported as-is.

using System.Globalization;
using Cue.Core.Agents.Claude;
using Cue.Core.Models;

namespace Cue.Core.Agents;

/// <summary>
/// Runs OpenAI Codex CLI (<c>codex exec --json</c>) using the user's existing logged-in Codex subscription.
/// Enforces <c>--sandbox read-only</c> during live calls and supports <c>--search</c> for live web lookup.
/// </summary>
public sealed class CodexCLIBackend : IAgentBackend
{
    private readonly CliHost _host;
    private readonly string _cliPathOverride;

    public CodexCLIBackend(CliHost host, string cliPathOverride = "")
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _cliPathOverride = cliPathOverride;
    }

    public string Name => "Codex CLI";

    public async Task<AgentRunResponse> RunAsync(
        AgentRunRequest request,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cli = _host.RequireCli("codex", _cliPathOverride);
        var logger = _host.Logger;
        var role = request.Role.RawValue;

        var (arguments, combinedPrompt) = BuildArguments(request);
        var restrict = WindowsToolPolicy.RestrictsCodex(request.AllowTools, request.ReadOnly, _host.ToolAccess());
        var plan = WindowsPromptDelivery.ApplyCodex(
            WindowsToolPolicy.AdjustCodex(arguments, restrict), combinedPrompt);
        var startedAt = _host.TimeProvider.GetUtcNow();
        var restrictedWorkspace = restrict
            ? WindowsToolPolicy.EmptyWorkspace(_host.PromptTempDirectory)
            : null;
        var workingDirectory = restrictedWorkspace ?? request.WorkingDirectory;

        SubprocessResult output;
        try
        {
            output = await SubprocessRunner.RunAsync(
                _host.Launcher,
                new ProcessLaunchSpec
                {
                    Executable = cli.Executable,
                    PrefixArgs = cli.PrefixArgs,
                    Arguments = plan.Arguments,
                    WorkingDirectory = workingDirectory,
                    RequireWorkingDirectory = restrictedWorkspace is not null,
                },
                request.TimeoutSeconds,
                onLine: line =>
                {
                    if (ExtractStatus(line) is { } status)
                    {
                        onStatus?.Invoke(status);
                    }
                },
                stdinPayload: plan.StdinPayload,
                registry: _host.Registry,
                timeProvider: _host.TimeProvider,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            WindowsToolPolicy.CleanupWorkspace(restrictedWorkspace);
        }

        if (output.StdoutTruncated || output.StderrTruncated)
        {
            logger.Warn(
                "codex",
                $"[{role}] Output capped (stdoutTruncated={(output.StdoutTruncated ? "true" : "false")}, stderrTruncated={(output.StderrTruncated ? "true" : "false")})");
        }

        var parsed = ParseCodexJSONL(output.StdoutLines);
        var durationMs = (int)(_host.TimeProvider.GetUtcNow() - startedAt).TotalMilliseconds;

        logger.Info("codex", $"[{role}] wall={durationMs}ms tools={parsed.ToolActivity.Count}");

        if (logger.IsLLMTraceEnabled)
        {
            var traceMeta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["exit_code"] = output.ExitCode.ToString(CultureInfo.InvariantCulture),
                ["tools"] = parsed.ToolActivity.Count.ToString(CultureInfo.InvariantCulture),
            };
            if (parsed.ThreadID is { } threadID)
            {
                traceMeta["thread_id"] = threadID;
            }
            if (output.ExitCode != 0 && output.Stderr.Length > 0)
            {
                traceMeta["stderr"] = SwiftText.PrefixCharacters(output.Stderr, 1_000);
            }
            logger.RecordLLMExchange(
                role: role,
                backend: "codex",
                model: request.Model ?? "",
                systemPrompt: request.SystemPrompt,
                prompt: request.Prompt,
                response: parsed.FinalText,
                durationMs: durationMs,
                metadata: traceMeta);
        }

        if (FailureText(output.StdoutLines) is { } failure)
        {
            logger.Error("codex", $"[{role}] turn failed: {SwiftText.PrefixCharacters(failure, 240)}");
            throw new AgentBackendError.TurnFailed(failure);
        }
        if (output.ExitCode != 0 && parsed.FinalText.Length == 0)
        {
            logger.Error("codex", $"[{role}] exit={output.ExitCode} stderr={SwiftText.PrefixCharacters(output.Stderr, 240)}");
            throw new AgentBackendError.NonZeroExit(output.ExitCode, output.Stderr);
        }
        if (parsed.FinalText.Length == 0)
        {
            throw new AgentBackendError.EmptyOutput();
        }

        return new AgentRunResponse(
            text: parsed.FinalText,
            backendName: Name,
            sessionID: parsed.ThreadID,
            toolActivity: parsed.ToolActivity,
            durationMs: durationMs);
    }

    /// <summary>
    /// Windows addition: the message of a <c>turn.failed</c> event, or of a top-level <c>error</c> event when no turn
    /// completed (reconnect notices are also <c>error</c> events). Failed items and stderr noise are not fatal.
    /// </summary>
    private static string? FailureText(IReadOnlyList<string> lines)
    {
        string? turnFailed = null;
        string? error = null;
        var completed = false;
        foreach (var line in lines)
        {
            if (ClaudeStreamParser.DecodeJSONLine(line) is not var (obj, type))
            {
                continue;
            }
            if (type == "turn.failed")
            {
                turnFailed = (JsonLookup.Object(obj, "error") is { } detail ? JsonLookup.String(detail, "message") : null)
                    ?? "Codex turn failed";
            }
            else if (type == "error")
            {
                error = JsonLookup.String(obj, "message") ?? "Codex error";
            }
            else if (type == "turn.completed")
            {
                completed = true;
            }
        }
        return turnFailed ?? (completed ? null : error);
    }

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

    private static string? ExtractStatus(string line)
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
