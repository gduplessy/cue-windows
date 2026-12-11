// Windows-only tests for plan 018 over a fake IProcessLauncher.

using System.Text;
using System.Text.Json;
using Cue.Core.Agents;
using Cue.Core.Agents.Claude;
using static Cue.Core.Tests.FakeCliHost;

namespace Cue.Core.Tests;

public sealed class CliProcessHostTests : IDisposable
{
    private readonly FakeCliHost _fake = new();

    public void Dispose() => _fake.Dispose();

    private static ProcessLaunchSpec Spec => new() { Executable = "fake.exe" };

    private Task<SubprocessResult> RunAsync(
        TimeProvider? time = null,
        int maxStdoutBytes = SubprocessLimits.MaxStdoutBytes,
        double timeoutSeconds = 60,
        CancellationToken cancellationToken = default) =>
        SubprocessRunner.RunAsync(
            _fake.Launcher,
            Spec,
            timeoutSeconds,
            _ => { },
            maxStdoutBytes: maxStdoutBytes,
            registry: _fake.Host.Registry,
            timeProvider: time,
            cancellationToken: cancellationToken);

    private static AgentRunRequest Request(string prompt = "hi", string system = "sys") =>
        new(AgentRole.FastCoach, prompt, system, allowTools: false, workingDirectory: Path.GetTempPath(), effort: "low");

    /// <summary>A one-shot child: answers once its stdin closes.</summary>
    private static Action<FakeProcess> OneShot(params string[] lines) => process =>
        process.Stdin.OnClosed = () =>
        {
            foreach (var line in lines)
            {
                process.Emit(line);
            }
            process.Exit(0);
        };

    /// <summary>A stream-json session: one result per turn, exits when stdin closes.</summary>
    private static Action<FakeProcess> Session(Func<int, string>? reply = null) => process =>
    {
        var turns = 0;
        process.Emit(Init);
        process.Stdin.OnLine = _ => process.Emit((reply ?? (n => Result($"reply {n}")))(++turns));
        process.Stdin.OnClosed = () => process.Exit(0);
    };

    private ClaudePersistentSession NewSession(int maxTurnsBeforeRecycle = 0, CliHost? host = null) =>
        new(host ?? _fake.Host, "system prompt", Path.GetTempPath(), maxTurnsBeforeRecycle: maxTurnsBeforeRecycle);

    // MARK: - SubprocessRunner

    [Fact]
    public async Task RunnerSplitsLinesIncludingAnUnterminatedTail()
    {
        _fake.Launcher.OnStart = process => process.Stdin.OnClosed = () =>
        {
            process.Emit("one\ntwo");
            process.EmitError("warning");
            process.Exit(3);
        };

        var result = await RunAsync();

        Assert.Equal(["one", "two"], result.StdoutLines);
        Assert.Equal("warning", result.Stderr);
        Assert.Equal(3, result.ExitCode);
        Assert.False(result.StdoutTruncated);
        Assert.True(_fake.Launcher.Processes[0].Disposed);
        Assert.Equal(0, _fake.Host.Registry.ActiveCount);
    }

    [Fact]
    public async Task RunnerTimeoutThrowsTimedOutAndClampsToFiveSeconds()
    {
        var time = new FastTimeProvider();

        var error = await Assert.ThrowsAsync<AgentBackendError.TimedOut>(() => RunAsync(time, timeoutSeconds: 1));

        Assert.Equal(1, error.Seconds);
        Assert.Equal(TimeSpan.FromSeconds(5), Assert.Single(time.DueTimes));
        Assert.True(_fake.Launcher.Processes[0].Killed);
        Assert.Equal(0, _fake.Host.Registry.ActiveCount);
    }

    [Fact]
    public async Task RunnerCapsStdout()
    {
        _fake.Launcher.OnStart = OneShot(new string('a', 40), new string('b', 40), new string('c', 40));

        var result = await RunAsync(maxStdoutBytes: 90);

        Assert.True(result.StdoutTruncated);
        Assert.Equal(2, result.StdoutLines.Count);
    }

    [Fact]
    public async Task RunnerCancellationKillsTheChild()
    {
        using var cancellation = new CancellationTokenSource();
        var run = RunAsync(cancellationToken: cancellation.Token);
        await WaitUntilAsync(() => _fake.Launcher.Processes.Count == 1);

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(_fake.Launcher.Processes[0].Killed);
    }

    // MARK: - CliEnvironment

    [Fact]
    public void ClaudeScrubOverridesRemovesHostingSessionVariablesOnly()
    {
        string[] scrubbed =
        [
            "CLAUDECODE", "CLAUDE_PID", "CLAUDE_EFFORT", "ANTHROPIC_BASE_URL",
            "CLAUDE_CODE_ENTRYPOINT", "claude_Agent_sdk_version", "CLAUDE_PREVIEW_X",
        ];
        var parent = scrubbed.Concat(["PATH", "ANTHROPIC_API_KEY", "CLAUDE_CONFIG_DIR"]).ToDictionary(name => name, _ => "v");

        var overrides = CliEnvironment.ClaudeScrubOverrides(parent);

        Assert.Equal(scrubbed.Order(StringComparer.Ordinal), overrides.Keys.Order(StringComparer.Ordinal));
        Assert.All(overrides.Values, Assert.Null);
    }

    [Theory]
    [InlineData("CLAUDE_CODE_GIT_BASH_PATH")]
    [InlineData("claude_code_git_bash_path")]
    public void ClaudeScrubOverridesPreservesGitBashPath(string gitBashVar)
    {
        var parent = new Dictionary<string, string>
        {
            ["CLAUDECODE"] = "1",
            ["CLAUDE_CODE_SSE_PORT"] = "12345",
            [gitBashVar] = @"D:\Tools\Git\bin\bash.exe",
        };

        var overrides = CliEnvironment.ClaudeScrubOverrides(parent);

        Assert.True(overrides.ContainsKey("CLAUDECODE"));
        Assert.Null(overrides["CLAUDECODE"]);
        Assert.True(overrides.ContainsKey("CLAUDE_CODE_SSE_PORT"));
        Assert.Null(overrides["CLAUDE_CODE_SSE_PORT"]);
        Assert.False(overrides.ContainsKey(gitBashVar));
    }

    [Fact]
    public void AuthFailureIsRecognised()
    {
        Assert.True(CliEnvironment.IsAuthFailure("Failed to authenticate: OAuth session expired and could not be refreshed"));
        Assert.False(CliEnvironment.IsAuthFailure("API Error: 529 overloaded"));
    }

    [Fact]
    public async Task ReadinessCombinesInstallationAndProbes()
    {
        var environment = new CliEnvironment(new FakeCliLocator());
        var settings = Cue.Core.Models.AppSettings.Default;
        settings.CodexCLIPath = "missing";

        var report = await environment.CheckReadinessAsync(settings, new FakeProbe());

        Assert.True(report.Installation.HasClaude);
        Assert.False(report.Installation.HasCodex);
        Assert.True(report.Claude!.Supported);
        Assert.Null(report.Codex);
        Assert.Null(report.GitBashPath);
    }

    private sealed class FakeProbe : ICliProbe
    {
        public Task<CliProbeResult> ProbeClaudeAsync(ResolvedCli claude, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CliProbeResult(true, "2.1.299", "ok"));

        public Task<CliProbeResult> ProbeCodexAsync(ResolvedCli codex, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CliProbeResult(true, "0.156.0", "ok"));

        public string? FindGitBash(string? configuredPath = null) => configuredPath;
    }

    // MARK: - One-shot backends

    [Fact]
    public async Task ClaudeOneShotKeepsPromptsOffArgvAndWritesOneLine()
    {
        var prompt = new string('p', 40_000);
        var promptFileSeen = false;
        _fake.Launcher.OnStart = process =>
        {
            promptFileSeen = _fake.PromptFiles.Length == 1;
            OneShot(Init, Result("done"))(process);
        };

        var response = await new ClaudeCLIBackend(_fake.Host).RunAsync(Request(prompt, new string('s', 5_000)));

        Assert.Equal("done", response.Text);
        var child = Assert.Single(_fake.Launcher.Processes);
        Assert.All(child.Spec.Arguments, argument => Assert.True(argument.Length <= 1_024));
        Assert.DoesNotContain("--", child.Spec.Arguments);
        Assert.DoesNotContain(child.Spec.Arguments, argument => argument.Contains("ppp", StringComparison.Ordinal));
        Assert.True(child.Stdin.IsClosed);
        Assert.Equal((byte)'{', child.Stdin.Bytes[0]); // no BOM
        Assert.Equal(child.Stdin.Text.Length - 1, child.Stdin.Text.IndexOf('\n', StringComparison.Ordinal));
        using var turn = JsonDocument.Parse(child.Stdin.Text);
        Assert.Equal(prompt, turn.RootElement.GetProperty("message").GetProperty("content").GetString());
        Assert.True(promptFileSeen);
        Assert.Empty(_fake.PromptFiles); // deleted after exit
    }

    [Fact]
    public async Task ClaudeEnvironmentHasScrubNullsThenSpecOverrides()
    {
        _fake.Launcher.OnStart = OneShot(Result("ok"));
        var host = _fake.Host with { GitBashPath = @"D:\git\bash.exe" };

        await new ClaudeCLIBackend(host).RunAsync(Request());

        var env = _fake.Launcher.Processes[0].Spec.EnvironmentOverrides;
        Assert.Null(env["CLAUDECODE"]);
        Assert.Null(env["CLAUDE_CODE_ENTRYPOINT"]);
        Assert.Equal("0", env["MAX_THINKING_TOKENS"]);
        Assert.Equal(@"D:\git\bash.exe", env["CLAUDE_CODE_GIT_BASH_PATH"]);
        Assert.False(env.ContainsKey("PATH"));
    }

    [Fact]
    public async Task ClaudeFailedResultThrowsTurnFailed()
    {
        _fake.Launcher.OnStart = OneShot(Result("Failed to authenticate: OAuth session expired", isError: true));

        var error = await Assert.ThrowsAsync<AgentBackendError.TurnFailed>(
            () => new ClaudeCLIBackend(_fake.Host).RunAsync(Request()));

        Assert.True(CliEnvironment.IsAuthFailure(error.ResultText));
    }

    [Fact]
    public async Task ClaudeExitWithoutOutputThrows()
    {
        _fake.Launcher.OnStart = process => process.Stdin.OnClosed = () =>
        {
            process.EmitError("boom");
            process.Exit(7);
        };

        var error = await Assert.ThrowsAsync<AgentBackendError.NonZeroExit>(
            () => new ClaudeCLIBackend(_fake.Host).RunAsync(Request()));

        Assert.Equal(7, error.Code);
        Assert.Equal("boom", error.Stderr);
        Assert.Empty(_fake.PromptFiles);
    }

    [Fact]
    public async Task MissingCliThrowsCliNotFound()
    {
        await Assert.ThrowsAsync<AgentBackendError.CliNotFound>(
            () => new ClaudeCLIBackend(_fake.Host, "missing").RunAsync(Request()));
        await Assert.ThrowsAsync<AgentBackendError.CliNotFound>(
            () => new CodexCLIBackend(_fake.Host, "missing").RunAsync(Request()));
        Assert.Empty(_fake.Launcher.Processes);
        Assert.Empty(_fake.PromptFiles);
    }

    [Fact]
    public async Task CodexSendsCombinedPromptOnStdinWithoutScrub()
    {
        _fake.Launcher.OnStart = OneShot(
            """{"type":"thread.started","thread_id":"t1"}""",
            """{"type":"item.started","item":{"type":"web_search"}}""",
            """{"type":"item.completed","item":{"type":"error","message":"mcp transport"}}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":"answer"}}""",
            """{"type":"turn.completed"}""");
        var statuses = new List<string>();

        var response = await new CodexCLIBackend(_fake.Host).RunAsync(Request("user text", "system text"), statuses.Add);

        Assert.Equal("answer", response.Text);
        Assert.Equal("t1", response.SessionID);
        Assert.Equal(["Searching web…"], statuses);
        var child = _fake.Launcher.Processes[0];
        Assert.Equal("-", child.Spec.Arguments[^1]);
        Assert.DoesNotContain(child.Spec.Arguments, argument => argument.Contains("text", StringComparison.Ordinal));
        Assert.Equal("<SYSTEM_INSTRUCTIONS>\nsystem text\n</SYSTEM_INSTRUCTIONS>\n\nuser text", child.Stdin.Text);
        Assert.Equal(Encoding.UTF8.GetByteCount(child.Stdin.Text), child.Stdin.Bytes.Length);
        Assert.True(child.Stdin.IsClosed);
        Assert.Empty(child.Spec.EnvironmentOverrides);
    }

    [Fact]
    public async Task CodexTurnFailureCarriesItsMessage()
    {
        _fake.Launcher.OnStart = OneShot(
            """{"type":"error","message":"400 model_not_found"}""",
            """{"type":"turn.failed","error":{"message":"400 model_not_found: no such model"}}""");

        var error = await Assert.ThrowsAsync<AgentBackendError.TurnFailed>(
            () => new CodexCLIBackend(_fake.Host).RunAsync(Request()));

        Assert.Contains("model_not_found: no such model", error.Message, StringComparison.Ordinal);
    }

    // MARK: - Persistent session

    [Fact]
    public async Task ThreeTurnsReuseOneProcess()
    {
        _fake.Launcher.OnStart = Session();
        await using var session = NewSession();

        string[] messages = ["a", "b", "c"];
        var replies = new List<string>();
        foreach (var message in messages)
        {
            replies.Add(await session.SendTurnAsync(message));
        }

        Assert.Equal(["reply 1", "reply 2", "reply 3"], replies);
        var child = Assert.Single(_fake.Launcher.Processes);
        Assert.Equal(
            string.Concat(messages.Select(WindowsPromptDelivery.UserTurnLine)),
            child.Stdin.Text);
        Assert.False(session.NeedsFreshContext());
        Assert.False(session.IsCurrentlyBusy());
        Assert.Equal(1UL, session.CurrentGeneration());
        Assert.Null(child.Spec.EnvironmentOverrides["CLAUDECODE"]);

        Assert.Equal(0, await session.StopAsync());
        Assert.True(child.Stdin.IsClosed);
        Assert.False(child.Killed);
        Assert.True(child.Disposed);
        Assert.True(session.NeedsFreshContext());
        Assert.Equal(0, _fake.Host.Registry.ActiveCount);
    }

    [Fact]
    public async Task RecyclesAfterMaxTurns()
    {
        _fake.Launcher.OnStart = Session();
        await using var session = NewSession(maxTurnsBeforeRecycle: 2);

        await session.SendTurnAsync("a");
        Assert.False(session.NeedsFreshContext());
        await session.SendTurnAsync("b");

        Assert.True(session.NeedsFreshContext());
        await session.SendTurnAsync("c");
        Assert.Equal(2, _fake.Launcher.Processes.Count);
        Assert.Equal(2UL, session.CurrentGeneration());
        await WaitUntilAsync(() => _fake.Launcher.Processes[0].Disposed);
        Assert.True(_fake.Launcher.Processes[0].Stdin.IsClosed);
        Assert.False(_fake.Launcher.Processes[0].Killed);
    }

    [Fact]
    public async Task ErrorResultFailsTheTurnWithoutRecycling()
    {
        _fake.Launcher.OnStart = Session(n => n == 1 ? Result("Failed to authenticate", isError: true) : Result("back"));
        await using var session = NewSession(maxTurnsBeforeRecycle: 1);

        await Assert.ThrowsAsync<AgentBackendError.TurnFailed>(() => session.SendTurnAsync("a"));

        Assert.False(session.NeedsFreshContext());
        Assert.Equal("back", await session.SendTurnAsync("b"));
        Assert.Single(_fake.Launcher.Processes);
    }

    [Fact]
    public async Task PromptFilesAreDeletedAfterInit()
    {
        _fake.Launcher.OnStart = process => process.Stdin.OnClosed = () => process.Exit(0);
        await using var session = NewSession();

        session.StartIfNeeded();
        Assert.Single(_fake.PromptFiles);
        _fake.Launcher.Processes[0].Emit(Init);

        await WaitUntilAsync(() => _fake.PromptFiles.Length == 0);
        Assert.False(session.NeedsFreshContext());
    }

    [Fact]
    public async Task ExitBeforeInitDeletesPromptFilesAndFailsTheTurn()
    {
        _fake.Launcher.OnStart = process => process.Stdin.OnLine = _ =>
        {
            process.EmitError("crashed");
            process.Exit(9);
        };
        await using var session = NewSession();

        var error = await Assert.ThrowsAsync<AgentBackendError.NonZeroExit>(() => session.SendTurnAsync("a"));

        Assert.Equal(9, error.Code);
        Assert.Equal("crashed", error.Stderr);
        Assert.True(session.NeedsFreshContext());
        await WaitUntilAsync(() => _fake.PromptFiles.Length == 0 && _fake.Host.Registry.ActiveCount == 0);
    }

    [Fact]
    public async Task TurnTimeoutKillsTheProcess()
    {
        var host = _fake.Host with { TimeProvider = new FastTimeProvider() };
        await using var session = NewSession(host: host);

        var error = await Assert.ThrowsAsync<AgentBackendError.TimedOut>(() => session.SendTurnAsync("a", timeoutSeconds: 1));

        Assert.Equal(5, error.Seconds);
        Assert.True(_fake.Launcher.Processes[0].Killed);
        Assert.True(session.NeedsFreshContext());
        Assert.False(session.IsCurrentlyBusy());
    }

    [Fact]
    public async Task CancellationKillsTheProcessAndBusyRefusesASecondTurn()
    {
        using var cancellation = new CancellationTokenSource();
        await using var session = NewSession();
        var turn = session.SendTurnAsync("a", cancellationToken: cancellation.Token);
        await WaitUntilAsync(() => _fake.Launcher.Processes.Count == 1);

        Assert.True(session.IsCurrentlyBusy());
        await Assert.ThrowsAsync<AgentBackendError.ProcessLaunchFailed>(() => session.SendTurnAsync("b"));
        Assert.Null(await session.TrySendTurnIfIdleAsync("b"));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        Assert.True(_fake.Launcher.Processes[0].Killed);
        Assert.False(session.IsCurrentlyBusy());
    }

    [Fact]
    public async Task PrewarmPingsOnceAndDoesNotCountTowardRecycle()
    {
        _fake.Launcher.OnStart = Session();
        await using var session = NewSession(maxTurnsBeforeRecycle: 2);

        await Task.WhenAll(session.PrewarmAsync(), session.PrewarmAsync());
        await session.PrewarmAsync();
        var reply = await session.SendTurnAsync("a");

        Assert.Equal("reply 2", reply);
        Assert.False(session.NeedsFreshContext());
        Assert.Contains("warm", _fake.Launcher.Processes[0].Stdin.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopKillsAProcessThatIgnoresStdinClose()
    {
        var host = _fake.Host with { TimeProvider = new FastTimeProvider() };
        var session = NewSession(host: host);
        session.StartIfNeeded();

        var exitCode = await session.StopAsync();

        Assert.Null(exitCode);
        Assert.True(_fake.Launcher.Processes[0].Killed);
    }

    [Fact]
    public async Task StopDuringWaitingPrewarmPreventsSpawnAndRejectsSubsequentTurns()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.Launcher.OnStart = process =>
        {
            process.Emit(Init);
            process.Stdin.OnLine = _ => started.TrySetResult();
            process.Stdin.OnClosed = () => process.Exit(0);
        };
        await using var session = NewSession();

        var prewarm = session.PrewarmAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var waitingTurn = session.SendTurnAsync("after-prewarm");

        await session.StopAsync();
        await prewarm;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingTurn);
        Assert.Single(_fake.Launcher.Processes);
        Assert.Equal(0, _fake.Host.Registry.ActiveCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.SendTurnAsync("after-stop"));
        Assert.Null(await session.TrySendTurnIfIdleAsync("after-stop"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.PrewarmAsync());
    }

    [Fact]
    public async Task StopDuringSlowProcessStartKillsAbandonedChildAndCleansUp()
    {
        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowLaunchToFinish = new ManualResetEventSlim(false);
        _fake.Launcher.OnStart = _ =>
        {
            launchEntered.TrySetResult();
            allowLaunchToFinish.Wait(TimeSpan.FromSeconds(5));
        };
        await using var session = NewSession();

        var turn = Task.Run(() => session.SendTurnAsync("slow-start"));
        await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            await session.StopAsync();
        }
        finally
        {
            allowLaunchToFinish.Set();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        var child = Assert.Single(_fake.Launcher.Processes);
        Assert.True(child.Killed);
        Assert.True(child.Disposed);
        Assert.Equal(0, _fake.Host.Registry.ActiveCount);
        Assert.Empty(_fake.PromptFiles);
        Assert.Null(await session.TrySendTurnIfIdleAsync("after-stop"));
    }

    [Fact]
    public async Task TrySendTurnIfIdleReturnsNullImmediatelyDuringSlowPrewarmLaunch()
    {
        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowLaunchToFinish = new ManualResetEventSlim(false);
        _fake.Launcher.OnStart = process =>
        {
            launchEntered.TrySetResult();
            allowLaunchToFinish.Wait(TimeSpan.FromSeconds(5));
            Session()(process);
        };
        await using var session = NewSession();

        var prewarm = session.PrewarmAsync();
        await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            var result = await session.TrySendTurnIfIdleAsync("overflow-query").WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Null(result);
        }
        finally
        {
            allowLaunchToFinish.Set();
        }

        await prewarm;
    }

    [Fact]
    public async Task EmptyErrorResultThrowsTurnFailedWithErrorsOrFallback()
    {
        _fake.Launcher.OnStart = OneShot(
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"","errors":["API 529 overloaded","rate limited"],"session_id":"s1"}""");
        var withErrors = await Assert.ThrowsAsync<AgentBackendError.TurnFailed>(
            () => new ClaudeCLIBackend(_fake.Host).RunAsync(Request()));
        Assert.Equal("API 529 overloaded; rate limited", withErrors.ResultText);

        _fake.Launcher.OnStart = OneShot(
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"   ","session_id":"s1"}""");
        var noDetail = await Assert.ThrowsAsync<AgentBackendError.TurnFailed>(
            () => new ClaudeCLIBackend(_fake.Host).RunAsync(Request()));
        Assert.Equal("CLI turn returned is_error with no detail", noDetail.ResultText);

        _fake.Launcher.OnStart = Session(_ =>
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"","session_id":"s1"}""");
        await using var session = NewSession();
        var persistentError = await Assert.ThrowsAsync<AgentBackendError.TurnFailed>(() => session.SendTurnAsync("a"));
        Assert.Equal("CLI turn returned is_error with no detail", persistentError.ResultText);
    }

    [Fact]
    public async Task PersistentEmptyNonErrorResultThrowsEmptyOutputWithoutRecycling()
    {
        _fake.Launcher.OnStart = Session(n => n == 1
            ? """{"type":"result","subtype":"success","is_error":false,"result":"   ","session_id":"s1"}"""
            : Result("real answer"));
        await using var session = NewSession(maxTurnsBeforeRecycle: 1);

        await Assert.ThrowsAsync<AgentBackendError.EmptyOutput>(() => session.SendTurnAsync("a"));
        Assert.False(session.NeedsFreshContext());
        Assert.Single(_fake.Launcher.Processes);

        Assert.Equal("real answer", await session.SendTurnAsync("b"));
        Assert.True(session.NeedsFreshContext());
        Assert.Single(_fake.Launcher.Processes);
    }
}
