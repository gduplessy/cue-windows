import AppKit
import Foundation
import Observation

/// Monitors macOS per-process Core Audio activity + camera hardware state
/// to detect when the user joins a video or audio call without triggering on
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

    private static let pollIntervalSeconds: TimeInterval = 2.0
    private static let requiredConsecutivePolls: Int = 2
    private static let dismissalCooldownSeconds: TimeInterval = 15 * 60
    private static let postWakeSettleSeconds: TimeInterval = 2.0

    public private(set) var detectedCall: DetectedCall?
    public private(set) var isMonitoring = false

    @ObservationIgnored private var timer: Timer?
    @ObservationIgnored private var activeCallKey: String?
    @ObservationIgnored private var pendingCallKey: String?
    @ObservationIgnored private var pendingCallPolls: Int = 0
    @ObservationIgnored private var consecutiveNoCallPolls: Int = 0
    @ObservationIgnored private var consecutiveInspectionErrors: Int = 0
    @ObservationIgnored private var lastDismissedKey: String?
    @ObservationIgnored private var lastDismissedAt: Date?
    @ObservationIgnored private var wakeSettleUntil: Date?
    @ObservationIgnored private var suppressOwnMic = false
    @ObservationIgnored private let workspaceObservers = WorkspaceObserverBox()

    @ObservationIgnored public var onCallDetected: ((DetectedCall) -> Void)?
    @ObservationIgnored public var onCallEnded: (() -> Void)?

    public init() {}

    /// Tell the detector when Cue itself is actively capturing the mic so it doesn't self-trigger.
    public func setCueSessionActive(_ active: Bool) {
        suppressOwnMic = active
        if active {
            resetDebounceState()
            detectedCall = nil
        }
    }

    public func dismissCurrentDetection() {
        lastDismissedKey = activeCallKey
        lastDismissedAt = Date()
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
        installSleepWakeObservers()
        poll()
        timer = Timer.scheduledTimer(withTimeInterval: Self.pollIntervalSeconds, repeats: true) { [weak self] activeTimer in
            guard let self else {
                activeTimer.invalidate()
                return
            }
            Task { @MainActor [weak self] in
                self?.poll()
            }
        }
    }

    public func stop() {
        isMonitoring = false
        timer?.invalidate()
        timer = nil
        workspaceObservers.clear()
        wakeSettleUntil = nil
        activeCallKey = nil
        detectedCall = nil
        resetDebounceState()
    }

    private func installSleepWakeObservers() {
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
        workspaceObservers.replace(center: center, tokens: [sleepToken, wakeToken])
    }

    private func handleSystemSleep() {
        resetDebounceState()
        CueLogger.shared.info("call-detector", "System entering sleep; cleared pending call-detection debounce state")
    }

    private func handleSystemWake() {
        resetDebounceState()
        wakeSettleUntil = Date().addingTimeInterval(Self.postWakeSettleSeconds)
        CueLogger.shared.info("call-detector", "System woke from sleep; reset stale call-detection debounce counters")
    }

    private func poll() {
        guard !suppressOwnMic else { return }

        if let settleUntil = wakeSettleUntil {
            if Date() < settleUntil {
                return
            }
            wakeSettleUntil = nil
        }

        guard let processes = AudioProcessInspector.fetchAudioProcessSnapshots() else {
            consecutiveInspectionErrors += 1
            if consecutiveInspectionErrors == 1 || consecutiveInspectionErrors % 15 == 0 {
                CueLogger.shared.warn("call-detector", "Transient Core Audio process inspection error (#\(consecutiveInspectionErrors)); holding previous call state")
            }
            return
        }
        consecutiveInspectionErrors = 0

        let cameraHot = AudioProcessInspector.isAnyCameraRunning()

        guard let candidate = Self.evaluateActiveCall(processes: processes, cameraHot: cameraHot) else {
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
           Date().timeIntervalSince(dismissedAt) < Self.dismissalCooldownSeconds {
            return
        }

        activeCallKey = familyKey
        pendingCallKey = nil
        pendingCallPolls = 0
        detectedCall = candidate
        onCallDetected?(candidate)
    }

    /// Evaluates per-process Core Audio activity and camera state to identify an active call.
    /// Aggregates input/output state across helper processes belonging to the same app family.
    nonisolated public static func evaluateActiveCall(
        processes: [AudioProcessSnapshot],
        cameraHot: Bool,
        ownBundleID: String = Bundle.main.bundleIdentifier ?? "com.cueapp.Cue"
    ) -> DetectedCall? {
        struct FamilyAggregate {
            let family: AppFamily
            var anyInput: Bool = false
            var anyOutput: Bool = false
            var mainPID: pid_t?
            var inputPID: pid_t?
            var firstPID: pid_t
        }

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

        // Select the highest-priority qualifying family in deterministic order
        // (dedicated conferencing apps first, then messaging apps, then browsers).
        for family in allFamilies {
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

    /// Checks whether any CoreMediaIO camera device is currently streaming.
    nonisolated public static func isAnyCameraRunning() -> Bool {
        AudioProcessInspector.isAnyCameraRunning()
    }
}
