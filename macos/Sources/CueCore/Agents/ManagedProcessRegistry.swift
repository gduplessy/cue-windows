import Foundation

/// Thread-safe registry of live child `Process` instances spawned by Cue agent backends.
/// Ensures zero orphan CLI subprocesses survive app termination (`applicationWillTerminate`).
public final class ManagedProcessRegistry: @unchecked Sendable {
    public static let shared = ManagedProcessRegistry()

    private let lock = NSLock()
    private var processes: [ObjectIdentifier: Process] = [:]

    public init() {}

    /// Registers a child process before launching it.
    public func register(_ process: Process) {
        let key = ObjectIdentifier(process)
        lock.lock()
        processes[key] = process
        lock.unlock()
    }

    /// Removes a child process once it terminates, fails to launch, or is torn down.
    public func unregister(_ process: Process) {
        let key = ObjectIdentifier(process)
        lock.lock()
        processes.removeValue(forKey: key)
        lock.unlock()
    }

    /// Number of currently registered child processes.
    public var activeCount: Int {
        lock.lock()
        defer { lock.unlock() }
        return processes.count
    }

    /// Sends `SIGTERM` to all registered running child processes and clears the registry.
    /// Safe to call synchronously from `applicationWillTerminate`.
    public func terminateAll() {
        let snapshot: [Process] = lock.withLock {
            let current = Array(processes.values)
            processes.removeAll()
            return current
        }

        for process in snapshot where process.isRunning {
            process.terminate()
        }
    }
}
