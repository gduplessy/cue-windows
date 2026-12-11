// Ported from macos/Sources/CueCore/Agents/AgentBackend.swift @ upstream 3c93cab
// Covers Swift `enum CLIEnvironment`. Windows: executable lookup is injected (ICliLocator, implemented in
// Cue.Platform.Windows). `enrichedEnvironment()` is not ported: it repairs the PATH of Finder-launched macOS
// apps, and Windows processes already inherit the user's PATH. Env scrub, auth-failure detection and
// capability probes are Windows additions (windows/spikes/CliSpike/FINDINGS.md, plan 004).

using System.Collections;
using Cue.Core.Logging;
using Cue.Core.Models;

namespace Cue.Core.Agents;

/// <summary>What to actually start for a CLI: an executable plus leading arguments (e.g. <c>node.exe</c> + <c>cli.js</c>).</summary>
/// <param name="Executable">Native executable handed to the process launcher.</param>
/// <param name="PrefixArgs">Arguments that precede the CLI's own (empty for a native executable).</param>
/// <param name="InstalledPath">The file the user installed: the executable itself, or the npm shim that was unwrapped.</param>
public sealed record ResolvedCli(string Executable, EquatableArray<string> PrefixArgs, string InstalledPath);

/// <summary>Finds installed CLIs. Windows seam for Swift's PATH walk in <c>resolveExecutable</c>.</summary>
public interface ICliLocator
{
    /// <summary>Returns how to launch <paramref name="name"/>, preferring <paramref name="overridePath"/>; <c>null</c> when not found.</summary>
    ResolvedCli? Resolve(string name, string overridePath = "");
}

/// <summary>Result of a capability probe. <paramref name="Version"/> is informational only; <paramref name="Supported"/> decides.</summary>
public sealed record CliProbeResult(bool Supported, string? Version, string Detail);

/// <summary>Capability probes against installed CLIs (implemented in <c>Cue.Platform.Windows</c>).</summary>
public interface ICliProbe
{
    Task<CliProbeResult> ProbeClaudeAsync(ResolvedCli claude, CancellationToken cancellationToken = default);

    Task<CliProbeResult> ProbeCodexAsync(ResolvedCli codex, CancellationToken cancellationToken = default);

    /// <summary>Git for Windows <c>bash.exe</c>, or <c>null</c>. Recommended, never required.</summary>
    string? FindGitBash(string? configuredPath = null);
}

/// <summary>Installation plus capability snapshot for System Readiness (plan 021). Probes are <c>null</c> for missing CLIs.</summary>
public sealed record CliReadinessReport(
    CLIInstallationStatus Installation,
    CliProbeResult? Claude,
    CliProbeResult? Codex,
    string? GitBashPath);

/// <summary>Everything the CLI backends need from the host process. Windows-only composition record.</summary>
public sealed record CliHost(IProcessLauncher Launcher, ICliLocator Locator)
{
    public ManagedProcessRegistry Registry { get; init; } = ManagedProcessRegistry.Shared;

    public CueLogger Logger { get; init; } = CueLogger.Shared;

    /// <summary>Where system-prompt files are written before a Claude launch.</summary>
    public string PromptTempDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "Cue", "prompts");

    /// <summary>Windows: what restricted agents may use, read at each launch. Locked unless the app says otherwise.</summary>
    public Func<ToolAccessPolicy> ToolAccess { get; init; } = () => ToolAccessPolicy.Locked;

    /// <summary>A non-standard Git <c>bash.exe</c> chosen by the user. <c>null</c> lets Claude Code find Git itself.</summary>
    public string? GitBashPath { get; init; }

    /// <summary>The environment the child inherits, read at each launch to compute the Claude scrub.</summary>
    public Func<IReadOnlyDictionary<string, string>> ParentEnvironment { get; init; } = CliEnvironment.CurrentEnvironment;

    /// <summary>Drives turn and process timeouts.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal ResolvedCli RequireCli(string name, string overridePath) =>
        Locator.Resolve(name, overridePath) ?? throw new AgentBackendError.CliNotFound(name);
}

public sealed class CliEnvironment
{
    private const string GitBashPathVariable = "CLAUDE_CODE_GIT_BASH_PATH";

    private static readonly string[] ScrubbedNames = ["CLAUDECODE", "CLAUDE_PID", "CLAUDE_EFFORT", "ANTHROPIC_BASE_URL"];

    private static readonly string[] ScrubbedPrefixes = ["CLAUDE_CODE_", "CLAUDE_AGENT_SDK", "CLAUDE_PREVIEW"];

    private readonly ICliLocator _locator;

    public CliEnvironment(ICliLocator locator)
    {
        ArgumentNullException.ThrowIfNull(locator);
        _locator = locator;
    }

    public ResolvedCli? ResolveExecutable(string name, string overridePath = "") => _locator.Resolve(name, overridePath);

    /// <summary>Synchronously resolves installed <c>claude</c> and <c>codex</c> CLI paths.</summary>
    public CLIInstallationStatus DetectInstalledCLIs(string claudeOverride = "", string codexOverride = "") =>
        new(
            ResolveExecutable("claude", claudeOverride)?.InstalledPath,
            ResolveExecutable("codex", codexOverride)?.InstalledPath);

    /// <summary>Non-blocking check for installed <c>claude</c> and <c>codex</c> CLIs suitable for UI status views.</summary>
    public Task<CLIInstallationStatus> CheckInstalledCLIsAsync(string claudeOverride = "", string codexOverride = "") =>
        Task.Run(() => DetectInstalledCLIs(claudeOverride, codexOverride));

    /// <summary>Non-blocking preflight check using configured <see cref="AppSettings"/> CLI overrides.</summary>
    public Task<CLIInstallationStatus> PreflightCheckAsync(AppSettings settings) =>
        CheckInstalledCLIsAsync(settings.ClaudeCLIPath, settings.CodexCLIPath);

    /// <summary>Windows addition: preflight plus capability probes (plan 021 renders the report).</summary>
    public async Task<CliReadinessReport> CheckReadinessAsync(
        AppSettings settings,
        ICliProbe probe,
        string? gitBashPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var (claude, codex) = await Task.Run(
            () => (ResolveExecutable("claude", settings.ClaudeCLIPath), ResolveExecutable("codex", settings.CodexCLIPath)),
            cancellationToken).ConfigureAwait(false);

        var claudeProbe = claude is null ? null : await probe.ProbeClaudeAsync(claude, cancellationToken).ConfigureAwait(false);
        var codexProbe = codex is null ? null : await probe.ProbeCodexAsync(codex, cancellationToken).ConfigureAwait(false);
        return new CliReadinessReport(
            new CLIInstallationStatus(claude?.InstalledPath, codex?.InstalledPath),
            claudeProbe,
            codexProbe,
            probe.FindGitBash(gitBashPath));
    }

    /// <summary>
    /// Windows addition (upstream does not scrub): variables inherited from a hosting Claude Code session make the
    /// child CLI use that session's auth proxy. Returns <c>name → null</c> (remove) for each one present.
    /// Never applied to <c>codex</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> ClaudeScrubOverrides(IReadOnlyDictionary<string, string> parentEnv)
    {
        ArgumentNullException.ThrowIfNull(parentEnv);
        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in parentEnv.Keys)
        {
            if (string.Equals(name, GitBashPathVariable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (ScrubbedNames.Contains(name, StringComparer.OrdinalIgnoreCase)
                || ScrubbedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                overrides[name] = null;
            }
        }
        return overrides;
    }

    /// <summary>Whether a failed <c>result</c> event is an expired or missing login (the user must run <c>/login</c>).</summary>
    public static bool IsAuthFailure(string resultText)
    {
        ArgumentNullException.ThrowIfNull(resultText);
        return resultText.StartsWith("Failed to authenticate", StringComparison.Ordinal);
    }

    public static IReadOnlyDictionary<string, string> CurrentEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            env[(string)entry.Key] = (string?)entry.Value ?? "";
        }
        return env;
    }
}
