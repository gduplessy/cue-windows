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
    public async Task EmptyWorkspaceReturnsDistinctEmptyDirectoriesForConcurrentCalls()
    {
        var paths = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => Task.Run(() => WindowsToolPolicy.EmptyWorkspace(_folder))));

        Assert.Equal(8, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var path in paths)
        {
            Assert.True(Directory.Exists(path));
            Assert.Empty(Directory.EnumerateFileSystemEntries(path));
            Assert.StartsWith("ws-", Path.GetFileName(path), StringComparison.Ordinal);
            Assert.Equal(Path.GetFullPath(_folder), Path.GetDirectoryName(Path.GetFullPath(path)));
        }

        // Deleting one launch's workspace must not affect a sibling launch's workspace.
        File.WriteAllText(Path.Combine(paths[0], "left-behind.txt"), "x");
        WindowsToolPolicy.CleanupWorkspace(paths[0]);

        Assert.False(Directory.Exists(paths[0]));
        Assert.True(Directory.Exists(paths[1]));
        Assert.Empty(Directory.EnumerateFileSystemEntries(paths[1]));
    }

    [Fact]
    public void EmptyWorkspaceSweepsStaleAndLegacyDirectoriesOncePerParent()
    {
        var parent = Path.Combine(_folder, "sweep-" + Guid.NewGuid().ToString("N"));
        var staleWorkspace = Path.Combine(parent, "ws-stale");
        var freshWorkspace = Path.Combine(parent, "ws-fresh");
        var legacyWorkspace = Path.Combine(parent, "empty-workspace");
        Directory.CreateDirectory(staleWorkspace);
        Directory.CreateDirectory(freshWorkspace);
        Directory.CreateDirectory(legacyWorkspace);
        Directory.SetLastWriteTimeUtc(staleWorkspace, DateTime.UtcNow.AddMinutes(-5));
        Directory.SetLastWriteTimeUtc(legacyWorkspace, DateTime.UtcNow.AddMinutes(-5));

        var created = WindowsToolPolicy.EmptyWorkspace(parent);

        Assert.True(Directory.Exists(created));
        Assert.False(Directory.Exists(staleWorkspace));
        Assert.False(Directory.Exists(legacyWorkspace));
        Assert.True(Directory.Exists(freshWorkspace));
    }

    [Fact]
    public void CleanupWorkspaceIgnoresNonWorkspaceDirectories()
    {
        var userDir = Path.Combine(_folder, "user-project");
        Directory.CreateDirectory(userDir);

        WindowsToolPolicy.CleanupWorkspace(userDir);
        WindowsToolPolicy.CleanupWorkspace(null);
        WindowsToolPolicy.CleanupWorkspace("   ");

        Assert.True(Directory.Exists(userDir));
    }

    [Fact]
    public async Task SubprocessRunnerThrowsWhenRequiredWorkingDirectoryIsMissing()
    {
        var launcher = new FakeProcessLauncher();
        var missing = Path.Combine(_folder, "does-not-exist");

        var missingError = Assert.Throws<AgentBackendError.ProcessLaunchFailed>(() =>
            SubprocessRunner.Launch(launcher, new ProcessLaunchSpec
            {
                Executable = "fake.exe",
                WorkingDirectory = missing,
                RequireWorkingDirectory = true,
            }));

        Assert.Contains("working directory", missingError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(launcher.Processes);

        Assert.Throws<AgentBackendError.ProcessLaunchFailed>(() =>
            SubprocessRunner.Launch(launcher, new ProcessLaunchSpec
            {
                Executable = "fake.exe",
                WorkingDirectory = null,
                RequireWorkingDirectory = true,
            }));
        Assert.Empty(launcher.Processes);

        // Non-required launches still fall back to inheriting the parent directory (null).
        await using var process = SubprocessRunner.Launch(launcher, new ProcessLaunchSpec
        {
            Executable = "fake.exe",
            WorkingDirectory = missing,
            RequireWorkingDirectory = false,
        });
        Assert.Same(process, Assert.Single(launcher.Processes));
        Assert.Null(((FakeProcess)process).Spec.WorkingDirectory);
    }

    [Fact]
    public async Task RestrictedClaudeAndCodexCleanUpPerLaunchWorkspaceAfterCompletion()
    {
        using var fake = new FakeCliHost();

        string? claudeWorkspace = null;
        var claudeWorkspaceExistedAtStart = false;
        var claudeRequiredWorkingDir = false;
        fake.Launcher.OnStart = process =>
        {
            claudeWorkspace = process.Spec.WorkingDirectory;
            claudeWorkspaceExistedAtStart = claudeWorkspace is not null && Directory.Exists(claudeWorkspace);
            claudeRequiredWorkingDir = process.Spec.RequireWorkingDirectory;
            process.Stdin.OnClosed = () =>
            {
                process.Emit(FakeCliHost.Init);
                process.Emit(FakeCliHost.Result("ok"));
                process.Exit(0);
            };
        };

        await new ClaudeCLIBackend(fake.Host).RunAsync(
            new AgentRunRequest(AgentRole.ResearchWorker, "q", "sys", allowTools: true, workingDirectory: _folder, readOnly: true));

        Assert.True(claudeRequiredWorkingDir);
        Assert.True(claudeWorkspaceExistedAtStart);
        Assert.NotNull(claudeWorkspace);
        Assert.StartsWith("ws-", Path.GetFileName(claudeWorkspace), StringComparison.Ordinal);
        Assert.False(Directory.Exists(claudeWorkspace));

        string? codexWorkspace = null;
        var codexWorkspaceExistedAtStart = false;
        var codexRequiredWorkingDir = false;
        fake.Launcher.OnStart = process =>
        {
            codexWorkspace = process.Spec.WorkingDirectory;
            codexWorkspaceExistedAtStart = codexWorkspace is not null && Directory.Exists(codexWorkspace);
            codexRequiredWorkingDir = process.Spec.RequireWorkingDirectory;
            process.Stdin.OnClosed = () =>
            {
                process.Emit("""{"type":"item.completed","item":{"type":"agent_message","text":"done"}}""");
                process.Emit("""{"type":"turn.completed"}""");
                process.Exit(0);
            };
        };

        await new CodexCLIBackend(fake.Host).RunAsync(
            new AgentRunRequest(AgentRole.FastCoach, "q", "sys", allowTools: false, workingDirectory: _folder, readOnly: true));

        Assert.True(codexRequiredWorkingDir);
        Assert.True(codexWorkspaceExistedAtStart);
        Assert.NotNull(codexWorkspace);
        Assert.StartsWith("ws-", Path.GetFileName(codexWorkspace), StringComparison.Ordinal);
        Assert.False(Directory.Exists(codexWorkspace));

        string? persistentWorkspace = null;
        var persistentWorkspaceExistedAtStart = false;
        var persistentRequiredWorkingDir = false;
        fake.Launcher.OnStart = process =>
        {
            persistentWorkspace = process.Spec.WorkingDirectory;
            persistentWorkspaceExistedAtStart = persistentWorkspace is not null && Directory.Exists(persistentWorkspace);
            persistentRequiredWorkingDir = process.Spec.RequireWorkingDirectory;
            process.Emit(FakeCliHost.Init);
            process.Stdin.OnLine = _ => process.Emit(FakeCliHost.Result("warm"));
            process.Stdin.OnClosed = () => process.Exit(0);
        };

        await using var session = new ClaudePersistentSession(fake.Host, "sys", _folder, allowTools: true, readOnly: true);
        Assert.Equal("warm", await session.SendTurnAsync("ping"));
        Assert.True(persistentRequiredWorkingDir);
        Assert.True(persistentWorkspaceExistedAtStart);
        Assert.NotNull(persistentWorkspace);
        Assert.True(Directory.Exists(persistentWorkspace));

        await session.StopAsync();
        Assert.False(Directory.Exists(persistentWorkspace));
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
