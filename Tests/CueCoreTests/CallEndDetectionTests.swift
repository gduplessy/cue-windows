@preconcurrency import AVFoundation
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

        // Meet ends at t=50; YouTube starts immediately (!anyInput, anyOutput=true, continuous remote speech)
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

        // At t=50..67 (up to 17s), extended 18s debounce holds
        #expect(sm.evaluate(at: Self.at(50), snapshot: youtubeSnap(at: 50)) == .none)
        #expect(sm.evaluate(at: Self.at(60), snapshot: youtubeSnap(at: 60)) == .none) // would have been 10s
        #expect(sm.evaluate(at: Self.at(67), snapshot: youtubeSnap(at: 67)) == .none)

        // At t=68 (18s debounce reached) -> enters 15s countdown, effectiveEndedAt clamped <= suspectEnteredAt (t=50)!
        let entered = sm.evaluate(at: Self.at(68), snapshot: youtubeSnap(at: 68))
        if case .enterPendingAutoEnd(let pending) = entered {
            #expect(pending.reason == .osCallEnded(appName: "Chrome (Web Call)"))
            #expect(pending.totalSeconds == 15)
            #expect(pending.effectiveEndedAt <= Self.at(50))
        } else {
            Issue.record("Expected enterPendingAutoEnd at t=68, got \(entered)")
        }

        // Continued YouTube narration during countdown does NOT cancel Path 1B!
        let tick = sm.evaluate(at: Self.at(73), snapshot: youtubeSnap(at: 73))
        if case .updatePendingAutoEnd(let pending) = tick {
            #expect(pending.secondsRemaining == 10)
        } else {
            Issue.record("Expected updatePendingAutoEnd despite YouTube speech, got \(tick)")
        }

        // Finalizes at t=83
        let finalized = sm.evaluate(at: Self.at(83), snapshot: youtubeSnap(at: 83))
        if case .finalizeCall(let reason, let endedAt) = finalized {
            #expect(reason == .osCallEnded(appName: "Chrome (Web Call)"))
            #expect(endedAt <= Self.at(50))
        } else {
            Issue.record("Expected finalizeCall at t=83, got \(finalized)")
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
        #expect(reason.badgeLabel == "AUTO-SAVED · 3m silence")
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

    @Test("System sleep >15s finalizes immediately with clamped timestamp regardless of route-change ordering")
    func systemSleepWakeOrderingAndClamping() {
        // Case 1: didWake followed immediately by routeOrAudioConfigChanged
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
        #expect(sm1.evaluate(at: Self.at(100), snapshot: active) == .none)
        #expect(sm1.handleEvent(.systemWillSleep, at: Self.at(120)) == .none)

        let wake1 = sm1.handleEvent(.systemDidWake(sleepDuration: 90, trackedOSAbsentOnWake: true), at: Self.at(210))
        // min(sleepStartedAt=120, lastActivityAt=100) = 100
        #expect(wake1 == .finalizeCall(reason: .systemSleep, effectiveEndedAt: Self.at(100)))
        // Follow-up route change after finalize is ignored
        #expect(sm1.handleEvent(.routeOrAudioConfigChanged, at: Self.at(210.1)) == .none)

        // Case 2: routeOrAudioConfigChanged arrives right BEFORE didWake on wake -> didWake STILL finalizes!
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
        #expect(wake2 == .finalizeCall(reason: .systemSleep, effectiveEndedAt: Self.at(120)))

        // Case 3: Short sleep (<= 15s) does NOT finalize
        var sm3 = CallEndStateMachine(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0)
        )
        #expect(sm3.handleEvent(.systemWillSleep, at: Self.at(50)) == .none)
        #expect(sm3.handleEvent(.systemDidWake(sleepDuration: 10, trackedOSAbsentOnWake: true), at: Self.at(60)) == .none)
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

        // 2. OS-drop path snooze (listen-only Chrome call where anyInput stays false)
        var osSM = CallEndStateMachine(
            origin: .autoDetected(familyKey: "com.google.Chrome", appName: "Chrome (Web Call)", isDedicated: false),
            startedAt: Self.at(0)
        )
        let listenOnly = CallEndSignalSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: false,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: Self.at(30),
            remoteSegmentCount: 4,
            totalSegmentCount: 5
        )
        #expect(osSM.evaluate(at: Self.at(40), snapshot: listenOnly) == .none)
        if case .enterPendingAutoEnd = osSM.evaluate(at: Self.at(50), snapshot: listenOnly) {
            // expected Path 1B
        } else {
            Issue.record("Expected OS-drop Path 1B at t=50")
        }

        // User clicks [Keep Listening] -> OS path snoozed while anyInput remains false (even 10 minutes later!)
        #expect(osSM.handleEvent(.userKeepListening, at: Self.at(52)) == .cancelPendingAutoEnd)
        for sec in stride(from: 60.0, through: 600.0, by: 30.0) {
            var ongoingWebinar = listenOnly
            ongoingWebinar.lastRemoteSpeechAt = Self.at(sec - 2)
            #expect(osSM.evaluate(at: Self.at(sec), snapshot: ongoingWebinar) == .none)
        }

        // Once trackedAnyInput genuinely returns (false -> true), OS path re-arms!
        var inputReturned = listenOnly
        inputReturned.trackedAnyInput = true
        inputReturned.lastRemoteSpeechAt = Self.at(610)
        #expect(osSM.evaluate(at: Self.at(610), snapshot: inputReturned) == .none)

        // Subsequent drop triggers Path 1B cleanly again
        var droppedAgain = listenOnly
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

@Suite("CallEndMonitor & CallOrchestrator Soft-Pause / Resume Integration")
struct CallEndMonitorAndOrchestratorTests {

    private final class MutableClock: @unchecked Sendable {
        private let lock = NSLock()
        private var current: Date

        init(_ initial: Date) {
            self.current = initial
        }

        func now() -> Date {
            lock.lock()
            defer { lock.unlock() }
            return current
        }

        func set(_ date: Date) {
            lock.lock()
            current = date
            lock.unlock()
        }
    }

    private actor StubTranscriptionEngine: TranscriptionEngine {
        nonisolated let name = "Stub STT"
        var stopAllCount = 0

        func startChannel(
            _ channel: AudioChannel,
            audioStream: sending AsyncStream<AVAudioPCMBuffer>,
            onUpdate: @escaping @Sendable (TranscriptionUpdate) -> Void
        ) async throws {}

        func updateVocabulary(_ terms: [String]) async {}

        func stopAll() async {
            stopAllCount += 1
        }
    }

    private static let t0 = Date(timeIntervalSince1970: 1_760_000_000)

    private static func at(_ seconds: TimeInterval) -> Date {
        t0.addingTimeInterval(seconds)
    }

    @MainActor
    private func makeOrchestrator(
        clock: MutableClock,
        exportDir: String,
        autoEndCalls: Bool = true,
        wakeOSAbsentChecker: @escaping @Sendable (String, Bool) -> Bool = { _, _ in true }
    ) -> (orchestrator: CallOrchestrator, monitor: CallEndMonitor, defaults: UserDefaults, suiteName: String) {
        let suiteName = "com.cueapp.tests.autoend.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suiteName)!
        let store = SettingsStore(userDefaults: defaults)
        var settings = AppSettings.default
        settings.backendChoice = .codexOnly
        settings.codexCLIPath = "/usr/bin/true"
        settings.useOnDeviceExtractor = false
        settings.useAppleCalendar = false
        settings.autoEndCalls = autoEndCalls
        settings.exportDirectory = exportDir
        store.settings = settings

        let monitor = CallEndMonitor(
            tickIntervalSeconds: 60.0,
            nowProvider: { clock.now() },
            wakeOSAbsentChecker: wakeOSAbsentChecker
        )
        let orchestrator = CallOrchestrator(
            settingsStore: store,
            speechEngine: StubTranscriptionEngine(),
            callEndMonitor: monitor,
            nowProvider: { clock.now() }
        )
        return (orchestrator, monitor, defaults, suiteName)
    }

    @Test("CallEndMonitor opportunistically late-binds manual sessions after >=4s and ignores stale pre-bind snapshots")
    @MainActor
    func monitorOpportunisticLateBindingAndStaleSnapshotSafety() {
        let clock = MutableClock(Self.at(0))
        let monitor = CallEndMonitor(tickIntervalSeconds: 60.0, nowProvider: { clock.now() })

        var lateBoundFamilies: [String] = []
        var pendingEvents: [PendingAutoEnd?] = []
        monitor.onLateBoundFamily = { lateBoundFamilies.append($0) }
        monitor.onPendingAutoEndChanged = { pendingEvents.append($0) }

        monitor.start(origin: .manual, startedAt: Self.at(0), enabled: true)
        #expect(monitor.trackedFamilyKey == nil)

        let zoomDetected = DetectedCall(
            appName: "Zoom",
            bundleID: "us.zoom.xos",
            pid: 4242,
            cameraActive: false,
            micActive: true
        )
        let preBindSnap = ActiveCallMonitoringSnapshot(
            trackedFamilyKey: nil,
            trackedFamilyName: nil,
            trackedFamilyIsDedicated: false,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            otherActiveCall: zoomDetected,
            isCoreAudioError: false
        )

        // Poll 1 (t=65) & Poll 2 (t=67, 2s elapsed < 4s): not yet late-bound
        clock.set(Self.at(65))
        monitor.recordMonitoringSnapshot(preBindSnap)
        #expect(lateBoundFamilies.isEmpty)
        #expect(monitor.trackedFamilyKey == nil)

        clock.set(Self.at(67))
        monitor.recordMonitoringSnapshot(preBindSnap)
        #expect(lateBoundFamilies.isEmpty)

        // Poll 3 (t=69, 4s elapsed >= 4s): opportunistically late-binds to Zoom!
        clock.set(Self.at(69))
        monitor.recordMonitoringSnapshot(preBindSnap)
        #expect(lateBoundFamilies == ["us.zoom.xos"])
        #expect(monitor.trackedFamilyKey == "us.zoom.xos")

        // Stale in-flight pre-bind snapshot arriving right after late-bind must NOT trigger OS drop
        clock.set(Self.at(70))
        monitor.recordMonitoringSnapshot(preBindSnap)
        clock.set(Self.at(85))
        monitor.tick()
        #expect(monitor.pendingAutoEnd == nil)

        // Record speech at t=88, then Zoom drops cleanly at t=90 -> fast 10s Path 1B fires at t=100!
        monitor.recordAcceptedFinalSegment(
            TranscriptSegment(channel: .remoteSystem, text: "Great talking with you today.", timestamp: Self.at(88))
        )
        let droppedSnap = ActiveCallMonitoringSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            otherActiveCall: nil,
            isCoreAudioError: false
        )
        clock.set(Self.at(90))
        monitor.recordMonitoringSnapshot(droppedSnap)
        clock.set(Self.at(99))
        monitor.tick()
        #expect(monitor.pendingAutoEnd == nil)

        clock.set(Self.at(100))
        monitor.tick()
        #expect(monitor.pendingAutoEnd?.reason == .osCallEnded(appName: "Zoom"))
        #expect(monitor.pendingAutoEnd?.effectiveEndedAt == Self.at(88))
        #expect(pendingEvents.last??.secondsRemaining == 15)

        monitor.stop()
    }

    @Test("CallEndMonitor evaluates wake-before-route ordering and cancels countdown when disabled mid-call")
    @MainActor
    func monitorWakeBeforeRouteAndDynamicDisable() {
        // 1. didWake arrives BEFORE wake-induced route change -> finalizes immediately & ignores route change
        let clock1 = MutableClock(Self.at(0))
        let monitor1 = CallEndMonitor(
            tickIntervalSeconds: 60.0,
            nowProvider: { clock1.now() },
            wakeOSAbsentChecker: { familyKey, isDedicated in
                #expect(familyKey == "us.zoom.xos")
                #expect(isDedicated == true)
                return true
            }
        )
        var finalized1: [(CallEndReason, Date)] = []
        monitor1.onAutoFinalize = { finalized1.append(($0, $1)) }

        monitor1.start(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0),
            enabled: true
        )
        monitor1.recordAcceptedFinalSegment(
            TranscriptSegment(channel: .remoteSystem, text: "Let's finalize the roadmap.", timestamp: Self.at(95))
        )
        clock1.set(Self.at(100))
        monitor1.recordSystemWillSleep(at: Self.at(100))

        clock1.set(Self.at(190))
        monitor1.recordSystemDidWake(at: Self.at(190), sleepDuration: 90)
        // Follow-up route change from audio hardware re-enumeration is ignored after finalize
        monitor1.recordRouteOrConfigChange(at: Self.at(190.1))

        #expect(finalized1.count == 1)
        #expect(finalized1.first?.0 == .systemSleep)
        #expect(finalized1.first?.1 == Self.at(95))

        // 2. Route change arrives right BEFORE didWake -> didWake STILL finalizes immediately!
        let clock2 = MutableClock(Self.at(0))
        let monitor2 = CallEndMonitor(
            tickIntervalSeconds: 60.0,
            nowProvider: { clock2.now() },
            wakeOSAbsentChecker: { _, _ in true }
        )
        var finalized2: [(CallEndReason, Date)] = []
        monitor2.onAutoFinalize = { finalized2.append(($0, $1)) }

        monitor2.start(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0),
            enabled: true
        )
        monitor2.recordAcceptedFinalSegment(
            TranscriptSegment(channel: .localMic, text: "Sounds good.", timestamp: Self.at(110))
        )
        monitor2.recordSystemWillSleep(at: Self.at(120))
        monitor2.recordRouteOrConfigChange(at: Self.at(200.0))
        monitor2.recordSystemDidWake(at: Self.at(200.05), sleepDuration: 80)

        #expect(finalized2.count == 1)
        #expect(finalized2.first?.0 == .systemSleep)
        #expect(finalized2.first?.1 == Self.at(110))

        // 3. Disabling auto-end mid-countdown cancels pendingAutoEnd and suppresses finalize
        let clock3 = MutableClock(Self.at(0))
        let monitor3 = CallEndMonitor(tickIntervalSeconds: 60.0, nowProvider: { clock3.now() })
        var pending3: [PendingAutoEnd?] = []
        var finalized3 = 0
        monitor3.onPendingAutoEndChanged = { pending3.append($0) }
        monitor3.onAutoFinalize = { _, _ in finalized3 += 1 }

        monitor3.start(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0),
            enabled: true
        )
        let droppedZoom = ActiveCallMonitoringSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            otherActiveCall: nil,
            isCoreAudioError: false
        )
        clock3.set(Self.at(20))
        monitor3.recordMonitoringSnapshot(droppedZoom)
        clock3.set(Self.at(30))
        monitor3.tick()
        #expect(monitor3.pendingAutoEnd != nil)

        monitor3.setEnabled(false)
        #expect(monitor3.pendingAutoEnd == nil)
        #expect(pending3.last == .some(nil))

        // Advancing well past countdown expiry while disabled never finalizes
        clock3.set(Self.at(100))
        monitor3.tick()
        #expect(finalized3 == 0)
        monitor3.stop()
    }

    @Test("CallOrchestrator.handleTranscriptionUpdate ignores late callbacks whenever state != .active")
    @MainActor
    func orchestratorIgnoresLateTranscriptionCallbacksWhenNotActive() async {
        let tmpDir = NSTemporaryDirectory() + "cue-late-cb-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }
        let clock = MutableClock(Self.at(0))
        let setup = makeOrchestrator(clock: clock, exportDir: tmpDir)
        defer { setup.defaults.removePersistentDomain(forName: setup.suiteName) }
        let orchestrator = setup.orchestrator

        for nonActiveState in [CallSessionState.idle, .starting, .finishing] {
            orchestrator.state = nonActiveState
            orchestrator.handleTranscriptionUpdate(
                TranscriptionUpdate(channel: .remoteSystem, text: "Late final segment", isFinal: true, timestamp: Self.at(5))
            )
            orchestrator.handleTranscriptionUpdate(
                TranscriptionUpdate(channel: .localMic, text: "Late volatile", isFinal: false, timestamp: Self.at(6))
            )
            #expect(orchestrator.transcript.isEmpty)
            #expect(orchestrator.volatileLocalText.isEmpty)
            #expect(orchestrator.volatileRemoteText.isEmpty)
            #expect(await orchestrator.contextStore.allSegments().isEmpty)
        }
    }

    @Test("CallOrchestrator soft-pause stages segments & echo removals, gates LLM dispatch, and flushes with 0 lost words on Keep Listening")
    @MainActor
    func orchestratorSoftPauseStagingAndKeepListeningFlush() async {
        let tmpDir = NSTemporaryDirectory() + "cue-softpause-flush-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }
        let clock = MutableClock(Self.at(0))
        let setup = makeOrchestrator(clock: clock, exportDir: tmpDir)
        defer { setup.defaults.removePersistentDomain(forName: setup.suiteName) }
        let orchestrator = setup.orchestrator
        let monitor = setup.monitor

        var observedPendingEvents: [PendingAutoEnd?] = []
        orchestrator.onPendingAutoEndChanged = { observedPendingEvents.append($0) }

        await orchestrator.startSession(
            callLabel: "Zoom",
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            enableAudioCapture: false
        )
        #expect(orchestrator.trackedFamilyKey == "us.zoom.xos")

        // Commit an initial remote segment and a local mic echo of a remote sentence
        clock.set(Self.at(20))
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(channel: .remoteSystem, text: "Let's review Q4 launch dates.", isFinal: true, timestamp: Self.at(20))
        )
        clock.set(Self.at(25))
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(channel: .localMic, text: "Can we push the Q4 launch date to November?", isFinal: true, timestamp: Self.at(25))
        )
        // Yield briefly so the contextStore Tasks commit the initial two segments
        try? await Task.sleep(nanoseconds: 50_000_000)
        #expect(orchestrator.transcript.count == 2)
        let committedEchoID = orchestrator.transcript[1].id

        // Trigger Path 1B soft-pause countdown (drop at t=26, enter countdown at t=36)
        let droppedZoom = ActiveCallMonitoringSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            otherActiveCall: nil,
            isCoreAudioError: false
        )
        clock.set(Self.at(26))
        orchestrator.handleCallMonitoringSnapshot(droppedZoom)
        clock.set(Self.at(36))
        monitor.tick()

        #expect(orchestrator.state == .active)
        #expect(orchestrator.pendingAutoEnd?.reason == .osCallEnded(appName: "Zoom"))
        #expect(orchestrator.debounceTask == nil)

        // Verify research dispatch & debounce are paused during soft-pause
        orchestrator.dispatchResearchWorker(query: "Q4 launch date", reason: "Should be gated")
        #expect(orchestrator.activeResearchTasks.isEmpty)

        // Incoming clean remote echo-replacement (within 4.5s echo window of t=25) + fresh speech during countdown
        // are staged in pendingGraceSegments / pendingGraceEchoRemovals without mutating committed transcript yet!
        clock.set(Self.at(28))
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(
                channel: .remoteSystem,
                text: "Can we push the Q4 launch date to November?",
                isFinal: true,
                timestamp: Self.at(28)
            )
        )
        clock.set(Self.at(37))
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(
                channel: .localMic,
                text: "Wait, I still have one more question about pricing.",
                isFinal: true,
                timestamp: Self.at(37)
            )
        )

        #expect(orchestrator.transcript.count == 2) // committed transcript untouched while pending
        #expect(orchestrator.pendingGraceEchoRemovals.contains(committedEchoID))
        #expect(orchestrator.pendingGraceSegments.count == 2)

        // User clicks [Keep Listening] -> flushes grace buffer & applies echo removal with 0 lost words!
        orchestrator.keepListening()
        try? await Task.sleep(nanoseconds: 50_000_000)

        #expect(orchestrator.pendingAutoEnd == nil)
        #expect(orchestrator.pendingGraceSegments.isEmpty)
        #expect(orchestrator.pendingGraceEchoRemovals.isEmpty)
        #expect(observedPendingEvents.last == .some(nil))

        // Echo segment removed, 2 staged segments flushed -> total 3 clean segments in both transcript & contextStore
        #expect(orchestrator.transcript.count == 3)
        #expect(!orchestrator.transcript.contains { $0.id == committedEchoID })
        #expect(orchestrator.transcript[1].channel == .remoteSystem)
        #expect(orchestrator.transcript[2].text == "Wait, I still have one more question about pricing.")

        let storedSegments = await orchestrator.contextStore.allSegments()
        #expect(storedSegments.count == 3)
        #expect(!storedSegments.contains { $0.id == committedEchoID })
        #expect(storedSegments.last?.text == "Wait, I still have one more question about pricing.")

        await orchestrator.stopSessionAndExport()
        #expect(orchestrator.state == .idle)
    }

    @Test("CallOrchestrator auto-finalize discards grace noise, clamps endedAt, and populates autoEndReasonLabel")
    @MainActor
    func orchestratorAutoFinalizeDiscardsNoiseAndClampsTimestamp() async throws {
        let tmpDir = NSTemporaryDirectory() + "cue-autofinalize-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }
        let clock = MutableClock(Self.at(0))
        let setup = makeOrchestrator(clock: clock, exportDir: tmpDir)
        defer { setup.defaults.removePersistentDomain(forName: setup.suiteName) }
        let orchestrator = setup.orchestrator
        let monitor = setup.monitor

        await orchestrator.startSession(
            callLabel: "Zoom",
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            enableAudioCapture: false
        )

        // Last real call speech at t=25
        clock.set(Self.at(25))
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(channel: .remoteSystem, text: "Thanks everyone, see you Monday!", isFinal: true, timestamp: Self.at(25))
        )
        try? await Task.sleep(nanoseconds: 50_000_000)

        // Zoom drops at t=30 -> enters countdown at t=40 with effectiveEndedAt = t=25
        let droppedZoom = ActiveCallMonitoringSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            otherActiveCall: nil,
            isCoreAudioError: false
        )
        clock.set(Self.at(30))
        orchestrator.handleCallMonitoringSnapshot(droppedZoom)
        clock.set(Self.at(40))
        monitor.tick()
        #expect(orchestrator.pendingAutoEnd?.effectiveEndedAt == Self.at(25))

        // Post-hangup YouTube/room noise arrives during countdown at t=43 -> staged only
        clock.set(Self.at(43))
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(channel: .remoteSystem, text: "Hey guys welcome back to my YouTube channel!", isFinal: true, timestamp: Self.at(43))
        )
        #expect(orchestrator.pendingGraceSegments.count == 1)
        #expect(orchestrator.transcript.count == 1)

        // Confirm auto-end now -> discards post-hangup noise and clamps endedAt to t=25!
        clock.set(Self.at(44))
        await orchestrator.confirmAutoEndNow()

        #expect(orchestrator.state == .idle)
        #expect(orchestrator.pendingAutoEnd == nil)
        #expect(orchestrator.pendingGraceSegments.isEmpty)
        #expect(orchestrator.transcript.count == 1)
        #expect(!orchestrator.transcript.contains { $0.text.contains("YouTube") })

        let report = try #require(orchestrator.lastReport)
        #expect(report.endedAt == Self.at(25))
        #expect(report.autoEndReasonLabel == "AUTO-SAVED · Zoom ended")

        let exportedMarkdown = try String(contentsOfFile: report.markdownPath, encoding: .utf8)
        #expect(exportedMarkdown.contains("Thanks everyone, see you Monday!"))
        #expect(!exportedMarkdown.contains("YouTube"))
    }

    @Test("CallOrchestrator.resumeLastSession preserves state, forces persistent coach re-seed after prewarm, respects 15m TTL, and overwrites existingPath")
    @MainActor
    func orchestratorResumePreservesStateReseedsCoachAndOverwritesMarkdown() async throws {
        let tmpDir = NSTemporaryDirectory() + "cue-resume-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }
        let clock = MutableClock(Self.at(0))
        let setup = makeOrchestrator(clock: clock, exportDir: tmpDir)
        defer { setup.defaults.removePersistentDomain(forName: setup.suiteName) }
        let orchestrator = setup.orchestrator

        await orchestrator.startSession(
            callLabel: "Northwind Review",
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            enableAudioCapture: false
        )

        let calendarMeeting = CalendarMeetingContext(
            title: "Northwind Quarterly Review",
            calendarName: "Work",
            startDate: Self.at(0),
            endDate: Self.at(30 * 60),
            attendees: [CalendarAttendee(name: "Jordan Rivera", email: "jordan@northwind.io", isCurrentUser: false)],
            hasVideoConferenceLink: true
        )
        orchestrator.activeCalendarMeeting = calendarMeeting

        let dossier = CallDossier(
            meetingTitle: "Northwind Quarterly Review",
            attendees: ["Jordan Rivera"],
            summary: "Reviewing Q4 enterprise rollout",
            keyFacts: ["Target launch is October 15"]
        )
        orchestrator.dossier = dossier
        await orchestrator.contextStore.setDossier(dossier)

        let docLink = CardLink(label: "Rollout Spec", urlString: "https://docs.google.com/document/d/spec/edit", kind: .googleDoc)
        orchestrator.referencedLinks = [docLink]
        _ = await orchestrator.contextStore.registerLinks([docLink])

        let savedTip = TipCard(kind: .research, title: "Northwind Contract", bullets: ["Annual renewal in Q4"], priority: .high)
        orchestrator.insertTip(savedTip)

        clock.set(Self.at(30))
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(channel: .remoteSystem, text: "Before pause: let's confirm the October 15 launch.", isFinal: true, timestamp: Self.at(30))
        )
        try? await Task.sleep(nanoseconds: 50_000_000)

        // Simulate persistent coach already having received dossier & links before premature stop
        let initialPeek = await orchestrator.contextStore.peekDeltaContextForPersistentCoach()
        #expect(initialPeek.text.contains("Northwind Quarterly Review"))
        await orchestrator.contextStore.commitPersistentCoachCursor(initialPeek.snapshot)
        #expect(await orchestrator.contextStore.peekDeltaContextForPersistentCoach().text.isEmpty)

        // Premature stop at t=60
        clock.set(Self.at(60))
        await orchestrator.stopSessionAndExport(effectiveEndedAt: Self.at(30), autoEndReason: .osCallEnded(appName: "Zoom"))
        #expect(orchestrator.state == .idle)

        let firstReport = try #require(orchestrator.lastReport)
        let firstPath = firstReport.markdownPath
        #expect(orchestrator.canResumeLastSession == true)

        // 15-minute TTL check: >15m past resumableEndedAt disables resume; back inside TTL re-enables
        clock.set(Self.at(60 + 16 * 60))
        #expect(orchestrator.canResumeLastSession == false)
        clock.set(Self.at(60 + 2 * 60))
        #expect(orchestrator.canResumeLastSession == true)

        // Resume session!
        await orchestrator.resumeLastSession()
        #expect(orchestrator.state == .active)
        #expect(orchestrator.lastReport == nil)
        #expect(orchestrator.startedAt == Self.at(0))
        #expect(orchestrator.activeCallName == "Northwind Review")
        #expect(orchestrator.dossier == dossier)
        #expect(orchestrator.tips.contains { $0.id == savedTip.id })
        #expect(orchestrator.referencedLinks == [docLink])
        #expect(orchestrator.activeCalendarMeeting == calendarMeeting)
        #expect(orchestrator.transcript.count == 1)
        #expect(orchestrator.sessionOrigin == .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true))

        // CRITICAL VERIFICATION: Even if `prewarm()` already started the subprocess (`needsFreshFromProcess == false`),
        // `forceCoachContextReseed == true` guarantees full dossier/links AND recent transcript tail are re-seeded!
        #expect(orchestrator.forceCoachContextReseed == true)
        let existingTail = await orchestrator.contextStore.allSegments()
        let prepared = await orchestrator.preparePersistentCoachContextUpdate(
            needsFreshFromProcess: false,
            genBefore: 1,
            tail: existingTail
        )
        #expect(prepared.needsFresh == true)
        #expect(prepared.newContextUpdates.contains("Northwind Quarterly Review"))
        #expect(prepared.newContextUpdates.contains("Rollout Spec"))
        #expect(prepared.newContextUpdates.contains("## Recent Transcript"))
        #expect(prepared.newContextUpdates.contains("Before pause: let's confirm the October 15 launch."))

        // Speak after resume and stop cleanly -> MUST overwrite `firstPath` instead of creating `(2).md`!
        clock.set(Self.at(210))
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(channel: .localMic, text: "After resume: yes, October 15 is locked in.", isFinal: true, timestamp: Self.at(210))
        )
        try? await Task.sleep(nanoseconds: 50_000_000)

        clock.set(Self.at(220))
        await orchestrator.stopSessionAndExport()
        #expect(orchestrator.state == .idle)

        let secondReport = try #require(orchestrator.lastReport)
        #expect(secondReport.markdownPath == firstPath)
        #expect(secondReport.startedAt == Self.at(0))

        let mdFiles = try FileManager.default.contentsOfDirectory(atPath: tmpDir).filter { $0.hasSuffix(".md") }
        #expect(mdFiles.count == 1)

        let finalMarkdown = try String(contentsOfFile: firstPath, encoding: .utf8)
        #expect(finalMarkdown.contains("Before pause: let's confirm the October 15 launch."))
        #expect(finalMarkdown.contains("After resume: yes, October 15 is locked in."))

        // Synced report or clearSession disables resume
        orchestrator.lastReport?.syncedWithAgent = true
        #expect(orchestrator.canResumeLastSession == false)
        orchestrator.lastReport?.syncedWithAgent = false
        #expect(orchestrator.canResumeLastSession == true)
        orchestrator.clearSession()
        #expect(orchestrator.canResumeLastSession == false)
        #expect(orchestrator.activeCalendarMeeting == nil)
    }

    @Test("CallEndMonitor.recordTrackedAppTerminated clears stale OS presence so ticks and audio callbacks do not auto-cancel countdown")
    @MainActor
    func monitorTrackedAppTerminatedSurvivesTicksAndAudioLevels() {
        let clock = MutableClock(Self.at(0))
        let monitor = CallEndMonitor(tickIntervalSeconds: 60, nowProvider: { clock.now() })
        var pendingUpdates: [PendingAutoEnd?] = []
        var finalized: (reason: CallEndReason, endedAt: Date)?
        monitor.onPendingAutoEndChanged = { pendingUpdates.append($0) }
        monitor.onAutoFinalize = { reason, endedAt in finalized = (reason, endedAt) }

        monitor.start(
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            startedAt: Self.at(0),
            enabled: true
        )

        // Active Zoom snapshot sets cached trackedAnyInput = true
        let activeZoom = ActiveCallMonitoringSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: true,
            otherActiveCall: nil,
            isCoreAudioError: false
        )
        clock.set(Self.at(20))
        monitor.recordMonitoringSnapshot(activeZoom)

        // User quits Zoom (Cmd+Q) before any dropped CoreAudio poll arrives
        clock.set(Self.at(25))
        monitor.recordTrackedAppTerminated(familyKey: "us.zoom.xos", at: Self.at(25))
        #expect(monitor.pendingAutoEnd?.reason == CallEndReason.appTerminated(appName: "Zoom"))
        #expect(monitor.pendingAutoEnd?.secondsRemaining == 10)

        // Immediate ticks + audio level bursts before the next CoreAudio poll MUST NOT auto-cancel!
        for second in 26...34 {
            clock.set(Self.at(TimeInterval(second)))
            monitor.recordAudioLevel(channel: .localMic, level: 0.4, at: Self.at(TimeInterval(second)))
            monitor.tick()
            #expect(monitor.pendingAutoEnd?.reason == CallEndReason.appTerminated(appName: "Zoom"))
        }

        // At t=35 (10s countdown elapsed), finalizes cleanly with .appTerminated
        clock.set(Self.at(35))
        monitor.tick()
        #expect(finalized?.reason == CallEndReason.appTerminated(appName: "Zoom"))
        #expect(!pendingUpdates.contains(where: { $0 == nil }))
    }

    @Test("CallDetector discards in-flight pre-quit poll snapshot when tracked app terminates mid-poll")
    @MainActor
    func detectorDiscardsStaleInFlightPollOnAppTermination() async {
        actor GatedInspector: AudioProcessInspecting {
            private var startedContinuation: CheckedContinuation<Void, Never>?
            private var releaseContinuation: CheckedContinuation<Void, Never>?
            private var didStart = false
            private var didRelease = false

            func waitUntilCaptureStarted() async {
                if didStart { return }
                await withCheckedContinuation { cont in
                    startedContinuation = cont
                }
            }

            func releaseCapture() {
                didRelease = true
                let cont = releaseContinuation
                releaseContinuation = nil
                cont?.resume()
            }

            func captureSnapshot() async -> AudioInspectionSnapshot {
                didStart = true
                let startCont = startedContinuation
                startedContinuation = nil
                startCont?.resume()

                if !didRelease {
                    await withCheckedContinuation { cont in
                        releaseContinuation = cont
                    }
                }

                return AudioInspectionSnapshot(
                    processes: [
                        AudioProcessSnapshot(pid: 99, bundleID: "us.zoom.xos", isRunningInput: true, isRunningOutput: true)
                    ],
                    cameraHot: true
                )
            }
        }

        let inspector = GatedInspector()
        let detector = CallDetector(inspector: inspector, pollIntervalSeconds: 60)
        detector.setMode(.activeMonitoring(trackedFamilyKey: "us.zoom.xos"))

        var receivedSnapshots: [ActiveCallMonitoringSnapshot] = []
        var terminatedFamilies: [String] = []
        detector.onMonitoringSnapshot = { receivedSnapshots.append($0) }
        detector.onTrackedAppTerminated = { terminatedFamilies.append($0) }

        let pollTask = Task { @MainActor in
            await detector.pollOnce()
        }
        await inspector.waitUntilCaptureStarted()

        // App quits while pollOnce() is awaiting CoreAudio capture
        detector.handleApplicationTerminated(bundleIdentifier: "us.zoom.xos")
        await inspector.releaseCapture()
        await pollTask.value

        #expect(terminatedFamilies == ["us.zoom.xos"])
        #expect(receivedSnapshots.isEmpty)
    }

    @Test("CallOrchestrator preserves clamped endedAt and autoEndReason if manual stop races with queued auto-finalize")
    @MainActor
    func orchestratorPreservesClampedFinalizeOnManualStopRace() async throws {
        let tmpDir = NSTemporaryDirectory() + "cue-race-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }
        let clock = MutableClock(Self.at(0))
        let setup = makeOrchestrator(clock: clock, exportDir: tmpDir)
        defer { setup.defaults.removePersistentDomain(forName: setup.suiteName) }
        let orchestrator = setup.orchestrator
        let monitor = setup.monitor

        await orchestrator.startSession(
            callLabel: "Zoom",
            origin: .autoDetected(familyKey: "us.zoom.xos", appName: "Zoom", isDedicated: true),
            enableAudioCapture: false
        )

        clock.set(Self.at(20))
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(channel: .remoteSystem, text: "Great call, bye everyone!", isFinal: true, timestamp: Self.at(20))
        )
        try? await Task.sleep(nanoseconds: 50_000_000)

        // Trigger instant app-quit countdown and let countdown expire -> queues onAutoFinalize Task
        clock.set(Self.at(25))
        orchestrator.handleTrackedAppTerminated("us.zoom.xos")
        clock.set(Self.at(35))
        monitor.tick()
        #expect(orchestrator.isPendingAutoFinalize == true)

        // Simulate user clicking manual End BEFORE the queued auto-finalize Task runs
        clock.set(Self.at(40))
        await orchestrator.stopSessionAndExport()
        #expect(orchestrator.state == .idle)

        let report = try #require(orchestrator.lastReport)
        #expect(report.endedAt == Self.at(20))
        #expect(report.autoEndReasonLabel == "AUTO-SAVED · Zoom closed")
    }
}
