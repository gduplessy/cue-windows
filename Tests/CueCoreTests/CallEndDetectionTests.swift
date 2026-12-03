import Foundation
import Testing
@testable import CueCore

@Suite("CallEndDetection — FarewellDetector, AdaptiveRMS, CalendarPrior & StateMachine")
struct CallEndDetectionTests {

    private static let t0 = Date(timeIntervalSince1970: 1_750_000_000)

    private static func at(_ seconds: TimeInterval) -> Date {
        t0.addingTimeInterval(seconds)
    }

    // MARK: - FarewellDetector & SpeechTextChangeTracker

    @Test("FarewellDetector promotes bilateral strong+strong and strong+soft within 20s and respects window expiry")
    func farewellBilateralAndUnilateral() {
        var detector = FarewellDetector()
        #expect(detector.state == .none)

        // Single strong farewell -> unilateral
        let s1 = detector.record(channel: .remoteSystem, text: "Alright, see you next week!", at: Self.at(10))
        #expect(s1 == .unilateral(channel: .remoteSystem, at: Self.at(10)))

        // Opposite channel strong farewell within 20s -> bilateral
        let s2 = detector.record(channel: .localMic, text: "Sounds good, talk soon!", at: Self.at(18))
        #expect(s2 == .bilateral(at: Self.at(18)))

        // Soft wrap-up followed by opposite-channel strong farewell within 20s -> bilateral
        var softThenStrong = FarewellDetector()
        #expect(softThenStrong.record(channel: .localMic, text: "That's all from me, thanks everyone.", at: Self.at(100)) == .none)
        #expect(
            softThenStrong.record(channel: .remoteSystem, text: "Have a great weekend!", at: Self.at(119))
                == .bilateral(at: Self.at(119))
        )

        // Strong farewell followed by opposite-channel soft wrap-up within 20s -> bilateral
        var strongThenSoft = FarewellDetector()
        #expect(
            strongThenSoft.record(channel: .remoteSystem, text: "Gotta run, take care!", at: Self.at(200))
                == .unilateral(channel: .remoteSystem, at: Self.at(200))
        )
        #expect(
            strongThenSoft.record(channel: .localMic, text: "Appreciate your time, I'll send the notes.", at: Self.at(215))
                == .bilateral(at: Self.at(215))
        )

        // Soft + soft alone stays .none
        var softOnly = FarewellDetector()
        #expect(softOnly.record(channel: .remoteSystem, text: "Let's wrap up.", at: Self.at(300)) == .none)
        #expect(softOnly.record(channel: .localMic, text: "Nothing else from me.", at: Self.at(305)) == .none)

        // Opposite-channel strong farewell outside 20s window stays unilateral on the newer channel
        var expired = FarewellDetector()
        #expect(
            expired.record(channel: .remoteSystem, text: "Bye!", at: Self.at(400))
                == .unilateral(channel: .remoteSystem, at: Self.at(400))
        )
        #expect(
            expired.record(channel: .localMic, text: "Bye!", at: Self.at(425))
                == .unilateral(channel: .localMic, at: Self.at(425))
        )
    }

    @Test("FarewellDetector rejects mid-sentence quotes while allowing long utterances ending with a farewell")
    func farewellMidSentenceQuoteRejection() {
        // Exact mid-sentence quote example from plan/brief
        #expect(FarewellDetector.classify(text: "Before we say goodbye to v1") == .none)
        #expect(
            FarewellDetector.classify(
                text: "So before we say goodbye to v1 let's check every billing endpoint and migration script"
            ) == .none
        )
        #expect(FarewellDetector.classify(text: "He said goodbye and walked out of the meeting") == .none)
        #expect(FarewellDetector.classify(text: "Don't say goodbye yet we have two slides left") == .none)
        #expect(FarewellDetector.classify(text: "Before we wrap up let's check the Q3 forecast") == .none)

        // Long (>10 tokens) utterance with strong farewell in the middle -> rejected
        #expect(
            FarewellDetector.classify(
                text: "Well bye is what our customer wrote yesterday when they asked us about the enterprise renewal timeline"
            ) == .none
        )

        // Long (>10 tokens) utterance with strong farewell in final 4 tokens -> accepted
        #expect(
            FarewellDetector.classify(
                text: "Awesome I will send over the updated contract tonight and have a great weekend"
            ) == .strongFarewell
        )

        // Short natural farewells -> accepted
        #expect(FarewellDetector.classify(text: "Bye bye!") == .strongFarewell)
        #expect(FarewellDetector.classify(text: "Catch you later!") == .strongFarewell)
        #expect(FarewellDetector.classify(text: "Got to run, see ya.") == .strongFarewell)
    }

    @Test("FarewellDetector invalidates instantly on substantive speech and protects against local-only 'bye honey'")
    func farewellInvalidationAndLocalOnlyProtection() {
        // 1. Local says "bye honey" in the room while remote continues talking -> instant invalidation
        var roomDetector = FarewellDetector()
        #expect(
            roomDetector.record(channel: .localMic, text: "Bye honey", at: Self.at(50))
                == .unilateral(channel: .localMic, at: Self.at(50))
        )
        #expect(
            roomDetector.record(
                channel: .remoteSystem,
                text: "So looking at the Q3 numbers revenue grew eighteen percent.",
                at: Self.at(53)
            ) == .none
        )

        // 2. Early attendee drop: bilateral farewell followed by remaining attendees continuing
        var earlyDrop = FarewellDetector()
        _ = earlyDrop.record(channel: .remoteSystem, text: "Gotta run, bye everyone!", at: Self.at(100))
        #expect(
            earlyDrop.record(channel: .localMic, text: "See you tomorrow!", at: Self.at(102))
                == .bilateral(at: Self.at(102))
        )
        // Short backchannel does NOT invalidate
        #expect(earlyDrop.record(channel: .remoteSystem, text: "You too", at: Self.at(104)) == .bilateral(at: Self.at(102)))
        #expect(earlyDrop.record(channel: .localMic, text: "Yeah thanks", at: Self.at(105)) == .bilateral(at: Self.at(102)))
        // Substantive non-farewell segment immediately clears back to .none
        #expect(
            earlyDrop.record(channel: .remoteSystem, text: "Okay now that Sarah dropped let's review pricing.", at: Self.at(108))
                == .none
        )

        // 3. Even if FarewellDetector didn't get a final segment yet, CallEndStateMachine ignores
        // `.unilateral(.localMic)` when remote speech continued afterwards.
        var sm = CallEndStateMachine(origin: .manual, startedAt: Self.at(0))
        let baseSnap = CallEndSignalSnapshot(
            lastRemoteSpeechAt: Self.at(65),
            lastLocalSpeechAt: Self.at(62),
            lastSubstantiveSpeechAt: Self.at(65),
            remoteSegmentCount: 3,
            totalSegmentCount: 5,
            farewellState: .unilateral(channel: .localMic, at: Self.at(62))
        )
        // 40s after farewell (would exceed Path 2B 35s if local unilateral were trusted),
        // but lastRemoteSpeechAt (65) > farewellAt (62) so Path 2B must NOT trigger!
        #expect(sm.evaluate(at: Self.at(106), snapshot: baseSnap) == .none)
    }

    @Test("SpeechTextChangeTracker filters empty/duplicate volatile text and detects changes per channel")
    func speechTextChangeTrackerBehavior() {
        var tracker = SpeechTextChangeTracker()

        // Punctuation-only returns false
        #expect(tracker.record(channel: .remoteSystem, text: "... !?") == false)
        // First real volatile emission returns true
        #expect(tracker.record(channel: .remoteSystem, text: "Hello there") == true)
        // Duplicate volatile emission (case/punctuation change only) returns false
        #expect(tracker.record(channel: .remoteSystem, text: "hello, there!") == false)
        // Channels are tracked independently
        #expect(tracker.record(channel: .localMic, text: "Hello there") == true)
        // New words on remote returns true
        #expect(tracker.record(channel: .remoteSystem, text: "Hello there everyone") == true)
        // Finalization matching last volatile returns false and clears volatile buffer
        #expect(tracker.record(channel: .remoteSystem, text: "Hello there everyone.", isFinal: true) == false)
        // Subsequent fresh utterance with identical text returns true
        #expect(tracker.record(channel: .remoteSystem, text: "Hello there everyone") == true)
    }

    // MARK: - CalendarEndPrior

    @Test("CalendarEndPrior computes mid-meeting, end-window, overtime, and ineligible multipliers accurately")
    func calendarEndPriorMultipliers() {
        let meeting = CalendarMeetingTiming(
            startDate: Self.at(0),
            endDate: Self.at(30 * 60),
            isAllDay: false,
            hasExternalAttendees: true,
            hasVideoConferenceLink: false
        )

        // Mid-meeting (Δt = -10m < -5m) -> 1.25
        #expect(CalendarEndPrior.multiplier(for: meeting, at: Self.at(20 * 60)) == 1.25)
        #expect(CalendarEndPrior.isNearScheduledEnd(meeting, at: Self.at(20 * 60)) == false)

        // End window boundaries: -5m, 0m, +10m -> 0.75
        #expect(CalendarEndPrior.multiplier(for: meeting, at: Self.at(25 * 60)) == 0.75)
        #expect(CalendarEndPrior.multiplier(for: meeting, at: Self.at(30 * 60)) == 0.75)
        #expect(CalendarEndPrior.multiplier(for: meeting, at: Self.at(40 * 60)) == 0.75)
        #expect(CalendarEndPrior.isNearScheduledEnd(meeting, at: Self.at(30 * 60)) == true)

        // Overtime (Δt = +12m > +10m) -> 0.85
        #expect(CalendarEndPrior.multiplier(for: meeting, at: Self.at(42 * 60)) == 0.85)
        #expect(CalendarEndPrior.isNearScheduledEnd(meeting, at: Self.at(42 * 60)) == false)

        // Ineligible: all-day event -> 1.0
        let allDay = CalendarMeetingTiming(
            startDate: Self.at(0),
            endDate: Self.at(24 * 3600),
            isAllDay: true,
            hasExternalAttendees: true,
            hasVideoConferenceLink: true
        )
        #expect(CalendarEndPrior.multiplier(for: allDay, at: Self.at(12 * 3600)) == 1.0)

        // Ineligible: solo focus block (no external attendees & no video conference link) -> 1.0
        let focusBlock = CalendarMeetingTiming(
            startDate: Self.at(0),
            endDate: Self.at(60 * 60),
            isAllDay: false,
            hasExternalAttendees: false,
            hasVideoConferenceLink: false
        )
        #expect(CalendarEndPrior.multiplier(for: focusBlock, at: Self.at(59 * 60)) == 1.0)

        // Ineligible: outside 10..180m duration -> 1.0
        let tooShort = CalendarMeetingTiming(
            startDate: Self.at(0),
            endDate: Self.at(5 * 60),
            isAllDay: false,
            hasExternalAttendees: false,
            hasVideoConferenceLink: true
        )
        let tooLong = CalendarMeetingTiming(
            startDate: Self.at(0),
            endDate: Self.at(240 * 60),
            isAllDay: false,
            hasExternalAttendees: true,
            hasVideoConferenceLink: true
        )
        #expect(CalendarEndPrior.multiplier(for: tooShort, at: Self.at(5 * 60)) == 1.0)
        #expect(CalendarEndPrior.multiplier(for: tooLong, at: Self.at(240 * 60)) == 1.0)
        #expect(CalendarEndPrior.multiplier(for: nil, at: Self.at(0)) == 1.0)
    }

    // MARK: - AdaptiveRMSActivityGate

    @Test("AdaptiveRMSActivityGate adapts to steady noise floors, rejects brief spikes, and detects >=300ms bursts")
    func adaptiveRMSActivityGateBehavior() {
        var gate = AdaptiveRMSActivityGate()

        // Steady quiet ambient noise (0.02) over 2s -> never active
        for step in 0..<20 {
            let active = gate.ingest(level: 0.02, at: Self.at(Double(step) * 0.1))
            #expect(active == false)
        }

        // Transient 100ms click spike (0.60) -> too short (<300ms), never active
        #expect(gate.ingest(level: 0.60, at: Self.at(2.1)) == false)
        #expect(gate.ingest(level: 0.60, at: Self.at(2.2)) == false)
        #expect(gate.ingest(level: 0.02, at: Self.at(2.3)) == false)

        // Sustained 400ms speech burst (0.25) -> triggers at >= 300ms
        #expect(gate.ingest(level: 0.25, at: Self.at(3.0)) == false)
        #expect(gate.ingest(level: 0.25, at: Self.at(3.1)) == false)
        #expect(gate.ingest(level: 0.25, at: Self.at(3.2)) == false)
        #expect(gate.ingest(level: 0.25, at: Self.at(3.3)) == true)
        #expect(gate.ingest(level: 0.25, at: Self.at(3.4)) == true)

        // Drops back to quiet -> immediately inactive
        #expect(gate.ingest(level: 0.02, at: Self.at(3.5)) == false)

        // Steady fan turns on (0.12) and persists > 5s -> floor adapts and gate settles back to false
        for step in 0..<65 {
            _ = gate.ingest(level: 0.12, at: Self.at(4.0 + Double(step) * 0.1))
        }
        #expect(gate.isActive == false)
        #expect(gate.noiseFloor >= 0.11)
    }

    // MARK: - Dedicated Apps (Zoom / FaceTime)

    @Test("Zoom/FaceTime clean hangup respects 15s grace, debounces 10s, counts down 15s, and clamps endedAt")
    func zoomCleanHangup() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )

        // Active during startup grace with speech at t=10
        let activeSnap = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(10),
            lastLocalSpeechAt: Self.at(12),
            lastSubstantiveSpeechAt: Self.at(12),
            remoteSegmentCount: 1,
            totalSegmentCount: 2
        )
        #expect(sm.evaluate(at: Self.at(10), snapshot: activeSnap) == .none)

        // Even if Zoom drops at t=12 (inside 15s startup grace), grace holds!
        var endedSnap = activeSnap
        endedSnap.trackedAnyInput = false
        endedSnap.trackedAnyOutput = false
        #expect(sm.evaluate(at: Self.at(14), snapshot: endedSnap) == .none)

        // At t=20 (past grace), Zoom is active with final speech at t=25
        var activeAt25 = activeSnap
        activeAt25.lastRemoteSpeechAt = Self.at(25)
        activeAt25.lastSubstantiveSpeechAt = Self.at(25)
        #expect(sm.evaluate(at: Self.at(25), snapshot: activeAt25) == .none)

        // Hangup at t=30 -> suspectEnding for 10s
        var hangupSnap = activeAt25
        hangupSnap.trackedAnyInput = false
        hangupSnap.trackedAnyOutput = false
        #expect(sm.evaluate(at: Self.at(30), snapshot: hangupSnap) == .none)
        #expect(sm.evaluate(at: Self.at(39), snapshot: hangupSnap) == .none)

        // At t=40 (10s debounce complete) -> enters 15s countdown with effectiveEndedAt = t=25
        let entered = sm.evaluate(at: Self.at(40), snapshot: hangupSnap)
        let expectedReason = CallEndReason.osCallEnded(appName: "Zoom")
        #expect(expectedReason.badgeLabel == "AUTO-SAVED · Zoom ended")
        #expect(
            entered == .enterPendingAutoEnd(
                PendingAutoEnd(
                    reason: expectedReason,
                    secondsRemaining: 15,
                    totalSeconds: 15,
                    effectiveEndedAt: Self.at(25),
                    sourceAppName: "Zoom",
                    nextCallAppName: nil
                )
            )
        )

        // Countdown tick at t=41 -> 14s remaining
        #expect(
            sm.evaluate(at: Self.at(41), snapshot: hangupSnap) == .updatePendingAutoEnd(
                PendingAutoEnd(
                    reason: expectedReason,
                    secondsRemaining: 14,
                    totalSeconds: 15,
                    effectiveEndedAt: Self.at(25),
                    sourceAppName: "Zoom",
                    nextCallAppName: nil
                )
            )
        )

        // Countdown hits 0 at t=55 -> finalizes at t=25 (last committed speech, clamped <= suspectEnteredAt t=30)
        #expect(
            sm.evaluate(at: Self.at(55), snapshot: hangupSnap)
                == .finalizeCall(reason: expectedReason, effectiveEndedAt: Self.at(25))
        )
    }

    @Test("Path 1A bilateral farewell + OS drop uses 4s debounce and 10s countdown; app termination fires immediately")
    func path1AAndAppTermination() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "com.apple.FaceTime", appName: "FaceTime", isDedicated: true),
            startedAt: Self.at(0)
        )

        let farewellSnap = CallEndSignalSnapshot(
            trackedFamilyKey: "com.apple.FaceTime",
            trackedFamilyName: "FaceTime",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(40),
            lastLocalSpeechAt: Self.at(42),
            lastSubstantiveSpeechAt: Self.at(38),
            remoteSegmentCount: 2,
            totalSegmentCount: 4,
            farewellState: .bilateral(at: Self.at(42))
        )

        #expect(sm.evaluate(at: Self.at(43), snapshot: farewellSnap) == .none)
        #expect(sm.evaluate(at: Self.at(46), snapshot: farewellSnap) == .none)

        let entered = sm.evaluate(at: Self.at(47), snapshot: farewellSnap)
        #expect(
            entered == .enterPendingAutoEnd(
                PendingAutoEnd(
                    reason: .osCallEnded(appName: "FaceTime"),
                    secondsRemaining: 10,
                    totalSeconds: 10,
                    effectiveEndedAt: Self.at(42),
                    sourceAppName: "FaceTime",
                    nextCallAppName: nil
                )
            )
        )
        #expect(
            sm.evaluate(at: Self.at(57), snapshot: farewellSnap)
                == .finalizeCall(reason: .osCallEnded(appName: "FaceTime"), effectiveEndedAt: Self.at(42))
        )

        // App termination bypasses debounce and enters immediate 10s countdown
        var quitSM = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )
        let activeZoom = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: true,
            lastRemoteSpeechAt: Self.at(28),
            remoteSegmentCount: 1,
            totalSegmentCount: 2
        )
        #expect(quitSM.evaluate(at: Self.at(30), snapshot: activeZoom) == .none)
        let quitTransition = quitSM.handleEvent(.trackedAppTerminated(appName: "Zoom"), at: Self.at(32))
        #expect(
            quitTransition == .enterPendingAutoEnd(
                PendingAutoEnd(
                    reason: .appTerminated(appName: "Zoom"),
                    secondsRemaining: 10,
                    totalSeconds: 10,
                    effectiveEndedAt: Self.at(28),
                    sourceAppName: "Zoom",
                    nextCallAppName: nil
                )
            )
        )
    }

    @Test("Zoom 'Disconnect Computer Audio' (!anyInput && anyOutput) stays alive while remote speaks")
    func zoomDisconnectComputerAudio() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )

        // Remote keeps speaking every 6s while Zoom input is disconnected (!anyInput && anyOutput)
        for sec in stride(from: 20.0, through: 120.0, by: 6.0) {
            let snap = CallEndSignalSnapshot(
                trackedFamilyKey: "us.zoom.xos",
                trackedFamilyName: "Zoom",
                trackedFamilyIsDedicated: true,
                trackedAnyInput: false,
                trackedAnyOutput: true,
                cameraHot: false,
                lastRemoteSpeechAt: Self.at(sec - 2.0),
                remoteSegmentCount: 5,
                totalSegmentCount: 5
            )
            #expect(sm.evaluate(at: Self.at(sec), snapshot: snap) == .none)
        }

        // Once remote stops speaking for >= 12s while !anyInput, OS-absence starts (12s silent + 10s debounce)
        let quietSnap = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(118),
            remoteSegmentCount: 5,
            totalSegmentCount: 5
        )
        #expect(sm.evaluate(at: Self.at(129), snapshot: quietSnap) == .none) // 11s silent -> still active
        #expect(sm.evaluate(at: Self.at(130), snapshot: quietSnap) == .none) // 12s silent -> osAbsent starts
        #expect(sm.evaluate(at: Self.at(139), snapshot: quietSnap) == .none) // 9s debounce
        let entered = sm.evaluate(at: Self.at(140), snapshot: quietSnap)     // 10s debounce -> confirms
        if case .enterPendingAutoEnd(let pending) = entered {
            #expect(pending.reason == .osCallEnded(appName: "Zoom"))
            #expect(pending.totalSeconds == 15)
        } else {
            Issue.record("Expected enterPendingAutoEnd after 12s remote silence + 10s debounce, got \(entered)")
        }
    }

    @Test("5s Zoom breakout-room drop recovers silently without countdown; later recovery cancels countdown")
    func zoomBreakoutRoomDropAndRecovery() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )

        let active = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(28),
            remoteSegmentCount: 2,
            totalSegmentCount: 3
        )
        var dropped = active
        dropped.trackedAnyInput = false
        dropped.trackedAnyOutput = false

        #expect(sm.evaluate(at: Self.at(28), snapshot: active) == .none)
        // Drop for 5s (t=30..34)
        #expect(sm.evaluate(at: Self.at(30), snapshot: dropped) == .none)
        #expect(sm.evaluate(at: Self.at(34), snapshot: dropped) == .none)
        // Reconnect at t=35 -> clears suspect cleanly
        #expect(sm.evaluate(at: Self.at(35), snapshot: active) == .none)
        #expect(sm.phase == .monitoring)

        // Drop for 11s -> enters confirmingEnd, then reconnect cancels it cleanly
        #expect(sm.evaluate(at: Self.at(50), snapshot: dropped) == .none)
        if case .enterPendingAutoEnd = sm.evaluate(at: Self.at(60), snapshot: dropped) {
            // expected
        } else {
            Issue.record("Expected enterPendingAutoEnd at t=60")
        }
        #expect(sm.evaluate(at: Self.at(63), snapshot: active) == .cancelPendingAutoEnd)
        #expect(sm.phase == .monitoring)
    }

    @Test("CoreAudio transient error holds state and does not advance OS-drop counters")
    func coreAudioErrorHoldsState() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )

        let errorSnap = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            isCoreAudioError: true,
            lastRemoteSpeechAt: Self.at(10),
            remoteSegmentCount: 1,
            totalSegmentCount: 2
        )
        #expect(sm.evaluate(at: Self.at(20), snapshot: errorSnap) == .none)
        #expect(sm.evaluate(at: Self.at(40), snapshot: errorSnap) == .none)
        #expect(sm.evaluate(at: Self.at(80), snapshot: errorSnap) == .none)
        #expect(sm.phase == .graceHold(until: Self.at(15)) || sm.phase == .monitoring)
    }

    // MARK: - Duplex Browsers & Messaging (Chrome/Meet, Discord)

    @Test("Chrome/Meet exit followed immediately by YouTube playback (!anyInput && anyOutput) still auto-ends")
    func chromeExitFollowedByYouTube() {
        // Case A: YouTube with live speech -> extends Path 1B debounce 10s -> 18s, still enters countdown & does NOT cancel
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "com.google.Chrome", appName: "Chrome (Web Call)", isDedicated: false),
            startedAt: Self.at(0)
        )

        let inCall = CallEndSignalSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(48),
            lastLocalSpeechAt: Self.at(49),
            lastSubstantiveSpeechAt: Self.at(49),
            remoteSegmentCount: 3,
            totalSegmentCount: 5
        )
        #expect(sm.evaluate(at: Self.at(49), snapshot: inCall) == .none)

        // 1. Muted browser/duplex call that releases mic (!anyInput && anyOutput) while remote keeps talking
        //    with NO output drop and NO farewell MUST stay alive indefinitely (zero false positives!).
        func mutedBrowserCallSnap(at sec: TimeInterval) -> CallEndSignalSnapshot {
            CallEndSignalSnapshot(
                trackedFamilyKey: "com.google.Chrome",
                trackedFamilyName: "Chrome (Web Call)",
                trackedFamilyIsDedicated: false,
                trackedAnyInput: false,
                trackedAnyOutput: true,
                cameraHot: false,
                lastRemoteSpeechAt: Self.at(sec - 1.0),
                lastLocalSpeechAt: Self.at(49),
                lastSubstantiveSpeechAt: Self.at(sec - 1.0),
                remoteSegmentCount: 10,
                totalSegmentCount: 12
            )
        }
        for sec in stride(from: 50.0, through: 110.0, by: 5.0) {
            #expect(sm.evaluate(at: Self.at(sec), snapshot: mutedBrowserCallSnap(at: sec)) == .none)
        }

        // 2. Now user actually leaves Meet at t=120 (both input & output drop briefly), then starts YouTube at t=122!
        let meetEndedGap = CallEndSignalSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(119),
            lastLocalSpeechAt: Self.at(49),
            lastSubstantiveSpeechAt: Self.at(119),
            remoteSegmentCount: 10,
            totalSegmentCount: 12
        )
        #expect(sm.evaluate(at: Self.at(120), snapshot: meetEndedGap) == .none)

        // YouTube starts playing at t=122 (!anyInput, anyOutput=true, continuous remote speech)
        func youtubeSnap(at sec: TimeInterval) -> CallEndSignalSnapshot {
            CallEndSignalSnapshot(
                trackedFamilyKey: "com.google.Chrome",
                trackedFamilyName: "Chrome (Web Call)",
                trackedFamilyIsDedicated: false,
                trackedAnyInput: false,
                trackedAnyOutput: true,
                cameraHot: false,
                lastRemoteSpeechAt: Self.at(sec - 1.0),
                lastLocalSpeechAt: Self.at(49),
                lastSubstantiveSpeechAt: Self.at(sec - 1.0),
                remoteSegmentCount: 10,
                totalSegmentCount: 12
            )
        }

        // At t=122..137 (up to 17s from t=120), extended 18s debounce holds
        #expect(sm.evaluate(at: Self.at(122), snapshot: youtubeSnap(at: 122)) == .none)
        #expect(sm.evaluate(at: Self.at(130), snapshot: youtubeSnap(at: 130)) == .none)
        #expect(sm.evaluate(at: Self.at(137), snapshot: youtubeSnap(at: 137)) == .none)

        // At t=138 (18s debounce reached) -> enters 15s countdown, effectiveEndedAt clamped <= suspectEnteredAt (t=120)!
        let entered = sm.evaluate(at: Self.at(138), snapshot: youtubeSnap(at: 138))
        if case .enterPendingAutoEnd(let pending) = entered {
            #expect(pending.reason == .osCallEnded(appName: "Chrome (Web Call)"))
            #expect(pending.totalSeconds == 15)
            #expect(pending.effectiveEndedAt <= Self.at(120))
        } else {
            Issue.record("Expected enterPendingAutoEnd at t=138, got \(entered)")
        }

        // Continued YouTube narration during countdown does NOT cancel Path 1B!
        let tick = sm.evaluate(at: Self.at(143), snapshot: youtubeSnap(at: 143))
        if case .updatePendingAutoEnd(let pending) = tick {
            #expect(pending.secondsRemaining == 10)
        } else {
            Issue.record("Expected updatePendingAutoEnd despite YouTube speech, got \(tick)")
        }

        // Finalizes at t=153
        let finalized = sm.evaluate(at: Self.at(153), snapshot: youtubeSnap(at: 153))
        if case .finalizeCall(let reason, let endedAt) = finalized {
            #expect(reason == .osCallEnded(appName: "Chrome (Web Call)"))
            #expect(endedAt <= Self.at(120))
        } else {
            Issue.record("Expected finalizeCall at t=153, got \(finalized)")
        }
    }

    @Test("Chrome lingering AudioService + bilateral farewell triggers Path 2A; Discord AFK triggers Path 3B at 5m")
    func lingeringChromeFarewellAndDiscordAFK() {
        // 1. Lingering Chrome AudioService (anyInput stays true) + bilateral farewell -> Path 2A (15s * m_cal + 15s)
        var chromeSM = CallEndStateMachine(
            origin: .autoDetected(familyKey: "com.google.Chrome", appName: "Chrome (Web Call)", isDedicated: false),
            startedAt: Self.at(0)
        )
        let chromeLingering = CallEndSignalSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: true,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(98),
            lastLocalSpeechAt: Self.at(100),
            lastSubstantiveSpeechAt: Self.at(95),
            remoteSegmentCount: 4,
            totalSegmentCount: 8,
            farewellState: .bilateral(at: Self.at(100))
        )
        #expect(chromeSM.evaluate(at: Self.at(100), snapshot: chromeLingering) == .none)
        #expect(chromeSM.evaluate(at: Self.at(114), snapshot: chromeLingering) == .none)

        let chromeConfirm = chromeSM.evaluate(at: Self.at(115), snapshot: chromeLingering)
        #expect(
            chromeConfirm == .enterPendingAutoEnd(
                PendingAutoEnd(
                    reason: .farewellSilence(appName: "Chrome (Web Call)"),
                    secondsRemaining: 15,
                    totalSeconds: 15,
                    effectiveEndedAt: Self.at(100),
                    sourceAppName: "Chrome (Web Call)",
                    nextCallAppName: nil
                )
            )
        )

        // 2. Discord AFK voice channel (anyInput stays true, no farewell, engaged) -> Path 3B (300s + 20s)
        var discordSM = CallEndStateMachine(
            origin: .autoDetected(familyKey: "com.hnc.Discord", appName: "Discord", isDedicated: false),
            startedAt: Self.at(0)
        )
        let discordAFK = CallEndSignalSnapshot(
            trackedFamilyKey: "com.hnc.Discord",
            trackedFamilyName: "Discord",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: true,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(60),
            lastLocalSpeechAt: Self.at(55),
            lastSubstantiveSpeechAt: Self.at(60),
            remoteSegmentCount: 3,
            totalSegmentCount: 5,
            farewellState: .none
        )
        #expect(discordSM.evaluate(at: Self.at(60), snapshot: discordAFK) == .none)
        #expect(discordSM.evaluate(at: Self.at(359), snapshot: discordAFK) == .none)
        let discordConfirm = discordSM.evaluate(at: Self.at(360), snapshot: discordAFK)
        #expect(
            discordConfirm == .enterPendingAutoEnd(
                PendingAutoEnd(
                    reason: .deepSilence(appName: "Discord"),
                    secondsRemaining: 20,
                    totalSeconds: 20,
                    effectiveEndedAt: Self.at(60),
                    sourceAppName: "Discord",
                    nextCallAppName: nil
                )
            )
        )
    }

    // MARK: - Muted Listener, Waiting Room, Manual Call & Late Binding

    @Test("Muted 45-minute listener never false-triggers while remote continues speaking")
    func muted45MinListener() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )

        for minute in 1...45 {
            let nowSec = TimeInterval(minute * 60)
            let snap = CallEndSignalSnapshot(
                trackedFamilyKey: "us.zoom.xos",
                trackedFamilyName: "Zoom",
                trackedFamilyIsDedicated: true,
                trackedAnyInput: true,
                trackedAnyOutput: true,
                cameraHot: false,
                lastRemoteSpeechAt: Self.at(nowSec - 5),
                lastLocalSpeechAt: nil,
                lastSubstantiveSpeechAt: Self.at(nowSec - 5),
                remoteSegmentCount: minute * 4,
                totalSegmentCount: minute * 4
            )
            #expect(sm.evaluate(at: Self.at(nowSec), snapshot: snap) == .none)
        }
    }

    @Test("8-minute unengaged waiting room does not trigger early; 10-minute idle cap triggers")
    func waitingRoomUnengagedGuard() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )

        let waitingRoom = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: nil,
            lastLocalSpeechAt: nil,
            remoteSegmentCount: 0,
            totalSegmentCount: 1 // < 2 total and 0 remote -> unengaged
        )

        #expect(sm.evaluate(at: Self.at(180), snapshot: waitingRoom) == .none)
        #expect(sm.evaluate(at: Self.at(300), snapshot: waitingRoom) == .none)
        #expect(sm.evaluate(at: Self.at(480), snapshot: waitingRoom) == .none) // 8 minutes -> safe!
        #expect(sm.evaluate(at: Self.at(599), snapshot: waitingRoom) == .none)

        // 10-minute idle cap fires
        let cap = sm.evaluate(at: Self.at(600), snapshot: waitingRoom)
        if case .enterPendingAutoEnd(let pending) = cap {
            #expect(pending.reason == .deepSilence(appName: "Zoom"))
            #expect(pending.totalSeconds == 20)
        } else {
            Issue.record("Expected 10m unengaged idle cap at t=600, got \(cap)")
        }
    }

    @Test("Manual speakerphone call respects 60s startup grace, 3m deep silence, and calendar prior scaling")
    func manualSpeakerphoneCall() {
        var sm = CallEndStateMachine(origin: .manual, startedAt: Self.at(0))

        // Engaged manual call with local-only segments (0 remote segments, >=2 total)
        let manualSnap = CallEndSignalSnapshot(
            lastRemoteSpeechAt: nil,
            lastLocalSpeechAt: Self.at(20),
            lastSubstantiveSpeechAt: Self.at(20),
            remoteSegmentCount: 0,
            totalSegmentCount: 4,
            farewellState: .bilateral(at: Self.at(20))
        )

        // Inside 60s manual startup grace -> must not trigger even with bilateral farewell + 35s silence
        #expect(sm.evaluate(at: Self.at(55), snapshot: manualSnap) == .none)

        // Fresh manual session testing Path 3A (3m = 180s silence + 20s countdown)
        var silenceSM = CallEndStateMachine(origin: .manual, startedAt: Self.at(0))
        let engagedManual = CallEndSignalSnapshot(
            lastRemoteSpeechAt: nil,
            lastLocalSpeechAt: Self.at(100),
            lastSubstantiveSpeechAt: Self.at(100),
            remoteSegmentCount: 0,
            totalSegmentCount: 3
        )
        #expect(silenceSM.evaluate(at: Self.at(100), snapshot: engagedManual) == .none)
        #expect(silenceSM.evaluate(at: Self.at(279), snapshot: engagedManual) == .none)

        let confirm = silenceSM.evaluate(at: Self.at(280), snapshot: engagedManual)
        let reason = CallEndReason.deepSilence(appName: nil)
        #expect(reason.badgeLabel == "AUTO-SAVED · Call went quiet")
        #expect(
            confirm == .enterPendingAutoEnd(
                PendingAutoEnd(
                    reason: reason,
                    secondsRemaining: 20,
                    totalSeconds: 20,
                    effectiveEndedAt: Self.at(100),
                    sourceAppName: nil,
                    nextCallAppName: nil
                )
            )
        )

        // Verify Calendar prior shortens manual Path 3A in end-window (180 * 0.75 = 135s)
        var calSM = CallEndStateMachine(origin: .manual, startedAt: Self.at(0))
        let eligibleCalTiming = CalendarMeetingTiming(
            startDate: Self.at(240 - 30 * 60),
            endDate: Self.at(240),
            isAllDay: false,
            hasExternalAttendees: true,
            hasVideoConferenceLink: true
        )
        let calSnap = CallEndSignalSnapshot(
            lastRemoteSpeechAt: Self.at(100),
            lastSubstantiveSpeechAt: Self.at(100),
            remoteSegmentCount: 2,
            totalSegmentCount: 4,
            calendarTiming: eligibleCalTiming
        )
        #expect(calSM.evaluate(at: Self.at(100), snapshot: calSnap) == .none)
        #expect(calSM.evaluate(at: Self.at(234), snapshot: calSnap) == .none) // 134s < 135s
        if case .enterPendingAutoEnd(let pending) = calSM.evaluate(at: Self.at(235), snapshot: calSnap) {
            #expect(pending.totalSeconds == 20)
        } else {
            Issue.record("Expected end-window Calendar prior to trigger Path 3A at 135s")
        }
    }

    @Test("Opportunistic late-binding upgrades a manual session to fast OS teardown detection")
    func opportunisticLateBinding() {
        var sm = CallEndStateMachine(origin: .manual, startedAt: Self.at(0))
        #expect(sm.trackedFamilyKey == nil)

        // Late-bind Zoom at t=70
        #expect(
            sm.handleEvent(.lateBindFamily(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true), at: Self.at(70))
                == .none
        )
        #expect(sm.trackedFamilyKey == "us.zoom.xos")

        let activeZoom = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(80),
            remoteSegmentCount: 2,
            totalSegmentCount: 3
        )
        #expect(sm.evaluate(at: Self.at(80), snapshot: activeZoom) == .none)

        // Zoom drops at t=90 -> triggers Path 1B after 10s (t=100) instead of waiting 3 minutes!
        var droppedZoom = activeZoom
        droppedZoom.trackedAnyInput = false
        droppedZoom.trackedAnyOutput = false
        #expect(sm.evaluate(at: Self.at(90), snapshot: droppedZoom) == .none)
        let confirm = sm.evaluate(at: Self.at(100), snapshot: droppedZoom)
        if case .enterPendingAutoEnd(let pending) = confirm {
            #expect(pending.reason == .osCallEnded(appName: "Zoom"))
            #expect(pending.totalSeconds == 15)
        } else {
            Issue.record("Expected fast OS teardown after late-binding, got \(confirm)")
        }
    }

    // MARK: - Route Immunity, Sleep/Wake, Bounded Camera Veto, Cross-App Switch & Snooze

    @Test("AirPods <-> Speaker route-change grants 10s immunity and cancels in-flight countdown")
    func routeChangeImmunity() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )

        let dropped = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(25),
            remoteSegmentCount: 2,
            totalSegmentCount: 3
        )

        // Start suspect at t=30, route change at t=36 resets suspect & holds 10s until t=46
        #expect(sm.evaluate(at: Self.at(30), snapshot: dropped) == .none)
        #expect(sm.handleEvent(.routeOrAudioConfigChanged, at: Self.at(36)) == .none)
        #expect(sm.evaluate(at: Self.at(45), snapshot: dropped) == .none) // still in 10s grace
        // Fresh 10s debounce starts at t=46, so t=55 still doesn't trigger, t=56 enters countdown
        #expect(sm.evaluate(at: Self.at(46), snapshot: dropped) == .none)
        #expect(sm.evaluate(at: Self.at(55), snapshot: dropped) == .none)
        if case .enterPendingAutoEnd = sm.evaluate(at: Self.at(56), snapshot: dropped) {
            // expected
        } else {
            Issue.record("Expected enterPendingAutoEnd at t=56 after fresh post-route debounce")
        }

        // Route change during active countdown cancels it and grants fresh 10s immunity
        #expect(sm.handleEvent(.routeOrAudioConfigChanged, at: Self.at(58)) == .cancelPendingAutoEnd)
        #expect(sm.evaluate(at: Self.at(67), snapshot: dropped) == .none)
    }

    @Test("System sleep >15s enters reversible 10s countdown with clamped timestamp, survives wake route churn, and auto-cancels if call reconnects")
    func systemSleepWakeOrderingAndClamping() {
        // Case 1: didWake followed immediately by routeOrAudioConfigChanged -> stays in 10s countdown and finalizes cleanly
        var sm1 = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )
        let active = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            lastRemoteSpeechAt: Self.at(100),
            remoteSegmentCount: 2,
            totalSegmentCount: 3
        )
        let absent = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            lastRemoteSpeechAt: Self.at(100),
            remoteSegmentCount: 2,
            totalSegmentCount: 3
        )
        #expect(sm1.evaluate(at: Self.at(100), snapshot: active) == .none)
        #expect(sm1.handleEvent(.systemWillSleep, at: Self.at(120)) == .none)

        let wake1 = sm1.handleEvent(.systemDidWake(sleepDuration: 90, trackedOSAbsentOnWake: true), at: Self.at(210))
        // min(sleepStartedAt=120, lastActivityAt=100) = 100
        #expect(
            wake1 == .enterPendingAutoEnd(
                PendingAutoEnd(
                    reason: .systemSleep,
                    secondsRemaining: 10,
                    totalSeconds: 10,
                    effectiveEndedAt: Self.at(100),
                    sourceAppName: "Zoom",
                    nextCallAppName: nil
                )
            )
        )
        // Wake-induced route change MUST NOT cancel the post-sleep countdown
        #expect(sm1.handleEvent(.routeOrAudioConfigChanged, at: Self.at(210.1)) == .none)
        // Countdown ticks cleanly and finalizes at t=220 with clamped endedAt=100
        if case .updatePendingAutoEnd(let p) = sm1.evaluate(at: Self.at(215), snapshot: absent) {
            #expect(p.secondsRemaining == 5)
        } else {
            Issue.record("Expected post-sleep countdown tick at t=215")
        }
        #expect(sm1.evaluate(at: Self.at(220), snapshot: absent) == .finalizeCall(reason: .systemSleep, effectiveEndedAt: Self.at(100)))

        // Case 2: routeOrAudioConfigChanged arrives right BEFORE didWake on wake -> didWake STILL enters 10s countdown
        //         AND auto-cancels if Zoom reconnects audio IO at t=213!
        var sm2 = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )
        var lateBuffered = active
        lateBuffered.lastRemoteSpeechAt = Self.at(125) // buffered after sleepStartedAt=120 -> must clamp to 120!
        #expect(sm2.evaluate(at: Self.at(119), snapshot: lateBuffered) == .none)
        #expect(sm2.handleEvent(.systemWillSleep, at: Self.at(120)) == .none)
        #expect(sm2.handleEvent(.routeOrAudioConfigChanged, at: Self.at(210.0)) == .none)

        let wake2 = sm2.handleEvent(.systemDidWake(sleepDuration: 90, trackedOSAbsentOnWake: true), at: Self.at(210.05))
        if case .enterPendingAutoEnd(let pending2) = wake2 {
            #expect(pending2.reason == .systemSleep)
            #expect(pending2.effectiveEndedAt == Self.at(120))
        } else {
            Issue.record("Expected enterPendingAutoEnd on wake2, got \(wake2)")
        }
        // Zoom audio IO reconnects 3s after wake -> auto-cancels countdown with zero lost call!
        #expect(sm2.evaluate(at: Self.at(213), snapshot: active) == .cancelPendingAutoEnd)

        // Case 3: Short sleep (<= 15s) does NOT enter countdown
        var sm3 = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )
        #expect(sm3.handleEvent(.systemWillSleep, at: Self.at(50)) == .none)
        #expect(sm3.handleEvent(.systemDidWake(sleepDuration: 10, trackedOSAbsentOnWake: true), at: Self.at(60)) == .none)
    }

    @Test("Countdown started during grace hold or experiencing transient CoreAudio error still ticks smoothly without freezing")
    func countdownNeverFreezesDuringGraceHoldOrCoreAudioError() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )
        let active = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            lastRemoteSpeechAt: Self.at(30),
            remoteSegmentCount: 2,
            totalSegmentCount: 3
        )
        let absent = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            lastRemoteSpeechAt: Self.at(30),
            remoteSegmentCount: 2,
            totalSegmentCount: 3
        )
        #expect(sm.evaluate(at: Self.at(30), snapshot: active) == .none)

        // AirPods disconnect enters 10s route-change grace hold (t=40..50)
        #expect(sm.handleEvent(.routeOrAudioConfigChanged, at: Self.at(40)) == .none)

        // User quits Zoom 1s later at t=41 while inside the grace hold!
        let started = sm.handleEvent(.trackedAppTerminated(appName: "Zoom"), at: Self.at(41))
        if case .enterPendingAutoEnd(let p) = started {
            #expect(p.secondsRemaining == 10)
        } else {
            Issue.record("Expected enterPendingAutoEnd on quit during grace hold")
        }

        // Must tick down smoothly at t=42, 43 (NOT freeze until t=50!)
        if case .updatePendingAutoEnd(let p42) = sm.evaluate(at: Self.at(42), snapshot: absent) {
            #expect(p42.secondsRemaining == 9)
        } else {
            Issue.record("Countdown froze during route grace hold at t=42")
        }

        // Transient CoreAudio error at t=45 MUST ALSO keep ticking instead of freezing!
        var errorSnap = absent
        errorSnap.isCoreAudioError = true
        if case .updatePendingAutoEnd(let p45) = sm.evaluate(at: Self.at(45), snapshot: errorSnap) {
            #expect(p45.secondsRemaining == 6)
        } else {
            Issue.record("Countdown froze during CoreAudio error at t=45")
        }

        // Finalizes cleanly at t=51
        #expect(sm.evaluate(at: Self.at(51), snapshot: absent) == .finalizeCall(reason: .appTerminated(appName: "Zoom"), effectiveEndedAt: Self.at(30)))
    }

    @Test("Bounded camera veto caps always-on OBS virtual cam at 30s and preserves state on transient nil CMIO")
    func boundedCameraVetoAlwaysOnOBS() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )

        let activeOBS = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: true,
            lastRemoteSpeechAt: Self.at(20),
            remoteSegmentCount: 2,
            totalSegmentCount: 3
        )
        #expect(sm.evaluate(at: Self.at(20), snapshot: activeOBS) == .none)

        // Zoom drops input & output at t=20, while OBS virtual cam stays hot (`true`)
        var droppedOBS = activeOBS
        droppedOBS.trackedAnyInput = false
        droppedOBS.trackedAnyOutput = false

        #expect(sm.evaluate(at: Self.at(20), snapshot: droppedOBS) == .none)
        // Transient CMIO nil at t=32 preserves cameraHot == true, so Path 1B does NOT fire at 10s!
        var transientNilCam = droppedOBS
        transientNilCam.cameraHot = nil
        #expect(sm.evaluate(at: Self.at(32), snapshot: transientNilCam) == .none)
        #expect(sm.evaluate(at: Self.at(49), snapshot: droppedOBS) == .none)

        // At t=50 (30s absence + 30s mutual silence), bounded camera veto cap fires!
        let entered = sm.evaluate(at: Self.at(50), snapshot: droppedOBS)
        if case .enterPendingAutoEnd(let pending) = entered {
            #expect(pending.reason == .osCallEnded(appName: "Zoom"))
            #expect(pending.totalSeconds == 15)
        } else {
            Issue.record("Expected bounded camera veto to fire at 30s, got \(entered)")
        }

        // Always-on OBS cameraHot == true must NOT auto-cancel the countdown
        if case .updatePendingAutoEnd(let pending) = sm.evaluate(at: Self.at(55), snapshot: droppedOBS) {
            #expect(pending.secondsRemaining == 10)
        } else {
            Issue.record("Expected countdown to continue while OBS virtual camera remains on")
        }
        #expect(
            sm.evaluate(at: Self.at(65), snapshot: droppedOBS)
                == .finalizeCall(reason: .osCallEnded(appName: "Zoom"), effectiveEndedAt: Self.at(20))
        )
    }

    @Test("Cross-app switch (Zoom -> Chrome) triggers fast 5s countdown even while camera remains hot")
    func crossAppSwitchZoomToChrome() {
        var sm = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )

        let chrome = OtherActiveCallFamily(
            familyKey: "com.google.Chrome",
            appName: "Chrome (Web Call)",
            isDedicated: false
        )
        let switchSnap = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: true, // camera stays hot because Chrome Meet is now using it
            otherActiveFamily: chrome,
            lastRemoteSpeechAt: Self.at(45),
            remoteSegmentCount: 3,
            totalSegmentCount: 5
        )

        #expect(sm.evaluate(at: Self.at(50), snapshot: switchSnap) == .none)
        #expect(sm.evaluate(at: Self.at(53), snapshot: switchSnap) == .none)

        // Sustained >= 4s -> fast 5s countdown `.switchedToNewCall`
        let entered = sm.evaluate(at: Self.at(54), snapshot: switchSnap)
        let expectedReason = CallEndReason.switchedToNewCall(previousApp: "Zoom", nextApp: "Chrome (Web Call)")
        #expect(
            entered == .enterPendingAutoEnd(
                PendingAutoEnd(
                    reason: expectedReason,
                    secondsRemaining: 5,
                    totalSeconds: 5,
                    effectiveEndedAt: Self.at(45),
                    sourceAppName: "Zoom",
                    nextCallAppName: "Chrome (Web Call)"
                )
            )
        )
        #expect(
            sm.evaluate(at: Self.at(59), snapshot: switchSnap)
                == .finalizeCall(reason: expectedReason, effectiveEndedAt: Self.at(45))
        )
    }

    @Test("[Keep Listening] snoozes silence paths for 5m and OS-drop paths until anyInput returns; [End Now] finalizes immediately")
    func keepListeningSnoozeAndUserEndNow() {
        // 1. Silence path snooze (5 minutes)
        var silenceSM = CallEndStateMachine(origin: .manual, startedAt: Self.at(0))
        let silentManual = CallEndSignalSnapshot(
            lastLocalSpeechAt: Self.at(70),
            lastSubstantiveSpeechAt: Self.at(70),
            remoteSegmentCount: 0,
            totalSegmentCount: 3
        )
        #expect(silenceSM.evaluate(at: Self.at(70), snapshot: silentManual) == .none)
        if case .enterPendingAutoEnd = silenceSM.evaluate(at: Self.at(250), snapshot: silentManual) {
            // expected at 180s
        } else {
            Issue.record("Expected manual deep silence at t=250")
        }

        // User clicks [Keep Listening] at t=255 -> snoozed until t=555 (5m)
        #expect(silenceSM.handleEvent(.userKeepListening, at: Self.at(255)) == .cancelPendingAutoEnd)
        #expect(silenceSM.evaluate(at: Self.at(400), snapshot: silentManual) == .none)
        #expect(silenceSM.evaluate(at: Self.at(554), snapshot: silentManual) == .none)
        if case .enterPendingAutoEnd = silenceSM.evaluate(at: Self.at(555), snapshot: silentManual) {
            // re-triggers after 5m snooze expires
        } else {
            Issue.record("Expected silence path to re-trigger at t=555 after 5m snooze")
        }

        // [End Now] immediately finalizes countdown
        #expect(
            silenceSM.handleEvent(.userEndNow, at: Self.at(558))
                == .finalizeCall(reason: .deepSilence(appName: nil), effectiveEndedAt: Self.at(70))
        )

        // 2. OS-drop path snooze (Chrome call where output drops so OS path triggers, then user clicks Keep Listening)
        var osSM = CallEndStateMachine(
            origin: .autoDetected(familyKey: "com.google.Chrome", appName: "Chrome (Web Call)", isDedicated: false),
            startedAt: Self.at(0)
        )
        let droppedChrome = CallEndSignalSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(30),
            remoteSegmentCount: 4,
            totalSegmentCount: 5
        )
        #expect(osSM.evaluate(at: Self.at(40), snapshot: droppedChrome) == .none)
        if case .enterPendingAutoEnd = osSM.evaluate(at: Self.at(50), snapshot: droppedChrome) {
            // expected Path 1B
        } else {
            Issue.record("Expected OS-drop Path 1B at t=50")
        }

        // User clicks [Keep Listening] -> OS path snoozed while anyInput remains false (even 10 minutes later!)
        #expect(osSM.handleEvent(.userKeepListening, at: Self.at(52)) == .cancelPendingAutoEnd)
        for sec in stride(from: 60.0, through: 600.0, by: 30.0) {
            var ongoingWebinar = droppedChrome
            ongoingWebinar.trackedAnyOutput = true
            ongoingWebinar.lastRemoteSpeechAt = Self.at(sec - 2)
            #expect(osSM.evaluate(at: Self.at(sec), snapshot: ongoingWebinar) == .none)
        }

        // Once trackedAnyInput genuinely returns (false -> true), OS path re-arms!
        var inputReturned = droppedChrome
        inputReturned.trackedAnyInput = true
        inputReturned.trackedAnyOutput = true
        inputReturned.lastRemoteSpeechAt = Self.at(610)
        #expect(osSM.evaluate(at: Self.at(610), snapshot: inputReturned) == .none)

        // Subsequent drop triggers Path 1B cleanly again
        var droppedAgain = droppedChrome
        droppedAgain.lastRemoteSpeechAt = Self.at(610)
        #expect(osSM.evaluate(at: Self.at(620), snapshot: droppedAgain) == .none)
        if case .enterPendingAutoEnd(let pending) = osSM.evaluate(at: Self.at(630), snapshot: droppedAgain) {
            #expect(pending.reason == .osCallEnded(appName: "Chrome (Web Call)"))
        } else {
            Issue.record("Expected OS path to re-arm after trackedAnyInput returned true")
        }
    }

    @Test("Path 1B accelerates to 7s near calendar end or unilateral farewell; Path 2B & Path 3 auto-cancel on speech/RMS/camera")
    func path1BAccelerationPath2BAndAutoCancels() {
        // 1. Path 1B accelerates to 7s near scheduled calendar end
        var accelSM = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )
        let endingMeeting = CalendarMeetingTiming(
            startDate: Self.at(-25 * 60),
            endDate: Self.at(5 * 60), // at t=30..40, Δt is ~ -4.5m -> inside -5m...10m end window!
            isAllDay: false,
            hasExternalAttendees: true,
            hasVideoConferenceLink: true
        )
        let droppedNearEnd = CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(25),
            remoteSegmentCount: 2,
            totalSegmentCount: 4,
            calendarTiming: endingMeeting
        )
        #expect(accelSM.evaluate(at: Self.at(30), snapshot: droppedNearEnd) == .none)
        #expect(accelSM.evaluate(at: Self.at(36), snapshot: droppedNearEnd) == .none)
        if case .enterPendingAutoEnd(let pending) = accelSM.evaluate(at: Self.at(37), snapshot: droppedNearEnd) {
            #expect(pending.reason == .osCallEnded(appName: "Zoom"))
            #expect(pending.totalSeconds == 15)
        } else {
            Issue.record("Expected accelerated 7s Path 1B near calendar end")
        }

        // 2. Path 2B (unilateral remote farewell + 35s silence) and auto-cancel on substantive speech
        var p2bSM = CallEndStateMachine(origin: .manual, startedAt: Self.at(0))
        let uniSnap = CallEndSignalSnapshot(
            lastRemoteSpeechAt: Self.at(100),
            lastSubstantiveSpeechAt: Self.at(95),
            remoteSegmentCount: 2,
            totalSegmentCount: 3,
            farewellState: .unilateral(channel: .remoteSystem, at: Self.at(100))
        )
        #expect(p2bSM.evaluate(at: Self.at(100), snapshot: uniSnap) == .none)
        #expect(p2bSM.evaluate(at: Self.at(134), snapshot: uniSnap) == .none)
        if case .enterPendingAutoEnd(let pending) = p2bSM.evaluate(at: Self.at(135), snapshot: uniSnap) {
            #expect(pending.reason == .farewellSilence(appName: nil))
            #expect(pending.totalSeconds == 15)
        } else {
            Issue.record("Expected Path 2B at 35s post-unilateral farewell")
        }
        var resumedSnap = uniSnap
        resumedSnap.lastSubstantiveSpeechAt = Self.at(138)
        resumedSnap.farewellState = .none
        #expect(p2bSM.evaluate(at: Self.at(138), snapshot: resumedSnap) == .cancelPendingAutoEnd)

        // 3. Path 3A auto-cancels on sustained adaptive RMS (>1.5s) even without STT text
        var rmsCancelSM = CallEndStateMachine(origin: .manual, startedAt: Self.at(0))
        let quietManual = CallEndSignalSnapshot(
            lastLocalSpeechAt: Self.at(80),
            lastSubstantiveSpeechAt: Self.at(80),
            remoteSegmentCount: 0,
            totalSegmentCount: 3
        )
        #expect(rmsCancelSM.evaluate(at: Self.at(80), snapshot: quietManual) == .none)
        if case .enterPendingAutoEnd = rmsCancelSM.evaluate(at: Self.at(260), snapshot: quietManual) {
            // entered Path 3A
        } else {
            Issue.record("Expected Path 3A at t=260")
        }
        var rmsActiveSnap = quietManual
        rmsActiveSnap.remoteAdaptiveAudioActive = true
        // Brief 1.0s pulse does not cancel yet; 2.0s (>1.5s) sustained RMS cancels!
        _ = rmsCancelSM.evaluate(at: Self.at(261), snapshot: rmsActiveSnap)
        _ = rmsCancelSM.evaluate(at: Self.at(262), snapshot: rmsActiveSnap)
        #expect(rmsCancelSM.evaluate(at: Self.at(263), snapshot: rmsActiveSnap) == .cancelPendingAutoEnd)
    }
}
