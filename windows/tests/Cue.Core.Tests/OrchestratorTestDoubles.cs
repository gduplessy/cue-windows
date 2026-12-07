// Shared doubles for the CallOrchestrator tests (plan 019).
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Cue.Core.Agents;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Core.Transcription;

namespace Cue.Core.Tests;

/// <summary>Stands in for Swift's <c>@MainActor</c>: one dedicated thread draining a FIFO queue.</summary>
internal sealed class SingleThreadContext : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

    public override void Post(SendOrPostCallback d, object? state)
    {
        try
        {
            _queue.Add((d, state));
        }
        catch (InvalidOperationException)
        {
            // Posted after the test finished; nothing is left to observe it.
        }
    }

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException("Never block the UI context.");

    public static Task Run(Func<SingleThreadContext, Task> body)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var context = new SingleThreadContext();
            SetSynchronizationContext(context);
            Exception? failure = null;
            context.Post(
                async _ =>
                {
                    try
                    {
                        await body(context);
                    }
                    catch (Exception error)
                    {
                        failure = error;
                    }
                    finally
                    {
                        context._queue.CompleteAdding();
                    }
                },
                null);
            try
            {
                foreach (var (callback, state) in context._queue.GetConsumingEnumerable())
                {
                    callback(state);
                }
            }
            catch (Exception error)
            {
                failure = error;
            }
            if (failure is null)
            {
                finished.SetResult();
            }
            else
            {
                finished.SetException(ExceptionDispatchInfo.Capture(failure).SourceException);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        return finished.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }
}

internal sealed class FakeTranscriptionEngine : ITranscriptionEngine
{
    public string Name => "Mock STT";

    public List<IReadOnlyList<string>> VocabularyUpdates { get; } = [];

    public Dictionary<AudioChannel, Action<TranscriptionUpdate>> Callbacks { get; } = [];

    /// <summary>Finals delivered from inside <see cref="StopAllAsync"/>, like a flushing engine.</summary>
    public List<TranscriptionUpdate> FlushOnStop { get; } = [];

    public int StopAllCount { get; private set; }

    public Task StartChannelAsync(
        AudioChannel channel,
        ChannelReader<AudioFrame> audioStream,
        Action<TranscriptionUpdate> onUpdate,
        CancellationToken ct = default)
    {
        Callbacks[channel] = onUpdate;
        return Task.CompletedTask;
    }

    public Task UpdateVocabularyAsync(IReadOnlyList<string> terms)
    {
        VocabularyUpdates.Add([.. terms]);
        return Task.CompletedTask;
    }

    public async Task StopAllAsync()
    {
        StopAllCount++;
        var flush = FlushOnStop.ToArray();
        FlushOnStop.Clear();
        await Task.Run(() =>
        {
            foreach (var update in flush)
            {
                Callbacks[update.Channel](update);
            }
        });
    }
}

internal sealed class FakeAudioCapture : IDualAudioCapture
{
    public AudioCaptureException? StartFailure { get; set; }

    public int StartCount { get; private set; }

    public int StopCount { get; private set; }

    public Action<float>? OnMicLevel { get; private set; }

    public Action<bool>? OnRemoteSilentWarning { get; private set; }

    public Task<DualAudioStreams> StartAsync(
        bool captureMic = true,
        bool captureSystemAudio = true,
        Action<float>? onMicLevel = null,
        Action<float>? onRemoteLevel = null,
        Action<bool>? onRemoteSilentWarning = null,
        Action? onAudioRouteOrConfigChanged = null,
        CancellationToken cancellationToken = default)
    {
        StartCount++;
        if (StartFailure is not null)
        {
            return Task.FromException<DualAudioStreams>(StartFailure);
        }
        OnMicLevel = onMicLevel;
        OnRemoteSilentWarning = onRemoteSilentWarning;
        return Task.FromResult(new DualAudioStreams(
            AudioFrameChannel.CreateBounded().Reader,
            AudioFrameChannel.CreateBounded().Reader));
    }

    public void Stop() => StopCount++;
}

internal sealed class RecordingMockBackend(Func<AgentRunRequest, Task<string>> handler) : IAgentBackend
{
    private readonly ConcurrentQueue<AgentRunRequest> _requests = new();

    public RecordingMockBackend(Func<AgentRunRequest, string> handler)
        : this(request => Task.FromResult(handler(request)))
    {
    }

    public string Name => "MockBackend";

    public IReadOnlyList<AgentRunRequest> Requests => [.. _requests];

    public IReadOnlyList<AgentRunRequest> RequestsFor(AgentRole role) => [.. _requests.Where(r => r.Role == role)];

    public async Task<AgentRunResponse> RunAsync(
        AgentRunRequest request,
        Action<string>? onStatus,
        CancellationToken cancellationToken = default)
    {
        _requests.Enqueue(request);
        return new AgentRunResponse(await handler(request), Name);
    }
}

internal sealed class AsyncGate
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task EnterAndWait()
    {
        _entered.TrySetResult();
        return _released.Task;
    }

    public Task WaitUntilEntered() => _entered.Task;

    public void Release() => _released.TrySetResult();
}

/// <summary>Temp directories, an isolated logger, and in-memory settings for one test.</summary>
internal sealed class OrchestratorSandbox : IDisposable
{
    public OrchestratorSandbox()
    {
        Root = Path.Combine(Path.GetTempPath(), "cue-tests", "orch-" + Guid.NewGuid().ToString("N"));
        ExportDirectory = Path.Combine(Root, "export");
        MemoryDirectory = Path.Combine(Root, "vault");
        Logger = new CueLogger(Path.Combine(Root, "logs"));
        SettingsStore = new SettingsStore(new InMemorySettingsStorage());
        Configure(s =>
        {
            s.ExportDirectory = ExportDirectory;
            s.MemoryDirectory = MemoryDirectory;
            s.WorkingDirectory = Root;
            return s;
        });
    }

    public string Root { get; }

    public string ExportDirectory { get; }

    public string MemoryDirectory { get; }

    public CueLogger Logger { get; }

    public SettingsStore SettingsStore { get; }

    public List<CallOrchestrator> Orchestrators { get; } = [];

    public void Configure(Func<AppSettings, AppSettings> change) => SettingsStore.Settings = change(SettingsStore.Settings);

    public CallOrchestrator Make(
        SingleThreadContext context,
        FakeTranscriptionEngine? speech = null,
        IAgentBackend? backend = null,
        FakeAudioCapture? audio = null,
        CallEndMonitor? monitor = null,
        Func<DateTimeOffset>? now = null,
        Cue.Core.Calendar.ICalendarProvider? calendar = null)
    {
        var orchestrator = new CallOrchestrator(
            SettingsStore,
            speech ?? new FakeTranscriptionEngine(),
            audio ?? new FakeAudioCapture(),
            context,
            callEndMonitor: monitor,
            nowProvider: now,
            backendFactory: backend is null ? null : (_, _) => backend,
            calendarProvider: calendar,
            logger: Logger);
        Orchestrators.Add(orchestrator);
        return orchestrator;
    }

    public void WriteVaultFile(string relativePath, string content)
    {
        var path = Path.Combine(MemoryDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    public string? ReadVaultFile(string relativePath)
    {
        var path = Path.Combine(MemoryDirectory, relativePath);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public void Dispose()
    {
        foreach (var orchestrator in Orchestrators)
        {
            orchestrator.Dispose();
        }
        try
        {
            Logger.Flush();
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // The logger or a late background read may still hold a file; the temp folder is disposable.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
