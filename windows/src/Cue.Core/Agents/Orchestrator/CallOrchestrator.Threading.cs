// Windows: no Swift counterpart. Stands in for @MainActor isolation and Swift `Task` handles.
namespace Cue.Core.Agents.Orchestrator;

/// <summary>
/// A Swift <c>Task { }</c> started from the main actor: the body is posted to the UI context (never run
/// inline), the handle exists before the body runs, and cancellation is cooperative.
/// </summary>
#pragma warning disable CA1001 // A CancellationTokenSource with no timer holds nothing to dispose, and late Cancel() must stay legal.
internal sealed class UiTask
#pragma warning restore CA1001
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private UiTask()
    {
    }

    /// <summary>Completes when the body has returned (Swift <c>await task.value</c>). Never faults.</summary>
    public Task Completion => _completion.Task;

    public CancellationToken Token => _cancellation.Token;

    public bool IsCancelled => _cancellation.IsCancellationRequested;

    public void Cancel() => _cancellation.Cancel();

    public static UiTask Start(SynchronizationContext context, Func<UiTask, Task> body, Action<Exception> onError)
    {
        var task = new UiTask();
        context.Post(_ => task.Run(body, onError), null);
        return task;
    }

    private async void Run(Func<UiTask, Task> body, Action<Exception> onError)
    {
        try
        {
            await body(this);
        }
        catch (OperationCanceledException)
        {
            // Swift's cancelled `try? await` simply falls through.
        }
#pragma warning disable CA1031 // An unhandled exception in a posted body would take the process down.
        catch (Exception error)
#pragma warning restore CA1031
        {
            onError(error);
        }
        finally
        {
            _completion.TrySetResult();
        }
    }
}

public sealed partial class CallOrchestrator
{
    private readonly SynchronizationContext _ui;
    private volatile int _uiThreadId;
    private volatile bool _disposed;

    private UiTask StartUiTask(Func<UiTask, Task> body) =>
        UiTask.Start(_ui, body, error => _log.Warn("session", $"Background task failed: {error.Message}"));

    /// <summary>Queues <paramref name="action"/> on the UI context; dropped after <see cref="Dispose"/>. Never blocks.</summary>
    private void PostToUi(Action action) =>
        _ui.Post(
            _ =>
            {
                if (!_disposed)
                {
                    action();
                }
            },
            null);

    private bool IsOnUiContext =>
        ReferenceEquals(SynchronizationContext.Current, _ui) || Environment.CurrentManagedThreadId == _uiThreadId;

    /// <summary>Completes after everything already queued on the UI context has run.</summary>
    private Task DrainUiQueueAsync()
    {
        var drained = new TaskCompletionSource();
        _ui.Post(_ => drained.SetResult(), null);
        return drained.Task;
    }
}
