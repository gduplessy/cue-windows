// Windows-only adapter (no Swift counterpart). Decisions from windows/spikes/CliSpike/FINDINGS.md (plan 004):
// prompt text never goes on argv (Win32 error 206 past 32,767 chars). System prompts move to hidden
// `--system-prompt-file` / `--append-system-prompt-file` flags, one-shot prompts to a stream-json stdin
// line, Codex prompts to stdin via `-`. Tool modes add the built-in `PowerShell` tool next to `Bash`.
// Launching, env scrub and temp-file deletion are plan 018.

using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Cue.Core.Agents.Claude;

namespace Cue.Core.Agents;

/// <summary>What the process host (plan 018) launches: argv, env overrides, optional stdin payload, temp files to delete.</summary>
public sealed record LaunchPlan(
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Env,
    string? StdinPayload,
    IReadOnlyList<string> TempFiles);

public static class WindowsPromptDelivery
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonWriterOptions TurnJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // A CLI reads its system prompt file while starting, so an older one belongs to a Cue that was killed.
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(1);

    private static readonly ConcurrentDictionary<string, bool> SweptDirectories = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Flags from <see cref="ClaudeCLIBackend.BuildLaunchSpec"/> that take a value. The walk copies flag and value
    /// as a pair, so a value is never mistaken for <c>--</c> or another flag.
    /// </summary>
    private static readonly HashSet<string> ValueFlags = new(StringComparer.Ordinal)
    {
        "--input-format", "--output-format", "--model", "--effort", "--max-turns", "--settings",
        "--tools", "--permission-mode", "--setting-sources", "--system-prompt", "--append-system-prompt",
        "--allowedTools", "--disallowedTools",
    };

    /// <summary>Rewrites a faithful <see cref="ClaudeCLILaunchSpec"/> so no prompt text is on argv.</summary>
    public static LaunchPlan Apply(ClaudeCLILaunchSpec spec, string tempDir)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrEmpty(tempDir);

        var source = spec.Arguments;
        var args = new List<string>(source.Count + 2);
        var tempFiles = new List<string>();
        string? oneShotPrompt = null;
        var hasPrompt = false;
        var hasInputFormat = false;

        for (var i = 0; i < source.Count; i++)
        {
            var arg = source[i];
            if (arg == "--")
            {
                // Upstream one-shot: `-- <prompt>` is always the tail.
                if (i + 2 != source.Count)
                {
                    throw new ArgumentException("Expected exactly one prompt after `--` at the end of the arguments.", nameof(spec));
                }
                oneShotPrompt = source[i + 1];
                hasPrompt = true;
                break;
            }
            if (!ValueFlags.Contains(arg) || i + 1 >= source.Count)
            {
                args.Add(arg);
                continue;
            }

            var value = source[++i];
            switch (arg)
            {
                case "--system-prompt":
                    args.Add("--system-prompt-file");
                    args.Add(WritePromptFile(tempDir, value, tempFiles));
                    break;
                case "--append-system-prompt":
                    args.Add("--append-system-prompt-file");
                    args.Add(WritePromptFile(tempDir, value, tempFiles));
                    break;
                case "--tools":
                case "--allowedTools":
                    args.Add(arg);
                    args.Add(AddPowerShellAfterBash(value));
                    break;
                case "--input-format":
                    hasInputFormat = true;
                    args.Add(arg);
                    args.Add(value);
                    break;
                default:
                    // `--settings {"alwaysThinkingEnabled":false}`, `--tools ""`, `--disallowedTools`, …: unchanged.
                    args.Add(arg);
                    args.Add(value);
                    break;
            }
        }

        string? stdinPayload = null;
        if (hasPrompt && !hasInputFormat)
        {
            var p = args.IndexOf("-p");
            if (p < 0)
            {
                throw new ArgumentException("One-shot launch spec has no `-p`.", nameof(spec));
            }
            args.InsertRange(p + 1, ["--input-format", "stream-json"]);
            stdinPayload = UserTurnLine(oneShotPrompt!);
        }

        return new LaunchPlan(args, spec.EnvironmentOverrides, stdinPayload, tempFiles);
    }

    /// <summary>
    /// Replaces the trailing positional prompt from <see cref="CodexCLIBackend.BuildArguments"/> with <c>-</c>
    /// (read instructions from stdin). Never pass a positional prompt and stdin together: Codex appends stdin
    /// as a <c>&lt;stdin&gt;</c> block.
    /// </summary>
    public static LaunchPlan ApplyCodex(IReadOnlyList<string> args, string combinedPrompt)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(combinedPrompt);
        if (args.Count == 0 || !string.Equals(args[^1], combinedPrompt, StringComparison.Ordinal))
        {
            throw new ArgumentException("The last Codex argument must be the combined prompt.", nameof(args));
        }
        var rewritten = new List<string>(args.Take(args.Count - 1)) { "-" };
        return new LaunchPlan(rewritten, new Dictionary<string, string>(StringComparer.Ordinal), combinedPrompt, []);
    }

    /// <summary>
    /// One stream-json user turn: <c>{"type":"user","message":{"role":"user","content":…}}</c> plus a single
    /// <c>\n</c>. Newlines inside <paramref name="content"/> are JSON-escaped, so the payload is exactly one line.
    /// Plan 018's persistent session reuses this for every turn.
    /// </summary>
    public static string UserTurnLine(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, TurnJsonOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "user");
            writer.WriteStartObject("message");
            writer.WriteString("role", "user");
            writer.WriteString("content", content);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    private static string WritePromptFile(string tempDir, string content, List<string> tempFiles)
    {
        Directory.CreateDirectory(tempDir);
        var fullDir = Path.GetFullPath(tempDir);
        if (!SweptDirectories.ContainsKey(fullDir) && DeleteLeftOverPromptFiles(tempDir))
        {
            SweptDirectories.TryAdd(fullDir, true);
        }
        var path = Path.Combine(tempDir, $"sys-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, content, Utf8NoBom);
        tempFiles.Add(path);
        return path;
    }

    /// <summary>
    /// Once per process and folder: removes prompt files that outlived their process. They can quote the user's profile
    /// and memory, and nothing else deletes them after a crash or <c>taskkill /F</c>.
    /// </summary>
    private static bool DeleteLeftOverPromptFiles(string tempDir)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(tempDir, "sys-*.txt"))
            {
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > StaleAfter)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file another process still holds is left for the next start; keep sweeping the rest.
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Enumeration itself failed; leave the folder unswept so a later call can retry.
            return false;
        }
    }

    private static string AddPowerShellAfterBash(string value)
    {
        var tools = value.Split(',').ToList();
        var bash = tools.IndexOf("Bash");
        if (bash < 0 || tools.Contains("PowerShell"))
        {
            return value;
        }
        tools.Insert(bash + 1, "PowerShell");
        return string.Join(",", tools);
    }
}
