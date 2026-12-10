// Windows: replaces the NSWorkspace sleep / wake / app-termination observers that Swift's CallDetector
// installs internally (macos/Sources/CueCore/Audio/CallDetector.swift installWorkspaceObservers).

namespace Cue.Core.Audio;

/// <summary>OS power and process-lifetime events consumed by <see cref="CallDetector"/>.</summary>
public interface ISystemEvents
{
    /// <summary>The machine is about to suspend. Argument: when.</summary>
    event Action<DateTimeOffset>? WillSleep;

    /// <summary>The machine resumed. Arguments: when, and how long it slept in seconds.</summary>
    event Action<DateTimeOffset, double>? DidWake;

    /// <summary>
    /// The application behind a watched process exited. The argument is a pid previously passed to
    /// <see cref="WatchProcess"/> (not necessarily the process the implementation actually waits on).
    /// </summary>
    event Action<int>? ProcessExited;

    /// <summary>
    /// Watches the application that owns <paramref name="pid"/> (its root process). Idempotent. Must not raise
    /// events synchronously.
    /// </summary>
    void WatchProcess(int pid);
}
