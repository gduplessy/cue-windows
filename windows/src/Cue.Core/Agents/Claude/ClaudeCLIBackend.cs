// Ported from macos/Sources/CueCore/Agents/Claude/ClaudeCLIBackend.swift @ upstream 3c93cab
// Windows: prompts leave argv through WindowsPromptDelivery, the environment is scrubbed of hosting-session
// variables, and a `result` with `is_error: true` raises AgentBackendError.TurnFailed instead of being returned
// as an answer (upstream returns its text; on Windows the usual cause is an expired login).

using System.Globalization;
using System.Text.Json;
using Cue.Core.Logging;
using Cue.Core.Models;

namespace Cue.Core.Agents.Claude;

/// <summary>
/// Runs Claude Code CLI (<c>claude</c>) headlessly via <c>--output-format stream-json</c>
/// using the user's existing logged-in Claude subscription (no API key required).
/// Supports persistent <c>--input-format stream-json</c> sessions (<see cref="ClaudePersistentSession"/>) for
/// low-latency cached coaching as well as parallel isolated worker invocations for deep research.
/// </summary>
public sealed partial class ClaudeCLIBackend : IAgentBackend
{
    private readonly CliHost _host;
    private readonly string _cliPathOverride;

    public ClaudeCLIBackend(CliHost host, string cliPathOverride = "")
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _cliPathOverride = cliPathOverride;
    }

    public string Name => "Claude Code";

    public async Task<AgentRunResponse> RunAsync(
        AgentRunRequest request,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cli = _host.RequireCli("claude", _cliPathOverride);
        var logger = _host.Logger;
        var role = request.Role.RawValue;

        var spec = BuildLaunchSpec(
            persistent: false,
            model: request.Model,
            effort: request.Effort,
            systemPrompt: request.SystemPrompt,
            prompt: request.Prompt,
            allowTools: request.AllowTools,
            readOnly: request.ReadOnly,
            allowWebSearch: request.AllowWebSearch,
            maxTurns: request.MaxTurns,
            disableThinking: request.DisableThinking,
            includeMCPServers: request.IncludeMCPServers,
            includeCloudMCPServers: request.IncludeCloudMCPServers,
            includeUserSkills: request.IncludeUserSkills);

        var startedAt = _host.TimeProvider.GetUtcNow();
        var toolTracker = new ClaudeToolCallTracker(role, logger);
        var (launch, plan) = PrepareLaunch(
            _host, cli, spec, request.WorkingDirectory,
            request.AllowTools, request.ReadOnly, request.AllowWebSearch);
        SubprocessResult output;
        try
        {
            output = await SubprocessRunner.RunAsync(
                _host.Launcher,
                launch,
                request.TimeoutSeconds,
                onLine: line =>
                {
                    if (toolTracker.ObserveLine(line) is { } status)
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
            DeleteTempFiles(plan.TempFiles, logger);
            if (launch.RequireWorkingDirectory)
            {
                WindowsToolPolicy.CleanupWorkspace(launch.WorkingDirectory);
            }
        }

        if (output.StdoutTruncated || output.StderrTruncated)
        {
            logger.Warn(
                "claude",
                $"[{role}] Output capped (stdoutTruncated={Flag(output.StdoutTruncated)}, stderrTruncated={Flag(output.StderrTruncated)})");
        }

        var parsed = ParseStreamJSONLines(output.StdoutLines);
        var durationMs = (int)(_host.TimeProvider.GetUtcNow() - startedAt).TotalMilliseconds;

        if (!parsed.Telemetry.PermissionDenials.IsEmpty)
        {
            logger.Warn("claude", $"[{role}] Permission denials: {string.Join(" | ", parsed.Telemetry.PermissionDenials)}");
        }
        if (parsed.Telemetry.HitMaxTurns)
        {
            logger.Warn("claude", $"[{role}] Hit --max-turns limit before emitting final output (turns={parsed.Telemetry.NumTurns})");
        }
        logger.Info("claude", $"[{role}] wall={durationMs}ms {parsed.Telemetry.CompactLogSummary}");
        var metricFields = MetricFields(parsed.Telemetry, parsed.Telemetry.ModelName ?? "");
        logger.RecordMetric(
            stage: $"claude.{role}",
            durationMs: durationMs,
            toolErrors: parsed.Telemetry.ToolErrors.Count,
            permissionDenials: parsed.Telemetry.PermissionDenials.Count,
            fields: metricFields);

        if (!request.SuppressTrace && logger.IsLLMTraceEnabled)
        {
            var traceMeta = new Dictionary<string, string>(metricFields, StringComparer.Ordinal)
            {
                ["exit_code"] = output.ExitCode.ToString(CultureInfo.InvariantCulture),
            };
            if (!parsed.Telemetry.PermissionDenials.IsEmpty)
            {
                traceMeta["permission_denials"] = string.Join(" | ", parsed.Telemetry.PermissionDenials);
            }
            if (output.ExitCode != 0 && output.Stderr.Length > 0)
            {
                traceMeta["stderr"] = SwiftText.PrefixCharacters(output.Stderr, 1_000);
            }
            logger.RecordLLMExchange(
                role: role,
                backend: "claude",
                model: parsed.Telemetry.ModelName ?? request.Model ?? "",
                systemPrompt: request.SystemPrompt,
                prompt: request.Prompt,
                response: parsed.FinalText,
                durationMs: durationMs,
                toolCalls: toolTracker.SnapshotTraceEntries(),
                metadata: traceMeta);
        }

        if (output.StdoutLines.Select(FailedTurnText).LastOrDefault(text => text is not null) is { } failure)
        {
            logger.Error("claude", $"[{role}] turn failed: {SwiftText.PrefixCharacters(failure, 240)}");
            throw new AgentBackendError.TurnFailed(failure);
        }
        if (output.ExitCode != 0 && parsed.FinalText.Length == 0)
        {
            logger.Error("claude", $"[{role}] exit={output.ExitCode} stderr={SwiftText.PrefixCharacters(output.Stderr, 240)}");
            throw new AgentBackendError.NonZeroExit(output.ExitCode, output.Stderr);
        }
        if (parsed.FinalText.Length == 0)
        {
            throw new AgentBackendError.EmptyOutput();
        }

        return new AgentRunResponse(
            text: parsed.FinalText,
            backendName: Name,
            sessionID: parsed.SessionID,
            toolActivity: parsed.ToolActivity,
            durationMs: durationMs,
            telemetry: parsed.Telemetry);
    }

    /// <summary>
    /// Windows: the one place a Claude launch is assembled. Applies the tool-access limits (plan 026), moves prompts off argv, then layers the environment:
    /// scrub, then the configured Git bash, then the launch spec's own overrides. The caller deletes
    /// <see cref="LaunchPlan.TempFiles"/>; they are already deleted when this throws.
    /// </summary>
    internal static (ProcessLaunchSpec Launch, LaunchPlan Plan) PrepareLaunch(
        CliHost host,
        ResolvedCli cli,
        ClaudeCLILaunchSpec spec,
        string workingDirectory,
        bool allowTools,
        bool readOnly,
        bool allowWebSearch)
    {
        string? restrictedWorkspace = null;
        if (WindowsToolPolicy.RestrictsClaude(allowTools, readOnly))
        {
            var policy = host.ToolAccess();
            spec = WindowsToolPolicy.RestrictClaude(spec, policy, allowWebSearch);
            if (!policy.AllowShell)
            {
                restrictedWorkspace = WindowsToolPolicy.EmptyWorkspace(host.PromptTempDirectory);
                workingDirectory = restrictedWorkspace;
            }
        }

        LaunchPlan plan;
        try
        {
            plan = WindowsPromptDelivery.Apply(spec, host.PromptTempDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WindowsToolPolicy.CleanupWorkspace(restrictedWorkspace);
            throw new AgentBackendError.ProcessLaunchFailed($"could not write the system prompt file: {ex.Message}");
        }
        catch
        {
            WindowsToolPolicy.CleanupWorkspace(restrictedWorkspace);
            throw;
        }

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in CliEnvironment.ClaudeScrubOverrides(host.ParentEnvironment()))
        {
            env[name] = value;
        }
        if (!string.IsNullOrWhiteSpace(host.GitBashPath))
        {
            env["CLAUDE_CODE_GIT_BASH_PATH"] = host.GitBashPath;
        }
        foreach (var (name, value) in plan.Env)
        {
            env[name] = value;
        }

        var launch = new ProcessLaunchSpec
        {
            Executable = cli.Executable,
            PrefixArgs = cli.PrefixArgs,
            Arguments = plan.Arguments,
            EnvironmentOverrides = env,
            WorkingDirectory = workingDirectory,
            RequireWorkingDirectory = restrictedWorkspace is not null,
        };
        return (launch, plan);
    }

    /// <summary>Deletion failures are logged, not thrown.</summary>
    internal static void DeleteTempFiles(IReadOnlyList<string> files, CueLogger logger)
    {
        foreach (var file in files)
        {
            try
            {
                File.Delete(file);
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.Warn("claude", $"could not delete prompt file {file}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// The error text of a failed <c>result</c> event, else <c>null</c>. <c>error_max_turns</c> keeps the upstream
    /// behaviour (partial assistant text is still used).
    /// </summary>
    internal static string? FailedTurnText(string line)
    {
        if (ClaudeStreamParser.DecodeJSONLine(line) is not var (obj, type)
            || type != "result"
            || JsonLookup.Bool(obj, "is_error") != true
            || JsonLookup.String(obj, "subtype") == "error_max_turns")
        {
            return null;
        }
        if (JsonLookup.String(obj, "result") is { } rawResult)
        {
            var trimmed = SwiftText.TrimWhitespaceAndNewlines(rawResult);
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }
        if (obj.TryGetProperty("errors", out var errorsProp) && errorsProp.ValueKind == JsonValueKind.Array)
        {
            var entries = new List<string>();
            foreach (var item in errorsProp.EnumerateArray())
            {
                var entry = item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Object => JsonLookup.String(item, "message") ?? item.GetRawText(),
                    _ => null,
                };
                if (entry is not null)
                {
                    var trimmed = SwiftText.TrimWhitespaceAndNewlines(entry);
                    if (trimmed.Length > 0)
                    {
                        entries.Add(trimmed);
                    }
                }
            }
            if (entries.Count > 0)
            {
                return string.Join("; ", entries);
            }
        }
        return "CLI turn returned is_error with no detail";
    }

    internal static Dictionary<string, string> MetricFields(AgentTelemetry telemetry, string model)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["model"] = model,
            ["ttft_ms"] = telemetry.TtftMs?.ToString(CultureInfo.InvariantCulture) ?? "",
            ["api_ms"] = telemetry.ApiMs?.ToString(CultureInfo.InvariantCulture) ?? "",
            ["turns"] = telemetry.NumTurns.ToString(CultureInfo.InvariantCulture),
            ["cache_read"] = telemetry.CacheReadTokens.ToString(CultureInfo.InvariantCulture),
            ["cache_write"] = telemetry.CacheCreationTokens.ToString(CultureInfo.InvariantCulture),
        };
        if (telemetry.HitMaxTurns)
        {
            fields["hit_max_turns"] = "true";
        }
        return fields;
    }

    private static string Flag(bool value) => value ? "true" : "false";
}
