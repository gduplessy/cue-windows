@preconcurrency import AVFoundation
import Foundation
import Testing
@testable import CueCore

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

    @Test("CallEndMonitor evaluates wake-before-route ordering with reversible 10s countdown and cancels countdown when disabled mid-call")
    @MainActor
    func monitorWakeBeforeRouteAndDynamicDisable() {
        // 1. didWake arrives BEFORE wake-induced route change -> enters 10s countdown, ignores route churn, finalizes at +10s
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
        #expect(monitor1.pendingAutoEnd?.reason == CallEndReason.systemSleep)
        #expect(monitor1.pendingAutoEnd?.effectiveEndedAt == Self.at(95))
        // Follow-up route change from audio hardware re-enumeration does NOT cancel post-sleep countdown
        monitor1.recordRouteOrConfigChange(at: Self.at(190.1))
        #expect(monitor1.pendingAutoEnd?.reason == CallEndReason.systemSleep)

        clock1.set(Self.at(200))
        monitor1.tick()
        #expect(finalized1.count == 1)
        #expect(finalized1.first?.0 == .systemSleep)
        #expect(finalized1.first?.1 == Self.at(95))

        // 2. Route change arrives right BEFORE didWake -> didWake STILL enters 10s countdown and finalizes at +10s!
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
        #expect(monitor2.pendingAutoEnd?.reason == CallEndReason.systemSleep)
        #expect(monitor2.pendingAutoEnd?.effectiveEndedAt == Self.at(110))

        clock2.set(Self.at(210.1))
        monitor2.tick()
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

    @Test("CallOrchestrator auto-finalize prunes post-hangup segments committed during pre-countdown debounce from transcript and contextStore")
    @MainActor
    func orchestratorPrunesPostHangupDebounceSegmentsBeforeExport() async throws {
        let tmpDir = NSTemporaryDirectory() + "cue-prune-debounce-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: tmpDir) }
        let clock = MutableClock(Self.at(0))
        let setup = makeOrchestrator(clock: clock, exportDir: tmpDir)
        defer { setup.defaults.removePersistentDomain(forName: setup.suiteName) }
        let orchestrator = setup.orchestrator
        let monitor = setup.monitor

        await orchestrator.startSession(
            callLabel: "Chrome (Web Call)",
            origin: .autoDetected(familyKey: "com.google.Chrome", appName: "Chrome (Web Call)", isDedicated: false),
            enableAudioCapture: false
        )

        // Real call speech at t=25
        clock.set(Self.at(25))
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(channel: .remoteSystem, text: "Sounds great, talk next week!", isFinal: true, timestamp: Self.at(25))
        )
        try? await Task.sleep(nanoseconds: 50_000_000)

        // Meet ends at t=30 (both input & output drop), starting debounce with effectiveEndedAt = t=25
        let meetDropped = ActiveCallMonitoringSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            otherActiveCall: nil,
            isCoreAudioError: false
        )
        clock.set(Self.at(30))
        orchestrator.handleCallMonitoringSnapshot(meetDropped)

        // YouTube starts playing at t=33 DURING the 10-18s pre-countdown debounce window!
        // Because `pendingAutoEnd` is still nil, this segment is committed to `transcript` & `contextStore`.
        let youtubePlaying = ActiveCallMonitoringSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: false,
            trackedAnyOutput: true,
            cameraHot: false,
            otherActiveCall: nil,
            isCoreAudioError: false
        )
        clock.set(Self.at(33))
        orchestrator.handleCallMonitoringSnapshot(youtubePlaying)
        orchestrator.handleTranscriptionUpdate(
            TranscriptionUpdate(channel: .remoteSystem, text: "Sponsor segment from a YouTube video during debounce!", isFinal: true, timestamp: Self.at(33))
        )
        try? await Task.sleep(nanoseconds: 50_000_000)
        #expect(orchestrator.transcript.count == 2)

        // Debounce finishes at t=48 -> enters countdown clamped to t=25
        clock.set(Self.at(48))
        monitor.tick()
        #expect(orchestrator.pendingAutoEnd?.effectiveEndedAt == Self.at(25))

        // Finalize -> MUST prune the t=33 YouTube segment from BOTH transcript and contextStore/Markdown!
        clock.set(Self.at(49))
        await orchestrator.confirmAutoEndNow()
        #expect(orchestrator.state == .idle)
        #expect(orchestrator.transcript.count == 1)
        #expect(!orchestrator.transcript.contains { $0.text.contains("YouTube") })

        let stored = await orchestrator.contextStore.allSegments()
        #expect(stored.count == 1)
        #expect(!stored.contains { $0.text.contains("YouTube") })

        let report = try #require(orchestrator.lastReport)
        #expect(report.endedAt == Self.at(25))
        let markdown = try String(contentsOfFile: report.markdownPath, encoding: .utf8)
        #expect(markdown.contains("Sounds great, talk next week!"))
        #expect(!markdown.contains("YouTube"))
    }
}
