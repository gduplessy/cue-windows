// Windows-only (ported from windows/spikes/CliSpike/CliResolver.cs, plan 004). Replaces the PATH walk in Swift
// `CLIEnvironment.resolveExecutable`: npm shims are unwrapped to node.exe + the JS entry point, so no shell is
// ever involved in launching a CLI.

using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Cue.Core.Agents;
using Cue.Core.Platform;

namespace Cue.Platform.Windows.Processes;

/// <summary>
/// Resolution order: override path; <c>%USERPROFILE%\.local\bin\{name}.exe</c>; each <c>where.exe {name}</c> hit.
/// </summary>
public sealed partial class WindowsCliLocator : ICliLocator
{
    private const int WhereTimeoutMs = 5_000;
    private static readonly TimeSpan WhereDrainTimeout = TimeSpan.FromSeconds(1);

    private static readonly Dictionary<string, string> KnownNpmEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = @"node_modules\@anthropic-ai\claude-code\cli.js",
        ["codex"] = @"node_modules\@openai\codex\bin\codex.js",
    };

    private readonly Func<string> _home;
    private readonly Func<string, IReadOnlyList<string>> _where;

    public WindowsCliLocator()
        : this(() => CuePaths.Home(), WhereExe)
    {
    }

    internal WindowsCliLocator(Func<string> home, Func<string, IReadOnlyList<string>> where)
    {
        _home = home;
        _where = where;
    }

    public ResolvedCli? Resolve(string name, string overridePath = "")
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        foreach (var candidate in Candidates(name, overridePath ?? ""))
        {
            if (!File.Exists(candidate))
            {
                continue;
            }
            switch (Path.GetExtension(candidate).ToUpperInvariant())
            {
                case ".EXE":
                    return new ResolvedCli(candidate, default, candidate);
                case ".CMD" or ".PS1" or ".BAT" or "":
                    if (UnwrapNpmShim(name, candidate) is { } unwrapped)
                    {
                        return unwrapped;
                    }
                    break;
                default:
                    break;
            }
        }
        return null;
    }

    private IEnumerable<string> Candidates(string name, string overridePath)
    {
        var trimmed = overridePath.Trim();
        if (trimmed.Length > 0)
        {
            var expanded = Environment.ExpandEnvironmentVariables(trimmed);
            if (expanded == "~" || expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith(@"~\", StringComparison.Ordinal))
            {
                expanded = Path.Join(_home(), expanded[1..]);
            }
            if (TryGetFullPath(expanded) is { } fullPath)
            {
                yield return fullPath;
            }
        }
        yield return Path.Combine(_home(), ".local", "bin", name + ".exe");
        foreach (var hit in _where(name))
        {
            yield return hit;
        }
    }

    private static string? TryGetFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private ResolvedCli? UnwrapNpmShim(string name, string shimPath)
    {
        var directory = Path.GetDirectoryName(shimPath)!;
        string? script = null;
        // Prefer the .cmd sibling: its target is the clearest to parse.
        var batch = Path.Combine(directory, Path.GetFileNameWithoutExtension(shimPath) + ".cmd");
        if (File.Exists(batch))
        {
            var match = ShimTarget().Match(File.ReadAllText(batch));
            if (match.Success)
            {
                script = TryGetFullPath(Path.Combine(directory, match.Groups[1].Value));
            }
        }
        if (script is null && KnownNpmEntries.TryGetValue(name, out var relative))
        {
            script = Path.Combine(directory, relative);
        }
        if (script is null || !File.Exists(script))
        {
            return null;
        }

        var node = Path.Combine(directory, "node.exe");
        if (!File.Exists(node))
        {
            var found = _where("node").FirstOrDefault(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            if (found is null)
            {
                return null;
            }
            node = found;
        }
        return new ResolvedCli(node, [script], shimPath);
    }

    private static string[] WhereExe(string name)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "where.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // where.exe also searches the current directory; a system folder keeps planted files out.
            WorkingDirectory = Environment.SystemDirectory,
        };
        startInfo.ArgumentList.Add(name);
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return [];
            }
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(WhereTimeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or AggregateException)
                {
                }
                return [];
            }
            if (!Task.WhenAll(stdoutTask, stderrTask).Wait(WhereDrainTimeout))
            {
                return [];
            }
            return stdoutTask.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or AggregateException)
        {
            return [];
        }
    }

    [GeneratedRegex(@"%~?dp0%?[\\/](node_modules[\\/][^""]+?\.(?:js|mjs|cjs))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShimTarget();
}
