// Windows-only tests (no Swift counterpart) for WindowsPromptDelivery (plan 010, decisions from spike 004).

using System.Text.Json;
using Cue.Core.Agents;
using Cue.Core.Agents.Claude;

namespace Cue.Core.Tests;

public sealed class WindowsPromptDeliveryTests : IDisposable
{
    private const string NonAsciiPrompt = "Say: Priya Nair — café, a quote \" and\na newline.";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"cue-prompt-delivery-{Guid.NewGuid()}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static ClaudeCLILaunchSpec NoToolsSpec(bool persistent, string systemPrompt = "Coach system", string? prompt = null) =>
        ClaudeCLIBackend.BuildLaunchSpec(
            persistent: persistent,
            model: "claude-haiku-4-5",
            effort: "low",
            systemPrompt: systemPrompt,
            prompt: prompt,
            allowTools: false,
            readOnly: true,
            allowWebSearch: false,
            maxTurns: 1,
            disableThinking: true,
            includeMCPServers: false,
            includeCloudMCPServers: false,
            includeUserSkills: false);

    private static ClaudeCLILaunchSpec ToolSpec(bool includeMCPServers, string? prompt = "Look up pricing") =>
        ClaudeCLIBackend.BuildLaunchSpec(
            persistent: false,
            model: "sonnet",
            effort: "low",
            systemPrompt: "Research system",
            prompt: prompt,
            allowTools: true,
            readOnly: true,
            allowWebSearch: true,
            maxTurns: 6,
            disableThinking: true,
            includeMCPServers: includeMCPServers,
            includeCloudMCPServers: false,
            includeUserSkills: false);

    private static string? FlagValue(string flag, IReadOnlyList<string> args)
    {
        var idx = args.ToList().IndexOf(flag);
        return idx < 0 || idx + 1 >= args.Count ? null : args[idx + 1];
    }

    [Fact]
    public void PromptFilesLeftByAKilledProcessAreRemovedOnFirstUse()
    {
        Directory.CreateDirectory(_tempDir);
        var stale = Path.Combine(_tempDir, "sys-left-over.txt");
        var recent = Path.Combine(_tempDir, "sys-just-written.txt");
        var other = Path.Combine(_tempDir, "notes.txt");
        foreach (var file in new[] { stale, recent, other })
        {
            File.WriteAllText(file, "x");
        }
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddHours(-1));

        var plan = WindowsPromptDelivery.Apply(NoToolsSpec(persistent: true), _tempDir);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other));
        Assert.All(plan.TempFiles, file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public void LockedStalePromptFileDoesNotAbortCleanupOfOtherStaleFiles()
    {
        Directory.CreateDirectory(_tempDir);
        var locked = Path.Combine(_tempDir, "sys-00-locked.txt");
        var unlockedA = Path.Combine(_tempDir, "sys-01-unlocked.txt");
        var unlockedB = Path.Combine(_tempDir, "sys-99-unlocked.txt");
        foreach (var file in new[] { locked, unlockedA, unlockedB })
        {
            File.WriteAllText(file, "x");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        }

        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var plan = WindowsPromptDelivery.Apply(NoToolsSpec(persistent: true), _tempDir);

            Assert.True(File.Exists(locked));
            Assert.False(File.Exists(unlockedA));
            Assert.False(File.Exists(unlockedB));
            Assert.All(plan.TempFiles, file => Assert.True(File.Exists(file)));
        }
    }

    [Fact(DisplayName = "No-tools 50k system prompt moves to a BOM-less file via --system-prompt-file")]
    public void LargeSystemPromptMovesToFile()
    {
        var systemPrompt = string.Concat(Enumerable.Repeat("Priya Nair — café. ", 2_700))[..50_000];
        var plan = WindowsPromptDelivery.Apply(NoToolsSpec(persistent: true, systemPrompt: systemPrompt), _tempDir);

        Assert.All(plan.Arguments, a => Assert.True(a.Length <= 1_024));
        Assert.Contains("--system-prompt-file", plan.Arguments);
        Assert.DoesNotContain("--system-prompt", plan.Arguments);
        var path = FlagValue("--system-prompt-file", plan.Arguments)!;
        Assert.True(File.Exists(path));
        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal(systemPrompt, File.ReadAllText(path));
    }

    [Fact(DisplayName = "Tool-mode system prompt moves to --append-system-prompt-file")]
    public void ToolModeSystemPromptUsesAppendFile()
    {
        var plan = WindowsPromptDelivery.Apply(ToolSpec(includeMCPServers: true), _tempDir);
        Assert.Contains("--append-system-prompt-file", plan.Arguments);
        Assert.DoesNotContain("--append-system-prompt", plan.Arguments);
        Assert.Equal("Research system", File.ReadAllText(FlagValue("--append-system-prompt-file", plan.Arguments)!));
    }

    [Fact(DisplayName = "One-shot prompt moves to a single stream-json stdin line after -p --input-format stream-json")]
    public void OneShotPromptMovesToStdin()
    {
        var plan = WindowsPromptDelivery.Apply(NoToolsSpec(persistent: false, prompt: NonAsciiPrompt), _tempDir);

        Assert.DoesNotContain("--", plan.Arguments);
        Assert.DoesNotContain(plan.Arguments, a => a.Contains("Priya", StringComparison.Ordinal));
        Assert.Single(plan.Arguments, a => a == "--input-format");
        var p = plan.Arguments.ToList().IndexOf("-p");
        Assert.Equal("--input-format", plan.Arguments[p + 1]);
        Assert.Equal("stream-json", plan.Arguments[p + 2]);

        var payload = plan.StdinPayload!;
        Assert.EndsWith("\n", payload, StringComparison.Ordinal);
        Assert.Equal(1, payload.Count(c => c == '\n'));
        var root = JsonElement.Parse(payload);
        Assert.Equal("user", root.GetProperty("type").GetString());
        Assert.Equal("user", root.GetProperty("message").GetProperty("role").GetString());
        Assert.Equal(NonAsciiPrompt, root.GetProperty("message").GetProperty("content").GetString());
    }

    [Fact(DisplayName = "Persistent spec keeps a single --input-format and has no stdin payload")]
    public void PersistentSpecHasNoStdinPayload()
    {
        var plan = WindowsPromptDelivery.Apply(NoToolsSpec(persistent: true), _tempDir);
        Assert.Single(plan.Arguments, a => a == "--input-format");
        Assert.Null(plan.StdinPayload);
    }

    [Fact(DisplayName = "--settings JSON stays on argv unchanged")]
    public void SettingsStayOnArgv()
    {
        var plan = WindowsPromptDelivery.Apply(NoToolsSpec(persistent: false, prompt: "hi"), _tempDir);
        Assert.Equal("""{"alwaysThinkingEnabled":false}""", FlagValue("--settings", plan.Arguments));
    }

    [Fact(DisplayName = "Tool-less --tools keeps its empty-string argv entry")]
    public void ToolLessKeepsEmptyToolsEntry()
    {
        var plan = WindowsPromptDelivery.Apply(NoToolsSpec(persistent: true), _tempDir);
        Assert.Equal("", FlagValue("--tools", plan.Arguments));
        Assert.DoesNotContain(plan.Arguments, a => a.Contains("PowerShell", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Tool modes add PowerShell after Bash in --tools/--allowedTools; --disallowedTools unchanged")]
    [InlineData(true)]
    [InlineData(false)]
    public void ToolModesAddPowerShellAfterBash(bool includeMCPServers)
    {
        var spec = ToolSpec(includeMCPServers);
        var plan = WindowsPromptDelivery.Apply(spec, _tempDir);
        foreach (var flag in new[] { "--tools", "--allowedTools" })
        {
            if (FlagValue(flag, spec.Arguments) is not { } original)
            {
                continue;
            }
            Assert.Contains("Bash", original.Split(','));
            var rewritten = FlagValue(flag, plan.Arguments)!;
            Assert.Equal(original.Replace("Bash", "Bash,PowerShell", StringComparison.Ordinal), rewritten);
        }
        Assert.Equal(FlagValue("--disallowedTools", spec.Arguments), FlagValue("--disallowedTools", plan.Arguments));
    }

    [Theory(DisplayName = "Security flags are preserved in the same order")]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void SecurityFlagsPreservedInOrder(bool allowTools, bool includeMCPServers)
    {
        var spec = allowTools ? ToolSpec(includeMCPServers) : NoToolsSpec(persistent: false, prompt: "hi");
        var plan = WindowsPromptDelivery.Apply(spec, _tempDir);
        string[] security =
        [
            "--tools", "", "--strict-mcp-config", "--permission-mode", "plan", "dontAsk", "--allowedTools",
            "--disallowedTools", "--disable-slash-commands", "--setting-sources",
        ];
        static IEnumerable<string> Pick(IEnumerable<string> args, string[] keep) =>
            args.Where(a => keep.Contains(a));
        Assert.Equal(Pick(spec.Arguments, security), Pick(plan.Arguments, security));
        Assert.Equal(FlagValue("--permission-mode", spec.Arguments), FlagValue("--permission-mode", plan.Arguments));
    }

    [Fact(DisplayName = "Env equals the spec's environment overrides")]
    public void EnvEqualsOverrides()
    {
        var spec = ToolSpec(includeMCPServers: true);
        var plan = WindowsPromptDelivery.Apply(spec, _tempDir);
        Assert.Equal(
            spec.EnvironmentOverrides.OrderBy(kv => kv.Key, StringComparer.Ordinal),
            plan.Env.OrderBy(kv => kv.Key, StringComparer.Ordinal));
    }

    [Fact(DisplayName = "Every temp file is under tempDir")]
    public void TempFilesUnderTempDir()
    {
        var plan = WindowsPromptDelivery.Apply(ToolSpec(includeMCPServers: false), _tempDir);
        Assert.NotEmpty(plan.TempFiles);
        var root = Path.GetFullPath(_tempDir) + Path.DirectorySeparatorChar;
        Assert.All(plan.TempFiles, f => Assert.StartsWith(root, Path.GetFullPath(f), StringComparison.OrdinalIgnoreCase));
    }

    [Theory(DisplayName = "ApplyCodex moves the combined prompt to stdin via -")]
    [InlineData("")]
    [InlineData("Codex system")]
    public void ApplyCodexMovesPromptToStdin(string systemPrompt)
    {
        var request = new AgentRunRequest(
            AgentRole.ResearchWorker,
            prompt: NonAsciiPrompt,
            systemPrompt: systemPrompt,
            allowTools: true,
            workingDirectory: _tempDir,
            model: "gpt-6-luna");
        var (args, combined) = CodexCLIBackend.BuildArguments(request);
        var plan = WindowsPromptDelivery.ApplyCodex(args, combined);

        Assert.Equal("-", plan.Arguments[^1]);
        Assert.DoesNotContain(plan.Arguments, a => a.Contains("Priya", StringComparison.Ordinal));
        Assert.Equal(combined, plan.StdinPayload);
        if (systemPrompt.Length > 0)
        {
            Assert.StartsWith("<SYSTEM_INSTRUCTIONS>\nCodex system\n</SYSTEM_INSTRUCTIONS>\n\n", plan.StdinPayload, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(NonAsciiPrompt, plan.StdinPayload);
        }
        Assert.Equal(["exec", "--json", "--skip-git-repo-check", "--sandbox", "read-only", "-m", "gpt-6-luna", "--search", "-"], plan.Arguments);
    }

    [Fact(DisplayName = "Codex parser treats item.completed errors as non-fatal warnings")]
    public void CodexParserIgnoresErrorItems()
    {
        string[] lines =
        [
            """{"type":"thread.started","thread_id":"thread-w"}""",
            """{"type":"item.completed","item":{"id":"item_0","type":"error","message":"unknown config key"}}""",
            """{"type":"item.completed","item":{"id":"item_1","type":"agent_message","text":"Priya Nair — café"}}""",
            """{"type":"item.completed","item":{"id":"item_2","type":"error","message":"skills budget exceeded"}}""",
        ];
        var parsed = CodexCLIBackend.ParseCodexJSONL(lines);
        Assert.Equal("Priya Nair — café", parsed.FinalText);
        Assert.Equal("thread-w", parsed.ThreadID);
        Assert.Empty(parsed.ToolActivity);
    }

    [Fact(DisplayName = "UserTurnLine escapes newlines and keeps non-ASCII readable")]
    public void UserTurnLineIsOneLine()
    {
        var line = WindowsPromptDelivery.UserTurnLine("a\nb — café");
        Assert.Equal("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"a\\nb — café\"}}\n", line);
    }
}
