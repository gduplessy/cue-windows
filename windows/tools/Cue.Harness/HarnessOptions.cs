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
    bool Trace,
    double Speed)
{
    public const string Usage = """
        Usage: Cue.Harness --transcript <file.txt> [--out <dir>] [--speed <x>] [--trace]
                           [--real-cli [--backend claude|codex] [--model <claude model>] [--allow-tools]]

        Transcript lines: [mm:ss] you|remote: text   (blank lines and lines starting with # are ignored)
        Default backends are stubs. --real-cli uses the installed CLIs and their existing logins.
        --trace writes full prompts and responses under <out>/logs.
        --allow-tools lets briefing and research turns use your MCP servers, skills and files (off by default).
        """;

    public static HarnessOptions Parse(string[] args)
    {
        string? transcript = null;
        var outDirectory = Path.Combine(Environment.CurrentDirectory, "cue-harness-out");
        var realCli = false;
        var allowTools = false;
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

        // Real CLI turns take seconds, so replay at call speed unless asked otherwise.
        return new HarnessOptions(
            Path.GetFullPath(transcript),
            Path.GetFullPath(outDirectory),
            realCli,
            backend,
            model,
            allowTools,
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
