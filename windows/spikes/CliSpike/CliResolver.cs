using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CliSpike;

/// <summary>What to actually start: an executable plus any leading args (e.g. node.exe + cli.js).</summary>
public sealed record ResolvedCli(string Name, string Executable, IReadOnlyList<string> PrefixArgs, string Source, string? ShimPath)
{
    public override string ToString() =>
        $"{Name}: exe={Executable}" + (PrefixArgs.Count > 0 ? $" script={string.Join(' ', PrefixArgs)}" : "") +
        $" (via {Source}{(ShimPath is null ? "" : $", shim={ShimPath}")})";
}

/// <summary>
/// Resolution order (plan 004 step 1): explicit path; %USERPROFILE%\.local\bin\{name}.exe; each `where.exe {name}` hit.
/// npm shims (.cmd/.ps1/extensionless sh) are unwrapped to node.exe + the JS entry point. Never launches cmd.exe.
/// </summary>
public static class CliResolver
{
    static readonly Dictionary<string, string> KnownNpmEntry = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = @"node_modules\@anthropic-ai\claude-code\cli.js",
        ["codex"] = @"node_modules\@openai\codex\bin\codex.js",
    };

    public static ResolvedCli? Resolve(string name, string? explicitPath = null, Action<string>? log = null)
    {
        log ??= _ => { };
        var candidates = new List<(string path, string source)>();
        if (!string.IsNullOrWhiteSpace(explicitPath)) candidates.Add((explicitPath, "explicit"));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        candidates.Add((Path.Combine(home, ".local", "bin", name + ".exe"), "~/.local/bin"));
        foreach (var hit in WhereExe(name)) candidates.Add((hit, "where.exe"));

        foreach (var (path, source) in candidates)
        {
            if (!File.Exists(path)) { log($"  skip {path} (missing)"); continue; }
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".exe")
            {
                log($"  hit  {path} (native exe)");
                return new ResolvedCli(name, path, [], source, null);
            }
            if (ext is ".cmd" or ".ps1" or ".bat" or "")
            {
                var unwrapped = UnwrapNpmShim(name, path, log);
                if (unwrapped is not null) return unwrapped with { Source = source };
                log($"  skip {path} (shim not understood)");
                continue;
            }
            log($"  skip {path} (unsupported extension {ext})");
        }
        return null;
    }

    static ResolvedCli? UnwrapNpmShim(string name, string shimPath, Action<string> log)
    {
        var dir = Path.GetDirectoryName(shimPath)!;
        string? script = null;
        // Prefer the .cmd sibling: its target is the clearest to parse.
        var cmd = Path.Combine(dir, Path.GetFileNameWithoutExtension(shimPath) + ".cmd");
        if (File.Exists(cmd))
        {
            var m = Regex.Match(File.ReadAllText(cmd), @"%dp0%\\(node_modules\\[^""]+?\.(?:js|mjs|cjs))", RegexOptions.IgnoreCase);
            if (m.Success) script = Path.Combine(dir, m.Groups[1].Value);
        }
        if (script is null && KnownNpmEntry.TryGetValue(name, out var rel)) script = Path.Combine(dir, rel);
        if (script is null || !File.Exists(script)) { log($"  shim {shimPath}: entry script not found"); return null; }

        var localNode = Path.Combine(dir, "node.exe");
        var node = File.Exists(localNode) ? localNode : WhereExe("node").FirstOrDefault(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        if (node is null) { log("  node.exe not found on PATH"); return null; }
        log($"  hit  {shimPath} (npm shim) -> {node} {script}");
        return new ResolvedCli(name, node, [script], "where.exe", shimPath);
    }

    public static IEnumerable<string> WhereExe(string name)
    {
        try
        {
            var psi = new ProcessStartInfo("where.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(name);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch { return []; }
    }
}
