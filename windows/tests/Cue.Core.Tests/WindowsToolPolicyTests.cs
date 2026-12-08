using Cue.Core.Agents;
using Cue.Core.Agents.Claude;
using Cue.Core.Models;

namespace Cue.Core.Tests;

public sealed class WindowsToolPolicyTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cue-policy-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void DefaultHasNoShellNoMcpNoSkillsAndNoUserSettings()
    {
        var args = Restricted(ToolAccessPolicy.Locked, webSearch: false);

        Assert.Contains("--restricted", args);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Contains("--disable-slash-commands", args);
        Assert.DoesNotContain("--add-dir", args);
        Assert.Equal("Read,Grep,Glob", Value(args, "--tools"));
        Assert.Equal("Read,Grep,Glob", Value(args, "--allowedTools"));
        Assert.Equal("dontAsk", Value(args, "--permission-mode"));
        var denied = Value(args, "--disallowedTools").Split(',');
        foreach (var tool in new[] { "Bash", "PowerShell", "Edit", "Write", "NotebookEdit", "Skill", "WebFetch", "WebSearch" })
        {
            Assert.Contains(tool, denied);
        }
        Assert.DoesNotContain(args, a => a.Contains("mcp__", StringComparison.Ordinal));
        Assert.Equal(["--", "what is new"], args.TakeLast(2));
        Assert.Contains("there is no shell", Value(args, "--append-system-prompt"), StringComparison.Ordinal);
    }

    [Fact]
    public void WebSearchAddsSearchButNotFetch()
    {
        var args = Restricted(ToolAccessPolicy.Locked, webSearch: true);

        Assert.Equal("Read,Grep,Glob,WebSearch", Value(args, "--tools"));
        Assert.Contains("WebFetch", Value(args, "--disallowedTools").Split(','));
        Assert.DoesNotContain("WebSearch", Value(args, "--disallowedTools").Split(','));
    }

    [Fact]
    public void OptInsAddShellNamedServersAndExistingFolders()
    {
        var policy = new ToolAccessPolicy
        {
            AllowShell = true,
            McpServers = ["notes", "*", "a,mcp__x", "notes"],
            Folders = [_folder, "relative", Path.Combine(_folder, "missing")],
        };

        var args = Restricted(policy, webSearch: true);

        Assert.Equal("Bash,Read,Grep,Glob,WebSearch,WebFetch", Value(args, "--tools"));
        Assert.Equal("Bash,Read,Grep,Glob,WebSearch,WebFetch,mcp__notes", Value(args, "--allowedTools"));
        Assert.DoesNotContain("--strict-mcp-config", args);
        Assert.DoesNotContain("Bash", Value(args, "--disallowedTools").Split(','));
        Assert.Equal(_folder, Value(args, "--add-dir"));
        Assert.Single(args, "--add-dir");
        Assert.DoesNotContain("there is no shell", Value(args, "--append-system-prompt"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)] // Sync Recap, which the user starts.
    [InlineData(false, true, false)] // Already runs with no tools.
    public void OnlyReadOnlyToolAgentsAreRestrictedForClaude(bool allowTools, bool readOnly, bool expected) =>
        Assert.Equal(expected, WindowsToolPolicy.RestrictsClaude(allowTools, readOnly));

    [Fact]
    public void CodexIsLockedForEveryReadOnlyRunUnlessAToolRunHasShell()
    {
        var shell = new ToolAccessPolicy { AllowShell = true };

        Assert.True(WindowsToolPolicy.RestrictsCodex(true, true, ToolAccessPolicy.Locked));
        Assert.True(WindowsToolPolicy.RestrictsCodex(false, true, shell));
        Assert.False(WindowsToolPolicy.RestrictsCodex(true, true, shell));
        Assert.False(WindowsToolPolicy.RestrictsCodex(true, false, ToolAccessPolicy.Locked));
    }

    [Fact]
    public void CodexLockTurnsOffShellAndUserConfigAndReplacesSearch()
    {
        string[] built = ["exec", "--json", "--sandbox", "read-only", "--search", "the prompt"];

        var locked = WindowsToolPolicy.AdjustCodex(built, restrict: true);

        Assert.DoesNotContain("--search", locked);
        Assert.Contains("--ignore-user-config", locked);
        Assert.Contains("features.shell_tool=false", locked);
        Assert.Contains("features.unified_exec=false", locked);
        Assert.Contains("web_search=live", locked);
        Assert.Equal("the prompt", locked[^1]);
        Assert.Contains("web_search=disabled", WindowsToolPolicy.AdjustCodex(["exec", "p"], restrict: true));
        Assert.Equal(["exec", "p"], WindowsToolPolicy.AdjustCodex(["exec", "p"], restrict: false));
    }

    [Fact]
    public void EmptyWorkspaceIsEmptiedBeforeUse()
    {
        var first = WindowsToolPolicy.EmptyWorkspace(_folder);
        File.WriteAllText(Path.Combine(first, "left-behind.txt"), "x");

        var second = WindowsToolPolicy.EmptyWorkspace(_folder);

        Assert.Equal(first, second);
        Assert.Empty(Directory.EnumerateFileSystemEntries(second));
    }

    private static IReadOnlyList<string> Restricted(ToolAccessPolicy policy, bool webSearch)
    {
        var spec = ClaudeCLIBackend.BuildLaunchSpec(
            persistent: false, model: "sonnet", effort: "low", systemPrompt: "be brief",
            allowTools: true, readOnly: true, allowWebSearch: webSearch, prompt: "what is new");
        return [.. WindowsToolPolicy.RestrictClaude(spec, policy, webSearch).Arguments];
    }

    private static string Value(IReadOnlyList<string> args, string flag)
    {
        var index = args.ToList().IndexOf(flag);
        Assert.True(index >= 0, $"missing {flag}");
        return args[index + 1];
    }
}
