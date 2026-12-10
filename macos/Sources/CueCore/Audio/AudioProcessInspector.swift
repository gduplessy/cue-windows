import AppKit
import CoreAudio
import CoreMediaIO
import Darwin
import Foundation

/// Snapshot of a single macOS Core Audio process object's input/output activity.
public struct AudioProcessSnapshot: Sendable, Equatable {
    public let pid: pid_t
    public let bundleID: String
    public let isRunningInput: Bool
    public let isRunningOutput: Bool

    public init(pid: pid_t, bundleID: String, isRunningInput: Bool, isRunningOutput: Bool) {
        self.pid = pid
        self.bundleID = bundleID
        self.isRunningInput = isRunningInput
        self.isRunningOutput = isRunningOutput
    }
}

/// Combined Core Audio process list and CoreMediaIO camera snapshot.
/// Optional fields distinguish transient OS IPC errors (`nil`) from true absence (`[]` / `false`).
public struct AudioInspectionSnapshot: Sendable, Equatable {
    public let processes: [AudioProcessSnapshot]?
    public let cameraHot: Bool?

    public init(processes: [AudioProcessSnapshot]?, cameraHot: Bool?) {
        self.processes = processes
        self.cameraHot = cameraHot
    }
}

/// Abstraction over Core Audio / CoreMediaIO inspection so `CallDetector` can be tested deterministically.
public protocol AudioProcessInspecting: Sendable {
    func captureSnapshot() async -> AudioInspectionSnapshot
}

/// Production inspector backed by `AudioProcessInspector.captureSnapshotOffMain()`.
public struct LiveAudioProcessInspector: AudioProcessInspecting, Sendable {
    public init() {}

    public func captureSnapshot() async -> AudioInspectionSnapshot {
        await AudioProcessInspector.captureSnapshotOffMain()
    }
}

/// Low-level Core Audio and CoreMediaIO hardware/process inspector.
/// Enumerates active per-process audio objects, filters stale/terminated PIDs,
/// and handles transient Core Audio property size/object races safely.
public enum AudioProcessInspector: Sendable {
    private static let maxPropertySizeRetries = 2
    private static let inspectionQueue = DispatchQueue(label: "com.cueapp.Cue.audioInspection", qos: .utility)

    /// Captures per-process Core Audio activity and CoreMediaIO camera state synchronously.
    public static func captureSnapshot() -> AudioInspectionSnapshot {
        AudioInspectionSnapshot(
            processes: fetchAudioProcessSnapshots(),
            cameraHot: isAnyCameraRunning()
        )
    }

    /// Captures Core Audio process activity and CoreMediaIO camera state off the main actor
    /// on a dedicated serial utility queue so HAL / CMIO IPC never blocks `@MainActor`.
    public static func captureSnapshotOffMain() async -> AudioInspectionSnapshot {
        await withCheckedContinuation { continuation in
            inspectionQueue.async {
                let snapshot = captureSnapshot()
                continuation.resume(returning: snapshot)
            }
        }
    }

    /// Returns `true` if the process with `pid` currently exists in the OS process table.
    /// Uses `kill(pid, 0)` so system daemons owned by another user (`EPERM`) still count as alive
    /// while exited/stale PIDs (`ESRCH`) are reliably rejected.
    public static func isProcessAlive(_ pid: pid_t) -> Bool {
        guard pid > 0 else { return false }
        if Darwin.kill(pid, 0) == 0 {
            return true
        }
        return errno == EPERM
    }

    /// Queries macOS Core Audio Process Objects (`kAudioHardwarePropertyProcessObjectList`)
    /// to inspect per-process audio input and output activity.
    /// Returns `nil` when Core Audio returns a system-level transient error, or an array (possibly empty) on success.
    public static func fetchAudioProcessSnapshots() -> [AudioProcessSnapshot]? {
        guard let processObjectIDs = fetchAudioObjectList(
            selector: kAudioHardwarePropertyProcessObjectList
        ) else {
            return nil
        }

        var snapshots: [AudioProcessSnapshot] = []
        snapshots.reserveCapacity(processObjectIDs.count)

        for objectID in processObjectIDs where objectID != kAudioObjectUnknown {
            guard let pid = readPID(for: objectID),
                  isProcessAlive(pid) else {
                continue
            }

            let runningApp = NSRunningApplication(processIdentifier: pid)
            if runningApp?.isTerminated == true {
                continue
            }

            var bundleID = readBundleID(for: objectID) ?? ""
            if bundleID.isEmpty {
                bundleID = runningApp?.bundleIdentifier ?? ""
            }

            let isRunningInput = readBoolProperty(
                objectID: objectID,
                selector: kAudioProcessPropertyIsRunningInput
            )
            let isRunningOutput = readBoolProperty(
                objectID: objectID,
                selector: kAudioProcessPropertyIsRunningOutput
            )

            snapshots.append(AudioProcessSnapshot(
                pid: pid,
                bundleID: bundleID,
                isRunningInput: isRunningInput,
                isRunningOutput: isRunningOutput
            ))
        }

        return snapshots
    }

    /// Convenience wrapper returning an empty array if Core Audio inspection fails transiently.
    public static func currentAudioProcessSnapshots() -> [AudioProcessSnapshot] {
        fetchAudioProcessSnapshots() ?? []
    }

    /// Checks whether any non-aggregate CoreAudio input device currently has an active recording client.
    public static func isAnyInputAudioDeviceRunning() -> Bool {
        guard let deviceIDs = fetchAudioObjectList(
            selector: kAudioHardwarePropertyDevices
        ) else {
            return false
        }

        for deviceID in deviceIDs where deviceID != kAudioObjectUnknown {
            // Confirm device has at least one input stream
            var streamAddress = AudioObjectPropertyAddress(
                mSelector: kAudioDevicePropertyStreams,
                mScope: kAudioObjectPropertyScopeInput,
                mElement: kAudioObjectPropertyElementMain
            )
            var streamSize: UInt32 = 0
            guard AudioObjectGetPropertyDataSize(deviceID, &streamAddress, 0, nil, &streamSize) == noErr,
                  streamSize > 0 else {
                continue
            }

            // Skip private aggregate tap devices created by audio tap utilities
            var transport: UInt32 = 0
            var transportSize = UInt32(MemoryLayout<UInt32>.size)
            var transportAddress = AudioObjectPropertyAddress(
                mSelector: kAudioDevicePropertyTransportType,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            if AudioObjectGetPropertyData(deviceID, &transportAddress, 0, nil, &transportSize, &transport) == noErr,
               transport == kAudioDeviceTransportTypeAggregate {
                continue
            }

            var isRunning: UInt32 = 0
            var runSize = UInt32(MemoryLayout<UInt32>.size)
            var runAddress = AudioObjectPropertyAddress(
                mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
                mScope: kAudioObjectPropertyScopeInput,
                mElement: kAudioObjectPropertyElementMain
            )
            if AudioObjectGetPropertyData(deviceID, &runAddress, 0, nil, &runSize, &isRunning) == noErr,
               isRunning != 0 {
                return true
            }
        }
        return false
    }

    /// Checks whether any CoreMediaIO camera device is currently streaming.
    /// Returns `nil` when CoreMediaIO reports a transient error so callers can preserve prior state.
    public static func isAnyCameraRunning() -> Bool? {
        guard let devices = fetchCameraDeviceIDs() else {
            return nil
        }

        guard !devices.isEmpty else {
            return false
        }

        var queriedAnyDevice = false
        for device in devices where device != CMIOObjectID(kCMIOObjectUnknown) {
            var runAddress = CMIOObjectPropertyAddress(
                mSelector: CMIOObjectPropertySelector(kCMIODevicePropertyDeviceIsRunningSomewhere),
                mScope: CMIOObjectPropertyScope(kCMIOObjectPropertyScopeGlobal),
                mElement: CMIOObjectPropertyElement(kCMIOObjectPropertyElementMain)
            )
            var isRunning: UInt32 = 0
            var outUsed: UInt32 = 0
            let status = CMIOObjectGetPropertyData(
                device,
                &runAddress,
                0,
                nil,
                UInt32(MemoryLayout<UInt32>.size),
                &outUsed,
                &isRunning
            )
            if status == noErr {
                queriedAnyDevice = true
                if isRunning != 0 {
                    return true
                }
            }
        }
        return queriedAnyDevice ? false : nil
    }

    // MARK: - Private Core Audio / CoreMediaIO Helpers

    private static func fetchAudioObjectList(selector: AudioObjectPropertySelector) -> [AudioObjectID]? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )

        for _ in 0..<maxPropertySizeRetries {
            var dataSize: UInt32 = 0
            let sizeStatus = AudioObjectGetPropertyDataSize(
                AudioObjectID(kAudioObjectSystemObject),
                &address,
                0,
                nil,
                &dataSize
            )
            guard sizeStatus == noErr else {
                return nil
            }

            let elementSize = MemoryLayout<AudioObjectID>.size
            let allocatedCount = Int(dataSize) / elementSize
            guard allocatedCount > 0 else {
                return []
            }

            var objectIDs = [AudioObjectID](repeating: kAudioObjectUnknown, count: allocatedCount)
            var actualSize = dataSize
            let readStatus = AudioObjectGetPropertyData(
                AudioObjectID(kAudioObjectSystemObject),
                &address,
                0,
                nil,
                &actualSize,
                &objectIDs
            )
            if readStatus == noErr {
                let actualCount = min(allocatedCount, Int(actualSize) / elementSize)
                return Array(objectIDs.prefix(actualCount))
            }
            if readStatus != kAudioHardwareBadPropertySizeError {
                return nil
            }
        }

        return nil
    }

    private static func fetchCameraDeviceIDs() -> [CMIODeviceID]? {
        var address = CMIOObjectPropertyAddress(
            mSelector: CMIOObjectPropertySelector(kCMIOHardwarePropertyDevices),
            mScope: CMIOObjectPropertyScope(kCMIOObjectPropertyScopeGlobal),
            mElement: CMIOObjectPropertyElement(kCMIOObjectPropertyElementMain)
        )

        for _ in 0..<maxPropertySizeRetries {
            var dataSize: UInt32 = 0
            let sizeStatus = CMIOObjectGetPropertyDataSize(
                CMIOObjectID(kCMIOObjectSystemObject),
                &address,
                0,
                nil,
                &dataSize
            )
            guard sizeStatus == noErr else {
                return nil
            }

            let elementSize = MemoryLayout<CMIODeviceID>.size
            let allocatedCount = Int(dataSize) / elementSize
            guard allocatedCount > 0 else {
                return []
            }

            var devices = [CMIODeviceID](repeating: CMIOObjectID(kCMIOObjectUnknown), count: allocatedCount)
            var usedSize: UInt32 = 0
            let readStatus = CMIOObjectGetPropertyData(
                CMIOObjectID(kCMIOObjectSystemObject),
                &address,
                0,
                nil,
                dataSize,
                &usedSize,
                &devices
            )
            if readStatus == noErr {
                let actualCount = min(allocatedCount, Int(usedSize) / elementSize)
                return Array(devices.prefix(actualCount))
            }
            if readStatus != OSStatus(kCMIOHardwareBadPropertySizeError) {
                return nil
            }
        }

        return nil
    }

    private static func readPID(for objectID: AudioObjectID) -> pid_t? {
        var pid: pid_t = 0
        var pidSize = UInt32(MemoryLayout<pid_t>.size)
        var pidAddress = AudioObjectPropertyAddress(
            mSelector: kAudioProcessPropertyPID,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        guard AudioObjectGetPropertyData(
            objectID,
            &pidAddress,
            0,
            nil,
            &pidSize,
            &pid
        ) == noErr, pid > 0 else {
            return nil
        }
        return pid
    }

    private static func readBundleID(for objectID: AudioObjectID) -> String? {
        var rawBundleID: Unmanaged<CFString>?
        var bundleSize = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        var bundleAddress = AudioObjectPropertyAddress(
            mSelector: kAudioProcessPropertyBundleID,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        guard AudioObjectGetPropertyData(
            objectID,
            &bundleAddress,
            0,
            nil,
            &bundleSize,
            &rawBundleID
        ) == noErr, let unmanaged = rawBundleID else {
            return nil
        }
        return unmanaged.takeRetainedValue() as String
    }

    private static func readBoolProperty(
        objectID: AudioObjectID,
        selector: AudioObjectPropertySelector
    ) -> Bool {
        var value: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        return AudioObjectGetPropertyData(
            objectID,
            &address,
            0,
            nil,
            &size,
            &value
        ) == noErr && value != 0
    }
}
