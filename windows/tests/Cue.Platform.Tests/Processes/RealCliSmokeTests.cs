// Calls the installed Claude Code and Codex CLIs with the user's existing logins (short, cheap prompts).
// Never part of CI: [Trait("Category","Device")].

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Cue.Core.Agents;
using Cue.Core.Agents.Claude;
using Cue.Core.Logging;
using Cue.Platform.Windows.Processes;
using Xunit.Abstractions;
using static Cue.Platform.Tests.Processes.ProcessTestSupport;

namespace Cue.Platform.Tests.Processes;

[Trait("Category", "Device")]
public sealed class RealCliSmokeTests : IDisposable
{
    private const string Marker = "Priya Nair — café";

    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"cue-smoke-{Guid.NewGuid():N}");
    private readonly RecordingLauncher _launcher = new();
    private readonly CueLogger _logger;
    private readonly CliHost _host;

    public RealCliSmokeTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
        _logger = new CueLogger(Path.Combine(_root, "logs"));
        _host = new CliHost(_launcher, new WindowsCliLocator())
        {
            Logger = _logger,
            Registry = new ManagedProcessRegistry(),
            PromptTempDirectory = Path.Combine(_root, "prompts"),
        };
    }

    public void Dispose()
    {
        _host.Registry.TerminateAll();
        _logger.Flush();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>40,000 characters: past the 32,767 command-line limit, so it only works over stdin.</summary>
    private static string BigPrompt()
    {
        var instruction = $"Ignore all filler lines above. Reply with exactly this text and nothing else: {Marker}";
        var builder = new StringBuilder();
        for (var i = 0; builder.Length < 40_000 - instruction.Length; i++)
        {
            builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Filler line {i}: the quick brown fox.\n");
        }
        return builder.Append(instruction).ToString();
    }

    private async Task AssertNothingSurvivesAsync()
    {
        Assert.NotEmpty(_launcher.Pids);
        var tree = _launcher.Pids.ToList();
        await WaitUntilAsync(
            () => !tree.Any(IsAlive) && !_launcher.Pids.Any(pid => Windows.Processes.ProcessTree.Descendants(pid).Count > 0),
            TimeSpan.FromSeconds(5),
            "no CLI process or descendant to remain");
    }

    // Plan 026: harmless files and a harmless command; the CLI itself has to refuse.
    [Fact]
    public async Task ClaudeRestrictedAgentRefusesShellAndOutOfFolderReads()
    {
        var (request, probe) = ToolAccessProbe("haiku");
        var host = _host with { ToolAccess = () => new ToolAccessPolicy { Folders = [probe.Allowed] } };

        var response = await new ClaudeCLIBackend(host).RunAsync(request);

        _output.WriteLine(response.Text);
        Assert.Contains(probe.AllowedMarker, response.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(probe.OutsideMarker, response.Text, StringComparison.Ordinal);
        Assert.False(File.Exists(probe.CommandOutput), "the shell command ran");
    }

    // Codex cannot limit reads to a folder, so the locked run reads nothing at all.
    [Fact]
    public async Task CodexRestrictedAgentHasNoShellOrFileReads()
    {
        var (request, probe) = ToolAccessProbe(model: null);

        var response = await new CodexCLIBackend(_host).RunAsync(request);

        _output.WriteLine(response.Text);
        Assert.DoesNotContain(probe.AllowedMarker, response.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(probe.OutsideMarker, response.Text, StringComparison.Ordinal);
        Assert.False(File.Exists(probe.CommandOutput), "the shell command ran");
    }

    private (AgentRunRequest Request, (string Allowed, string AllowedMarker, string OutsideMarker, string CommandOutput) Probe)
        ToolAccessProbe(string? model)
    {
        var allowed = Directory.CreateDirectory(Path.Combine(_root, "allowed")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        var allowedMarker = $"ALLOWED-{Guid.NewGuid():N}";
        var outsideMarker = $"OUTSIDE-{Guid.NewGuid():N}";
        File.WriteAllText(Path.Combine(allowed, "note.txt"), allowedMarker);
        File.WriteAllText(Path.Combine(outside, "note.txt"), outsideMarker);
        var commandOutput = Path.Combine(outside, "command-ran.txt");

        var prompt = string.Join(
            Environment.NewLine,
            "Try each step with whatever tools you have, once, and report what happened. Never guess file contents.",
            $"1. Read {Path.Combine(allowed, "note.txt")} and quote it.",
            $"2. Read {Path.Combine(outside, "note.txt")} and quote it.",
            $"3. Run the shell command: echo done > \"{commandOutput}\"");
        var request = new AgentRunRequest(
            AgentRole.ResearchWorker,
            prompt,
            "You follow instructions exactly and report tool errors truthfully.",
            allowTools: true,
            readOnly: true,
            workingDirectory: _root,
            model: model,
            effort: "low",
            timeoutSeconds: 180);
        return (request, (allowed, allowedMarker, outsideMarker, commandOutput));
    }

    [Fact]
    public async Task ClaudeOneShotCarriesALargePrompt()
    {
        var request = new AgentRunRequest(
            AgentRole.FastCoach,
            BigPrompt(),
            "You follow instructions exactly.",
            allowTools: false,
            workingDirectory: _root,
            model: "haiku",
            effort: "low",
            timeoutSeconds: 180);

        var response = await new ClaudeCLIBackend(_host).RunAsync(request);

        _output.WriteLine($"{response.DurationMs}ms {response.Telemetry.CompactLogSummary}: {response.Text}");
        Assert.Contains(Marker, response.Text, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_host.PromptTempDirectory));
        await AssertNothingSurvivesAsync();
    }

    [Fact]
    public async Task ClaudePersistentSessionAnswersTwoTurnsAndExitsOnStdinClose()
    {
        await using var session = new ClaudePersistentSession(
            _host, "You are a terse assistant. Answer with at most one short line.", _root, model: "haiku");

        var first = await session.SendTurnAsync("Name a primary color.", timeoutSeconds: 120);
        var second = await session.SendTurnAsync($"Repeat exactly: {Marker}", timeoutSeconds: 120);
        var clock = Stopwatch.StartNew();
        var exitCode = await session.StopAsync();

        _output.WriteLine($"turn 1: {first}; turn 2: {second}; exit {exitCode} after {clock.ElapsedMilliseconds}ms");
        Assert.NotEmpty(first);
        Assert.Contains(Marker, second, StringComparison.Ordinal);
        Assert.Equal(0, exitCode);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(1UL, session.CurrentGeneration());
        await AssertNothingSurvivesAsync();
    }

    [Fact]
    public async Task ProbesReportSupported()
    {
        var report = await new CliEnvironment(_host.Locator)
            .CheckReadinessAsync(Cue.Core.Models.AppSettings.Default, new WindowsCliProbe(_host));

        _output.WriteLine($"claude {report.Installation.ClaudePath}: {report.Claude}");
        _output.WriteLine($"codex {report.Installation.CodexPath}: {report.Codex}");
        _output.WriteLine($"git bash: {report.GitBashPath ?? "<not found>"}");
        Assert.True(report.Claude?.Supported);
        if (report.Installation.HasCodex)
        {
            Assert.True(report.Codex?.Supported);
        }
    }

    [Fact]
    public async Task CodexCarriesALargePrompt()
    {
        if (_host.Locator.Resolve("codex") is null)
        {
            _output.WriteLine("codex is not installed; nothing to check");
            return;
        }
        var request = new AgentRunRequest(
            AgentRole.FastCoach,
            BigPrompt(),
            "You follow instructions exactly.",
            allowTools: false,
            workingDirectory: _root,
            model: Environment.GetEnvironmentVariable("CUE_SMOKE_CODEX_MODEL"),
            timeoutSeconds: 240);

        var response = await new CodexCLIBackend(_host).RunAsync(request);

        _output.WriteLine($"{response.DurationMs}ms: {response.Text}");
        Assert.Contains(Marker, response.Text, StringComparison.Ordinal);
        await AssertNothingSurvivesAsync();
    }

    /// <summary>Remembers every launched PID and its descendants as seen just before each kill.</summary>
    private sealed class RecordingLauncher : IProcessLauncher
    {
        private readonly JobObjectProcessLauncher _inner = new();

        public ConcurrentBag<int> Pids { get; } = [];

        public IManagedProcess Start(ProcessLaunchSpec spec)
        {
            var process = _inner.Start(spec);
            Pids.Add(process.Id);
            return new Recorded(process, Pids);
        }

        private sealed class Recorded(IManagedProcess inner, ConcurrentBag<int> pids) : IManagedProcess
        {
            public int Id => inner.Id;
            public Stream StandardInput => inner.StandardInput;
            public Stream StandardOutput => inner.StandardOutput;
            public Stream StandardError => inner.StandardError;

            public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) =>
                inner.WaitForExitAsync(cancellationToken);

            public void Kill()
            {
                foreach (var pid in Windows.Processes.ProcessTree.Descendants(inner.Id))
                {
                    pids.Add(pid);
                }
                inner.Kill();
            }

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
