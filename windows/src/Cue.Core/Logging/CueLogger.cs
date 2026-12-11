// Ported from macos/Sources/CueCore/Logging/CueLogger.swift @ upstream 3c93cab

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using Cue.Core.Models;
using Cue.Core.Platform;

namespace Cue.Core.Logging;

/// <summary>One captured tool invocation &amp; bounded output for optional full LLM retro traces.</summary>
public sealed record LLMToolTraceEntry(
    string Tool,
    string Input,
    string Output,
    int DurationMs,
    bool IsError);

/// <summary>
/// Structured diagnostic &amp; performance logger writing to:
/// 1. The debugger output (Windows stand-in for Apple Unified Logging)
/// 2. Human-readable rotating log at <c>%LOCALAPPDATA%\Cue\Logs\cue.log</c>
///    (rotates <c>cue.log</c> -> <c>cue.log.1</c> -> <c>cue.log.2</c> when exceeding 10 MB)
/// 3. Per-session JSONL waterfall trace at <c>Logs\sessions\&lt;timestamp&gt;.jsonl</c>
///    (pruned to keep the most recent 30 sessions, mirrored to <c>Logs\latest-session.jsonl</c>)
/// 4. Optional opt-in full LLM prompt/context/tool/response trace at
///    <c>Logs\sessions\&lt;timestamp&gt;-llm.jsonl</c> (owner-only, pruned to last 15 sessions,
///    mirrored to <c>Logs\latest-llm-trace.jsonl</c>).
/// Writes run in order on a single background consumer; <see cref="Flush"/> waits for them.
/// </summary>
public sealed class CueLogger : ISettingsStoreLog
{
    public const ulong DefaultMaxLogFileBytes = 10 * 1024 * 1024;
    public const int DefaultMaxArchivedLogs = 2;
    public const int DefaultMaxSessionFiles = 30;
    public const int DefaultMaxLLMTraceFiles = 15;
    public const int DefaultMaxToolInputChars = 2_048;
    public const int DefaultMaxToolOutputChars = 2_048;

    private static readonly Lazy<CueLogger> SharedInstance = new(() => new CueLogger(CuePaths.Logs()));

    private static readonly JsonWriterOptions JsonOptions = new()
    {
        // Windows: Swift JSONSerialization does not escape non-ASCII; relaxed escaping keeps traces readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Channel<Action> _queue = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _consumerTask;

    private readonly Lock _flagLock = new();
    private bool _llmTraceEnabledStorage;

    private readonly string _logsDirectoryPath;
    private readonly string _sessionsDirectoryPath;
    private readonly string _logFilePath;
    private readonly string _latestSessionPath;
    private readonly string _latestLLMTracePath;
    private readonly ulong _maxLogFileBytes;
    private readonly int _maxArchivedLogs;
    private readonly int _maxSessionFiles;
    private readonly int _maxLLMTraceFiles;

    // Mutated exclusively on the queue consumer
    private string? _activeSessionFilePath;
    private string? _activeLLMTraceFilePath;
    private bool _activeLLMTraceInitialized;
    private string? _lastLLMTraceFilePath;
    private readonly HashSet<string> _seenSystemPromptHashes = new(StringComparer.Ordinal);
    private SessionMetricsAccumulator _sessionMetrics = new();

    private sealed class SessionMetricsAccumulator
    {
        public string SessionID { get; init; } = "";
        public string Label { get; init; } = "";
        public string Backend { get; init; } = "";
        public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
        public List<int> Tier0DurationsMs { get; } = [];
        public List<int> Tier1DurationsMs { get; } = [];
        public List<int> WarmWorkerDurationsMs { get; } = [];
        public List<int> ParallelWorkerDurationsMs { get; } = [];
        public List<int> UtteranceToCardMs { get; } = [];
        public int ToolCallsCount { get; set; }
        public int ToolErrorsCount { get; set; }
        public int PermissionDenialsCount { get; set; }
        public int DroppedTranscriptCount { get; set; }
    }

    /// <summary>Creates a logger rooted at a custom directory with configurable rotation and retention limits.</summary>
    /// <param name="createOwnerOnlyFile">
    /// Creates (or truncates) a file only the current user can read, for LLM traces (Swift sets POSIX <c>0600</c>).
    /// Defaults to a plain <see cref="FileStream"/>; the app composition root (plan 021) passes a DACL-setting one.
    /// </param>
    public CueLogger(
        string logsDirectoryPath,
        ulong maxLogFileBytes = DefaultMaxLogFileBytes,
        int maxArchivedLogs = DefaultMaxArchivedLogs,
        int maxSessionFiles = DefaultMaxSessionFiles,
        int maxLLMTraceFiles = DefaultMaxLLMTraceFiles,
        Func<string, Stream>? createOwnerOnlyFile = null)
    {
        ArgumentNullException.ThrowIfNull(logsDirectoryPath);
        var sessionsDir = Path.Combine(logsDirectoryPath, "sessions");
        try
        {
            Directory.CreateDirectory(sessionsDir);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        _logsDirectoryPath = logsDirectoryPath;
        _sessionsDirectoryPath = sessionsDir;
        _logFilePath = Path.Combine(logsDirectoryPath, "cue.log");
        _latestSessionPath = Path.Combine(logsDirectoryPath, "latest-session.jsonl");
        _latestLLMTracePath = Path.Combine(logsDirectoryPath, "latest-llm-trace.jsonl");
        _maxLogFileBytes = Math.Max(1, maxLogFileBytes);
        _maxArchivedLogs = Math.Max(0, maxArchivedLogs);
        _maxSessionFiles = Math.Max(1, maxSessionFiles);
        _maxLLMTraceFiles = Math.Max(1, maxLLMTraceFiles);
        CreateOwnerOnlyFile = createOwnerOnlyFile ?? DefaultCreateOwnerOnlyFile;

        _consumerTask = Task.Run(ConsumeQueueAsync);

        Enqueue(() =>
        {
            RotateLogIfNeededLocked();
            PruneSessionFilesLocked();
            PruneLLMTraceFilesLocked();
        });
    }

    /// <summary>The process-wide logger rooted at <see cref="CuePaths.Logs"/> (Swift <c>CueLogger.shared</c>).</summary>
    public static CueLogger Shared => SharedInstance.Value;

    /// <summary>
    /// Windows: hook that creates or truncates an owner-only file for LLM traces (Swift <c>0600</c>).
    /// Read on the background writer; set it before enabling LLM tracing.
    /// </summary>
    public Func<string, Stream> CreateOwnerOnlyFile { get; set; }

    public string LogPath => _logFilePath;

    public string LogsDirectoryPath => _logsDirectoryPath;

    public string LatestSessionTracePath => _latestSessionPath;

    public string LatestLLMTracePath => _latestLLMTracePath;

    public bool IsLLMTraceEnabled
    {
        get
        {
            lock (_flagLock)
            {
                return _llmTraceEnabledStorage;
            }
        }
    }

    public void SetLLMTraceEnabled(bool enabled)
    {
        lock (_flagLock)
        {
            _llmTraceEnabledStorage = enabled;
        }
    }

    /// <summary>Blocks until all previously enqueued log writes and rotation tasks complete.</summary>
    public void Flush()
    {
        if (_consumerTask.IsCompleted)
        {
            return;
        }
        using var drained = new ManualResetEventSlim(false);
        Enqueue(drained.Set);
        while (!drained.Wait(TimeSpan.FromMilliseconds(50)))
        {
            if (_consumerTask.IsCompleted)
            {
                return;
            }
        }
    }

    public void StartSessionTrace(string label, string backend)
    {
        var now = DateTimeOffset.UtcNow;
        var sessionID = NewShortID();
        var stamp = FormatFileStamp(now);
        var filename = $"{stamp}_{sessionID}.jsonl";
        var llmFilename = $"{stamp}_{sessionID}-llm.jsonl";

        Enqueue(() =>
        {
            var path = Path.Combine(_sessionsDirectoryPath, filename);
            _activeSessionFilePath = path;
            _activeLLMTraceFilePath = Path.Combine(_sessionsDirectoryPath, llmFilename);
            _activeLLMTraceInitialized = false;
            _seenSystemPromptHashes.Clear();
            _sessionMetrics = new SessionMetricsAccumulator { SessionID = sessionID, Label = label, Backend = backend, StartedAt = now };
            TryIO(() => File.WriteAllBytes(path, []));
            TryIO(() => File.WriteAllBytes(_latestSessionPath, []));
            PruneSessionFilesLocked();
            WriteEventLocked("session.start", new Dictionary<string, object?>
            {
                ["session_id"] = sessionID,
                ["label"] = label,
                ["backend"] = backend,
            });
        });
    }

    public void EndSessionTrace()
    {
        Enqueue(() =>
        {
            var metrics = _sessionMetrics;
            var totalSec = Math.Max(0, (int)(DateTimeOffset.UtcNow - metrics.StartedAt).TotalSeconds);
            var summaryLine = FormatSummaryLocked(totalSec);
            AppendFileLocked("INFO", "summary", summaryLine);
            WriteEventLocked("session.summary", new Dictionary<string, object?>
            {
                ["session_id"] = metrics.SessionID,
                ["duration_s"] = totalSec,
                ["tier0_count"] = metrics.Tier0DurationsMs.Count,
                ["tier0_p50_ms"] = Percentile(metrics.Tier0DurationsMs, 0.50) ?? -1,
                ["tier1_count"] = metrics.Tier1DurationsMs.Count,
                ["tier1_p50_ms"] = Percentile(metrics.Tier1DurationsMs, 0.50) ?? -1,
                ["warm_worker_count"] = metrics.WarmWorkerDurationsMs.Count,
                ["warm_worker_p50_ms"] = Percentile(metrics.WarmWorkerDurationsMs, 0.50) ?? -1,
                ["parallel_worker_count"] = metrics.ParallelWorkerDurationsMs.Count,
                ["parallel_worker_p50_ms"] = Percentile(metrics.ParallelWorkerDurationsMs, 0.50) ?? -1,
                ["e2e_card_count"] = metrics.UtteranceToCardMs.Count,
                ["e2e_card_p50_ms"] = Percentile(metrics.UtteranceToCardMs, 0.50) ?? -1,
                ["tool_calls"] = metrics.ToolCallsCount,
                ["tool_errors"] = metrics.ToolErrorsCount,
                ["permission_denials"] = metrics.PermissionDenialsCount,
                ["dropped_transcripts"] = metrics.DroppedTranscriptCount,
            });
            if (_activeLLMTraceInitialized && _activeLLMTraceFilePath is { } activeLLM)
            {
                _lastLLMTraceFilePath = activeLLM;
            }
            _activeSessionFilePath = null;
            _activeLLMTraceFilePath = null;
            _activeLLMTraceInitialized = false;
        });
    }

    public void RecordMetric(
        string stage,
        int? durationMs = null,
        int? utteranceToCardMs = null,
        int toolErrors = 0,
        int permissionDenials = 0,
        IReadOnlyDictionary<string, string>? fields = null)
    {
        Enqueue(() =>
        {
            var metrics = _sessionMetrics;
            if (durationMs is { } duration)
            {
                switch (stage)
                {
                    case "tier0.extract": metrics.Tier0DurationsMs.Add(duration); break;
                    case "tier1.coach": metrics.Tier1DurationsMs.Add(duration); break;
                    case "tier2.warm": metrics.WarmWorkerDurationsMs.Add(duration); break;
                    case "tier2.parallel": metrics.ParallelWorkerDurationsMs.Add(duration); break;
                    default: break;
                }
            }
            if (utteranceToCardMs is { } e2e)
            {
                metrics.UtteranceToCardMs.Add(e2e);
            }
            if (stage == "tool.result")
            {
                metrics.ToolCallsCount += 1;
            }
            if (stage == "transcript.drop")
            {
                metrics.DroppedTranscriptCount += 1;
            }
            metrics.ToolErrorsCount += toolErrors;
            metrics.PermissionDenialsCount += permissionDenials;

            var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (fields is not null)
            {
                foreach (var (key, value) in fields)
                {
                    payload[key] = value;
                }
            }
            if (durationMs is { } d) { payload["duration_ms"] = d; }
            if (utteranceToCardMs is { } u) { payload["e2e_utterance_to_card_ms"] = u; }
            if (toolErrors > 0) { payload["tool_errors"] = toolErrors; }
            if (permissionDenials > 0) { payload["permission_denials"] = permissionDenials; }
            WriteEventLocked(stage, payload);
        });
    }

    /// <summary>
    /// Records a full LLM exchange (deduplicated system prompt, user prompt/context, bounded tool calls,
    /// and raw response) into the opt-in owner-only per-session <c>-llm.jsonl</c> trace.
    /// No-op with zero disk I/O when <see cref="IsLLMTraceEnabled"/> is <c>false</c>.
    /// </summary>
    public void RecordLLMExchange(
        string role,
        string backend,
        string model,
        string systemPrompt,
        string prompt,
        string response,
        int durationMs,
        IReadOnlyList<LLMToolTraceEntry>? toolCalls = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        if (!IsLLMTraceEnabled)
        {
            return;
        }
        ArgumentNullException.ThrowIfNull(systemPrompt);

        var systemPromptHash = systemPrompt.Length == 0 ? null : Sha256Prefix(systemPrompt);
        var tools = toolCalls ?? [];
        var meta = metadata ?? new Dictionary<string, string>();

        Enqueue(() =>
        {
            if (EnsureLLMTraceFileLocked() is not { } targetPath)
            {
                return;
            }

            var boundedTools = tools.Select(entry => (object?)new Dictionary<string, object?>
            {
                ["tool"] = entry.Tool,
                ["input"] = TruncateForTrace(entry.Input, DefaultMaxToolInputChars),
                ["output"] = TruncateForTrace(entry.Output, DefaultMaxToolOutputChars),
                ["duration_ms"] = entry.DurationMs,
                ["is_error"] = entry.IsError,
            }).ToList();

            if (systemPromptHash is not null && _seenSystemPromptHashes.Add(systemPromptHash))
            {
                WriteLLMEventLocked("llm.system_prompt", targetPath, new Dictionary<string, object?>
                {
                    ["session_id"] = _sessionMetrics.SessionID,
                    ["hash"] = systemPromptHash,
                    ["chars"] = SwiftText.CharacterCount(systemPrompt),
                    ["text"] = systemPrompt,
                });
            }

            var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["session_id"] = _sessionMetrics.SessionID,
                ["role"] = role,
                ["backend"] = backend,
                ["model"] = model,
                ["duration_ms"] = durationMs,
                ["prompt"] = prompt,
                ["response"] = response,
            };
            if (systemPromptHash is not null)
            {
                fields["system_prompt_hash"] = systemPromptHash;
            }
            if (boundedTools.Count > 0)
            {
                fields["tool_calls"] = boundedTools;
            }
            if (meta.Count > 0)
            {
                fields["metadata"] = meta;
            }

            WriteLLMEventLocked("llm.exchange", targetPath, fields);
        });
    }

    public void Info(string category, string message)
    {
        message = LogRedactor.Redact(message);
        WriteDebugOutput("INFO", category, message);
        Enqueue(() => AppendFileLocked("INFO", category, message));
    }

    public void Warn(string category, string message)
    {
        message = LogRedactor.Redact(message);
        WriteDebugOutput("WARN", category, message);
        Enqueue(() => AppendFileLocked("WARN", category, message));
    }

    public void Error(string category, string message)
    {
        message = LogRedactor.Redact(message);
        WriteDebugOutput("ERROR", category, message);
        Enqueue(() => AppendFileLocked("ERROR", category, message));
    }

    // Windows: SettingsStore reaches the logger through the ISettingsStoreLog seam (plan 007).
    void ISettingsStoreLog.LogWarning(string category, string message) => Warn(category, message);

    void ISettingsStoreLog.LogError(string category, string message) => Error(category, message);

    /// <summary>Computes a short deterministic SHA-256 hex digest (16 hex chars) for system-prompt deduplication.</summary>
    public static string Sha256Prefix(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(digest, 0, 8);
    }

    private static FileStream DefaultCreateOwnerOnlyFile(string path) =>
        new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

    private static string TruncateForTrace(string text, int maxChars)
    {
        var count = SwiftText.CharacterCount(text);
        if (count <= maxChars)
        {
            return text;
        }
        var omitted = count - maxChars;
        return $"{SwiftText.PrefixCharacters(text, maxChars)}… [truncated {omitted} chars]";
    }

    // Windows: replaces os.Logger (Unified Logging); DefaultTraceListener forwards to OutputDebugString.
    private static void WriteDebugOutput(string level, string category, string message) =>
        Trace.WriteLine($"[{level}] [{category}] {message}");

    private static string NewShortID() => Guid.NewGuid().ToString("N")[..8];

    // Swift DateFormatter "yyyy-MM-dd_HH-mm-ss" in en_US_POSIX and the local time zone.
    private static string FormatFileStamp(DateTimeOffset date) =>
        date.ToLocalTime().ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);

    // Swift ISO8601DateFormatter with [.withInternetDateTime, .withFractionalSeconds] (UTC).
    private static string FormatTimestamp(DateTimeOffset date) =>
        date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private void Enqueue(Action work) => _queue.Writer.TryWrite(work);

    private async Task ConsumeQueueAsync()
    {
        await foreach (var work in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                work();
            }
            catch (IOException)
            {
                // Swift ignores file errors (`try?`).
            }
            catch (UnauthorizedAccessException)
            {
            }
#pragma warning disable CA1031 // Windows (plan 036): the single logging consumer must never die or subsequent Flush() calls deadlock and queued logs leak.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Trace.WriteLine($"[CueLogger] queue item failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static void TryIO(Action action)
    {
        try
        {
            action();
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string? EnsureLLMTraceFileLocked()
    {
        if (_activeLLMTraceFilePath is { } active)
        {
            if (!_activeLLMTraceInitialized)
            {
                CreatePrivateFile(active);
                CreatePrivateFile(_latestLLMTracePath);
                _activeLLMTraceInitialized = true;
                _lastLLMTraceFilePath = active;
                PruneLLMTraceFilesLocked();
                WriteLLMEventLocked("llm.session.start", active, new Dictionary<string, object?>
                {
                    ["session_id"] = _sessionMetrics.SessionID,
                    ["label"] = _sessionMetrics.Label,
                    ["backend"] = _sessionMetrics.Backend,
                });
            }
            return active;
        }
        // Allow post-call sync (which runs right after endSessionTrace) to append to the just-ended session trace.
        if (_lastLLMTraceFilePath is { } previous && File.Exists(previous))
        {
            return previous;
        }
        // Standalone LLM call outside a tracked call session: create a standalone trace file.
        var path = Path.Combine(_sessionsDirectoryPath, $"{FormatFileStamp(DateTimeOffset.UtcNow)}_{NewShortID()}-llm.jsonl");
        CreatePrivateFile(path);
        CreatePrivateFile(_latestLLMTracePath);
        _lastLLMTraceFilePath = path;
        PruneLLMTraceFilesLocked();
        return path;
    }

    // Windows: Swift creates or truncates the file and sets POSIX 0600; here the CreateOwnerOnlyFile hook
    // creates or truncates it with an owner-only ACL.
    private void CreatePrivateFile(string path) => TryIO(() => CreateOwnerOnlyFile(path).Dispose());

    private void WriteLLMEventLocked(string stage, string targetPath, Dictionary<string, object?> fields)
    {
        fields["ts"] = FormatTimestamp(DateTimeOffset.UtcNow);
        fields["stage"] = stage;
        var data = SerializeLine(fields);
        AppendBytes(data, targetPath, privatePermissions: true);
        AppendBytes(data, _latestLLMTracePath, privatePermissions: true);
    }

    private void AppendFileLocked(string level, string category, string message)
    {
        var timestamp = FormatTimestamp(DateTimeOffset.UtcNow);
        var line = $"{timestamp} [{level}] [{category}] {message}\n";
        RotateLogIfNeededLocked();
        AppendBytes(Encoding.UTF8.GetBytes(line), _logFilePath);
    }

    /// <summary>
    /// Rotates <c>cue.log</c> -> <c>cue.log.1</c> -> <c>cue.log.2</c> (dropping older archives) once
    /// <c>cue.log</c> exceeds the size limit.
    /// </summary>
    private void RotateLogIfNeededLocked()
    {
        var info = new FileInfo(_logFilePath);
        if (!info.Exists || (ulong)info.Length <= _maxLogFileBytes)
        {
            return;
        }

        var legacyArchive = Path.Combine(_logsDirectoryPath, "cue.prev.log");
        if (File.Exists(legacyArchive))
        {
            TryIO(() => File.Delete(legacyArchive));
        }

        if (_maxArchivedLogs <= 0)
        {
            TryIO(() => File.Delete(_logFilePath));
            return;
        }

        var oldestArchive = Path.Combine(_logsDirectoryPath, $"cue.log.{_maxArchivedLogs}");
        if (File.Exists(oldestArchive))
        {
            TryIO(() => File.Delete(oldestArchive));
        }

        if (_maxArchivedLogs > 1)
        {
            for (var index = _maxArchivedLogs - 1; index >= 1; index--)
            {
                var source = Path.Combine(_logsDirectoryPath, $"cue.log.{index}");
                var destination = Path.Combine(_logsDirectoryPath, $"cue.log.{index + 1}");
                if (File.Exists(source))
                {
                    if (File.Exists(destination))
                    {
                        TryIO(() => File.Delete(destination));
                    }
                    TryIO(() => File.Move(source, destination));
                }
            }
        }

        var firstArchive = Path.Combine(_logsDirectoryPath, "cue.log.1");
        if (File.Exists(firstArchive))
        {
            TryIO(() => File.Delete(firstArchive));
        }
        TryIO(() => File.Move(_logFilePath, firstArchive));
    }

    /// <summary>Prunes regular <c>sessions/*.jsonl</c> (excluding <c>*-llm.jsonl</c>) to keep at most the session limit.</summary>
    private void PruneSessionFilesLocked() =>
        PruneFilesInSessionsLocked(
            name => Path.GetExtension(name) == ".jsonl" && !name.EndsWith("-llm.jsonl", StringComparison.Ordinal),
            _maxSessionFiles,
            _activeSessionFilePath);

    /// <summary>Prunes <c>sessions/*-llm.jsonl</c> to keep at most the LLM trace limit.</summary>
    private void PruneLLMTraceFilesLocked() =>
        PruneFilesInSessionsLocked(
            name => name.EndsWith("-llm.jsonl", StringComparison.Ordinal),
            _maxLLMTraceFiles,
            _activeLLMTraceFilePath ?? _lastLLMTraceFilePath);

    private void PruneFilesInSessionsLocked(Func<string, bool> predicate, int maxCount, string? protectedPath)
    {
        FileInfo[] entries;
        try
        {
            entries = new DirectoryInfo(_sessionsDirectoryPath).GetFiles();
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        // Windows: "hidden" covers both dot-files (macOS skipsHiddenFiles) and the Hidden attribute.
        var files = entries
            .Where(f => !f.Name.StartsWith('.') && !f.Attributes.HasFlag(FileAttributes.Hidden) && predicate(f.Name))
            .Select(f => (Path: f.FullName, Name: f.Name, ModifiedAt: f.LastWriteTimeUtc))
            .ToList();

        if (files.Count <= maxCount)
        {
            return;
        }

        files.Sort((lhs, rhs) =>
        {
            if (lhs.ModifiedAt != rhs.ModifiedAt)
            {
                return rhs.ModifiedAt.CompareTo(lhs.ModifiedAt);
            }
            return string.CompareOrdinal(rhs.Name, lhs.Name);
        });

        // Windows: paths compare case-insensitively (NTFS).
        var activePath = protectedPath is null ? null : Path.GetFullPath(protectedPath);
        var activePresent = activePath is not null
            && files.Any(f => string.Equals(f.Path, activePath, StringComparison.OrdinalIgnoreCase));
        var nonActiveBudget = Math.Max(0, maxCount - (activePresent ? 1 : 0));

        var keptNonActive = 0;
        foreach (var item in files)
        {
            if (activePath is not null && string.Equals(item.Path, activePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (keptNonActive < nonActiveBudget)
            {
                keptNonActive += 1;
            }
            else
            {
                TryIO(() => File.Delete(item.Path));
            }
        }
    }

    private void WriteEventLocked(string stage, Dictionary<string, object?> fields)
    {
        if (_activeSessionFilePath is not { } sessionPath)
        {
            return;
        }
        fields["ts"] = FormatTimestamp(DateTimeOffset.UtcNow);
        fields["stage"] = stage;
        var data = SerializeLine(fields);
        AppendBytes(data, sessionPath);
        AppendBytes(data, _latestSessionPath);
    }

    private void AppendBytes(byte[] data, string path, bool privatePermissions = false)
    {
        TryIO(() =>
        {
            if (!File.Exists(path) && privatePermissions)
            {
                // Windows: Swift writes then sets 0600; the hook creates the file owner-only up front.
                using var created = CreateOwnerOnlyFile(path);
                created.Write(data);
                return;
            }
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.Write(data);
        });
    }

    /// <summary>One JSON object with keys sorted (Swift <c>JSONSerialization</c> <c>.sortedKeys</c>) plus a trailing newline.</summary>
    private static byte[] SerializeLine(IReadOnlyDictionary<string, object?> fields)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, JsonOptions))
        {
            WriteJsonValue(writer, fields);
        }
        buffer.WriteByte(0x0A);
        return buffer.ToArray();
    }

    private static void WriteJsonValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                // Windows: tokens and email addresses stay out of the traces.
                writer.WriteStringValue(LogRedactor.Redact(s));
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case IReadOnlyDictionary<string, object?> dict:
                WriteJsonObject(writer, dict.Select(kv => (kv.Key, kv.Value)));
                break;
            case IReadOnlyDictionary<string, string> stringDict:
                WriteJsonObject(writer, stringDict.Select(kv => (kv.Key, (object?)kv.Value)));
                break;
            case IEnumerable<object?> list:
                writer.WriteStartArray();
                foreach (var item in list)
                {
                    WriteJsonValue(writer, item);
                }
                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }

    private static void WriteJsonObject(Utf8JsonWriter writer, IEnumerable<(string Key, object? Value)> pairs)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in pairs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            writer.WritePropertyName(key);
            WriteJsonValue(writer, value);
        }
        writer.WriteEndObject();
    }

    private string FormatSummaryLocked(int totalSeconds)
    {
        static string Stat(List<int> values)
        {
            if (values.Count == 0)
            {
                return "n=0";
            }
            var p50 = Percentile(values, 0.50) ?? 0;
            var maxV = values.Max();
            return $"n={values.Count} p50={p50}ms max={maxV}ms";
        }
        var m = _sessionMetrics;
        return $"SESSION SUMMARY ({totalSeconds}s) | tier0({Stat(m.Tier0DurationsMs)}) | tier1({Stat(m.Tier1DurationsMs)}) | warm({Stat(m.WarmWorkerDurationsMs)}) | parallel({Stat(m.ParallelWorkerDurationsMs)}) | e2e_card({Stat(m.UtteranceToCardMs)}) | tools={m.ToolCallsCount} tool_errs={m.ToolErrorsCount} denials={m.PermissionDenialsCount} dropped_stt={m.DroppedTranscriptCount}";
    }

    private static int? Percentile(List<int> values, double p)
    {
        if (values.Count == 0)
        {
            return null;
        }
        var sorted = values.Order().ToList();
        var idx = Math.Min(sorted.Count - 1, Math.Max(0, (int)((sorted.Count - 1) * p)));
        return sorted[idx];
    }
}
