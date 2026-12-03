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
            return "AUTO-SAVED · Call went quiet"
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
    case systemSleep
    case osFarewell
    case osStandard
    case farewellBilateral
    case farewellUnilateral
    case deepSilenceManual
    case deepSilenceTracked
    case deepSilenceUnengaged

    var isOSDriven: Bool {
        switch self {
        case .crossAppSwitch, .appTerminated, .systemSleep, .osFarewell, .osStandard:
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
