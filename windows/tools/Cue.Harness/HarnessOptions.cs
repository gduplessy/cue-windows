using System.Globalization;
using System.Text.RegularExpressions;
using Cue.Core.Models;

namespace Cue.Harness;

internal sealed record ScriptLine(TimeSpan At, AudioChannel Channel, string Text);

internal sealed partial record HarnessOptions(
    string TranscriptPath,
    string OutDirectory,
    bool RealCli,
    AgentBackendChoice Backend,
    string Model,
    bool AllowTools,
    IReadOnlyList<string> AllowedFolders,
    IReadOnlyList<string> AllowedMcpServers,
    bool AllowShell,
    bool Trace,
    double Speed)
{
    public const string Usage = """
        Usage: Cue.Harness --transcript <file.txt> [--out <dir>] [--speed <x>] [--trace]
                           [--real-cli [--backend claude|codex] [--model <claude model>] [--allow-tools]
                            [--allow-folder <path>] [--allow-mcp <name>] [--allow-shell]]

        Transcript lines: [mm:ss] you|remote: text   (blank lines and lines starting with # are ignored)
        Default backends are stubs. --real-cli uses the installed CLIs and their existing logins.
        --trace writes full prompts and responses under <out>/logs.
        --allow-tools bypasses the harness no-tools wrapper so briefing and research run under Cue's
                      restricted-by-default tool policy (no shell, no MCP servers, no folders until opted in).
        --allow-folder <path>  opt in a readable folder for restricted Claude runs (repeatable; implies --allow-tools).
        --allow-mcp <name>     opt in a named MCP server for restricted Claude runs (repeatable; implies --allow-tools).
        --allow-shell          opt in shell access for tool-using turns (implies --allow-tools).
        """;

    public static HarnessOptions Parse(string[] args)
    {
        string? transcript = null;
        var outDirectory = Path.Combine(Environment.CurrentDirectory, "cue-harness-out");
        var realCli = false;
        var allowTools = false;
        var allowedFolders = new List<string>();
        var allowedMcpServers = new List<string>();
        var allowShell = false;
        var trace = false;
        var backend = AgentBackendChoice.ClaudeOnly;
        var model = "claude-haiku-4-5";
        double? speed = null;

        for (var i = 0; i < args.Length; i++)
        {
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value.");
            switch (args[i])
            {
                case "--transcript":
                    transcript = Value();
                    break;
                case "--out":
                    outDirectory = Value();
                    break;
                case "--real-cli":
                    realCli = true;
                    break;
                case "--allow-tools":
                    allowTools = true;
                    break;
                case "--allow-folder":
                    allowedFolders.Add(Path.GetFullPath(Value()));
                    break;
                case "--allow-mcp":
                    allowedMcpServers.Add(Value());
                    break;
                case "--allow-shell":
                    allowShell = true;
                    break;
                case "--trace":
                    trace = true;
                    break;
                case "--backend":
                    backend = Value() switch
                    {
                        "claude" => AgentBackendChoice.ClaudeOnly,
                        "codex" => AgentBackendChoice.CodexOnly,
                        var other => throw new ArgumentException($"Unknown backend '{other}'."),
                    };
                    break;
                case "--model":
                    model = Value();
                    break;
                case "--speed":
                    speed = double.Parse(Value(), CultureInfo.InvariantCulture);
                    if (!(speed > 0))
                    {
                        throw new ArgumentException("--speed must be greater than zero.");
                    }
                    break;
                default:
                    throw new ArgumentException($"Unknown argument '{args[i]}'.");
            }
        }

        if (transcript is null)
        {
            throw new ArgumentException("--transcript is required.");
        }

        var effectiveAllowTools = allowTools || allowShell || allowedFolders.Count > 0 || allowedMcpServers.Count > 0;

        // Real CLI turns take seconds, so replay at call speed unless asked otherwise.
        return new HarnessOptions(
            Path.GetFullPath(transcript),
            Path.GetFullPath(outDirectory),
            realCli,
            backend,
            model,
            effectiveAllowTools,
            allowedFolders,
            allowedMcpServers,
            allowShell,
            trace,
            speed ?? (realCli ? 1 : 20));
    }

    public static IReadOnlyList<ScriptLine> ReadScript(string path)
    {
        var lines = new List<ScriptLine>();
        var number = 0;
        foreach (var raw in File.ReadLines(path))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            var match = LinePattern().Match(line);
            if (!match.Success)
            {
                throw new FormatException($"{path}({number}): expected '[mm:ss] you|remote: text'.");
            }
            lines.Add(new ScriptLine(
                new TimeSpan(
                    0,
                    int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture)),
                match.Groups["who"].Value == "you" ? AudioChannel.LocalMic : AudioChannel.RemoteSystem,
                match.Groups["text"].Value));
        }
        return lines.Count > 0 ? lines : throw new FormatException($"{path}: no transcript lines.");
    }

    [GeneratedRegex(@"^\[(?<m>\d{1,3}):(?<s>[0-5]\d)\]\s+(?<who>you|remote):\s*(?<text>\S.*)$")]
    private static partial Regex LinePattern();
}
