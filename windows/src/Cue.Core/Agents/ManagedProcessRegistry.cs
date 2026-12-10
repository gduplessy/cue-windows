// Ported from macos/Sources/CueCore/Agents/ManagedProcessRegistry.swift @ upstream 3c93cab
// Windows: holds IManagedProcess handles. Kill() closes the child's Job Object, so the whole tree dies
// (upstream SIGTERMs direct children only). A crash of Cue closes the job handles too.

namespace Cue.Core.Agents;

/// <summary>
/// Thread-safe registry of live child processes spawned by Cue agent backends.
/// Ensures zero orphan CLI subprocesses survive app termination.
/// </summary>
public sealed class ManagedProcessRegistry
{
    private readonly Lock _lock = new();
    private readonly HashSet<IManagedProcess> _processes = new(ReferenceEqualityComparer.Instance);

    public static ManagedProcessRegistry Shared { get; } = new();

    /// <summary>Registers a child process.</summary>
    public void Register(IManagedProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        lock (_lock)
        {
            _processes.Add(process);
        }
    }

    /// <summary>Removes a child process once it terminates or is torn down.</summary>
    public void Unregister(IManagedProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        lock (_lock)
        {
            _processes.Remove(process);
        }
    }

    /// <summary>Number of currently registered child processes.</summary>
    public int ActiveCount
    {
        get
        {
            lock (_lock)
            {
                return _processes.Count;
            }
        }
    }

    /// <summary>Kills every registered process tree and clears the registry. Safe to call synchronously on app exit.</summary>
    public void TerminateAll()
    {
        IManagedProcess[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _processes];
            _processes.Clear();
        }

        foreach (var process in snapshot)
        {
            process.Kill();
        }
    }
}
