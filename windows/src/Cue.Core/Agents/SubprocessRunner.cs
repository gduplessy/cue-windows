// Ported from macos/Sources/CueCore/Agents/AgentBackend.swift @ upstream 3c93cab
// Covers Swift `SubprocessResult` and `enum SubprocessRunner`. Windows: Foundation `Process` is replaced by the
// IProcessLauncher seam (Job Object host in Cue.Platform.Windows); `ManagedPipeHandle` is not needed because
// each pipe has exactly one blocking reader. Swift hands the child the null device on stdin; here stdin carries
// an optional prompt payload and is then closed (prompts never go on argv).

using Cue.Core.Agents.Claude;

namespace Cue.Core.Agents;

/// <summary>One child launch.</summary>
public sealed record ProcessLaunchSpec
{
    public required string Executable { get; init; }

    /// <summary>Arguments before <see cref="Arguments"/>, e.g. the npm CLI's <c>cli.js</c>.</summary>
    public IReadOnlyList<string> PrefixArgs { get; init; } = [];

    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Applied over the inherited environment. A <c>null</c> value removes the variable.</summary>
    public IReadOnlyDictionary<string, string?> EnvironmentOverrides { get; init; } =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

    /// <summary><c>null</c> inherits the parent's working directory.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// Windows (plan 031): when <c>true</c>, <see cref="SubprocessRunner.Launch"/> throws instead of falling back
    /// to an inherited working directory if <see cref="WorkingDirectory"/> is missing.
    /// </summary>
    public bool RequireWorkingDirectory { get; init; }
}

/// <summary>A running child and its stdio pipes. Disposing releases the handles and kills the whole process tree.</summary>
public interface IManagedProcess : IAsyncDisposable
{
    int Id { get; }

    Stream StandardInput { get; }

    Stream StandardOutput { get; }

    Stream StandardError { get; }

    Task<int> WaitForExitAsync(CancellationToken cancellationToken = default);

    /// <summary>Kills the whole process tree. Idempotent; output already in the pipes stays readable.</summary>
    void Kill();
}

public interface IProcessLauncher
{
    IManagedProcess Start(ProcessLaunchSpec spec);
}

public sealed record SubprocessResult(
    int ExitCode,
    IReadOnlyList<string> StdoutLines,
    string Stderr,
    bool StdoutTruncated,
    bool StderrTruncated);

/// <summary>
/// Shared one-shot subprocess runner with <see cref="ManagedProcessRegistry"/> tracking, deterministic
/// cleanup, bounded stdout/stderr accumulation, timeouts, and cancellation.
/// </summary>
public static class SubprocessRunner
{
    /// <summary>How long to wait for pipe EOF after the child exits before killing what still holds the pipes.</summary>
    internal static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(1);

    public static async Task<SubprocessResult> RunAsync(
        IProcessLauncher launcher,
        ProcessLaunchSpec spec,
        double timeoutSeconds,
        Action<string> onLine,
        string? stdinPayload = null,
        int maxStdoutBytes = SubprocessLimits.MaxStdoutBytes,
        int maxStderrBytes = SubprocessLimits.MaxStderrBytes,
        ManagedProcessRegistry? registry = null,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(onLine);
        cancellationToken.ThrowIfCancellationRequested();
        registry ??= ManagedProcessRegistry.Shared;

        var process = Launch(launcher, spec);
        registry.Register(process);
        try
        {
            var accumulator = new BoundedAccumulator(maxStdoutBytes, maxStderrBytes);
            var stdout = ReadToEndAsync(process.StandardOutput, (buffer, count) =>
            {
                foreach (var line in accumulator.AppendStdout(buffer.AsSpan(0, count)))
                {
                    onLine(line);
                }
            });
            var stderr = ReadToEndAsync(process.StandardError, (buffer, count) => accumulator.AppendStderr(buffer.AsSpan(0, count)));
            var stdin = WriteAndCloseAsync(process.StandardInput, stdinPayload);

            var effectiveTimeout = ClampTimeout(timeoutSeconds);
            using var timeoutSource = new CancellationTokenSource(effectiveTimeout, timeProvider ?? TimeProvider.System);
            var timedOut = false;
            var exit = process.WaitForExitAsync(CancellationToken.None);
            await using (timeoutSource.Token.Register(() =>
            {
                if (!exit.IsCompleted)
                {
                    Volatile.Write(ref timedOut, true);
                    process.Kill();
                }
            }).ConfigureAwait(false))
            await using (cancellationToken.Register(process.Kill).ConfigureAwait(false))
            {
                await exit.ConfigureAwait(false);
            }

            var exitCode = await exit.ConfigureAwait(false);
            var readers = Task.WhenAll(stdout, stderr);
            await Task.WhenAny(readers, Task.Delay(DrainGrace, CancellationToken.None)).ConfigureAwait(false);
            // Grandchildren (MCP servers) may still hold the pipes: killing the tree produces EOF.
            process.Kill();
            await readers.ConfigureAwait(false);
            await stdin.ConfigureAwait(false);
            var finalized = accumulator.Finish();

            if (Volatile.Read(ref timedOut))
            {
                throw new AgentBackendError.TimedOut(timeoutSeconds);
            }
            cancellationToken.ThrowIfCancellationRequested();

            return finalized with { ExitCode = exitCode };
        }
        finally
        {
            registry.Unregister(process);
            await process.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static TimeSpan ClampTimeout(double timeoutSeconds) =>
        TimeSpan.FromSeconds(Math.Max(5.0, Math.Min(timeoutSeconds, 86_400.0)));

    internal static IManagedProcess Launch(IProcessLauncher launcher, ProcessLaunchSpec spec)
    {
        if (spec.RequireWorkingDirectory)
        {
            // Windows (plan 031): restricted runs must fail closed rather than inherit Cue's working directory.
            if (string.IsNullOrWhiteSpace(spec.WorkingDirectory) || !Directory.Exists(spec.WorkingDirectory))
            {
                throw new AgentBackendError.ProcessLaunchFailed("Required agent working directory does not exist.");
            }
        }
        else if (spec.WorkingDirectory is { } directory && !Directory.Exists(directory))
        {
            // Swift sets the working directory only when it exists.
            spec = spec with { WorkingDirectory = null };
        }
        try
        {
            return launcher.Start(spec);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or AgentBackendError))
        {
            throw new AgentBackendError.ProcessLaunchFailed(ex.Message);
        }
    }

    /// <summary>Blocking reads on a dedicated thread (anonymous pipes have no overlapped I/O) until EOF.</summary>
    internal static Task ReadToEndAsync(Stream stream, Action<byte[], int> onChunk) =>
        Task.Factory.StartNew(
            () =>
            {
                var buffer = new byte[65_536];
                while (true)
                {
                    int count;
                    try
                    {
                        count = stream.Read(buffer, 0, buffer.Length);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        return;
                    }
                    if (count <= 0)
                    {
                        return;
                    }
                    onChunk(buffer, count);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    /// <summary>Writes the payload (UTF-8, no BOM) off the caller's thread, then closes stdin. A dead child is not an error here.</summary>
    private static Task WriteAndCloseAsync(Stream stdin, string? payload) =>
        Task.Run(() =>
        {
            try
            {
                if (payload is not null)
                {
                    stdin.Write(System.Text.Encoding.UTF8.GetBytes(payload));
                    stdin.Flush();
                }
                stdin.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        });

#pragma warning disable CA1001 // MemoryStream holds no unmanaged resources.
    private sealed class BoundedAccumulator(int maxStdoutBytes, int maxStderrBytes)
    {
        private readonly Lock _lock = new();
        private readonly MemoryStream _lineBuffer = new();
        private readonly MemoryStream _stderr = new();
        private readonly List<string> _lines = [];
        private bool _droppingOversizedLine;
        private int _stdoutBytesStored;
        private bool _stdoutTruncated;
        private bool _stderrTruncated;

        public List<string> AppendStdout(ReadOnlySpan<byte> chunk)
        {
            var emitted = new List<string>();
            lock (_lock)
            {
                if (_stdoutBytesStored >= maxStdoutBytes)
                {
                    _stdoutTruncated = true;
                    return emitted;
                }

                var rest = chunk;
                while (!rest.IsEmpty)
                {
                    var nl = rest.IndexOf((byte)0x0A);
                    if (nl < 0)
                    {
                        if (!_droppingOversizedLine)
                        {
                            if (_lineBuffer.Length + rest.Length <= SubprocessLimits.MaxSingleLineBytes)
                            {
                                _lineBuffer.Write(rest);
                            }
                            else
                            {
                                _lineBuffer.SetLength(0);
                                _droppingOversizedLine = true;
                                _stdoutTruncated = true;
                            }
                        }
                        break;
                    }

                    if (!_droppingOversizedLine)
                    {
                        if (_lineBuffer.Length + nl <= SubprocessLimits.MaxSingleLineBytes)
                        {
                            _lineBuffer.Write(rest[..nl]);
                            if (Utf8Text.TryDecode(BufferedLine()) is { } line && Store(line))
                            {
                                emitted.Add(line);
                            }
                        }
                        else
                        {
                            _stdoutTruncated = true;
                        }
                    }
                    _lineBuffer.SetLength(0);
                    _droppingOversizedLine = false;
                    rest = rest[(nl + 1)..];
                    if (_stdoutBytesStored >= maxStdoutBytes)
                    {
                        _stdoutTruncated = true;
                        break;
                    }
                }
            }
            return emitted;
        }

        public void AppendStderr(ReadOnlySpan<byte> chunk)
        {
            lock (_lock)
            {
                var remaining = maxStderrBytes - (int)_stderr.Length;
                if (remaining <= 0)
                {
                    _stderrTruncated = true;
                    return;
                }
                if (chunk.Length <= remaining)
                {
                    _stderr.Write(chunk);
                }
                else
                {
                    _stderr.Write(chunk[..remaining]);
                    _stderrTruncated = true;
                }
            }
        }

        /// <summary>Flushes a trailing unterminated line and returns the result (exit code filled by the caller).</summary>
        public SubprocessResult Finish()
        {
            lock (_lock)
            {
                if (!_droppingOversizedLine && _lineBuffer.Length > 0 && _stdoutBytesStored < maxStdoutBytes
                    && Utf8Text.TryDecode(BufferedLine()) is { } trailing)
                {
                    foreach (var part in trailing.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!Store(part))
                        {
                            break;
                        }
                    }
                }
                _lineBuffer.SetLength(0);
                var stderr = Utf8Text.TryDecode(_stderr.GetBuffer().AsSpan(0, (int)_stderr.Length)) ?? "";
                return new SubprocessResult(0, _lines.ToArray(), stderr, _stdoutTruncated, _stderrTruncated);
            }
        }

        private ReadOnlySpan<byte> BufferedLine() => _lineBuffer.GetBuffer().AsSpan(0, (int)_lineBuffer.Length);

        private bool Store(string line)
        {
            var cost = System.Text.Encoding.UTF8.GetByteCount(line) + 1;
            if (_stdoutBytesStored + cost > maxStdoutBytes)
            {
                _stdoutTruncated = true;
                return false;
            }
            _lines.Add(line);
            _stdoutBytesStored += cost;
            return true;
        }
    }
#pragma warning restore CA1001
}
