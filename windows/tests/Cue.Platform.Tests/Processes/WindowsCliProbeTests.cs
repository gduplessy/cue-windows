using System.Text;
using Cue.Core.Agents;
using Cue.Core.Logging;
using Cue.Platform.Windows.Processes;

namespace Cue.Platform.Tests.Processes;

public sealed class WindowsCliProbeTests : IDisposable
{
    private static readonly ResolvedCli ClaudeCli = new(@"C:\fake\claude.exe", default, @"C:\fake\claude.exe");
    private static readonly ResolvedCli CodexCli = new(@"C:\fake\codex.exe", default, @"C:\fake\codex.exe");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"cue-probe-tests-{Guid.NewGuid():N}");
    private readonly CueLogger _logger;

    public WindowsCliProbeTests()
    {
        Directory.CreateDirectory(_root);
        _logger = new CueLogger(Path.Combine(_root, "logs"));
    }

    public void Dispose()
    {
        _logger.Flush();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(string relativePath, string content = "")
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private WindowsCliProbe CreateProbe(
        IProcessLauncher launcher,
        IReadOnlyDictionary<string, string>? parentEnvironment = null,
        string? gitBashPath = null)
    {
        var env = parentEnvironment ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var host = new CliHost(launcher, new StubLocator())
        {
            Logger = _logger,
            Registry = new ManagedProcessRegistry(),
            PromptTempDirectory = Path.Combine(_root, "prompts"),
            GitBashPath = gitBashPath,
            ParentEnvironment = () => env,
        };
        return new WindowsCliProbe(host);
    }

    [Fact]
    public async Task ProbeClaudeAsyncPassesWhenRestrictedAndPromptFileFlagsAreSupported()
    {
        var launcher = new StubLauncher(spec => spec.Arguments switch
        {
            ["--version"] => (0, "2.1.339 (Claude Code)\n", ""),
            ["--restricted", "--system-prompt-file", _] => (1, "", "Error: System prompt file not found\n"),
            ["--append-system-prompt-file", _] => (1, "", "Error: Append system prompt file not found\n"),
            _ => (1, "", "unexpected arguments"),
        });
        var env = new Dictionary<string, string>
        {
            ["CLAUDECODE"] = "1",
            ["CLAUDE_CODE_GIT_BASH_PATH"] = @"D:\Tools\Git\bin\bash.exe",
        };
        var probe = CreateProbe(launcher, env);

        var result = await probe.ProbeClaudeAsync(ClaudeCli);

        Assert.True(result.Supported);
        Assert.Equal("2.1.339 (Claude Code)", result.Version);
        Assert.Equal(3, launcher.Specs.Count);
        Assert.Equal("--restricted", launcher.Specs[1].Arguments[0]);
        Assert.Equal("--system-prompt-file", launcher.Specs[1].Arguments[1]);
        Assert.Equal("--append-system-prompt-file", launcher.Specs[2].Arguments[0]);
        Assert.Null(launcher.Specs[1].EnvironmentOverrides["CLAUDECODE"]);
        Assert.False(launcher.Specs[1].EnvironmentOverrides.ContainsKey("CLAUDE_CODE_GIT_BASH_PATH"));
    }

    [Fact]
    public async Task ProbeClaudeAsyncReturnsUnsupportedWhenRestrictedFlagIsUnknown()
    {
        var launcher = new StubLauncher(spec => spec.Arguments switch
        {
            ["--version"] => (0, "2.1.200 (Claude Code)\n", ""),
            ["--restricted", "--system-prompt-file", _] => (1, "", "error: unknown option '--restricted'\n"),
            ["--append-system-prompt-file", _] => (1, "", "Error: Append system prompt file not found\n"),
            _ => (1, "", "unexpected arguments"),
        });
        var probe = CreateProbe(launcher);

        var result = await probe.ProbeClaudeAsync(ClaudeCli);

        Assert.False(result.Supported);
        Assert.Equal("2.1.200 (Claude Code)", result.Version);
        Assert.Contains("--restricted", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeCodexAsyncPassesWhenStdinAndIgnoreUserConfigAreSupported()
    {
        var launcher = new StubLauncher(spec => spec.Arguments switch
        {
            ["--version"] => (0, "codex-cli 0.174.0\n", ""),
            ["exec", "--help"] => (
                0,
                "Usage: codex exec\nIf `-` is used, instructions are read from stdin.\n  --ignore-user-config  Do not load user config\n",
                ""),
            _ => (1, "", "unexpected arguments"),
        });
        var probe = CreateProbe(launcher);

        var result = await probe.ProbeCodexAsync(CodexCli);

        Assert.True(result.Supported);
        Assert.Equal("codex-cli 0.174.0", result.Version);
        Assert.Equal(2, launcher.Specs.Count);
    }

    [Fact]
    public async Task ProbeCodexAsyncReturnsUnsupportedWhenIgnoreUserConfigIsMissing()
    {
        var launcher = new StubLauncher(spec => spec.Arguments switch
        {
            ["--version"] => (0, "codex-cli 0.156.0\n", ""),
            ["exec", "--help"] => (0, "Usage: codex exec\nIf `-` is used, instructions are read from stdin.\n", ""),
            _ => (1, "", "unexpected arguments"),
        });
        var probe = CreateProbe(launcher);

        var result = await probe.ProbeCodexAsync(CodexCli);

        Assert.False(result.Supported);
        Assert.Equal("codex-cli 0.156.0", result.Version);
        Assert.Contains("--ignore-user-config", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void FindGitBashPrefersExplicitPathThenParentEnvironment()
    {
        var explicitBash = Write(@"explicit\bash.exe");
        var hostBash = Write(@"host\bash.exe");
        var envBash = Write(@"env\bash.exe");
        var env = new Dictionary<string, string>
        {
            ["CLAUDE_CODE_GIT_BASH_PATH"] = envBash,
        };
        var launcher = new StubLauncher(_ => (0, "", ""));

        var probeWithoutHostPath = CreateProbe(launcher, env);
        var probeWithHostPath = CreateProbe(launcher, env, gitBashPath: hostBash);

        Assert.Equal(explicitBash, probeWithoutHostPath.FindGitBash(explicitBash));
        Assert.Equal(envBash, probeWithoutHostPath.FindGitBash());
        Assert.Equal(envBash, probeWithoutHostPath.FindGitBash(Path.Combine(_root, "missing", "bash.exe")));
        Assert.Equal(explicitBash, probeWithHostPath.FindGitBash(explicitBash));
        Assert.Equal(hostBash, probeWithHostPath.FindGitBash());
    }

    private sealed class StubLocator : ICliLocator
    {
        public ResolvedCli? Resolve(string name, string overridePath = "") => null;
    }

    private sealed class StubLauncher(Func<ProcessLaunchSpec, (int ExitCode, string Stdout, string Stderr)> handler) : IProcessLauncher
    {
        public List<ProcessLaunchSpec> Specs { get; } = [];

        public IManagedProcess Start(ProcessLaunchSpec spec)
        {
            Specs.Add(spec);
            var (exitCode, stdout, stderr) = handler(spec);
            return new StubProcess(exitCode, stdout, stderr);
        }
    }

    private sealed class StubProcess(int exitCode, string stdout, string stderr) : IManagedProcess
    {
        private readonly MemoryStream _stdin = new();
        private readonly MemoryStream _stdout = new(Encoding.UTF8.GetBytes(stdout), writable: false);
        private readonly MemoryStream _stderr = new(Encoding.UTF8.GetBytes(stderr), writable: false);

        public int Id => 4242;
        public Stream StandardInput => _stdin;
        public Stream StandardOutput => _stdout;
        public Stream StandardError => _stderr;

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) => Task.FromResult(exitCode);

        public void Kill()
        {
        }

        public ValueTask DisposeAsync()
        {
            _stdin.Dispose();
            _stdout.Dispose();
            _stderr.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
