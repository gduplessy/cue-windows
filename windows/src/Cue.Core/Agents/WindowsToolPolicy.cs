// Windows-only adapter (no Swift counterpart), plan 026. The pre-call brief and research agents read text that
// other people control (call speech, calendar invites), so their tool access is cut down here, after the ported
// launch spec is built. Enforcement is by CLI flags only, never by prompt wording. Behaviour checked against
// claude 2.1.339 and codex-cli 0.174.0; the "Restricted" Device tests in RealCliSmokeTests repeat the check.

using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Cue.Core.Agents.Claude;

namespace Cue.Core.Agents;

/// <summary>What the owner has opted in to. The default grants no shell, no MCP server and no folder.</summary>
public sealed record ToolAccessPolicy
{
    public static ToolAccessPolicy Locked { get; } = new();

    /// <summary>Folders the read-only agents may read (Claude only).</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];

    /// <summary>Restores shell access. A shell can read and send anything the user can.</summary>
    public bool AllowShell { get; init; }

    /// <summary>MCP server names whose tools may be used without a prompt (Claude only).</summary>
    public IReadOnlyList<string> McpServers { get; init; } = [];
}

public static partial class WindowsToolPolicy
{
    private const string NoShellNote =
        "Tool limits on this PC: there is no shell. Use only the tools you have been given, and skip any lookup "
        + "that would need something else.";

    // Stale per-launch workspaces belong to a Cue that crashed or was killed mid-run.
    private static readonly TimeSpan StaleWorkspaceAfter = TimeSpan.FromMinutes(1);

    private static readonly ConcurrentDictionary<string, bool> SweptWorkspaceParents = new(StringComparer.OrdinalIgnoreCase);

    // Flags this adapter replaces; each takes one value.
    private static readonly HashSet<string> Replaced = new(StringComparer.Ordinal)
    {
        "--tools", "--allowedTools", "--disallowedTools", "--permission-mode", "--setting-sources",
    };

    // Other flags with a value, copied as a pair so a value is never read as a flag.
    private static readonly HashSet<string> Kept = new(StringComparer.Ordinal)
    {
        "--input-format", "--output-format", "--model", "--effort", "--max-turns", "--settings",
        "--system-prompt", "--append-system-prompt",
    };

    // Codex has no per-folder read limit (`--sandbox read-only` reads the whole disk), so without the shell
    // opt-in it gets no file access at all. `--ignore-user-config` drops the user's MCP servers.
    private static readonly string[] CodexLockFlags =
    [
        "--ignore-user-config",
        "--ignore-rules",
        "-c", "features.shell_tool=false",
        "-c", "features.unified_exec=false",
        "-c", "features.apps=false",
        "-c", "features.plugins=false",
        "-c", "features.hooks=false",
        "-c", "features.multi_agent=false",
        "-c", "features.view_image=false",
    ];

    /// <summary>The Claude agents this plan restricts: the ones that run tools while only reading.</summary>
    public static bool RestrictsClaude(bool allowTools, bool readOnly) => allowTools && readOnly;

    /// <summary>
    /// Codex runs a shell even when upstream asks for no tools, so every read-only Codex run is locked. The shell
    /// opt-in applies only to the runs that are meant to use tools.
    /// </summary>
    public static bool RestrictsCodex(bool allowTools, bool readOnly, ToolAccessPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return readOnly && !(allowTools && policy.AllowShell);
    }

    /// <summary>Server names that are safe to put after <c>mcp__</c>; anything else (such as <c>*</c>) is dropped.</summary>
    public static IReadOnlyList<string> ValidMcpServers(IEnumerable<string>? names) =>
        [.. (names ?? []).Select(n => (n ?? "").Trim()).Where(n => McpName().IsMatch(n)).Distinct(StringComparer.Ordinal)];

    /// <summary>Fully qualified folders that exist now.</summary>
    public static IReadOnlyList<string> ValidFolders(IEnumerable<string>? folders) =>
        [.. (folders ?? [])
            .Select(f => (f ?? "").Trim())
            .Where(f => Path.IsPathFullyQualified(f) && Directory.Exists(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Rewrites the ported tool-mode arguments into <c>--restricted</c> mode. A CLI too old for the flag fails to
    /// start, which is the safe outcome.
    /// </summary>
    public static ClaudeCLILaunchSpec RestrictClaude(
        ClaudeCLILaunchSpec spec,
        ToolAccessPolicy policy,
        bool allowWebSearch)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(policy);

        var args = new List<string>();
        var tail = new List<string>();
        var source = spec.Arguments;
        for (var i = 0; i < source.Count; i++)
        {
            var arg = source[i];
            if (arg == "--")
            {
                tail.AddRange(source.Skip(i));
                break;
            }
            if (arg is "--strict-mcp-config" or "--disable-slash-commands")
            {
                continue;
            }
            if (Replaced.Contains(arg))
            {
                i++;
                continue;
            }
            args.Add(arg);
            if (Kept.Contains(arg) && i + 1 < source.Count)
            {
                var value = source[++i];
                var isPrompt = arg is "--system-prompt" or "--append-system-prompt";
                args.Add(isPrompt && !policy.AllowShell ? value + "\n\n" + NoShellNote : value);
            }
        }

        var shell = policy.AllowShell;
        var servers = ValidMcpServers(policy.McpServers);

        var tools = new List<string>();
        if (shell)
        {
            tools.Add("Bash"); // WindowsPromptDelivery adds PowerShell beside it.
        }
        tools.AddRange(["Read", "Grep", "Glob"]);
        if (allowWebSearch)
        {
            tools.Add("WebSearch");
            if (shell)
            {
                // A fetch of any address can carry file contents out, so it waits for the shell opt-in.
                tools.Add("WebFetch");
            }
        }

        var disallowed = new List<string>(ClaudeCLIBackend.DisallowedOrchestrationTools);
        disallowed.AddRange(["Edit", "Write", "NotebookEdit", "Skill", "ListMcpResourcesTool", "ReadMcpResourceTool"]);
        if (!shell)
        {
            disallowed.AddRange(["Bash", "PowerShell", "WebFetch"]);
        }
        if (!allowWebSearch)
        {
            disallowed.AddRange(["WebSearch", "WebFetch"]);
        }

        // `--restricted` ignores the user's, project's and local settings, so their allow rules cannot widen this.
        args.Add("--restricted");
        if (servers.Count == 0)
        {
            args.Add("--strict-mcp-config");
        }
        args.AddRange(
        [
            "--tools", string.Join(",", tools),
            "--permission-mode", "dontAsk",
            "--allowedTools", string.Join(",", tools.Concat(servers.Select(s => "mcp__" + s))),
            "--disallowedTools", string.Join(",", disallowed.Distinct(StringComparer.Ordinal)),
            "--disable-slash-commands",
        ]);
        foreach (var folder in ValidFolders(policy.Folders))
        {
            args.AddRange(["--add-dir", folder]);
        }
        args.AddRange(tail);

        return new ClaudeCLILaunchSpec(args, spec.EnvironmentOverrides);
    }

    /// <summary>
    /// Adjusts the arguments from <see cref="CodexCLIBackend.BuildArguments"/>, whose last item is the prompt.
    /// <c>codex exec</c> rejects <c>--search</c>, so web search is always set through <c>-c web_search</c>.
    /// </summary>
    public static IReadOnlyList<string> AdjustCodex(IReadOnlyList<string> arguments, bool restrict)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count == 0)
        {
            throw new ArgumentException("Expected the prompt as the last argument.", nameof(arguments));
        }
        var options = arguments.Take(arguments.Count - 1).ToList();
        var search = options.Remove("--search");
        if (restrict)
        {
            options.AddRange(CodexLockFlags);
        }
        if (search)
        {
            options.AddRange(["-c", "web_search=live"]);
        }
        else if (restrict)
        {
            options.AddRange(["-c", "web_search=disabled"]);
        }
        options.Add(arguments[^1]);
        return options;
    }

    /// <summary>
    /// Creates a unique empty folder used as the working directory of a restricted run, because the CLI lets an
    /// agent read everything under its working directory. Throws rather than fall back to an inherited directory.
    /// </summary>
    public static string EmptyWorkspace(string promptTempDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(promptTempDirectory);
        try
        {
            Directory.CreateDirectory(promptTempDirectory);
            if (SweptWorkspaceParents.TryAdd(Path.GetFullPath(promptTempDirectory), true))
            {
                SweepStaleWorkspaces(promptTempDirectory);
            }
            var path = Path.Combine(promptTempDirectory, $"ws-{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AgentBackendError.ProcessLaunchFailed($"could not prepare the agent workspace: {ex.Message}");
        }
    }

    /// <summary>Best-effort removal of a per-launch <c>ws-*</c> workspace created by <see cref="EmptyWorkspace"/>.</summary>
    public static void CleanupWorkspace(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var name = Path.GetFileName(trimmed);
        if (!name.StartsWith("ws-", StringComparison.Ordinal))
        {
            return;
        }
        try
        {
            if (Directory.Exists(trimmed))
            {
                Directory.Delete(trimmed, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; SweepStaleWorkspaces reclaims leftovers on a later launch.
        }
    }

    private static void SweepStaleWorkspaces(string promptTempDirectory)
    {
        List<string> candidates;
        try
        {
            candidates = [.. Directory.EnumerateDirectories(promptTempDirectory, "ws-*")];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var now = DateTime.UtcNow;
        foreach (var directory in candidates)
        {
            try
            {
                if (now - Directory.GetLastWriteTimeUtc(directory) > StaleWorkspaceAfter)
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use by another process; leave it for a later sweep.
            }
        }

        // One-time cleanup of the legacy shared folder from builds before plan 031.
        var legacy = Path.Combine(promptTempDirectory, "empty-workspace");
        try
        {
            if (Directory.Exists(legacy) && now - Directory.GetLastWriteTimeUtc(legacy) > StaleWorkspaceAfter)
            {
                Directory.Delete(legacy, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Legacy folder still in use by an older process; leave it for a later sweep.
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_-]*\z")]
    private static partial Regex McpName();
}
