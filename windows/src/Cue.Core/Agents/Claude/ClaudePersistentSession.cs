// Ported from macos/Sources/CueCore/Agents/Claude/ClaudePersistentSession.swift @ upstream 3c93cab
// Windows: the actor is a sealed class whose state is guarded by one lock; no await happens inside it.
// Differences: prompt files and env scrub (see ClaudeCLIBackend.PrepareLaunch); orderly shutdown closes stdin and
// waits before killing the tree (recycle and StopAsync), while timeout/cancel kill at once; a failed `result`
// raises AgentBackendError.TurnFailed and leaves the process alive and the recycle counter unchanged.

using System.Globalization;
using Cue.Core.Logging;
using Cue.Core.Models;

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
    private readonly List<Task<int?>> _shutdowns = [];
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
    private bool _stopped;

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
            if (_stopped)
            {
                return Task.FromCanceled(new CancellationToken(canceled: true));
            }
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
                if (_stopped || cancellation.IsCancellationRequested || _prewarmCancellation != cancellation || _isBusy)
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
        var child = TryInstallChild(CancellationToken.None, out var abandoned, out var aborted);
        if (abandoned is { } cleanup)
        {
            CleanupAbandonedChildSync(cleanup);
        }
        if (aborted || child is null)
        {
            throw new OperationCanceledException();
        }
    }

    private async Task<Child> EnsureChildStartedAsync(CancellationToken cancellationToken)
    {
        var child = TryInstallChild(cancellationToken, out var abandoned, out var aborted);
        if (abandoned is { } cleanup)
        {
            await CleanupAbandonedChildAsync(cleanup).ConfigureAwait(false);
        }
        if (aborted || child is null)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        return child;
    }

    // Windows (plan 036): prepare and launch outside _lock so TrySendTurnIfIdleAsync never blocks on disk or process I/O.
    private Child? TryInstallChild(
        CancellationToken cancellationToken,
        out AbandonedChild? abandoned,
        out bool aborted)
    {
        abandoned = null;
        aborted = false;

        lock (_lock)
        {
            if (_stopped)
            {
                aborted = true;
                return null;
            }
            if (_child is { IsRunning: true } existing)
            {
                return existing;
            }
            // Tear down any stale subprocess state WITHOUT cancelling an in-flight prewarm task
            // (this runs inside the prewarm turn too).
            TearDownProcessLocked(graceful: false);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            aborted = true;
            return null;
        }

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

        var candidate = new Child(process, plan.TempFiles, restrictedWorkspace);
        Child? installed;
        lock (_lock)
        {
            if (_stopped || cancellationToken.IsCancellationRequested)
            {
                abandoned = new AbandonedChild(process, plan.TempFiles, restrictedWorkspace);
                aborted = true;
                return null;
            }
            if (_child is { IsRunning: true } existing)
            {
                abandoned = new AbandonedChild(process, plan.TempFiles, restrictedWorkspace);
                installed = existing;
            }
            else
            {
                _child = candidate;
                _processGeneration++;
                _turnsInCurrentProcess = 0;
                installed = candidate;
            }
        }

        if (ReferenceEquals(installed, candidate))
        {
            StartChildIo(candidate);
        }
        return installed;
    }

    private void StartChildIo(Child child)
    {
        try
        {
            var lines = new ClaudeStreamLineBuffer();
            child.Stdout = SubprocessRunner.ReadToEndAsync(child.Process.StandardOutput, (buffer, count) =>
            {
                foreach (var line in lines.Append(buffer.AsSpan(0, count)))
                {
                    HandleStdoutLine(line, child);
                }
            });
            child.Stderr = SubprocessRunner.ReadToEndAsync(
                child.Process.StandardError,
                (buffer, count) => child.StderrTail.Append(buffer.AsSpan(0, count)));
            child.AttachSupervisor(Task.Run(() => SuperviseAsync(child)));
        }
        catch
        {
            child.AttachSupervisor(Task.CompletedTask);
            throw;
        }
    }

    private async Task CleanupAbandonedChildAsync(AbandonedChild abandoned)
    {
        abandoned.Process.Kill();
        _host.Registry.Unregister(abandoned.Process);
        await abandoned.Process.DisposeAsync().ConfigureAwait(false);
        ClaudeCLIBackend.DeleteTempFiles(abandoned.TempFiles, _host.Logger);
        WindowsToolPolicy.CleanupWorkspace(abandoned.RestrictedWorkspace);
    }

    private void CleanupAbandonedChildSync(AbandonedChild abandoned)
    {
        abandoned.Process.Kill();
        _host.Registry.Unregister(abandoned.Process);
        abandoned.Process.DisposeAsync().AsTask().GetAwaiter().GetResult();
        ClaudeCLIBackend.DeleteTempFiles(abandoned.TempFiles, _host.Logger);
        WindowsToolPolicy.CleanupWorkspace(abandoned.RestrictedWorkspace);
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
        ClaudeToolCallTracker tracker;
        Action<string>? statusHandler;
        lock (_lock)
        {
            if (_child != child)
            {
                return;
            }
            tracker = _toolTracker;
            statusHandler = _activeStatusHandler;
        }

        var status = tracker.ObserveLine(line);
        var decoded = ClaudeStreamParser.DecodeJSONLine(line);
        var failure = decoded is { Type: "result" } ? ClaudeCLIBackend.FailedTurnText(line) : null;

        IReadOnlyList<string>? deleteTempFiles = null;
        TurnRecord? turnRecord = null;
        TaskCompletionSource<string>? completed = null;
        var final = "";

        if (decoded is var (obj, type))
        {
            if (type == "system" && JsonLookup.String(obj, "subtype") == "init")
            {
                lock (_lock)
                {
                    if (_child == child)
                    {
                        deleteTempFiles = child.TempFiles;
                    }
                }
            }
            else if (type == "assistant")
            {
                var texts = ClaudeStreamParser.ExtractAssistantTexts(obj);
                if (!texts.IsEmpty)
                {
                    var joined = string.Join("\n", texts);
                    lock (_lock)
                    {
                        if (_child == child)
                        {
                            _assistantFallback = joined;
                        }
                    }
                }
            }
            else if (type == "result")
            {
                var resultText = JsonLookup.String(obj, "result");
                lock (_lock)
                {
                    if (_child != child)
                    {
                        return;
                    }
                    final = !string.IsNullOrWhiteSpace(resultText) ? resultText : _assistantFallback;
                    _assistantFallback = "";
                    turnRecord = new TurnRecord(
                        line,
                        final,
                        _activeTurnLabel,
                        _activeTurnStartedAt,
                        _processGeneration,
                        _activeTurnPrompt,
                        _host.Logger.IsLLMTraceEnabled ? tracker.SnapshotTraceEntries() : default);
                    completed = _pending;
                    _pending = null;
                }
            }
        }

        if (deleteTempFiles is not null)
        {
            ClaudeCLIBackend.DeleteTempFiles(deleteTempFiles, _host.Logger);
        }
        if (turnRecord is { } record)
        {
            RecordTurn(record);
        }
        if (status is not null)
        {
            statusHandler?.Invoke(status);
        }
        if (failure is not null)
        {
            completed?.TrySetException(new AgentBackendError.TurnFailed(failure));
        }
        else if (completed is not null && string.IsNullOrWhiteSpace(final))
        {
            completed.TrySetException(new AgentBackendError.EmptyOutput());
        }
        else
        {
            completed?.TrySetResult(final);
        }
    }

    private void RecordTurn(TurnRecord record)
    {
        var logger = _host.Logger;
        var label = record.Label;
        var wallMs = (int)(_host.TimeProvider.GetUtcNow() - record.StartedAt).TotalMilliseconds;
        var telemetry = ClaudeStreamParser.ParseStreamJSONLines([record.ResultLine]).Telemetry;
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
            ["process_generation"] = record.ProcessGeneration.ToString(CultureInfo.InvariantCulture),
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
            prompt: record.Prompt,
            response: record.Final,
            durationMs: wallMs,
            toolCalls: record.ToolCalls,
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
        if (!string.IsNullOrWhiteSpace(fallback))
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
            if (_stopped)
            {
                throw new OperationCanceledException(cancellationToken);
            }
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
            if (_stopped)
            {
                throw new OperationCanceledException(cancellationToken);
            }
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
            if (_stopped || _isBusy || _inFlightPrewarm is not null)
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
            var child = await EnsureChildStartedAsync(cancellationToken).ConfigureAwait(false);
            var turn = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Stream stdin;
            lock (_lock)
            {
                if (_stopped)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (_child != child)
                {
                    if (child.Exit.IsCompletedSuccessfully && child.Exit.Result != 0)
                    {
                        throw new AgentBackendError.NonZeroExit(child.Exit.Result, child.StderrTail.Snapshot());
                    }
                    throw new AgentBackendError.EmptyOutput();
                }
                _activeTurnLabel = label;
                _activeTurnPrompt = userMessage;
                _activeTurnStartedAt = _host.TimeProvider.GetUtcNow();
                _toolTracker = new ClaudeToolCallTracker(label, _host.Logger);
                _activeStatusHandler = onStatus;
                _assistantFallback = "";
                _pending = turn;
                stdin = child.Process.StandardInput;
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
                if (_stopped)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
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
    public async Task<int?> StopAsync()
    {
        CancellationTokenSource? prewarm;
        Task<int?>[] shutdowns;
        lock (_lock)
        {
            _stopped = true;
            prewarm = _prewarmCancellation;
            _prewarmCancellation = null;
            _inFlightPrewarm = null;
            TearDownProcessLocked(graceful: true);
            shutdowns = [.. _shutdowns];
        }
        try
        {
            prewarm?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        if (shutdowns.Length == 0)
        {
            return null;
        }
        var results = await Task.WhenAll(shutdowns).ConfigureAwait(false);
        lock (_lock)
        {
            foreach (var task in shutdowns)
            {
                _shutdowns.Remove(task);
            }
        }
        return results[^1];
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
        _shutdowns.RemoveAll(static task => task.IsCompleted);
        // Off the caller's thread and context: a quit handler may block on StopAsync.
        _shutdowns.Add(Task.Run(() => ShutdownAsync(child, graceful)));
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
        await child.WaitForSupervisorAsync().ConfigureAwait(false);
        return exitCode;
    }

    private readonly record struct AbandonedChild(
        IManagedProcess Process,
        IReadOnlyList<string> TempFiles,
        string? RestrictedWorkspace);

    private readonly record struct TurnRecord(
        string ResultLine,
        string Final,
        string Label,
        DateTimeOffset StartedAt,
        ulong ProcessGeneration,
        string Prompt,
        EquatableArray<LLMToolTraceEntry> ToolCalls);

    private sealed class Child(IManagedProcess process, IReadOnlyList<string> tempFiles, string? restrictedWorkspace)
    {
        private readonly TaskCompletionSource<Task> _supervisorReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IManagedProcess Process { get; } = process;

        public IReadOnlyList<string> TempFiles { get; } = tempFiles;

        public string? RestrictedWorkspace { get; } = restrictedWorkspace;

        public Task<int> Exit { get; } = process.WaitForExitAsync(CancellationToken.None);

        public BoundedStderrTailBuffer StderrTail { get; } = new();

        public Task Stdout { get; set; } = Task.CompletedTask;

        public Task Stderr { get; set; } = Task.CompletedTask;

        public bool IsRunning => !Exit.IsCompleted;

        public void AttachSupervisor(Task supervisor) => _supervisorReady.TrySetResult(supervisor);

        public async Task WaitForSupervisorAsync()
        {
            var supervisor = await _supervisorReady.Task.ConfigureAwait(false);
            await supervisor.ConfigureAwait(false);
        }
    }
}
