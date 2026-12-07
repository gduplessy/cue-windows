// Windows-only (plan 021): macOS runs one copy of an app bundle; here a named mutex enforces it.

namespace Cue.Platform.Windows.Startup;

/// <summary>
/// Held by the first Cue process of the logon session. A later launch sets the named event, which asks the first
/// one to show its HUD, and exits.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string DefaultName = @"Local\Cue.Windows.SingleInstance";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _showRequest;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle showRequest)
    {
        _mutex = mutex;
        _showRequest = showRequest;
    }

    /// <summary>
    /// Returns the guard when this is the first instance; otherwise signals the first one and returns
    /// <c>null</c>. Existence of the mutex decides, so no thread ownership is involved.
    /// </summary>
    public static SingleInstance? Acquire(string name = DefaultName)
    {
        var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Show");
        var mutex = new Mutex(initiallyOwned: false, name, out var createdNew);
        if (createdNew)
        {
            return new SingleInstance(mutex, showRequest);
        }

        showRequest.Set();
        mutex.Dispose();
        showRequest.Dispose();
        return null;
    }

    /// <summary><paramref name="onShowRequested"/> runs on a thread-pool thread.</summary>
    public void Listen(Action onShowRequested)
    {
        ArgumentNullException.ThrowIfNull(onShowRequested);
        _wait?.Unregister(null);
        _wait = ThreadPool.RegisterWaitForSingleObject(
            _showRequest,
            (_, _) => onShowRequested(),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    public void Dispose()
    {
        _wait?.Unregister(null);
        _wait = null;
        _showRequest.Dispose();
        _mutex.Dispose();
    }
}
