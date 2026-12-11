// Windows-only (plan 018; windows/spikes/CliSpike/FINDINGS.md). The system-prompt file flags Cue depends on are
// hidden from `claude --help`, so support is probed rather than inferred from the version string. Each probe
// fails before the auth step and costs no tokens.

using Cue.Core.Agents;

namespace Cue.Platform.Windows.Processes;

public sealed class WindowsCliProbe : ICliProbe
{
    private const double TimeoutSeconds = 15;
    private const string ClaudeRequirement = "Claude Code ≥ 2.1.299 with --restricted required";
    private const string CodexRequirement = "codex-cli with stdin and --ignore-user-config required";

    private readonly CliHost _host;

    public WindowsCliProbe(CliHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
    }

    public async Task<CliProbeResult> ProbeClaudeAsync(ResolvedCli claude, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claude);
        var scrub = CliEnvironment.ClaudeScrubOverrides(_host.ParentEnvironment());
        var missing = Path.Combine(Path.GetTempPath(), $"cue-probe-{Guid.NewGuid():N}.txt");

        var version = FirstLine(await RunAsync(claude, ["--version"], scrub, cancellationToken).ConfigureAwait(false));
        var system = await RunAsync(claude, ["--restricted", "--system-prompt-file", missing], scrub, cancellationToken).ConfigureAwait(false);
        var append = await RunAsync(claude, ["--append-system-prompt-file", missing], scrub, cancellationToken).ConfigureAwait(false);

        var supported = system.Contains("System prompt file not found", StringComparison.Ordinal)
            && append.Contains("Append system prompt file not found", StringComparison.Ordinal);
        return new CliProbeResult(
            supported,
            version,
            supported ? "system prompt file and restricted mode flags available" : ClaudeRequirement);
    }

    public async Task<CliProbeResult> ProbeCodexAsync(ResolvedCli codex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(codex);
        var none = new Dictionary<string, string?>();
        var version = FirstLine(await RunAsync(codex, ["--version"], none, cancellationToken).ConfigureAwait(false));
        var help = await RunAsync(codex, ["exec", "--help"], none, cancellationToken).ConfigureAwait(false);

        var supported = help.Contains("read from stdin", StringComparison.Ordinal)
            && help.Contains("--ignore-user-config", StringComparison.Ordinal);
        return new CliProbeResult(
            supported,
            version,
            supported ? "prompt on stdin and --ignore-user-config available" : CodexRequirement);
    }

    public string? FindGitBash(string? configuredPath = null)
    {
        var parent = _host.ParentEnvironment();
        parent.TryGetValue("CLAUDE_CODE_GIT_BASH_PATH", out var fromEnvironment);
        string?[] candidates =
        [
            configuredPath ?? _host.GitBashPath,
            fromEnvironment,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe"),
        ];
        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    }

    /// <summary>Stdout and stderr of one short run; empty when it cannot be launched or times out.</summary>
    private async Task<string> RunAsync(
        ResolvedCli cli,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await SubprocessRunner.RunAsync(
                _host.Launcher,
                new ProcessLaunchSpec
                {
                    Executable = cli.Executable,
                    PrefixArgs = cli.PrefixArgs,
                    Arguments = arguments,
                    EnvironmentOverrides = environment,
                    WorkingDirectory = Path.GetTempPath(),
                },
                TimeoutSeconds,
                onLine: _ => { },
                registry: _host.Registry,
                timeProvider: _host.TimeProvider,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return string.Join("\n", result.StdoutLines) + "\n" + result.Stderr;
        }
        catch (AgentBackendError ex)
        {
            _host.Logger.Warn("readiness", $"probe {string.Join(' ', arguments.Take(1))} failed: {ex.Message}");
            return "";
        }
    }

    private static string? FirstLine(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
}
