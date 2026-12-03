import Foundation

// MARK: - Supporting Public Types

/// Provenance of a Cue listening session.
public enum SessionOrigin: Sendable, Equatable {
    case autoDetected(familyKey: String, appName: String, isDedicated: Bool)
    case manual
}

/// Reason a live call session is ending or was automatically finalized.
public enum CallEndReason: Sendable, Equatable {
    case osCallEnded(appName: String)
    case appTerminated(appName: String)
    case farewellSilence(appName: String?)
    case deepSilence(appName: String?)
    case systemSleep
    case switchedToNewCall(previousApp: String, nextApp: String)

    /// Concise caption shown on `HUDPostCallView` after an automatic save.
    public var badgeLabel: String {
        switch self {
        case .osCallEnded(let appName):
            return "AUTO-SAVED · \(appName) ended"
        case .appTerminated(let appName):
            return "AUTO-SAVED · \(appName) closed"
        case .farewellSilence(let appName):
            if let appName, !appName.isEmpty {
                return "AUTO-SAVED · \(appName) wrapped up"
            }
            return "AUTO-SAVED · Call wrapped up"
        case .deepSilence(let appName):
            if let appName, !appName.isEmpty {
                return "AUTO-SAVED · \(appName) quiet"
            }
            return "AUTO-SAVED · 3m silence"
        case .systemSleep:
            return "AUTO-SAVED · Mac slept"
        case .switchedToNewCall(let previousApp, _):
            return "AUTO-SAVED · Switched from \(previousApp)"
        }
    }

    /// Headline shown during the reversible soft-pause countdown banner.
    public var countdownTitle: String {
        switch self {
        case .osCallEnded(let appName):
            return "\(appName) call ended"
        case .appTerminated(let appName):
            return "\(appName) closed"
        case .farewellSilence(let appName):
            if let appName, !appName.isEmpty {
                return "\(appName) call wrapped up"
            }
            return "Call wrapped up"
        case .deepSilence:
            return "Call went quiet"
        case .systemSleep:
            return "Mac went to sleep"
        case .switchedToNewCall(_, let nextApp):
            return "Switching to \(nextApp)"
        }
    }
}

/// Active soft-pause countdown state displayed to the user before automatic finalization.
public struct PendingAutoEnd: Sendable, Equatable {
    public let reason: CallEndReason
    public let secondsRemaining: Int
    public let totalSeconds: Int
    public let effectiveEndedAt: Date
    public let sourceAppName: String?
    public let nextCallAppName: String?

    public init(
        reason: CallEndReason,
        secondsRemaining: Int,
        totalSeconds: Int,
        effectiveEndedAt: Date,
        sourceAppName: String? = nil,
        nextCallAppName: String? = nil
    ) {
        self.reason = reason
        self.secondsRemaining = secondsRemaining
        self.totalSeconds = totalSeconds
        self.effectiveEndedAt = effectiveEndedAt
        self.sourceAppName = sourceAppName
        self.nextCallAppName = nextCallAppName
    }
}

/// Pure timing and eligibility metadata extracted from the active calendar meeting.
public struct CalendarMeetingTiming: Sendable, Equatable {
    public let startDate: Date
    public let endDate: Date
    public let isAllDay: Bool
    public let hasExternalAttendees: Bool
    public let hasVideoConferenceLink: Bool

    public init(
        startDate: Date,
        endDate: Date,
        isAllDay: Bool,
        hasExternalAttendees: Bool,
        hasVideoConferenceLink: Bool
    ) {
        self.startDate = startDate
        self.endDate = endDate
        self.isAllDay = isAllDay
        self.hasExternalAttendees = hasExternalAttendees
        self.hasVideoConferenceLink = hasVideoConferenceLink
    }
}

/// Soft timeout multiplier derived from the active calendar meeting schedule.
/// Never acts as a hard cutoff.
public enum CalendarEndPrior: Sendable {
    public static let minimumEligibleDuration: TimeInterval = 10 * 60
    public static let maximumEligibleDuration: TimeInterval = 180 * 60

    public static func isEligible(_ timing: CalendarMeetingTiming) -> Bool {
        guard !timing.isAllDay else { return false }
        let duration = timing.endDate.timeIntervalSince(timing.startDate)
        guard duration >= minimumEligibleDuration, duration <= maximumEligibleDuration else {
            return false
        }
        return timing.hasExternalAttendees || timing.hasVideoConferenceLink
    }

    public static func multiplier(for timing: CalendarMeetingTiming?, at now: Date) -> Double {
        guard let timing, isEligible(timing) else { return 1.0 }
        let delta = now.timeIntervalSince(timing.endDate)
        if delta < -5 * 60 {
            return 1.25
        } else if delta <= 10 * 60 {
            return 0.75
        } else {
            return 0.85
        }
    }

    public static func isNearScheduledEnd(_ timing: CalendarMeetingTiming?, at now: Date) -> Bool {
        guard let timing, isEligible(timing) else { return false }
        let delta = now.timeIntervalSince(timing.endDate)
        return delta >= -5 * 60 && delta <= 10 * 60
    }
}

/// Lightweight rolling adaptive-floor RMS activity gate on normalized `[0, 1]` levels.
///
/// Tracks the minimum energy across ~5 seconds of 250ms buckets so steady ambient noise (fans,
/// HVAC, room tone) adapts into the floor while sustained bursts (`>= 300ms`) well above the floor
/// act as a non-STT safety veto against premature silence detection.
public struct AdaptiveRMSActivityGate: Sendable, Equatable {
    private struct FloorBucket: Sendable, Equatable {
        let start: Date
        var minLevel: Double
    }

    public static let floorWindowSeconds: TimeInterval = 5.0
    public static let bucketDurationSeconds: TimeInterval = 0.25
    public static let sustainedDurationSeconds: TimeInterval = 0.30
    public static let minimumNoiseFloor: Double = 0.005
    public static let floorMultiplier: Double = 2.2
    public static let minimumAbsoluteMargin: Double = 0.03

    private var buckets: [FloorBucket] = []
    private var aboveFloorSince: Date?
    public private(set) var isActive: Bool = false

    public init() {}

    /// Current estimated rolling noise floor in `[minimumNoiseFloor, 1.0]`.
    public var noiseFloor: Double {
        guard let minBucket = buckets.map(\.minLevel).min() else {
            return Self.minimumNoiseFloor
        }
        return max(Self.minimumNoiseFloor, minBucket)
    }

    /// Current energy threshold required to count as active speech/sound above ambient noise.
    public var activeThreshold: Double {
        let floor = noiseFloor
        return max(floor * Self.floorMultiplier, floor + Self.minimumAbsoluteMargin)
    }

    /// Ingests a normalized RMS level in `[0, 1]` at `timestamp` and returns whether sustained
    /// above-floor activity is currently detected.
    @discardableResult
    public mutating func ingest(level: Float, at timestamp: Date) -> Bool {
        let clamped = level.isFinite ? max(0.0, min(1.0, Double(level))) : 0.0

        // Drop buckets older than the 5-second rolling noise-floor window.
        let cutoff = timestamp.addingTimeInterval(-Self.floorWindowSeconds)
        buckets.removeAll { $0.start < cutoff }

        if var last = buckets.last, timestamp.timeIntervalSince(last.start) < Self.bucketDurationSeconds {
            last.minLevel = min(last.minLevel, clamped)
            buckets[buckets.count - 1] = last
        } else {
            buckets.append(FloorBucket(start: timestamp, minLevel: clamped))
        }

        let threshold = activeThreshold
        if clamped >= threshold {
            if let started = aboveFloorSince {
                isActive = timestamp.timeIntervalSince(started) + 1e-6 >= Self.sustainedDurationSeconds
            } else {
                aboveFloorSince = timestamp
                isActive = false
            }
        } else {
            aboveFloorSince = nil
            isActive = false
        }

        return isActive
    }

    public mutating func reset() {
        buckets.removeAll()
        aboveFloorSince = nil
        isActive = false
    }
}

/// Another active call app family observed alongside the currently tracked session.
public struct OtherActiveCallFamily: Sendable, Equatable {
    public let familyKey: String
    public let appName: String
    public let isDedicated: Bool

    public init(familyKey: String, appName: String, isDedicated: Bool) {
        self.familyKey = familyKey
        self.appName = appName
        self.isDedicated = isDedicated
    }
}

/// Snapshot of OS audio, camera, speech, farewell, and calendar signals fed into `CallEndStateMachine`.
public struct CallEndSignalSnapshot: Sendable, Equatable {
    public var trackedFamilyKey: String?
    public var trackedFamilyName: String?
    public var trackedFamilyIsDedicated: Bool
    public var trackedAnyInput: Bool
    public var trackedAnyOutput: Bool
    public var cameraHot: Bool?
    public var isCoreAudioError: Bool
    public var otherActiveFamily: OtherActiveCallFamily?
    public var lastRemoteSpeechAt: Date?
    public var lastLocalSpeechAt: Date?
    public var lastSubstantiveSpeechAt: Date?
    public var remoteAdaptiveAudioActive: Bool
    public var localAdaptiveAudioActive: Bool
    public var remoteSegmentCount: Int
    public var totalSegmentCount: Int
    public var farewellState: FarewellState
    public var calendarTiming: CalendarMeetingTiming?

    public init(
        trackedFamilyKey: String? = nil,
        trackedFamilyName: String? = nil,
        trackedFamilyIsDedicated: Bool = false,
        trackedAnyInput: Bool = false,
        trackedAnyOutput: Bool = false,
        cameraHot: Bool? = nil,
        isCoreAudioError: Bool = false,
        otherActiveFamily: OtherActiveCallFamily? = nil,
        lastRemoteSpeechAt: Date? = nil,
        lastLocalSpeechAt: Date? = nil,
        lastSubstantiveSpeechAt: Date? = nil,
        remoteAdaptiveAudioActive: Bool = false,
        localAdaptiveAudioActive: Bool = false,
        remoteSegmentCount: Int = 0,
        totalSegmentCount: Int = 0,
        farewellState: FarewellState = .none,
        calendarTiming: CalendarMeetingTiming? = nil
    ) {
        self.trackedFamilyKey = trackedFamilyKey
        self.trackedFamilyName = trackedFamilyName
        self.trackedFamilyIsDedicated = trackedFamilyIsDedicated
        self.trackedAnyInput = trackedAnyInput
        self.trackedAnyOutput = trackedAnyOutput
        self.cameraHot = cameraHot
        self.isCoreAudioError = isCoreAudioError
        self.otherActiveFamily = otherActiveFamily
        self.lastRemoteSpeechAt = lastRemoteSpeechAt
        self.lastLocalSpeechAt = lastLocalSpeechAt
        self.lastSubstantiveSpeechAt = lastSubstantiveSpeechAt
        self.remoteAdaptiveAudioActive = remoteAdaptiveAudioActive
        self.localAdaptiveAudioActive = localAdaptiveAudioActive
        self.remoteSegmentCount = remoteSegmentCount
        self.totalSegmentCount = totalSegmentCount
        self.farewellState = farewellState
        self.calendarTiming = calendarTiming
    }
}

/// Asynchronous lifecycle or user interaction events delivered to `CallEndStateMachine`.
public enum CallEndEvent: Sendable, Equatable {
    case routeOrAudioConfigChanged
    case trackedAppTerminated(appName: String)
    case systemWillSleep
    case systemDidWake(sleepDuration: TimeInterval, trackedOSAbsentOnWake: Bool)
    case userKeepListening
    case userEndNow
    case lateBindFamily(familyKey: String, appName: String, isDedicated: Bool)
}

/// Action emitted by `CallEndStateMachine` after evaluating a signal snapshot or event.
public enum CallEndTransition: Sendable, Equatable {
    case none
    case enterPendingAutoEnd(PendingAutoEnd)
    case updatePendingAutoEnd(PendingAutoEnd)
    case cancelPendingAutoEnd
    case finalizeCall(reason: CallEndReason, effectiveEndedAt: Date)
}

/// Classification of the detection path driving suspect/confirming states.
public enum CallEndPath: Sendable, Equatable {
    case crossAppSwitch
    case appTerminated
    case osFarewell
    case osStandard
    case farewellBilateral
    case farewellUnilateral
    case deepSilenceManual
    case deepSilenceTracked
    case deepSilenceUnengaged

    var isOSDriven: Bool {
        switch self {
        case .crossAppSwitch, .appTerminated, .osFarewell, .osStandard:
            return true
        case .farewellBilateral, .farewellUnilateral, .deepSilenceManual, .deepSilenceTracked, .deepSilenceUnengaged:
            return false
        }
    }
}

/// Observable high-level phase of `CallEndStateMachine`.
public enum CallEndPhase: Sendable, Equatable {
    case graceHold(until: Date)
    case monitoring
    case suspectEnding(path: CallEndPath, since: Date)
    case confirmingEnd(path: CallEndPath, startedAt: Date, totalSeconds: Int)
    case snoozed
    case ended
}

// MARK: - Pure Multi-Signal Fusion State Machine

/// Pure, deterministic, `Sendable` value-type state machine that fuses CoreAudio process presence,
/// camera hardware state, dual-channel speech/RMS activity, deterministic farewells, calendar
/// timing priors, route changes, and sleep/wake events into reversible call-end transitions.
public struct CallEndStateMachine: Sendable, Equatable {
    public static let autoDetectedStartupGraceSeconds: TimeInterval = 15.0
    public static let manualStartupGraceSeconds: TimeInterval = 60.0
    public static let routeChangeImmunitySeconds: TimeInterval = 10.0
    public static let sleepFinalizeThresholdSeconds: TimeInterval = 15.0
    public static let silenceSnoozeSeconds: TimeInterval = 5 * 60

    public static let dedicatedRemoteSilenceForInputOnlyDropSeconds: TimeInterval = 12.0
    public static let duplexLiveRemoteSpeechRecencySeconds: TimeInterval = 4.0
    public static let farewellRecencyForPath1Seconds: TimeInterval = 45.0
    public static let cameraVetoCapSeconds: TimeInterval = 30.0
    public static let crossAppSwitchSustainSeconds: TimeInterval = 4.0
    public static let sustainedAudioCancelSeconds: TimeInterval = 1.5

    public static let path1ADebounceSeconds: TimeInterval = 4.0
    public static let path1ACountdownSeconds: Int = 10
    public static let path1BBaseDebounceSeconds: TimeInterval = 10.0
    public static let path1BAcceleratedDebounceSeconds: TimeInterval = 7.0
    public static let path1BDuplexLiveSpeechDebounceSeconds: TimeInterval = 18.0
    public static let path1BCountdownSeconds: Int = 15
    public static let crossAppSwitchCountdownSeconds: Int = 5
    public static let appTerminatedCountdownSeconds: Int = 10

    public static let path2ABaseSilenceSeconds: TimeInterval = 15.0
    public static let path2AClampRange: ClosedRange<TimeInterval> = 12.0...20.0
    public static let path2ACountdownSeconds: Int = 15

    public static let path2BBaseSilenceSeconds: TimeInterval = 35.0
    public static let path2BClampRange: ClosedRange<TimeInterval> = 25.0...45.0
    public static let path2BCountdownSeconds: Int = 15

    public static let path3ABaseSilenceSeconds: TimeInterval = 180.0
    public static let path3AClampRange: ClosedRange<TimeInterval> = 120.0...240.0
    public static let path3ACountdownSeconds: Int = 20

    public static let path3BBaseSilenceSeconds: TimeInterval = 300.0
    public static let unengagedIdleCapSeconds: TimeInterval = 600.0
    public static let path3BCountdownSeconds: Int = 20

    private struct ConfirmContext: Sendable, Equatable {
        let path: CallEndPath
        let startedAt: Date
        let totalSeconds: Int
        let effectiveEndedAt: Date
        let reason: CallEndReason
        let sourceAppName: String?
        let nextCallAppName: String?
        let cameraWasHotAtStart: Bool
        var lastReportedSecondsRemaining: Int
        var remoteSpeechCountSinceStart: Int
        var firstRemoteSpeechSinceStart: Date?
    }

    public let origin: SessionOrigin
    public let sessionStartedAt: Date

    public private(set) var phase: CallEndPhase
    public private(set) var trackedFamilyKey: String?
    public private(set) var trackedFamilyName: String?
    public private(set) var trackedFamilyIsDedicated: Bool
    public private(set) var hasObservedCallEngagement: Bool = false

    private var graceHoldUntil: Date?
    private var lastKnownCameraHot: Bool = false
    private var sleepStartedAt: Date?

    // Monotonic activity tracking
    private var lastObservedRemoteSpeechAt: Date?
    private var lastObservedLocalSpeechAt: Date?
    private var lastObservedSubstantiveSpeechAt: Date?
    private var lastObservedFarewellAt: Date?
    private var lastAdaptiveAudioAt: Date?
    private var remoteAdaptiveActiveSince: Date?
    private var localAdaptiveActiveSince: Date?
    private var lastActivityBeforeSuspect: Date?

    // Debounce timers
    private var inputAbsentSince: Date?
    private var osAbsentSince: Date?
    private var otherFamilyKey: String?
    private var otherFamilySince: Date?

    // Snooze tracking
    private var silenceSnoozedUntil: Date?
    private var osPathSnoozedUntilInputReturns: Bool = false

    // Active confirmation context
    private var confirmContext: ConfirmContext?

    public init(origin: SessionOrigin, startedAt: Date) {
        self.origin = origin
        self.sessionStartedAt = startedAt

        switch origin {
        case .autoDetected(let familyKey, let appName, let isDedicated):
            self.trackedFamilyKey = familyKey
            self.trackedFamilyName = appName
            self.trackedFamilyIsDedicated = isDedicated
            let until = startedAt.addingTimeInterval(Self.autoDetectedStartupGraceSeconds)
            self.graceHoldUntil = until
            self.phase = .graceHold(until: until)
        case .manual:
            self.trackedFamilyKey = nil
            self.trackedFamilyName = nil
            self.trackedFamilyIsDedicated = false
            let until = startedAt.addingTimeInterval(Self.manualStartupGraceSeconds)
            self.graceHoldUntil = until
            self.phase = .graceHold(until: until)
        }
    }

    // MARK: - Event Handling

    /// Processes a discrete lifecycle, hardware, or user event at `now`.
    public mutating func handleEvent(_ event: CallEndEvent, at now: Date) -> CallEndTransition {
        if case .ended = phase {
            return .none
        }

        switch event {
        case .systemWillSleep:
            sleepStartedAt = now
            return .none

        case .systemDidWake(let sleepDuration, let trackedOSAbsentOnWake):
            let recordedSleepStart = sleepStartedAt ?? now.addingTimeInterval(-max(0, sleepDuration))
            sleepStartedAt = nil

            // Evaluate sleep finalization BEFORE any route-change immunity can swallow it.
            if sleepDuration > Self.sleepFinalizeThresholdSeconds &&
                (trackedOSAbsentOnWake || trackedFamilyKey == nil) {
                let effectiveEndedAt = sleepEffectiveEndedAt(sleepStartedAt: recordedSleepStart)
                confirmContext = nil
                phase = .ended
                return .finalizeCall(reason: .systemSleep, effectiveEndedAt: effectiveEndedAt)
            }

            // Brief sleep or call still alive on wake: reset transient OS counters and hold 10s.
            return enterRouteChangeImmunity(at: now)

        case .routeOrAudioConfigChanged:
            return enterRouteChangeImmunity(at: now)

        case .trackedAppTerminated(let appName):
            let resolvedAppName = appName.isEmpty ? (trackedFamilyName ?? "Call app") : appName
            let suspectAt = osAbsentSince ?? now
            let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: suspectAt)
            return beginConfirmation(
                path: .appTerminated,
                reason: .appTerminated(appName: resolvedAppName),
                totalSeconds: Self.appTerminatedCountdownSeconds,
                effectiveEndedAt: effectiveEndedAt,
                sourceAppName: resolvedAppName,
                nextCallAppName: nil,
                at: now
            )

        case .lateBindFamily(let familyKey, let appName, let isDedicated):
            trackedFamilyKey = familyKey
            trackedFamilyName = appName
            trackedFamilyIsDedicated = isDedicated
            osPathSnoozedUntilInputReturns = false
            clearOSTimers()
            return .none

        case .userKeepListening:
            guard let context = confirmContext else {
                return .none
            }
            if context.path.isOSDriven {
                osPathSnoozedUntilInputReturns = true
            } else {
                silenceSnoozedUntil = now.addingTimeInterval(Self.silenceSnoozeSeconds)
            }
            confirmContext = nil
            clearOSTimers()
            phase = .snoozed
            return .cancelPendingAutoEnd

        case .userEndNow:
            if let context = confirmContext {
                confirmContext = nil
                phase = .ended
                return .finalizeCall(reason: context.reason, effectiveEndedAt: context.effectiveEndedAt)
            }
            let fallbackReason: CallEndReason
            if let appName = trackedFamilyName {
                fallbackReason = .osCallEnded(appName: appName)
            } else {
                fallbackReason = .deepSilence(appName: nil)
            }
            let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: now)
            phase = .ended
            return .finalizeCall(reason: fallbackReason, effectiveEndedAt: effectiveEndedAt)
        }
    }

    // MARK: - Snapshot Evaluation

    /// Evaluates the latest fused signal snapshot at `now` and returns any state transition.
    public mutating func evaluate(at now: Date, snapshot: CallEndSignalSnapshot) -> CallEndTransition {
        if case .ended = phase {
            return .none
        }

        // Preserve prior camera state when CMIO returns a transient nil error.
        if let cameraHot = snapshot.cameraHot {
            lastKnownCameraHot = cameraHot
        }

        // Update engagement and speech/RMS activity clocks even during errors or grace holds.
        updateEngagementAndActivity(at: now, snapshot: snapshot)

        // CoreAudio transient inspection error: hold state and never advance OS-drop counters.
        if snapshot.isCoreAudioError {
            return .none
        }

        // Clear OS-drop snooze only when tracked app input genuinely returns (false -> true).
        if trackedFamilyKey != nil && snapshot.trackedAnyInput {
            osPathSnoozedUntilInputReturns = false
        }

        // Clear expired silence snooze.
        if let until = silenceSnoozedUntil, now >= until {
            silenceSnoozedUntil = nil
        }

        // Keep adaptive-audio and speech activity fresh while waiting out a startup or route grace hold.
        if let holdUntil = graceHoldUntil {
            if now < holdUntil {
                lastActivityBeforeSuspect = latestCommittedSpeechAt()
                phase = .graceHold(until: holdUntil)
                return .none
            }
            graceHoldUntil = nil
            if case .graceHold = phase {
                phase = isAnySnoozeActive(at: now) ? .snoozed : .monitoring
            }
        }

        // Track cross-app switch persistence independently of current phase.
        updateOtherFamilyTracking(at: now, snapshot: snapshot)

        // Track tracked-family input drop & OS-absence start timestamps.
        let osAbsent = computeIsTrackedOSAbsent(at: now, snapshot: snapshot)
        if trackedFamilyKey != nil {
            if snapshot.trackedAnyInput {
                inputAbsentSince = nil
            } else if inputAbsentSince == nil {
                inputAbsentSince = now
            }

            if osAbsent {
                if osAbsentSince == nil {
                    osAbsentSince = now
                    lastActivityBeforeSuspect = latestCommittedSpeechAt()
                }
            } else {
                osAbsentSince = nil
            }
        } else {
            inputAbsentSince = nil
            osAbsentSince = nil
        }

        // Handle active soft-pause countdown (`.confirmingEnd`).
        if confirmContext != nil {
            return evaluateConfirmingEnd(at: now, snapshot: snapshot, osAbsent: osAbsent)
        }

        // Refresh pre-suspect activity watermark while not suspecting OS absence.
        if osAbsentSince == nil {
            lastActivityBeforeSuspect = latestCommittedSpeechAt()
        }

        let effectiveFarewell = sanitizedFarewellState(from: snapshot)
        let mutualSilence = computeMutualSilence(at: now, snapshot: snapshot, effectiveFarewell: effectiveFarewell)
        let mCal = CalendarEndPrior.multiplier(for: snapshot.calendarTiming, at: now)
        let nearCalEnd = CalendarEndPrior.isNearScheduledEnd(snapshot.calendarTiming, at: now)
        let appName = trackedFamilyName ?? snapshot.trackedFamilyName ?? "Call"

        // 1. Cross-app switch (e.g. Zoom -> Chrome Meet)
        if trackedFamilyKey != nil,
           !osPathSnoozedUntilInputReturns,
           osAbsent,
           let other = snapshot.otherActiveFamily,
           other.familyKey != trackedFamilyKey,
           let otherSince = otherFamilySince {
            let sustained = now.timeIntervalSince(otherSince)
            if sustained + 1e-6 >= Self.crossAppSwitchSustainSeconds {
                let suspectAt = osAbsentSince ?? otherSince
                let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: suspectAt)
                return beginConfirmation(
                    path: .crossAppSwitch,
                    reason: .switchedToNewCall(previousApp: appName, nextApp: other.appName),
                    totalSeconds: Self.crossAppSwitchCountdownSeconds,
                    effectiveEndedAt: effectiveEndedAt,
                    sourceAppName: appName,
                    nextCallAppName: other.appName,
                    at: now
                )
            }
            phase = .suspectEnding(path: .crossAppSwitch, since: osAbsentSince ?? otherSince)
            return .none
        }

        // 2. Path 1A & Path 1B (OS Teardown)
        if trackedFamilyKey != nil,
           !osPathSnoozedUntilInputReturns,
           osAbsent,
           let absentSince = osAbsentSince {
            let absentDuration = now.timeIntervalSince(absentSince)
            let hasBilateralFarewell: Bool
            if case .bilateral(let farewellAt) = effectiveFarewell,
               now.timeIntervalSince(farewellAt) <= Self.farewellRecencyForPath1Seconds {
                hasBilateralFarewell = true
            } else {
                hasBilateralFarewell = false
            }

            let hasUnilateralFarewell: Bool
            if case .unilateral(_, let farewellAt) = effectiveFarewell,
               now.timeIntervalSince(farewellAt) <= Self.farewellRecencyForPath1Seconds {
                hasUnilateralFarewell = true
            } else {
                hasUnilateralFarewell = false
            }

            let cameraVetoState = evaluateCameraVetoForOSPath(snapshot: snapshot, mutualSilence: mutualSilence)
            switch cameraVetoState {
            case .blocked:
                // Camera hot while audio output still active (e.g. Zoom Disconnect Computer Audio with webcam on).
                phase = .suspectEnding(path: hasBilateralFarewell ? .osFarewell : .osStandard, since: absentSince)
                return .none

            case .capped(let requiredSeconds):
                let chosenPath: CallEndPath = hasBilateralFarewell ? .osFarewell : .osStandard
                let countdown = hasBilateralFarewell ? Self.path1ACountdownSeconds : Self.path1BCountdownSeconds
                if absentDuration + 1e-6 >= requiredSeconds && mutualSilence + 1e-6 >= requiredSeconds {
                    let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: absentSince)
                    return beginConfirmation(
                        path: chosenPath,
                        reason: .osCallEnded(appName: appName),
                        totalSeconds: countdown,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: appName,
                        nextCallAppName: nil,
                        at: now
                    )
                }
                phase = .suspectEnding(path: chosenPath, since: absentSince)
                return .none

            case .clear:
                if hasBilateralFarewell {
                    if absentDuration + 1e-6 >= Self.path1ADebounceSeconds {
                        let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: absentSince)
                        return beginConfirmation(
                            path: .osFarewell,
                            reason: .osCallEnded(appName: appName),
                            totalSeconds: Self.path1ACountdownSeconds,
                            effectiveEndedAt: effectiveEndedAt,
                            sourceAppName: appName,
                            nextCallAppName: nil,
                            at: now
                        )
                    }
                    phase = .suspectEnding(path: .osFarewell, since: absentSince)
                    return .none
                }

                let debounceTarget = path1BDebounceSeconds(
                    at: now,
                    snapshot: snapshot,
                    nearCalEnd: nearCalEnd,
                    hasUnilateralFarewell: hasUnilateralFarewell
                )
                if absentDuration + 1e-6 >= debounceTarget {
                    let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: absentSince)
                    return beginConfirmation(
                        path: .osStandard,
                        reason: .osCallEnded(appName: appName),
                        totalSeconds: Self.path1BCountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: appName,
                        nextCallAppName: nil,
                        at: now
                    )
                }
                phase = .suspectEnding(path: .osStandard, since: absentSince)
                return .none
            }
        }

        // Silence-driven paths (2A, 2B, 3A, 3B, unengaged 10m cap) respect the 5-minute silence snooze.
        let silenceSnoozed = isSilenceSnoozed(at: now)
        if !silenceSnoozed {
            // 3. Path 2A (Lingering OS / Manual + Bilateral Farewell)
            if hasObservedCallEngagement,
               case .bilateral(let farewellAt) = effectiveFarewell,
               (!lastKnownCameraHot || trackedFamilyKey == nil) {
                let threshold = clamp(Self.path2ABaseSilenceSeconds * mCal, to: Self.path2AClampRange)
                let postFarewellSilence = min(mutualSilence, max(0, now.timeIntervalSince(farewellAt)))
                if postFarewellSilence + 1e-6 >= threshold {
                    let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: now)
                    return beginConfirmation(
                        path: .farewellBilateral,
                        reason: .farewellSilence(appName: trackedFamilyName),
                        totalSeconds: Self.path2ACountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: trackedFamilyName,
                        nextCallAppName: nil,
                        at: now
                    )
                }
                if postFarewellSilence > 0 {
                    phase = .suspectEnding(path: .farewellBilateral, since: farewellAt)
                    return .none
                }
            }

            // 4. Path 2B (Lingering OS / Manual + Unilateral Farewell)
            if hasObservedCallEngagement,
               case .unilateral(_, let farewellAt) = effectiveFarewell,
               !lastKnownCameraHot {
                let threshold = clamp(Self.path2BBaseSilenceSeconds * mCal, to: Self.path2BClampRange)
                let postFarewellSilence = min(mutualSilence, max(0, now.timeIntervalSince(farewellAt)))
                if postFarewellSilence + 1e-6 >= threshold {
                    let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: now)
                    return beginConfirmation(
                        path: .farewellUnilateral,
                        reason: .farewellSilence(appName: trackedFamilyName),
                        totalSeconds: Self.path2BCountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: trackedFamilyName,
                        nextCallAppName: nil,
                        at: now
                    )
                }
                if postFarewellSilence > 0 {
                    phase = .suspectEnding(path: .farewellUnilateral, since: farewellAt)
                    return .none
                }
            }

            // 5. Path 3A (Deep Silence — Manual / No Attached OS App)
            if trackedFamilyKey == nil, hasObservedCallEngagement {
                let threshold = clamp(Self.path3ABaseSilenceSeconds * mCal, to: Self.path3AClampRange)
                if mutualSilence + 1e-6 >= threshold {
                    let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: now)
                    return beginConfirmation(
                        path: .deepSilenceManual,
                        reason: .deepSilence(appName: nil),
                        totalSeconds: Self.path3ACountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: nil,
                        nextCallAppName: nil,
                        at: now
                    )
                }
            }

            // 6. Path 3B (Deep Silence — Tracked OS Still Active)
            if trackedFamilyKey != nil, hasObservedCallEngagement, !lastKnownCameraHot {
                let threshold = Self.path3BBaseSilenceSeconds * mCal
                if mutualSilence + 1e-6 >= threshold {
                    let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: now)
                    return beginConfirmation(
                        path: .deepSilenceTracked,
                        reason: .deepSilence(appName: trackedFamilyName),
                        totalSeconds: Self.path3BCountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: trackedFamilyName,
                        nextCallAppName: nil,
                        at: now
                    )
                }
            }

            // 7. Unengaged Lobby 10-minute Idle Cap
            if !hasObservedCallEngagement, (!lastKnownCameraHot || trackedFamilyKey == nil) {
                if mutualSilence + 1e-6 >= Self.unengagedIdleCapSeconds {
                    let effectiveEndedAt = clampedEffectiveEndedAt(suspectEnteredAt: now)
                    return beginConfirmation(
                        path: .deepSilenceUnengaged,
                        reason: .deepSilence(appName: trackedFamilyName),
                        totalSeconds: Self.path3BCountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: trackedFamilyName,
                        nextCallAppName: nil,
                        at: now
                    )
                }
            }
        }

        phase = isAnySnoozeActive(at: now) ? .snoozed : .monitoring
        return .none
    }

    // MARK: - Private Helpers

    private enum CameraVetoResult {
        case clear
        case capped(requiredSeconds: TimeInterval)
        case blocked
    }

    private mutating func enterRouteChangeImmunity(at now: Date) -> CallEndTransition {
        let until = now.addingTimeInterval(Self.routeChangeImmunitySeconds)
        if let existing = graceHoldUntil {
            graceHoldUntil = max(existing, until)
        } else {
            graceHoldUntil = until
        }

        let wasConfirming = confirmContext != nil
        confirmContext = nil
        clearOSTimers()
        phase = .graceHold(until: graceHoldUntil ?? until)
        return wasConfirming ? .cancelPendingAutoEnd : .none
    }

    private mutating func clearOSTimers() {
        inputAbsentSince = nil
        osAbsentSince = nil
        otherFamilyKey = nil
        otherFamilySince = nil
    }

    private mutating func beginConfirmation(
        path: CallEndPath,
        reason: CallEndReason,
        totalSeconds: Int,
        effectiveEndedAt: Date,
        sourceAppName: String?,
        nextCallAppName: String?,
        at now: Date
    ) -> CallEndTransition {
        let clampedTotal = max(1, totalSeconds)
        let pending = PendingAutoEnd(
            reason: reason,
            secondsRemaining: clampedTotal,
            totalSeconds: clampedTotal,
            effectiveEndedAt: effectiveEndedAt,
            sourceAppName: sourceAppName,
            nextCallAppName: nextCallAppName
        )
        confirmContext = ConfirmContext(
            path: path,
            startedAt: now,
            totalSeconds: clampedTotal,
            effectiveEndedAt: effectiveEndedAt,
            reason: reason,
            sourceAppName: sourceAppName,
            nextCallAppName: nextCallAppName,
            cameraWasHotAtStart: lastKnownCameraHot,
            lastReportedSecondsRemaining: clampedTotal,
            remoteSpeechCountSinceStart: 0,
            firstRemoteSpeechSinceStart: nil
        )
        phase = .confirmingEnd(path: path, startedAt: now, totalSeconds: clampedTotal)
        return .enterPendingAutoEnd(pending)
    }

    private mutating func evaluateConfirmingEnd(
        at now: Date,
        snapshot: CallEndSignalSnapshot,
        osAbsent: Bool
    ) -> CallEndTransition {
        guard var context = confirmContext else {
            return .none
        }

        // Track sustained remote speech during confirmation for Path 2 auto-cancel.
        if let remoteAt = lastObservedRemoteSpeechAt, remoteAt > context.startedAt {
            if context.firstRemoteSpeechSinceStart == nil {
                context.firstRemoteSpeechSinceStart = remoteAt
            }
            context.remoteSpeechCountSinceStart += 1
        }

        if shouldAutoCancelConfirmation(context: context, at: now, snapshot: snapshot, osAbsent: osAbsent) {
            confirmContext = nil
            clearOSTimers()
            phase = .monitoring
            return .cancelPendingAutoEnd
        }

        let elapsed = max(0, now.timeIntervalSince(context.startedAt))
        if elapsed + 1e-6 >= Double(context.totalSeconds) {
            confirmContext = nil
            phase = .ended
            return .finalizeCall(reason: context.reason, effectiveEndedAt: context.effectiveEndedAt)
        }

        let remaining = max(1, Int(ceil(Double(context.totalSeconds) - elapsed - 1e-6)))
        if remaining != context.lastReportedSecondsRemaining {
            context.lastReportedSecondsRemaining = remaining
            confirmContext = context
            let pending = PendingAutoEnd(
                reason: context.reason,
                secondsRemaining: remaining,
                totalSeconds: context.totalSeconds,
                effectiveEndedAt: context.effectiveEndedAt,
                sourceAppName: context.sourceAppName,
                nextCallAppName: context.nextCallAppName
            )
            return .updatePendingAutoEnd(pending)
        }

        confirmContext = context
        return .none
    }

    private func shouldAutoCancelConfirmation(
        context: ConfirmContext,
        at now: Date,
        snapshot: CallEndSignalSnapshot,
        osAbsent: Bool
    ) -> Bool {
        let cameraTurnedOn = lastKnownCameraHot && !context.cameraWasHotAtStart
        let remoteAdaptiveDuration = remoteAdaptiveActiveSince.map { max(0, now.timeIntervalSince($0)) } ?? 0
        let localAdaptiveDuration = localAdaptiveActiveSince.map { max(0, now.timeIntervalSince($0)) } ?? 0

        switch context.path {
        case .appTerminated:
            // Only cancel app-terminated countdown if the app relaunched and resumed input.
            return snapshot.trackedAnyInput

        case .osFarewell, .osStandard, .crossAppSwitch:
            // Tracked OS family returning (or camera turning back on from off) cancels Path 1;
            // post-call YouTube audio/speech does NOT cancel Path 1.
            if !osAbsent || snapshot.trackedAnyInput {
                return true
            }
            if context.path != .crossAppSwitch && cameraTurnedOn {
                return true
            }
            return false

        case .farewellBilateral, .farewellUnilateral:
            // Substantive speech, farewell invalidation, or sustained remote speech (>1.5s) cancels Path 2.
            let effectiveFarewell = sanitizedFarewellState(from: snapshot)
            if effectiveFarewell == .none {
                return true
            }
            if let substantiveAt = lastObservedSubstantiveSpeechAt, substantiveAt > context.startedAt {
                return true
            }
            if remoteAdaptiveDuration > Self.sustainedAudioCancelSeconds {
                return true
            }
            if let firstRemote = context.firstRemoteSpeechSinceStart,
               let latestRemote = lastObservedRemoteSpeechAt,
               latestRemote.timeIntervalSince(firstRemote) > Self.sustainedAudioCancelSeconds {
                return true
            }
            if trackedFamilyKey != nil && cameraTurnedOn {
                return true
            }
            return false

        case .deepSilenceManual:
            // Any new speech or sustained adaptive RMS (>1.5s) cancels Path 3A.
            if hasNewSpeech(after: context.startedAt) {
                return true
            }
            if remoteAdaptiveDuration > Self.sustainedAudioCancelSeconds ||
                localAdaptiveDuration > Self.sustainedAudioCancelSeconds {
                return true
            }
            return false

        case .deepSilenceTracked, .deepSilenceUnengaged:
            // Any new speech, sustained adaptive RMS (>1.5s), or camera turning on cancels Path 3B.
            if hasNewSpeech(after: context.startedAt) {
                return true
            }
            if remoteAdaptiveDuration > Self.sustainedAudioCancelSeconds ||
                localAdaptiveDuration > Self.sustainedAudioCancelSeconds {
                return true
            }
            if cameraTurnedOn {
                return true
            }
            return false
        }
    }

    private func hasNewSpeech(after boundary: Date) -> Bool {
        if let remote = lastObservedRemoteSpeechAt, remote > boundary { return true }
        if let local = lastObservedLocalSpeechAt, local > boundary { return true }
        if let substantive = lastObservedSubstantiveSpeechAt, substantive > boundary { return true }
        return false
    }

    private mutating func updateEngagementAndActivity(at now: Date, snapshot: CallEndSignalSnapshot) {
        if snapshot.remoteSegmentCount >= 1 || snapshot.totalSegmentCount >= 2 {
            hasObservedCallEngagement = true
        }

        if let remote = snapshot.lastRemoteSpeechAt {
            lastObservedRemoteSpeechAt = maxDate(lastObservedRemoteSpeechAt, remote)
        }
        if let local = snapshot.lastLocalSpeechAt {
            lastObservedLocalSpeechAt = maxDate(lastObservedLocalSpeechAt, local)
        }
        if let substantive = snapshot.lastSubstantiveSpeechAt {
            lastObservedSubstantiveSpeechAt = maxDate(lastObservedSubstantiveSpeechAt, substantive)
        }
        if let farewellAt = snapshot.farewellState.detectedAt {
            lastObservedFarewellAt = maxDate(lastObservedFarewellAt, farewellAt)
        }

        if snapshot.remoteAdaptiveAudioActive {
            if remoteAdaptiveActiveSince == nil {
                remoteAdaptiveActiveSince = now
            }
            lastAdaptiveAudioAt = maxDate(lastAdaptiveAudioAt, now)
        } else {
            remoteAdaptiveActiveSince = nil
        }

        if snapshot.localAdaptiveAudioActive {
            if localAdaptiveActiveSince == nil {
                localAdaptiveActiveSince = now
            }
            lastAdaptiveAudioAt = maxDate(lastAdaptiveAudioAt, now)
        } else {
            localAdaptiveActiveSince = nil
        }
    }

    private mutating func updateOtherFamilyTracking(at now: Date, snapshot: CallEndSignalSnapshot) {
        if let other = snapshot.otherActiveFamily, other.familyKey != trackedFamilyKey {
            if otherFamilyKey == other.familyKey {
                if otherFamilySince == nil {
                    otherFamilySince = now
                }
            } else {
                otherFamilyKey = other.familyKey
                otherFamilySince = now
            }
        } else {
            otherFamilyKey = nil
            otherFamilySince = nil
        }
    }

    private func computeIsTrackedOSAbsent(at now: Date, snapshot: CallEndSignalSnapshot) -> Bool {
        guard trackedFamilyKey != nil else { return false }

        if trackedFamilyIsDedicated {
            if !snapshot.trackedAnyInput && !snapshot.trackedAnyOutput {
                return true
            }
            if !snapshot.trackedAnyInput {
                if snapshot.remoteAdaptiveAudioActive {
                    return false
                }
                let remoteSilentSeconds: TimeInterval
                if let lastRemote = lastObservedRemoteSpeechAt {
                    remoteSilentSeconds = max(0, now.timeIntervalSince(lastRemote))
                } else if let droppedAt = inputAbsentSince {
                    remoteSilentSeconds = max(0, now.timeIntervalSince(droppedAt))
                } else {
                    remoteSilentSeconds = 0
                }
                return remoteSilentSeconds + 1e-6 >= Self.dedicatedRemoteSilenceForInputOnlyDropSeconds
            }
            return false
        } else {
            // Duplex family (browsers, Slack, Discord, Signal, WhatsApp):
            // ignore `trackedAnyOutput` so post-call YouTube/Spotify does not block auto-end.
            return !snapshot.trackedAnyInput
        }
    }

    private func evaluateCameraVetoForOSPath(
        snapshot: CallEndSignalSnapshot,
        mutualSilence: TimeInterval
    ) -> CameraVetoResult {
        guard lastKnownCameraHot else { return .clear }

        // Bounded camera veto: if both input & output are absent, cap veto at 30s of absence + mutual silence
        // so an always-on virtual camera (OBS/Camo) never blocks auto-end indefinitely.
        if !snapshot.trackedAnyInput && !snapshot.trackedAnyOutput {
            return .capped(requiredSeconds: Self.cameraVetoCapSeconds)
        }
        return .blocked
    }

    private func path1BDebounceSeconds(
        at now: Date,
        snapshot: CallEndSignalSnapshot,
        nearCalEnd: Bool,
        hasUnilateralFarewell: Bool
    ) -> TimeInterval {
        if !trackedFamilyIsDedicated,
           snapshot.trackedAnyOutput,
           !hasUnilateralFarewell,
           isLiveRemoteSpeech(at: now, snapshot: snapshot) {
            return Self.path1BDuplexLiveSpeechDebounceSeconds
        }

        if nearCalEnd || hasUnilateralFarewell {
            return Self.path1BAcceleratedDebounceSeconds
        }

        return Self.path1BBaseDebounceSeconds
    }

    private func isLiveRemoteSpeech(at now: Date, snapshot: CallEndSignalSnapshot) -> Bool {
        if snapshot.remoteAdaptiveAudioActive {
            return true
        }
        if let lastRemote = lastObservedRemoteSpeechAt,
           now.timeIntervalSince(lastRemote) <= Self.duplexLiveRemoteSpeechRecencySeconds {
            return true
        }
        return false
    }

    private func sanitizedFarewellState(from snapshot: CallEndSignalSnapshot) -> FarewellState {
        switch snapshot.farewellState {
        case .none:
            return .none
        case .bilateral:
            return snapshot.farewellState
        case .unilateral(let channel, let farewellAt):
            // Never let a `.localMic`-only farewell act as valid unilateral when `.remoteSystem`
            // continued speaking afterwards (e.g. "bye honey" in the room during an active call).
            if channel == .localMic,
               let lastRemote = lastObservedRemoteSpeechAt,
               lastRemote > farewellAt {
                return .none
            }
            return snapshot.farewellState
        }
    }

    private func computeMutualSilence(
        at now: Date,
        snapshot: CallEndSignalSnapshot,
        effectiveFarewell: FarewellState
    ) -> TimeInterval {
        if snapshot.remoteAdaptiveAudioActive || snapshot.localAdaptiveAudioActive {
            return 0
        }

        let latestActivity = maxDate(
            latestCommittedSpeechAt(),
            maxDate(lastAdaptiveAudioAt, effectiveFarewell.detectedAt)
        )

        if let latestActivity {
            return max(0, now.timeIntervalSince(latestActivity))
        }
        return max(0, now.timeIntervalSince(sessionStartedAt))
    }

    private func latestCommittedSpeechAt() -> Date? {
        maxDate(
            maxDate(lastObservedRemoteSpeechAt, lastObservedLocalSpeechAt),
            maxDate(lastObservedSubstantiveSpeechAt, lastObservedFarewellAt)
        )
    }

    private func clampedEffectiveEndedAt(suspectEnteredAt: Date) -> Date {
        let lastActivity = latestCommittedSpeechAt() ?? lastActivityBeforeSuspect ?? lastAdaptiveAudioAt
        let baseline = max(lastActivity ?? sessionStartedAt, sessionStartedAt)
        return min(baseline, max(suspectEnteredAt, sessionStartedAt))
    }

    private func sleepEffectiveEndedAt(sleepStartedAt: Date) -> Date {
        let lastActivity = latestCommittedSpeechAt() ?? lastAdaptiveAudioAt
        if let lastActivity {
            return max(sessionStartedAt, min(sleepStartedAt, lastActivity))
        }
        return max(sessionStartedAt, sleepStartedAt)
    }

    private func isSilenceSnoozed(at now: Date) -> Bool {
        guard let until = silenceSnoozedUntil else { return false }
        return now < until
    }

    private func isAnySnoozeActive(at now: Date) -> Bool {
        osPathSnoozedUntilInputReturns || isSilenceSnoozed(at: now)
    }

    private func maxDate(_ lhs: Date?, _ rhs: Date?) -> Date? {
        switch (lhs, rhs) {
        case (nil, nil): return nil
        case (let a?, nil): return a
        case (nil, let b?): return b
        case (let a?, let b?): return max(a, b)
        }
    }

    private func clamp(_ value: TimeInterval, to range: ClosedRange<TimeInterval>) -> TimeInterval {
        min(max(value, range.lowerBound), range.upperBound)
    }
}
