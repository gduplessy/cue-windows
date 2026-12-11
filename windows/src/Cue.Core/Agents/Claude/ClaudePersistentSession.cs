// Ported from macos/Sources/CueCore/Agents/Claude/ClaudePersistentSession.swift @ upstream 3c93cab
// Windows: the actor is a sealed class whose state is guarded by one lock; no await happens inside it.
// Differences: prompt files and env scrub (see ClaudeCLIBackend.PrepareLaunch); orderly shutdown closes stdin and
// waits before killing the tree (recycle and StopAsync), while timeout/cancel kill at once; a failed `result`
// raises AgentBackendError.TurnFailed and leaves the process alive and the recycle counter unchanged.

using System.Globalization;

namespace Cue.Core.Agents.Claude;

/// <summary>
/// Long-lived bidirectional <c>claude -p --input-format stream-json --output-format stream-json</c> process.
/// Keeps the system prompt, tool/MCP schemas, and prior turns hot in Anthropic's prompt cache
/// for both low-latency pure-reasoning coaching and warm tool-enabled research workers.
/// </summary>
public sealed class ClaudePersistentSession : IAsyncDisposable
{
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(10);

    private readonly CliHost _host;
    private readonly string _cliPathOverride;
    private readonly string _systemPrompt;
    private readonly string? _model;
    private readonly string? _effort;
    private readonly bool _allowTools;
    private readonly bool _readOnly;
    private readonly bool _allowWebSearch;
    private readonly string _workingDirectory;
    private readonly int _maxTurnsBeforeRecycle;
    private readonly int? _maxTurnsPerRequest;
    private readonly bool? _disableThinking;
    private readonly bool _includeMCPServers;
    private readonly bool _includeCloudMCPServers;
    private readonly bool _includeUserSkills;

    private readonly Lock _lock = new();
    private Child? _child;
    private Task<int?> _lastShutdown = Task.FromResult<int?>(null);
    private ulong _processGeneration;
    private int _turnsInCurrentProcess;
    private Task? _inFlightPrewarm;
    private CancellationTokenSource? _prewarmCancellation;
    private TaskCompletionSource<string>? _pending;
    private string _assistantFallback = "";
    private Action<string>? _activeStatusHandler;
    private string _activeTurnLabel = "persistent";
    private string _activeTurnPrompt = "";
    private DateTimeOffset _activeTurnStartedAt;
    private ClaudeToolCallTracker _toolTracker;
    private bool _isBusy;
    private bool _isWarmed;

    public ClaudePersistentSession(
        CliHost host,
        string systemPrompt,
        string workingDirectory,
        string cliPathOverride = "",
        string? model = "claude-haiku-4-5",
        string? effort = "low",
        bool allowTools = false,
        bool readOnly = true,
        bool allowWebSearch = true,
        int maxTurnsBeforeRecycle = 0,
        int? maxTurnsPerRequest = null,
        bool? disableThinking = null,
        bool includeMCPServers = true,
        bool includeCloudMCPServers = true,
        bool includeUserSkills = true)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(systemPrompt);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        _host = host;
        _cliPathOverride = cliPathOverride;
        _systemPrompt = systemPrompt;
        _model = model;
        _effort = effort;
        _allowTools = allowTools;
        _readOnly = readOnly;
        _allowWebSearch = allowWebSearch;
        _maxTurnsBeforeRecycle = maxTurnsBeforeRecycle;
        _workingDirectory = workingDirectory;
        _maxTurnsPerRequest = maxTurnsPerRequest;
        _disableThinking = disableThinking;
        _includeMCPServers = includeMCPServers;
        _includeCloudMCPServers = includeCloudMCPServers;
        _includeUserSkills = includeUserSkills;
        _toolTracker = new ClaudeToolCallTracker("persistent", host.Logger);
    }

    public ulong ProcessGeneration
    {
        get
        {
            lock (_lock)
            {
                return _processGeneration;
            }
        }
    }

    public bool IsCurrentlyBusy()
    {
        lock (_lock)
        {
            return _isBusy || _inFlightPrewarm is not null;
        }
    }

    public ulong CurrentGeneration() => ProcessGeneration;

    /// <summary>
    /// Returns <c>true</c> when no running subprocess is currently alive (e.g. before initial launch,
    /// after <c>maxTurnsBeforeRecycle</c> teardown, or after an unexpected exit), so callers can
    /// re-seed full context before constructing the next turn's prompt.
    /// </summary>
    public bool NeedsFreshContext()
    {
        lock (_lock)
        {
            return _child is not { IsRunning: true };
        }
    }

    /// <summary>
    /// Starts the persistent subprocess and sends a tiny warm-up ping if not yet warmed,
    /// so turn 1 of the call hits a warm process and cached prompt prefix.
    /// </summary>
    public Task PrewarmAsync()
    {
        lock (_lock)
        {
            if (_isWarmed && _child is { IsRunning: true })
            {
                return Task.CompletedTask;
            }
            if (_inFlightPrewarm is { } existing)
            {
                return existing;
            }
            if (_isBusy)
            {
                return Task.CompletedTask;
            }

            var cancellation = new CancellationTokenSource();
            _prewarmCancellation = cancellation;
            // The ping's cleanup takes the lock, so the field is assigned before it can be cleared.
            var task = Task.Run(() => RunPrewarmPingAsync(cancellation));
            _inFlightPrewarm = task;
            return task;
        }
    }

    private async Task RunPrewarmPingAsync(CancellationTokenSource cancellation)
    {
        try
        {
            lock (_lock)
            {
                if (cancellation.IsCancellationRequested || _prewarmCancellation != cancellation || _isBusy)
                {
                    return;
                }
                _isBusy = true;
            }

            var label = _allowTools ? "prewarm.research" : "prewarm.coach";
            var started = _host.TimeProvider.GetUtcNow();
            try
            {
                await ExecuteTurnAsync(
                    """Reply with JSON: {"warm":true}""",
                    label,
                    timeoutSeconds: 45,
                    onStatus: null,
                    countsTowardRecycle: false,
                    cancellation.Token).ConfigureAwait(false);
                var ms = (int)(_host.TimeProvider.GetUtcNow() - started).TotalMilliseconds;
                _host.Logger.Info("prewarm", $"[{label}] ready in {ms}ms (model={_model ?? "default"})");
                _host.Logger.RecordMetric(
                    stage: label,
                    durationMs: ms,
                    fields: new Dictionary<string, string>(StringComparer.Ordinal) { ["model"] = _model ?? "default" });
            }
            catch (Exception ex)
            {
                // Swift catches every error here: a failed warm-up never fails the caller.
                lock (_lock)
                {
                    _isWarmed = false;
                }
                _host.Logger.Warn("prewarm", $"[{label}] failed: {ex.Message}");
            }
        }
        finally
        {
            lock (_lock)
            {
                if (_prewarmCancellation == cancellation)
                {
                    _inFlightPrewarm = null;
                    _prewarmCancellation = null;
                }
            }
            cancellation.Dispose();
        }
    }

    public void StartIfNeeded()
    {
        lock (_lock)
        {
            StartIfNeededLocked();
        }
    }

    private void StartIfNeededLocked()
    {
        if (_child is { IsRunning: true })
        {
            return;
        }
        // Tear down any stale subprocess state WITHOUT cancelling an in-flight prewarm task
        // (this runs inside the prewarm turn too).
        TearDownProcessLocked(graceful: false);

        var cli = _host.RequireCli("claude", _cliPathOverride);
        var spec = ClaudeCLIBackend.BuildLaunchSpec(
            persistent: true,
            model: _model,
            effort: _effort,
            systemPrompt: _systemPrompt,
            allowTools: _allowTools,
            readOnly: _readOnly,
            allowWebSearch: _allowWebSearch,
            prompt: null,
            maxTurns: _maxTurnsPerRequest,
            disableThinking: _disableThinking,
            includeMCPServers: _includeMCPServers,
            includeCloudMCPServers: _includeCloudMCPServers,
            includeUserSkills: _includeUserSkills);

        var (launch, plan) = ClaudeCLIBackend.PrepareLaunch(
            _host, cli, spec, _workingDirectory, _allowTools, _readOnly, _allowWebSearch);
        var restrictedWorkspace = launch.RequireWorkingDirectory ? launch.WorkingDirectory : null;
        IManagedProcess process;
        try
        {
            process = SubprocessRunner.Launch(_host.Launcher, launch);
        }
        catch
        {
            ClaudeCLIBackend.DeleteTempFiles(plan.TempFiles, _host.Logger);
            WindowsToolPolicy.CleanupWorkspace(restrictedWorkspace);
            throw;
        }
        _host.Registry.Register(process);

        var child = new Child(process, plan.TempFiles, restrictedWorkspace);
        _child = child;
        _processGeneration++;
        _turnsInCurrentProcess = 0;

        var lines = new ClaudeStreamLineBuffer();
        child.Stdout = SubprocessRunner.ReadToEndAsync(process.StandardOutput, (buffer, count) =>
        {
            foreach (var line in lines.Append(buffer.AsSpan(0, count)))
            {
                HandleStdoutLine(line, child);
            }
        });
        child.Stderr = SubprocessRunner.ReadToEndAsync(
            process.StandardError,
            (buffer, count) => child.StderrTail.Append(buffer.AsSpan(0, count)));
        child.Supervisor = Task.Run(() => SuperviseAsync(child));
    }

    /// <summary>Waits for the child to end, drains its pipes, then releases it.</summary>
    private async Task SuperviseAsync(Child child)
    {
        await Task.WhenAny(child.Stdout, child.Exit).ConfigureAwait(false);
        var readers = Task.WhenAll(child.Stdout, child.Stderr);
        await Task.WhenAny(readers, Task.Delay(SubprocessRunner.DrainGrace)).ConfigureAwait(false);

        bool unexpected;
        lock (_lock)
        {
            unexpected = _child == child;
        }
        // During an orderly shutdown the shutdown task decides when to kill; otherwise the child is finished.
        if (!unexpected)
        {
            await child.Exit.ConfigureAwait(false);
            await Task.WhenAny(readers, Task.Delay(SubprocessRunner.DrainGrace)).ConfigureAwait(false);
        }
        if (!child.Exit.IsCompleted)
        {
            await Task.WhenAny(child.Exit, Task.Delay(SubprocessRunner.DrainGrace)).ConfigureAwait(false);
        }
        var exitCode = child.Exit.IsCompletedSuccessfully ? child.Exit.Result : (int?)null;
        // MCP grandchildren may still hold the pipes: killing the tree produces EOF.
        child.Process.Kill();
        await readers.ConfigureAwait(false);

        HandleStreamEnded(child, exitCode);
        ClaudeCLIBackend.DeleteTempFiles(child.TempFiles, _host.Logger);
        _host.Registry.Unregister(child.Process);
        await child.Process.DisposeAsync().ConfigureAwait(false);
        WindowsToolPolicy.CleanupWorkspace(child.RestrictedWorkspace);
    }

    private void HandleStdoutLine(string line, Child child)
    {
        Action<string>? statusHandler;
        string? status;
        TaskCompletionSource<string>? completed = null;
        var final = "";
        string? failure = null;

        lock (_lock)
        {
            if (_child != child)
            {
                return;
            }
            status = _toolTracker.ObserveLine(line);
            statusHandler = _activeStatusHandler;

            if (ClaudeStreamParser.DecodeJSONLine(line) is var (obj, type))
            {
                if (type == "system" && JsonLookup.String(obj, "subtype") == "init")
                {
                    ClaudeCLIBackend.DeleteTempFiles(child.TempFiles, _host.Logger);
                }
                else if (type == "assistant")
                {
                    var texts = ClaudeStreamParser.ExtractAssistantTexts(obj);
                    if (!texts.IsEmpty)
                    {
                        _assistantFallback = string.Join("\n", texts);
                    }
                }
                else if (type == "result")
                {
                    final = JsonLookup.String(obj, "result") is { Length: > 0 } text ? text : _assistantFallback;
                    _assistantFallback = "";
                    failure = ClaudeCLIBackend.FailedTurnText(line);
                    RecordTurnLocked(line, final);
                    completed = _pending;
                    _pending = null;
                }
            }
        }

        if (status is not null)
        {
            statusHandler?.Invoke(status);
        }
        if (failure is not null)
        {
            completed?.TrySetException(new AgentBackendError.TurnFailed(failure));
        }
        else
        {
            completed?.TrySetResult(final);
        }
    }

    private void RecordTurnLocked(string resultLine, string final)
    {
        var logger = _host.Logger;
        var label = _activeTurnLabel;
        var wallMs = (int)(_host.TimeProvider.GetUtcNow() - _activeTurnStartedAt).TotalMilliseconds;
        var telemetry = ClaudeStreamParser.ParseStreamJSONLines([resultLine]).Telemetry;
        if (!telemetry.PermissionDenials.IsEmpty)
        {
            logger.Warn("claude", $"[{label}] Permission denials: {string.Join(" | ", telemetry.PermissionDenials)}");
        }
        if (telemetry.HitMaxTurns)
        {
            logger.Warn("claude", $"[{label}] Hit --max-turns limit before emitting final output (turns={telemetry.NumTurns})");
        }
        logger.Info("claude", $"[{label}] wall={wallMs}ms {telemetry.CompactLogSummary}");
        var metricFields = ClaudeCLIBackend.MetricFields(telemetry, telemetry.ModelName ?? _model ?? "");
        logger.RecordMetric(
            stage: $"claude.{label}",
            durationMs: wallMs,
            permissionDenials: telemetry.PermissionDenials.Count,
            fields: metricFields);
        if (!logger.IsLLMTraceEnabled)
        {
            return;
        }
        var traceMeta = new Dictionary<string, string>(metricFields, StringComparer.Ordinal)
        {
            ["persistent"] = "true",
            ["process_generation"] = _processGeneration.ToString(CultureInfo.InvariantCulture),
        };
        if (!telemetry.PermissionDenials.IsEmpty)
        {
            traceMeta["permission_denials"] = string.Join(" | ", telemetry.PermissionDenials);
        }
        logger.RecordLLMExchange(
            role: label,
            backend: "claude-persistent",
            model: telemetry.ModelName ?? _model ?? "",
            systemPrompt: _systemPrompt,
            prompt: _activeTurnPrompt,
            response: final,
            durationMs: wallMs,
            toolCalls: _toolTracker.SnapshotTraceEntries(),
            metadata: traceMeta);
    }

    private void HandleStreamEnded(Child child, int? exitCode)
    {
        TaskCompletionSource<string>? pending;
        string fallback;
        string stderr;
        lock (_lock)
        {
            if (_child != child)
            {
                return;
            }
            stderr = child.StderrTail.Snapshot();
            _isWarmed = false;
            _child = null;
            fallback = _assistantFallback;
            _assistantFallback = "";
            pending = _pending;
            _pending = null;
        }

        if (pending is null)
        {
            return;
        }
        if (fallback.Length > 0)
        {
            pending.TrySetResult(fallback);
        }
        else if (exitCode is { } code && code != 0)
        {
            pending.TrySetException(new AgentBackendError.NonZeroExit(code, stderr));
        }
        else
        {
            pending.TrySetException(new AgentBackendError.EmptyOutput());
        }
    }

    /// <summary>Kills the process and fails the turn, if <paramref name="turn"/> is still the pending one.</summary>
    private void AbortTurn(TaskCompletionSource<string> turn, Exception error)
    {
        lock (_lock)
        {
            if (_pending != turn)
            {
                return;
            }
            _pending = null;
            TearDownProcessLocked(graceful: false);
        }
        turn.TrySetException(error);
    }

    /// <summary>Sends a turn, waiting cleanly if an initial <see cref="PrewarmAsync"/> ping is finishing.</summary>
    public async Task<string> SendTurnAsync(
        string userMessage,
        string label = "persistent.coach",
        double timeoutSeconds = 45,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        Task? prewarm;
        lock (_lock)
        {
            prewarm = _inFlightPrewarm;
        }
        if (prewarm is not null)
        {
            var waitStart = _host.TimeProvider.GetUtcNow();
            await prewarm.WaitAsync(cancellationToken).ConfigureAwait(false);
            var waitMs = (int)(_host.TimeProvider.GetUtcNow() - waitStart).TotalMilliseconds;
            if (waitMs > 50)
            {
                _host.Logger.Info("claude", $"[{label}] waited {waitMs}ms for prewarm to finish");
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (_isBusy)
            {
                throw new AgentBackendError.ProcessLaunchFailed("Persistent session is currently busy");
            }
            _isBusy = true;
        }
        return await ExecuteTurnAsync(userMessage, label, timeoutSeconds, onStatus, countsTowardRecycle: true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically claims the warm persistent session if idle and runs the turn; returns <c>null</c> immediately
    /// if busy or warming so callers can overflow to a parallel subprocess with zero TOCTOU race.
    /// </summary>
    public async Task<string?> TrySendTurnIfIdleAsync(
        string userMessage,
        string label = "persistent.research",
        double timeoutSeconds = 50,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (_isBusy || _inFlightPrewarm is not null)
            {
                return null;
            }
            _isBusy = true;
        }
        return await ExecuteTurnAsync(userMessage, label, timeoutSeconds, onStatus, countsTowardRecycle: true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Runs one turn. The caller has already claimed the session (<c>_isBusy</c>); this releases it.</summary>
    private async Task<string> ExecuteTurnAsync(
        string userMessage,
        string label,
        double timeoutSeconds,
        Action<string>? onStatus,
        bool countsTowardRecycle,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var turn = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Stream stdin;
            lock (_lock)
            {
                _activeTurnLabel = label;
                _activeTurnPrompt = userMessage;
                _activeTurnStartedAt = _host.TimeProvider.GetUtcNow();
                _toolTracker = new ClaudeToolCallTracker(label, _host.Logger);
                StartIfNeededLocked();
                _activeStatusHandler = onStatus;
                _assistantFallback = "";
                _pending = turn;
                stdin = _child!.Process.StandardInput;
            }

            var effectiveTimeout = SubprocessRunner.ClampTimeout(timeoutSeconds);
            using var timeout = new CancellationTokenSource(effectiveTimeout, _host.TimeProvider);
            await using var onTimeout = timeout.Token
                .Register(() => AbortTurn(turn, new AgentBackendError.TimedOut(effectiveTimeout.TotalSeconds)))
                .ConfigureAwait(false);
            await using var onCancel = cancellationToken
                .Register(() => AbortTurn(turn, new OperationCanceledException(cancellationToken)))
                .ConfigureAwait(false);

            // Written off the caller's thread: a child that stops reading must not outlive the turn timeout.
            var line = System.Text.Encoding.UTF8.GetBytes(WindowsPromptDelivery.UserTurnLine(userMessage));
            _ = Task.Run(
                () =>
                {
                    try
                    {
                        stdin.Write(line);
                        stdin.Flush();
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        AbortTurn(turn, new AgentBackendError.ProcessLaunchFailed($"could not write to stdin: {ex.Message}"));
                    }
                },
                CancellationToken.None);

            var response = await turn.Task.ConfigureAwait(false);

            lock (_lock)
            {
                _isWarmed = true;
                if (countsTowardRecycle)
                {
                    _turnsInCurrentProcess++;
                }
            }
            return response;
        }
        finally
        {
            lock (_lock)
            {
                _activeStatusHandler = null;
                _activeTurnPrompt = "";
                _isBusy = false;
                if (countsTowardRecycle && _maxTurnsBeforeRecycle > 0 && _turnsInCurrentProcess >= _maxTurnsBeforeRecycle)
                {
                    TearDownProcessLocked(graceful: true);
                }
            }
        }
    }

    /// <summary>
    /// External teardown: cancels any in-flight prewarm, closes stdin, waits up to 10 s for the process to exit and
    /// then kills what remains. Returns the exit code when the process ended on its own, else <c>null</c>.
    /// </summary>
    public Task<int?> StopAsync()
    {
        CancellationTokenSource? prewarm;
        lock (_lock)
        {
            prewarm = _prewarmCancellation;
            _prewarmCancellation = null;
            _inFlightPrewarm = null;
        }
        try
        {
            prewarm?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        lock (_lock)
        {
            TearDownProcessLocked(graceful: true);
            return _lastShutdown;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>
    /// Internal subprocess cleanup used by start, recycle, and turn cancellation/timeout without cancelling the
    /// in-flight prewarm task.
    /// </summary>
    private void TearDownProcessLocked(bool graceful)
    {
        _activeStatusHandler = null;
        _isWarmed = false;
        _turnsInCurrentProcess = 0;
        var pending = _pending;
        _pending = null;
        pending?.TrySetException(new OperationCanceledException());

        if (_child is not { } child)
        {
            return;
        }
        _child = null;
        if (!graceful)
        {
            child.Process.Kill();
        }
        // Off the caller's thread and context: a quit handler may block on StopAsync.
        _lastShutdown = Task.Run(() => ShutdownAsync(child, graceful));
    }

    private async Task<int?> ShutdownAsync(Child child, bool graceful)
    {
        int? exitCode = null;
        if (graceful)
        {
            try
            {
                child.Process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
            await Task.WhenAny(child.Exit, Task.Delay(ShutdownGrace, _host.TimeProvider)).ConfigureAwait(false);
            if (child.Exit.IsCompletedSuccessfully)
            {
                exitCode = child.Exit.Result;
            }
            else
            {
                child.Process.Kill();
            }
        }
        await child.Supervisor.ConfigureAwait(false);
        return exitCode;
    }

    private sealed class Child(IManagedProcess process, IReadOnlyList<string> tempFiles, string? restrictedWorkspace)
    {
        public IManagedProcess Process { get; } = process;

        public IReadOnlyList<string> TempFiles { get; } = tempFiles;

        public string? RestrictedWorkspace { get; } = restrictedWorkspace;

        public Task<int> Exit { get; } = process.WaitForExitAsync(CancellationToken.None);

        public BoundedStderrTailBuffer StderrTail { get; } = new();

        public Task Stdout { get; set; } = Task.CompletedTask;

        public Task Stderr { get; set; } = Task.CompletedTask;

        public Task Supervisor { get; set; } = Task.CompletedTask;

        public bool IsRunning => !Exit.IsCompleted;
    }
}
