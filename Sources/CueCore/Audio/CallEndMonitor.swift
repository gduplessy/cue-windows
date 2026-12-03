import Foundation

public extension SessionOrigin {
    /// Builds an `.autoDetected` session origin from a `DetectedCall`, resolving canonical family metadata.
    static func from(_ detected: DetectedCall) -> SessionOrigin {
        if let info = CallDetector.familyInfo(forBundleID: detected.bundleID) {
            return .autoDetected(
                familyKey: info.familyKey,
                appName: info.displayName,
                isDedicated: info.isDedicated
            )
        }
        return .autoDetected(
            familyKey: detected.bundleID,
            appName: detected.appName,
            isDedicated: false
        )
    }

    /// Canonical tracked app family key when started from an auto-detected call, or `nil` for manual sessions.
    var familyKey: String? {
        switch self {
        case .autoDetected(let familyKey, _, _):
            return familyKey
        case .manual:
            return nil
        }
    }

    /// Human-readable conferencing app name when started from an auto-detected call, or `nil` for manual sessions.
    var appName: String? {
        switch self {
        case .autoDetected(_, let appName, _):
            return appName
        case .manual:
            return nil
        }
    }
}

/// Thread-safe, peak-preserving level throttle that coalesces high-frequency audio callback RMS levels
/// before hopping to `@MainActor` for live UI meters and `AdaptiveRMSActivityGate` updates.
final class AudioLevelThrottle: @unchecked Sendable {
    private let lock = NSLock()
    private let minInterval: TimeInterval
    private var lastEmitUptime: TimeInterval = 0
    private var pendingPeak: Float = 0

    init(minInterval: TimeInterval = 0.05) {
        self.minInterval = max(0, minInterval)
    }

    /// Ingests a raw normalized `[0, 1]` level and returns the coalesced peak when the interval elapses.
    func ingest(_ level: Float, uptime: TimeInterval = ProcessInfo.processInfo.systemUptime) -> Float? {
        let clamped: Float = level.isFinite ? min(1.0, max(0.0, level)) : 0.0
        lock.lock()
        defer { lock.unlock() }
        if clamped > pendingPeak {
            pendingPeak = clamped
        }
        guard lastEmitUptime == 0 || (uptime - lastEmitUptime) >= minInterval else {
            return nil
        }
        let emitted = pendingPeak
        pendingPeak = 0
        lastEmitUptime = uptime
        return emitted
    }

    func reset() {
        lock.lock()
        lastEmitUptime = 0
        pendingPeak = 0
        lock.unlock()
    }
}

/// Thin `@MainActor` coordinator bridging `CallDetector` OS snapshots, app termination, sleep/wake,
/// `DualAudioCaptureManager` route changes & RMS levels, `AppleSpeechEngine` volatile/final text,
/// `FarewellDetector`, and `CalendarMeetingTiming` into the pure `CallEndStateMachine`.
@MainActor
public final class CallEndMonitor {
    /// Minimum sustained duration (in seconds) an active conferencing app must remain present
    /// across >=2 monitoring polls before a `.manual` session opportunistically late-binds to it.
    public static let lateBindSustainSeconds: TimeInterval = 4.0
    public static let lateBindMinimumPolls: Int = 2

    public private(set) var isRunning: Bool = false
    public private(set) var isEnabled: Bool = true
    public private(set) var pendingAutoEnd: PendingAutoEnd?

    /// Currently tracked conferencing app family key (either from `.autoDetected` origin or late-bound).
    public var trackedFamilyKey: String? {
        stateMachine?.trackedFamilyKey
    }

    /// Current high-level phase of the underlying state machine, or `nil` when stopped.
    public var phase: CallEndPhase? {
        stateMachine?.phase
    }

    /// Invoked when entering, ticking, or cancelling soft-pause countdown (`nil` on cancel/disable).
    /// Note: Auto-finalization delivers `onAutoFinalize` directly without emitting a cancel callback,
    /// so callers can flush staged grace segments on cancel and discard them on finalize.
    public var onPendingAutoEndChanged: ((PendingAutoEnd?) -> Void)?

    /// Invoked when the countdown hits 0, the user confirms `End Now`, or post-sleep wake finalizes the call.
    public var onAutoFinalize: ((CallEndReason, Date) -> Void)?

    /// Invoked when a `.manual` session opportunistically late-binds to a conferencing app family
    /// so `CallDetector.bindTrackedFamily(_:)` starts tracking that family.
    public var onLateBoundFamily: ((String) -> Void)?

    private let tickIntervalSeconds: TimeInterval
    private let nowProvider: @Sendable () -> Date
    private let wakeOSAbsentChecker: @Sendable (_ familyKey: String, _ isDedicated: Bool) -> Bool

    private var stateMachine: CallEndStateMachine?
    private var sessionOrigin: SessionOrigin = .manual
    private final class TickTaskBox: @unchecked Sendable {
        private let lock = NSLock()
        private var task: Task<Void, Never>?

        func replace(with newTask: Task<Void, Never>?) {
            let previous: Task<Void, Never>?
            lock.lock()
            previous = task
            task = newTask
            lock.unlock()
            previous?.cancel()
        }

        func cancel() {
            replace(with: nil)
        }

        deinit {
            cancel()
        }
    }

    private let tickTaskBox = TickTaskBox()
    private var lifecycleGeneration: UInt64 = 0

    // Signal aggregators
    private var farewellDetector = FarewellDetector()
    private var speechChangeTracker = SpeechTextChangeTracker()
    private var localRMSGate = AdaptiveRMSActivityGate()
    private var remoteRMSGate = AdaptiveRMSActivityGate()
    private var calendarTiming: CalendarMeetingTiming?

    // Latest OS presence state
    private var trackedAnyInput: Bool = false
    private var trackedAnyOutput: Bool = false
    private var latestCameraHot: Bool?
    private var latestIsCoreAudioError: Bool = false
    private var latestOtherActiveFamily: OtherActiveCallFamily?

    // Late-binding candidate state for `.manual` sessions
    private var lateBindCandidateKey: String?
    private var lateBindCandidateSince: Date?
    private var lateBindCandidatePolls: Int = 0

    // Speech & engagement tracking
    private var lastRemoteSpeechAt: Date?
    private var lastLocalSpeechAt: Date?
    private var lastSubstantiveSpeechAt: Date?
    private var remoteSegmentCount: Int = 0
    private var totalSegmentCount: Int = 0

    public init(
        tickIntervalSeconds: TimeInterval = 1.0,
        nowProvider: @escaping @Sendable () -> Date = { Date() },
        wakeOSAbsentChecker: @escaping @Sendable (_ familyKey: String, _ isDedicated: Bool) -> Bool = CallEndMonitor.defaultWakeOSAbsentCheck
    ) {
        self.tickIntervalSeconds = max(0.05, tickIntervalSeconds)
        self.nowProvider = nowProvider
        self.wakeOSAbsentChecker = wakeOSAbsentChecker
    }

    // MARK: - Lifecycle

    /// Starts active call-end monitoring for a live session.
    public func start(
        origin: SessionOrigin,
        startedAt: Date? = nil,
        enabled: Bool,
        initialRemoteSegmentCount: Int = 0,
        initialTotalSegmentCount: Int = 0,
        initialCalendarTiming: CalendarMeetingTiming? = nil
    ) {
        stopTickLoop()
        lifecycleGeneration &+= 1

        let startTime = startedAt ?? nowProvider()
        sessionOrigin = origin
        stateMachine = CallEndStateMachine(origin: origin, startedAt: startTime)
        isEnabled = enabled
        isRunning = true
        pendingAutoEnd = nil

        farewellDetector.reset()
        speechChangeTracker.reset()
        localRMSGate.reset()
        remoteRMSGate.reset()
        calendarTiming = initialCalendarTiming

        // Assume tracked app is active at session start until a real monitoring snapshot reports otherwise.
        switch origin {
        case .autoDetected:
            trackedAnyInput = true
            trackedAnyOutput = true
        case .manual:
            trackedAnyInput = false
            trackedAnyOutput = false
        }
        latestCameraHot = nil
        latestIsCoreAudioError = false
        latestOtherActiveFamily = nil

        clearLateBindCandidate()

        lastRemoteSpeechAt = nil
        lastLocalSpeechAt = nil
        lastSubstantiveSpeechAt = nil
        remoteSegmentCount = max(0, initialRemoteSegmentCount)
        totalSegmentCount = max(0, initialTotalSegmentCount)

        if enabled {
            startTickLoop()
        }
    }

    /// Stops monitoring, cancels the 1s tick loop, and resets all transient state.
    public func stop() {
        stopTickLoop()
        lifecycleGeneration &+= 1
        isRunning = false
        pendingAutoEnd = nil
        stateMachine = nil

        farewellDetector.reset()
        speechChangeTracker.reset()
        localRMSGate.reset()
        remoteRMSGate.reset()
        calendarTiming = nil

        trackedAnyInput = false
        trackedAnyOutput = false
        latestCameraHot = nil
        latestIsCoreAudioError = false
        latestOtherActiveFamily = nil
        clearLateBindCandidate()

        lastRemoteSpeechAt = nil
        lastLocalSpeechAt = nil
        lastSubstantiveSpeechAt = nil
        remoteSegmentCount = 0
        totalSegmentCount = 0
    }

    /// Dynamically enables or disables auto-end detection mid-session.
    /// Turning it off immediately cancels any active soft-pause countdown so callers flush staged speech.
    public func setEnabled(_ enabled: Bool) {
        let wasEnabled = isEnabled
        isEnabled = enabled
        guard isRunning else { return }

        if !enabled {
            stopTickLoop()
            if pendingAutoEnd != nil {
                pendingAutoEnd = nil
                CueLogger.shared.info("auto-end", "Auto-end disabled mid-countdown; cancelled pending auto-end")
                onPendingAutoEndChanged?(nil)
            }
            return
        }

        if !wasEnabled {
            // Re-initialize state machine cleanly at current time preserving tracked family & engagement
            // so elapsed durations while disabled never trigger an unexpected immediate finalization.
            let rebuiltOrigin: SessionOrigin
            if let key = stateMachine?.trackedFamilyKey {
                rebuiltOrigin = .autoDetected(
                    familyKey: key,
                    appName: stateMachine?.trackedFamilyName ?? "Call",
                    isDedicated: stateMachine?.trackedFamilyIsDedicated ?? false
                )
            } else {
                rebuiltOrigin = sessionOrigin
            }
            stateMachine = CallEndStateMachine(origin: rebuiltOrigin, startedAt: nowProvider())
            startTickLoop()
        }
    }

    // MARK: - Signal Ingestion

    /// Feeds the latest per-process Core Audio + camera snapshot from `CallDetector`.
    public func recordMonitoringSnapshot(_ snapshot: ActiveCallMonitoringSnapshot, at date: Date? = nil) {
        guard isRunning, stateMachine != nil else { return }
        let now = date ?? nowProvider()

        if let cameraHot = snapshot.cameraHot {
            latestCameraHot = cameraHot
        }
        latestIsCoreAudioError = snapshot.isCoreAudioError

        // Handle opportunistic late-binding for manual sessions when another call family stays active >= 4s.
        if isEnabled && stateMachine?.trackedFamilyKey == nil {
            handleOpportunisticLateBinding(snapshot: snapshot, at: now)
        }

        if let boundKey = stateMachine?.trackedFamilyKey {
            if snapshot.trackedFamilyKey == boundKey {
                trackedAnyInput = snapshot.trackedAnyInput
                trackedAnyOutput = snapshot.trackedAnyOutput
                latestOtherActiveFamily = snapshot.otherActiveCall.map(Self.otherFamily(from:))
            } else if let other = snapshot.otherActiveCall,
                      Self.canonicalFamilyKey(for: other.bundleID) == boundKey {
                // In-flight snapshot captured just before `CallDetector.bindTrackedFamily` applied:
                // treat the newly bound family as active rather than falsely absent.
                trackedAnyInput = other.micActive
                trackedAnyOutput = true
                latestOtherActiveFamily = nil
            } else if snapshot.trackedFamilyKey == nil {
                // Stale pre-bind snapshot where the newly bound app was not listed in `otherActiveCall`;
                // keep prior tracked OS flags until the next post-bind poll arrives.
                latestOtherActiveFamily = snapshot.otherActiveCall.map(Self.otherFamily(from:))
            } else {
                trackedAnyInput = snapshot.trackedAnyInput
                trackedAnyOutput = snapshot.trackedAnyOutput
                latestOtherActiveFamily = snapshot.otherActiveCall.map(Self.otherFamily(from:))
            }
        } else {
            trackedAnyInput = false
            trackedAnyOutput = false
            latestOtherActiveFamily = snapshot.otherActiveCall.map(Self.otherFamily(from:))
        }

        guard isEnabled else { return }
        evaluateNow(at: now)
    }

    /// Feeds an instant main-app termination notification for a tracked conferencing family.
    public func recordTrackedAppTerminated(familyKey: String, at date: Date? = nil) {
        guard isRunning, isEnabled, var sm = stateMachine else { return }
        guard let trackedKey = sm.trackedFamilyKey else { return }

        let canonicalIncoming = Self.canonicalFamilyKey(for: familyKey)
        guard canonicalIncoming.caseInsensitiveCompare(trackedKey) == .orderedSame else {
            return
        }

        let now = date ?? nowProvider()
        // Clear cached OS presence for the terminated family so immediate ticks or
        // audio callbacks before the next CoreAudio poll do not auto-cancel `.appTerminated`.
        trackedAnyInput = false
        trackedAnyOutput = false

        let appName = sm.trackedFamilyName
            ?? CallDetector.familyInfo(forBundleID: familyKey)?.displayName
            ?? "Call app"
        let transition = sm.handleEvent(.trackedAppTerminated(appName: appName), at: now)
        stateMachine = sm
        applyTransition(transition)
    }

    /// Feeds audio output route changes, microphone engine reconfigurations, or tap sample-rate changes.
    public func recordRouteOrConfigChange(at date: Date? = nil) {
        guard isRunning, isEnabled, var sm = stateMachine else { return }
        let now = date ?? nowProvider()
        let transition = sm.handleEvent(.routeOrAudioConfigChanged, at: now)
        stateMachine = sm
        applyTransition(transition)
    }

    /// Records the timestamp when macOS begins sleeping.
    public func recordSystemWillSleep(at date: Date? = nil) {
        guard isRunning, var sm = stateMachine else { return }
        let now = date ?? nowProvider()
        let transition = sm.handleEvent(.systemWillSleep, at: now)
        stateMachine = sm
        if isEnabled {
            applyTransition(transition)
        }
    }

    /// Immediately checks live OS presence on wake and evaluates sleep finalization BEFORE any
    /// wake-induced route change can enter route-change immunity.
    public func recordSystemDidWake(at date: Date? = nil, sleepDuration: TimeInterval) {
        guard isRunning, isEnabled, var sm = stateMachine else { return }
        let now = date ?? nowProvider()

        let trackedOSAbsentOnWake: Bool
        if let trackedKey = sm.trackedFamilyKey {
            trackedOSAbsentOnWake = wakeOSAbsentChecker(trackedKey, sm.trackedFamilyIsDedicated)
        } else {
            trackedOSAbsentOnWake = true
        }

        if trackedOSAbsentOnWake {
            // Clear stale pre-sleep OS presence so immediate ticks before the first post-wake
            // CoreAudio poll do not falsely auto-cancel the reversible post-sleep countdown.
            trackedAnyInput = false
            trackedAnyOutput = false
        }

        let transition = sm.handleEvent(
            .systemDidWake(sleepDuration: sleepDuration, trackedOSAbsentOnWake: trackedOSAbsentOnWake),
            at: now
        )
        stateMachine = sm
        applyTransition(transition)
    }

    /// Feeds normalized `[0, 1]` RMS levels into the rolling adaptive noise-floor safety veto.
    public func recordAudioLevel(channel: AudioChannel, level: Float, at date: Date? = nil) {
        guard isRunning else { return }
        let now = date ?? nowProvider()
        let changed: Bool
        switch channel {
        case .localMic:
            let prev = localRMSGate.isActive
            let next = localRMSGate.ingest(level: level, at: now)
            changed = (prev != next)
        case .remoteSystem:
            let prev = remoteRMSGate.isActive
            let next = remoteRMSGate.ingest(level: level, at: now)
            changed = (prev != next)
        }

        if changed && isEnabled && pendingAutoEnd != nil {
            evaluateNow(at: now)
        }
    }

    /// Feeds volatile STT text; only refreshes speech clocks when normalized tokens actually change.
    public func recordVolatileSpeech(channel: AudioChannel, text: String, at date: Date? = nil) {
        guard isRunning else { return }
        let now = date ?? nowProvider()
        guard speechChangeTracker.record(channel: channel, text: text, isFinal: false) else {
            return
        }

        switch channel {
        case .localMic:
            lastLocalSpeechAt = Self.maxDate(lastLocalSpeechAt, now)
        case .remoteSystem:
            lastRemoteSpeechAt = Self.maxDate(lastRemoteSpeechAt, now)
        }

        if isEnabled && pendingAutoEnd != nil {
            evaluateNow(at: now)
        }
    }

    /// Feeds a `TranscriptCleaner`-accepted final segment for engagement, farewell, and speech-clock tracking.
    public func recordAcceptedFinalSegment(
        _ segment: TranscriptSegment,
        removedEchoCount: Int = 0,
        at date: Date? = nil
    ) {
        guard isRunning else { return }
        let timestamp = segment.timestamp
        _ = speechChangeTracker.record(channel: segment.channel, text: segment.text, isFinal: true)

        if removedEchoCount > 0 {
            totalSegmentCount = max(0, totalSegmentCount - removedEchoCount)
        }
        totalSegmentCount += 1
        switch segment.channel {
        case .localMic:
            lastLocalSpeechAt = Self.maxDate(lastLocalSpeechAt, timestamp)
        case .remoteSystem:
            remoteSegmentCount += 1
            lastRemoteSpeechAt = Self.maxDate(lastRemoteSpeechAt, timestamp)
        }

        let utteranceKind = FarewellDetector.classify(text: segment.text)
        _ = farewellDetector.record(channel: segment.channel, text: segment.text, at: timestamp)

        if utteranceKind == .none && HeuristicSpeechTrigger.isSubstantive([segment]) {
            lastSubstantiveSpeechAt = Self.maxDate(lastSubstantiveSpeechAt, timestamp)
        }

        if isEnabled {
            evaluateNow(at: date ?? max(nowProvider(), timestamp))
        }
    }

    /// Updates active calendar timing used for the soft timeout multiplier `m_cal`.
    public func setCalendarTiming(_ timing: CalendarMeetingTiming?) {
        calendarTiming = timing
    }

    /// Cancels the active soft-pause countdown and snoozes the triggering path.
    public func userKeepListening(at date: Date? = nil) {
        guard isRunning, var sm = stateMachine else { return }
        let now = date ?? nowProvider()
        let transition = sm.handleEvent(.userKeepListening, at: now)
        stateMachine = sm
        applyTransition(transition)
    }

    /// Immediately finalizes an active soft-pause countdown.
    public func userEndNow(at date: Date? = nil) {
        guard isRunning, var sm = stateMachine else { return }
        let now = date ?? nowProvider()
        let transition = sm.handleEvent(.userEndNow, at: now)
        stateMachine = sm
        applyTransition(transition)
    }

    /// Advances debounce, silence, and countdown timers synchronously (called by the 1s tick loop and tests).
    public func tick(at date: Date? = nil) {
        guard isRunning, isEnabled, stateMachine != nil else { return }
        evaluateNow(at: date ?? nowProvider())
    }

    // MARK: - Default Wake Presence Helper

    /// Synchronous Core Audio check used on system wake so `systemDidWake` evaluates live presence
    /// before any wake-induced route change can trigger route-change immunity.
    nonisolated public static func defaultWakeOSAbsentCheck(familyKey: String, isDedicated: Bool) -> Bool {
        guard let processes = AudioProcessInspector.fetchAudioProcessSnapshots() else {
            return false
        }
        let snapshot = CallDetector.evaluateMonitoringSnapshot(
            processes: processes,
            cameraHot: nil,
            trackedFamilyKey: familyKey
        )
        if isDedicated {
            return !snapshot.trackedAnyInput && !snapshot.trackedAnyOutput
        } else {
            return !snapshot.trackedAnyInput
        }
    }

    // MARK: - Private Helpers

    private func startTickLoop() {
        stopTickLoop()
        let expectedGeneration = lifecycleGeneration
        let intervalNanoseconds = UInt64(tickIntervalSeconds * 1_000_000_000)

        let newTask = Task { @MainActor [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: intervalNanoseconds)
                guard let self,
                      !Task.isCancelled,
                      self.isRunning,
                      self.isEnabled,
                      self.lifecycleGeneration == expectedGeneration else {
                    break
                }
                self.tick()
            }
        }
        tickTaskBox.replace(with: newTask)
    }

    private func stopTickLoop() {
        tickTaskBox.cancel()
    }

    private func handleOpportunisticLateBinding(snapshot: ActiveCallMonitoringSnapshot, at now: Date) {
        guard !snapshot.isCoreAudioError else { return }
        guard let candidate = snapshot.otherActiveCall else {
            clearLateBindCandidate()
            return
        }

        let info = CallDetector.familyInfo(forBundleID: candidate.bundleID)
        let familyKey = info?.familyKey ?? candidate.bundleID
        let appName = info?.displayName ?? candidate.appName
        let isDedicated = info?.isDedicated ?? false

        if lateBindCandidateKey == familyKey {
            lateBindCandidatePolls += 1
        } else {
            lateBindCandidateKey = familyKey
            lateBindCandidateSince = now
            lateBindCandidatePolls = 1
        }

        guard lateBindCandidatePolls >= Self.lateBindMinimumPolls,
              let since = lateBindCandidateSince,
              now.timeIntervalSince(since) + 1e-6 >= Self.lateBindSustainSeconds else {
            return
        }

        clearLateBindCandidate()
        guard var sm = stateMachine else { return }
        let transition = sm.handleEvent(
            .lateBindFamily(familyKey: familyKey, appName: appName, isDedicated: isDedicated),
            at: now
        )
        stateMachine = sm

        CueLogger.shared.info("auto-end", "Opportunistically late-bound manual session to \(appName) (\(familyKey))")
        onLateBoundFamily?(familyKey)
        applyTransition(transition)
    }

    private func clearLateBindCandidate() {
        lateBindCandidateKey = nil
        lateBindCandidateSince = nil
        lateBindCandidatePolls = 0
    }

    private func evaluateNow(at now: Date) {
        guard var sm = stateMachine else { return }
        let signalSnapshot = buildSignalSnapshot(for: sm)
        let transition = sm.evaluate(at: now, snapshot: signalSnapshot)
        stateMachine = sm
        applyTransition(transition)
    }

    private func buildSignalSnapshot(for sm: CallEndStateMachine) -> CallEndSignalSnapshot {
        CallEndSignalSnapshot(
            trackedFamilyKey: sm.trackedFamilyKey,
            trackedFamilyName: sm.trackedFamilyName,
            trackedFamilyIsDedicated: sm.trackedFamilyIsDedicated,
            trackedAnyInput: trackedAnyInput,
            trackedAnyOutput: trackedAnyOutput,
            cameraHot: latestCameraHot,
            isCoreAudioError: latestIsCoreAudioError,
            otherActiveFamily: latestOtherActiveFamily,
            lastRemoteSpeechAt: lastRemoteSpeechAt,
            lastLocalSpeechAt: lastLocalSpeechAt,
            lastSubstantiveSpeechAt: lastSubstantiveSpeechAt,
            remoteAdaptiveAudioActive: remoteRMSGate.isActive,
            localAdaptiveAudioActive: localRMSGate.isActive,
            remoteSegmentCount: remoteSegmentCount,
            totalSegmentCount: totalSegmentCount,
            farewellState: farewellDetector.state,
            calendarTiming: calendarTiming
        )
    }

    private func applyTransition(_ transition: CallEndTransition) {
        switch transition {
        case .none:
            break

        case .enterPendingAutoEnd(let pending):
            pendingAutoEnd = pending
            CueLogger.shared.info(
                "auto-end",
                "Entered soft-pause countdown (\(pending.totalSeconds)s): \(pending.reason.countdownTitle)"
            )
            onPendingAutoEndChanged?(pending)

        case .updatePendingAutoEnd(let pending):
            pendingAutoEnd = pending
            onPendingAutoEndChanged?(pending)

        case .cancelPendingAutoEnd:
            if pendingAutoEnd != nil {
                pendingAutoEnd = nil
                CueLogger.shared.info("auto-end", "Cancelled soft-pause countdown")
                onPendingAutoEndChanged?(nil)
            }

        case .finalizeCall(let reason, let effectiveEndedAt):
            pendingAutoEnd = nil
            stopTickLoop()
            isRunning = false
            CueLogger.shared.info("auto-end", "Auto-finalizing call: \(reason.badgeLabel)")
            onAutoFinalize?(reason, effectiveEndedAt)
        }
    }

    private static func otherFamily(from call: DetectedCall) -> OtherActiveCallFamily {
        if let info = CallDetector.familyInfo(forBundleID: call.bundleID) {
            return OtherActiveCallFamily(
                familyKey: info.familyKey,
                appName: info.displayName,
                isDedicated: info.isDedicated
            )
        }
        return OtherActiveCallFamily(
            familyKey: call.bundleID,
            appName: call.appName,
            isDedicated: false
        )
    }

    private static func canonicalFamilyKey(for rawBundleID: String) -> String {
        if let info = CallDetector.familyInfo(forBundleID: rawBundleID) {
            return info.familyKey
        }
        return rawBundleID.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func maxDate(_ lhs: Date?, _ rhs: Date?) -> Date? {
        switch (lhs, rhs) {
        case (nil, nil): return nil
        case (let a?, nil): return a
        case (nil, let b?): return b
        case (let a?, let b?): return max(a, b)
        }
    }
}
