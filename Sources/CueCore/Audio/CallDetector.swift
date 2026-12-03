import AppKit
import Foundation
import Observation

/// Operating mode for `CallDetector`.
/// - `idleDiscovery`: watches for newly started calls while Cue is idle.
/// - `activeMonitoring`: keeps per-process Core Audio polling active during a live Cue session
///   to emit `ActiveCallMonitoringSnapshot` updates for auto-end detection.
public enum CallDetectorMode: Sendable, Equatable {
    case idleDiscovery
    case activeMonitoring(trackedFamilyKey: String?)
}

/// Public metadata for a recognized conferencing/browser app family.
public struct AppFamilyInfo: Sendable, Equatable {
    public let familyKey: String
    public let displayName: String
    public let isDedicated: Bool

    public init(familyKey: String, displayName: String, isDedicated: Bool) {
        self.familyKey = familyKey
        self.displayName = displayName
        self.isDedicated = isDedicated
    }
}

/// Per-poll Core Audio + camera presence snapshot emitted while `CallDetector` is in `.activeMonitoring` mode.
public struct ActiveCallMonitoringSnapshot: Sendable, Equatable {
    public let trackedFamilyKey: String?
    public let trackedFamilyName: String?
    public let trackedFamilyIsDedicated: Bool
    public let trackedAnyInput: Bool
    public let trackedAnyOutput: Bool
    public let cameraHot: Bool?
    public let otherActiveCall: DetectedCall?
    public let isCoreAudioError: Bool

    public init(
        trackedFamilyKey: String?,
        trackedFamilyName: String?,
        trackedFamilyIsDedicated: Bool,
        trackedAnyInput: Bool,
        trackedAnyOutput: Bool,
        cameraHot: Bool?,
        otherActiveCall: DetectedCall?,
        isCoreAudioError: Bool
    ) {
        self.trackedFamilyKey = trackedFamilyKey
        self.trackedFamilyName = trackedFamilyName
        self.trackedFamilyIsDedicated = trackedFamilyIsDedicated
        self.trackedAnyInput = trackedAnyInput
        self.trackedAnyOutput = trackedAnyOutput
        self.cameraHot = cameraHot
        self.otherActiveCall = otherActiveCall
        self.isCoreAudioError = isCoreAudioError
    }
}

/// Monitors macOS per-process Core Audio activity + camera hardware state
/// to detect when the user joins or leaves a video or audio call without triggering on
/// dictation, transcription, or recording utilities.
@MainActor
@Observable
public final class CallDetector {
    private struct AppFamily: Sendable {
        let id: String
        let displayName: String
        let prefixes: [String]
        let isDedicated: Bool
    }

    private struct FamilyAggregate {
        let family: AppFamily
        var anyInput: Bool = false
        var anyOutput: Bool = false
        var mainPID: pid_t?
        var inputPID: pid_t?
        var firstPID: pid_t
    }

    private final class WorkspaceObserverBox: @unchecked Sendable {
        private let lock = NSLock()
        private var entries: [(center: NotificationCenter, token: NSObjectProtocol)] = []

        func replace(center: NotificationCenter, tokens: [NSObjectProtocol]) {
            lock.lock()
            let previous = entries
            entries = tokens.map { (center, $0) }
            lock.unlock()

            for entry in previous {
                entry.center.removeObserver(entry.token)
            }
        }

        func clear() {
            lock.lock()
            let previous = entries
            entries = []
            lock.unlock()

            for entry in previous {
                entry.center.removeObserver(entry.token)
            }
        }

        deinit {
            clear()
        }
    }

    /// Bundle ID substrings belonging to dictation, transcription, voice-note, DAW,
    /// or screen-recording tools that should never trigger call detection.
    nonisolated private static let ignoredUtilitySubstrings: [String] = [
        "whisper",
        "wispr",
        "spokenly",
        "voiceink",
        "dictat",
        "speech",
        "siri",
        "audacity",
        "garageband",
        "logicpro",
        "ableton",
        "obsproject",
        "screenstudio",
        "cleanshot"
    ]

    /// Sub-process / helper bundle ID markers whose termination should NOT be treated
    /// as the parent conferencing application quitting.
    nonisolated private static let helperBundleSubstrings: [String] = [
        ".helper",
        "cpthost",
        "autoupdater",
        "plugincontainer",
        "com.apple.webkit."
    ]

    /// Dedicated conferencing apps & helpers: active audio input on the process family
    /// itself is sufficient to indicate a live call.
    nonisolated private static let dedicatedFamilies: [AppFamily] = [
        AppFamily(
            id: "us.zoom.xos",
            displayName: "Zoom",
            prefixes: ["us.zoom.xos", "us.zoom.cpthost", "us.zoom.zoomautoupdater"],
            isDedicated: true
        ),
        AppFamily(
            id: "com.microsoft.teams",
            displayName: "Microsoft Teams",
            prefixes: ["com.microsoft.teams2", "com.microsoft.teams"],
            isDedicated: true
        ),
        AppFamily(
            id: "com.apple.FaceTime",
            displayName: "FaceTime",
            prefixes: ["com.apple.facetime", "com.apple.avconferenced", "com.apple.telephonyutilities"],
            isDedicated: true
        ),
        AppFamily(
            id: "com.cisco.webex",
            displayName: "Webex",
            prefixes: ["com.cisco.webex", "com.webex."],
            isDedicated: true
        ),
        AppFamily(
            id: "co.around.Around",
            displayName: "Around",
            prefixes: ["co.around.around"],
            isDedicated: true
        )
    ]

    /// Multi-purpose messaging & browser apps (including `.helper` / `WebKit` audio helpers):
    /// require active input AND (active output OR active camera) across the aggregated app family.
    nonisolated private static let duplexFamilies: [AppFamily] = [
        AppFamily(
            id: "org.whispersystems.signal-desktop",
            displayName: "Signal",
            prefixes: ["org.whispersystems.signal-desktop", "org.whispersystems.signal"],
            isDedicated: false
        ),
        AppFamily(
            id: "net.whatsapp.WhatsApp",
            displayName: "WhatsApp",
            prefixes: ["net.whatsapp.whatsapp"],
            isDedicated: false
        ),
        AppFamily(
            id: "com.tinyspeck.slackmacgap",
            displayName: "Slack",
            prefixes: ["com.tinyspeck.slackmacgap"],
            isDedicated: false
        ),
        AppFamily(
            id: "com.hnc.Discord",
            displayName: "Discord",
            prefixes: ["com.hnc.discord"],
            isDedicated: false
        ),
        AppFamily(
            id: "ru.keepcoder.Telegram",
            displayName: "Telegram",
            prefixes: ["ru.keepcoder.telegram", "org.telegram.desktop"],
            isDedicated: false
        ),
        AppFamily(
            id: "com.google.Chrome",
            displayName: "Chrome (Web Call)",
            prefixes: ["com.google.chrome"],
            isDedicated: false
        ),
        AppFamily(
            id: "company.thebrowser.Browser",
            displayName: "Arc (Web Call)",
            prefixes: ["company.thebrowser.browser"],
            isDedicated: false
        ),
        AppFamily(
            id: "com.apple.Safari",
            displayName: "Safari (Web Call)",
            prefixes: ["com.apple.safari", "com.apple.webkit."],
            isDedicated: false
        ),
        AppFamily(
            id: "com.brave.Browser",
            displayName: "Brave (Web Call)",
            prefixes: ["com.brave.browser"],
            isDedicated: false
        ),
        AppFamily(
            id: "org.mozilla.firefox",
            displayName: "Firefox (Web Call)",
            prefixes: ["org.mozilla.firefox", "org.mozilla.plugincontainer"],
            isDedicated: false
        ),
        AppFamily(
            id: "com.microsoft.edgemac",
            displayName: "Edge (Web Call)",
            prefixes: ["com.microsoft.edgemac"],
            isDedicated: false
        ),
        AppFamily(
            id: "app.zen-browser.zen",
            displayName: "Zen (Web Call)",
            prefixes: ["app.zen-browser.zen"],
            isDedicated: false
        )
    ]

    nonisolated private static let allFamilies: [AppFamily] = dedicatedFamilies + duplexFamilies

    private static let defaultPollIntervalSeconds: TimeInterval = 2.0
    private static let requiredConsecutivePolls: Int = 2
    private static let dismissalCooldownSeconds: TimeInterval = 15 * 60
    private static let postWakeSettleSeconds: TimeInterval = 2.0

    public private(set) var detectedCall: DetectedCall?
    public private(set) var isMonitoring = false
    public var isRunning: Bool { isMonitoring }
    public private(set) var mode: CallDetectorMode = .idleDiscovery

    @ObservationIgnored private let inspector: any AudioProcessInspecting
    @ObservationIgnored private let pollIntervalSeconds: TimeInterval
    @ObservationIgnored private let nowProvider: @Sendable () -> Date
    @ObservationIgnored private var pollTask: Task<Void, Never>?
    @ObservationIgnored private var lifecycleGeneration: UInt64 = 0
    @ObservationIgnored private var pollSnapshotGeneration: UInt64 = 0
    @ObservationIgnored private var isPollInFlight = false
    @ObservationIgnored private var activeCallKey: String?
    @ObservationIgnored private var pendingCallKey: String?
    @ObservationIgnored private var pendingCallPolls: Int = 0
    @ObservationIgnored private var consecutiveNoCallPolls: Int = 0
    @ObservationIgnored private var consecutiveInspectionErrors: Int = 0
    @ObservationIgnored private var lastKnownCameraHot = false
    @ObservationIgnored private var lastDismissedKey: String?
    @ObservationIgnored private var lastDismissedAt: Date?
    @ObservationIgnored private var wakeSettleUntil: Date?
    @ObservationIgnored private var sleepStartedAt: Date?
    @ObservationIgnored private let workspaceObservers = WorkspaceObserverBox()

    @ObservationIgnored public var onCallDetected: ((DetectedCall) -> Void)?
    @ObservationIgnored public var onCallEnded: (() -> Void)?
    @ObservationIgnored public var onMonitoringSnapshot: ((ActiveCallMonitoringSnapshot) -> Void)?
    @ObservationIgnored public var onTrackedAppTerminated: ((String) -> Void)?
    @ObservationIgnored public var onSystemWillSleep: ((Date) -> Void)?
    @ObservationIgnored public var onSystemDidWake: ((Date, TimeInterval) -> Void)?

    public init(
        inspector: any AudioProcessInspecting = LiveAudioProcessInspector(),
        pollIntervalSeconds: TimeInterval = 2.0,
        nowProvider: @escaping @Sendable () -> Date = { Date() }
    ) {
        self.inspector = inspector
        self.pollIntervalSeconds = max(0.05, pollIntervalSeconds)
        self.nowProvider = nowProvider
    }

    /// Transitions between idle call-start discovery and active-session OS monitoring.
    /// Clears stale discovery state (`detectedCall`, debounce counters) on transition.
    /// Pass `preserveActiveCallKey` when returning to `.idleDiscovery` while the call app
    /// may still be active (e.g. manual End or silence auto-end) so the start banner does not
    /// immediately reappear for the same session.
    public func setMode(_ newMode: CallDetectorMode, preserveActiveCallKey: String? = nil) {
        let normalizedMode: CallDetectorMode
        switch newMode {
        case .idleDiscovery:
            normalizedMode = .idleDiscovery
            activeCallKey = Self.normalizeTrackedFamilyKey(preserveActiveCallKey)
        case .activeMonitoring(let trackedFamilyKey):
            normalizedMode = .activeMonitoring(trackedFamilyKey: Self.normalizeTrackedFamilyKey(trackedFamilyKey))
            activeCallKey = nil
        }

        mode = normalizedMode
        detectedCall = nil
        resetDebounceState()
    }

    /// Opportunistically binds (or clears) the tracked conferencing app family while in `.activeMonitoring` mode.
    public func bindTrackedFamily(_ familyKey: String?) {
        guard case .activeMonitoring = mode else { return }
        mode = .activeMonitoring(trackedFamilyKey: Self.normalizeTrackedFamilyKey(familyKey))
    }

    /// Backward-compatible helper toggling between `.activeMonitoring` and `.idleDiscovery`.
    /// Prefer `setMode(_:)` when the tracked family key is known explicitly.
    public func setCueSessionActive(_ active: Bool) {
        if active {
            let inferredKey = activeCallKey ?? detectedCall?.bundleID
            setMode(.activeMonitoring(trackedFamilyKey: inferredKey))
        } else {
            setMode(.idleDiscovery)
        }
    }

    public func dismissCurrentDetection() {
        lastDismissedKey = activeCallKey
        lastDismissedAt = nowProvider()
        detectedCall = nil
    }

    public func resetDebounceState() {
        pendingCallKey = nil
        pendingCallPolls = 0
        consecutiveNoCallPolls = 0
        consecutiveInspectionErrors = 0
    }

    public func start() {
        guard !isMonitoring else { return }
        isMonitoring = true
        lifecycleGeneration &+= 1
        let expectedGeneration = lifecycleGeneration
        installWorkspaceObservers()

        let intervalNanoseconds = UInt64(pollIntervalSeconds * 1_000_000_000)
        pollTask = Task { @MainActor [weak self] in
            while !Task.isCancelled {
                guard let self,
                      self.isMonitoring,
                      self.lifecycleGeneration == expectedGeneration else {
                    break
                }
                await self.pollOnce()
                guard self.isMonitoring,
                      self.lifecycleGeneration == expectedGeneration,
                      !Task.isCancelled else {
                    break
                }
                try? await Task.sleep(nanoseconds: intervalNanoseconds)
            }
        }
    }

    public func stop() {
        lifecycleGeneration &+= 1
        isMonitoring = false
        pollTask?.cancel()
        pollTask = nil
        workspaceObservers.clear()
        wakeSettleUntil = nil
        sleepStartedAt = nil
        activeCallKey = nil
        detectedCall = nil
        resetDebounceState()
    }

    /// Executes a single non-overlapping off-main-actor inspection poll and updates detector state.
    public func pollOnce() async {
        guard !isPollInFlight else { return }
        isPollInFlight = true
        defer { isPollInFlight = false }

        if case .idleDiscovery = mode, let settleUntil = wakeSettleUntil {
            if nowProvider() < settleUntil {
                return
            }
            wakeSettleUntil = nil
        }

        let expectedGeneration = lifecycleGeneration
        let expectedSnapshotGeneration = pollSnapshotGeneration
        let rawSnapshot = await inspector.captureSnapshot()
        guard lifecycleGeneration == expectedGeneration,
              pollSnapshotGeneration == expectedSnapshotGeneration else { return }

        if let cameraHot = rawSnapshot.cameraHot {
            lastKnownCameraHot = cameraHot
        }

        switch mode {
        case .idleDiscovery:
            processIdleDiscoveryPoll(snapshot: rawSnapshot)
        case .activeMonitoring(let trackedFamilyKey):
            processActiveMonitoringPoll(trackedFamilyKey: trackedFamilyKey, snapshot: rawSnapshot)
        }
    }

    private func processIdleDiscoveryPoll(snapshot: AudioInspectionSnapshot) {
        if let settleUntil = wakeSettleUntil {
            if nowProvider() < settleUntil {
                return
            }
            wakeSettleUntil = nil
        }

        guard let processes = snapshot.processes else {
            consecutiveInspectionErrors += 1
            if consecutiveInspectionErrors == 1 || consecutiveInspectionErrors % 15 == 0 {
                CueLogger.shared.warn("call-detector", "Transient Core Audio process inspection error (#\(consecutiveInspectionErrors)); holding previous call state")
            }
            return
        }
        consecutiveInspectionErrors = 0

        let effectiveCameraHot = snapshot.cameraHot ?? lastKnownCameraHot

        guard let candidate = Self.evaluateActiveCall(processes: processes, cameraHot: effectiveCameraHot) else {
            pendingCallKey = nil
            pendingCallPolls = 0
            if activeCallKey != nil {
                consecutiveNoCallPolls += 1
                if consecutiveNoCallPolls >= Self.requiredConsecutivePolls {
                    activeCallKey = nil
                    detectedCall = nil
                    consecutiveNoCallPolls = 0
                    onCallEnded?()
                }
            }
            return
        }

        consecutiveNoCallPolls = 0
        let familyKey = candidate.bundleID

        if familyKey == activeCallKey {
            pendingCallKey = nil
            pendingCallPolls = 0
            return
        }

        if familyKey == pendingCallKey {
            pendingCallPolls += 1
        } else {
            pendingCallKey = familyKey
            pendingCallPolls = 1
        }

        guard pendingCallPolls >= Self.requiredConsecutivePolls else {
            return
        }

        if familyKey == lastDismissedKey,
           let dismissedAt = lastDismissedAt,
           nowProvider().timeIntervalSince(dismissedAt) < Self.dismissalCooldownSeconds {
            return
        }

        activeCallKey = familyKey
        pendingCallKey = nil
        pendingCallPolls = 0
        detectedCall = candidate
        onCallDetected?(candidate)
    }

    private func processActiveMonitoringPoll(
        trackedFamilyKey: String?,
        snapshot: AudioInspectionSnapshot
    ) {
        if snapshot.processes == nil {
            consecutiveInspectionErrors += 1
            if consecutiveInspectionErrors == 1 || consecutiveInspectionErrors % 15 == 0 {
                CueLogger.shared.warn("call-detector", "Transient Core Audio process inspection error (#\(consecutiveInspectionErrors)) during active monitoring")
            }
        } else {
            consecutiveInspectionErrors = 0
        }

        let monitoringSnapshot = Self.evaluateMonitoringSnapshot(
            processes: snapshot.processes,
            cameraHot: snapshot.cameraHot,
            fallbackCameraHot: lastKnownCameraHot,
            trackedFamilyKey: trackedFamilyKey
        )
        onMonitoringSnapshot?(monitoringSnapshot)
    }

    private func installWorkspaceObservers() {
        let center = NSWorkspace.shared.notificationCenter
        let sleepToken = center.addObserver(
            forName: NSWorkspace.willSleepNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.handleSystemSleep()
            }
        }
        let wakeToken = center.addObserver(
            forName: NSWorkspace.didWakeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.handleSystemWake()
            }
        }
        let terminateToken = center.addObserver(
            forName: NSWorkspace.didTerminateApplicationNotification,
            object: nil,
            queue: .main
        ) { [weak self] notification in
            let bundleID = (notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication)?
                .bundleIdentifier
            guard let bundleID, !bundleID.isEmpty else { return }
            Task { @MainActor [weak self] in
                self?.handleApplicationTerminated(bundleIdentifier: bundleID)
            }
        }
        workspaceObservers.replace(center: center, tokens: [sleepToken, wakeToken, terminateToken])
    }

    func handleSystemSleep() {
        let now = nowProvider()
        sleepStartedAt = now
        resetDebounceState()
        CueLogger.shared.info("call-detector", "System entering sleep; cleared pending call-detection debounce state")
        onSystemWillSleep?(now)
    }

    func handleSystemWake() {
        let now = nowProvider()
        let sleepDuration = sleepStartedAt.map { max(0, now.timeIntervalSince($0)) } ?? 0
        sleepStartedAt = nil
        resetDebounceState()
        wakeSettleUntil = now.addingTimeInterval(Self.postWakeSettleSeconds)
        CueLogger.shared.info("call-detector", "System woke from sleep (duration=\(String(format: "%.1f", sleepDuration))s); reset stale call-detection debounce counters")
        onSystemDidWake?(now, sleepDuration)
    }

    func handleApplicationTerminated(bundleIdentifier: String) {
        guard case .activeMonitoring(let trackedFamilyKey) = mode,
              let trackedFamilyKey else {
            return
        }

        let normalized = bundleIdentifier.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !normalized.isEmpty else { return }

        // Ignore sub-process/helper exits (e.g. Chrome renderer helpers, Zoom CptHost)
        // and browser PWA wrappers (e.g. `com.google.Chrome.app.<id>`) so only main
        // application termination fires instant quit detection.
        if Self.helperBundleSubstrings.contains(where: { normalized.contains($0) }) {
            return
        }

        let trackedLower = trackedFamilyKey.lowercased()
        let matchesTracked = normalized == trackedLower
            || (trackedLower == "com.microsoft.teams" && normalized == "com.microsoft.teams2")

        guard matchesTracked else { return }
        // Invalidate any in-flight CoreAudio poll started prior to app quit without
        // stopping `pollTask`, so it cannot deliver a stale `trackedAnyInput == true` snapshot.
        pollSnapshotGeneration &+= 1
        CueLogger.shared.info("call-detector", "Tracked conferencing app terminated: \(bundleIdentifier) (family=\(trackedFamilyKey))")
        onTrackedAppTerminated?(trackedFamilyKey)
    }

    // MARK: - Pure Evaluation Helpers

    /// Resolves canonical family metadata for a bundle identifier (or helper bundle identifier).
    nonisolated public static func familyInfo(forBundleID bundleID: String) -> AppFamilyInfo? {
        let normalized = bundleID.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !normalized.isEmpty else { return nil }
        guard let family = matchFamily(forLowercasedBundleID: normalized) else { return nil }
        return AppFamilyInfo(
            familyKey: family.id,
            displayName: family.displayName,
            isDedicated: family.isDedicated
        )
    }

    /// Evaluates per-process Core Audio activity and camera state to identify an active call.
    /// Aggregates input/output state across helper processes belonging to the same app family.
    nonisolated public static func evaluateActiveCall(
        processes: [AudioProcessSnapshot],
        cameraHot: Bool,
        ownBundleID: String = Bundle.main.bundleIdentifier ?? "com.cueapp.Cue"
    ) -> DetectedCall? {
        let aggregates = aggregateFamilies(processes: processes, ownBundleID: ownBundleID)
        return selectActiveCall(from: aggregates, cameraHot: cameraHot, excludingFamilyKey: nil)
    }

    /// Evaluates per-process Core Audio activity and camera state for an actively monitored session.
    nonisolated public static func evaluateMonitoringSnapshot(
        processes: [AudioProcessSnapshot]?,
        cameraHot: Bool?,
        fallbackCameraHot: Bool = false,
        trackedFamilyKey: String?,
        ownBundleID: String = Bundle.main.bundleIdentifier ?? "com.cueapp.Cue"
    ) -> ActiveCallMonitoringSnapshot {
        let normalizedTrackedKey = normalizeTrackedFamilyKey(trackedFamilyKey)
        let trackedInfo = normalizedTrackedKey.flatMap { familyInfo(forBundleID: $0) }
        let resolvedKey = trackedInfo?.familyKey ?? normalizedTrackedKey

        guard let processes else {
            return ActiveCallMonitoringSnapshot(
                trackedFamilyKey: resolvedKey,
                trackedFamilyName: trackedInfo?.displayName,
                trackedFamilyIsDedicated: trackedInfo?.isDedicated ?? false,
                trackedAnyInput: false,
                trackedAnyOutput: false,
                cameraHot: cameraHot,
                otherActiveCall: nil,
                isCoreAudioError: true
            )
        }

        let aggregates = aggregateFamilies(processes: processes, ownBundleID: ownBundleID)
        let trackedAggregate = resolvedKey.flatMap { aggregates[$0] }
        let effectiveCameraHot = cameraHot ?? fallbackCameraHot
        let otherActiveCall = selectActiveCall(
            from: aggregates,
            cameraHot: effectiveCameraHot,
            excludingFamilyKey: resolvedKey
        )

        return ActiveCallMonitoringSnapshot(
            trackedFamilyKey: resolvedKey,
            trackedFamilyName: trackedInfo?.displayName,
            trackedFamilyIsDedicated: trackedInfo?.isDedicated ?? false,
            trackedAnyInput: trackedAggregate?.anyInput ?? false,
            trackedAnyOutput: trackedAggregate?.anyOutput ?? false,
            cameraHot: cameraHot,
            otherActiveCall: otherActiveCall,
            isCoreAudioError: false
        )
    }

    nonisolated private static func aggregateFamilies(
        processes: [AudioProcessSnapshot],
        ownBundleID: String
    ) -> [String: FamilyAggregate] {
        let normalizedOwn = ownBundleID.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        var aggregates: [String: FamilyAggregate] = [:]

        for process in processes {
            guard process.pid > 0 else { continue }
            let normalizedBundle = process.bundleID.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            guard !normalizedBundle.isEmpty else { continue }

            // Ignore our own app (and any sub-bundle helpers)
            if !normalizedOwn.isEmpty,
               normalizedBundle == normalizedOwn || normalizedBundle.hasPrefix(normalizedOwn + ".") {
                continue
            }

            // Signal Desktop's bundle ID (`org.whispersystems.signal-desktop`) contains "whisper"
            // from Open Whisper Systems; match it before applying the dictation utility blocklist.
            let isSignalDesktop = normalizedBundle.hasPrefix("org.whispersystems.signal")

            if !isSignalDesktop,
               ignoredUtilitySubstrings.contains(where: { normalizedBundle.contains($0) }) {
                continue
            }

            guard let family = matchFamily(forLowercasedBundleID: normalizedBundle) else {
                continue
            }

            let isMainAppProcess = normalizedBundle == family.id.lowercased()
            if var existing = aggregates[family.id] {
                if process.isRunningInput {
                    existing.anyInput = true
                    if existing.inputPID == nil {
                        existing.inputPID = process.pid
                    }
                }
                if process.isRunningOutput {
                    existing.anyOutput = true
                }
                if isMainAppProcess, existing.mainPID == nil {
                    existing.mainPID = process.pid
                }
                aggregates[family.id] = existing
            } else {
                aggregates[family.id] = FamilyAggregate(
                    family: family,
                    anyInput: process.isRunningInput,
                    anyOutput: process.isRunningOutput,
                    mainPID: isMainAppProcess ? process.pid : nil,
                    inputPID: process.isRunningInput ? process.pid : nil,
                    firstPID: process.pid
                )
            }
        }

        return aggregates
    }

    nonisolated private static func selectActiveCall(
        from aggregates: [String: FamilyAggregate],
        cameraHot: Bool,
        excludingFamilyKey: String?
    ) -> DetectedCall? {
        // Select the highest-priority qualifying family in deterministic order
        // (dedicated conferencing apps first, then messaging apps, then browsers).
        for family in allFamilies {
            if family.id == excludingFamilyKey { continue }
            guard let aggregate = aggregates[family.id] else { continue }
            let isActiveCall: Bool
            if family.isDedicated {
                isActiveCall = aggregate.anyInput
            } else {
                isActiveCall = aggregate.anyInput && (aggregate.anyOutput || cameraHot)
            }
            guard isActiveCall else { continue }

            let primaryPID = aggregate.mainPID ?? aggregate.inputPID ?? aggregate.firstPID
            return DetectedCall(
                appName: family.displayName,
                bundleID: family.id,
                pid: primaryPID,
                cameraActive: cameraHot,
                micActive: aggregate.anyInput
            )
        }
        return nil
    }

    nonisolated private static func normalizeTrackedFamilyKey(_ raw: String?) -> String? {
        guard let trimmed = raw?.trimmingCharacters(in: .whitespacesAndNewlines),
              !trimmed.isEmpty else {
            return nil
        }
        if let info = familyInfo(forBundleID: trimmed) {
            return info.familyKey
        }
        return trimmed
    }

    nonisolated private static func matchFamily(forLowercasedBundleID bundleID: String) -> AppFamily? {
        for family in allFamilies {
            if family.prefixes.contains(where: { bundleID.hasPrefix($0) }) {
                return family
            }
        }
        return nil
    }

    /// Queries macOS Core Audio Process Objects (`kAudioHardwarePropertyProcessObjectList`)
    /// to inspect per-process audio input and output activity.
    nonisolated public static func currentAudioProcessSnapshots() -> [AudioProcessSnapshot] {
        AudioProcessInspector.currentAudioProcessSnapshots()
    }

    /// Checks whether any CoreAudio input device currently has an active recording client.
    nonisolated public static func isAnyInputAudioDeviceRunning() -> Bool {
        AudioProcessInspector.isAnyInputAudioDeviceRunning()
    }

    /// Checks whether any CoreMediaIO camera device is currently streaming (`nil` on transient CMIO errors).
    nonisolated public static func isAnyCameraRunning() -> Bool? {
        AudioProcessInspector.isAnyCameraRunning()
    }
}
