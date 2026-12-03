@preconcurrency import AVFoundation
import CoreAudio
import Foundation
import Testing
@testable import CueCore

@Suite("Audio RingBuffer, TranscriptCleaner & CallDetector")
struct AudioAndDetectorTests {

    @Test("LockFreeAudioRingBuffer handles wrap-around without corruption")
    func ringBufferWrapAround() {
        let rb = LockFreeAudioRingBuffer(minimumCapacity: 1024)
        let first: [Float] = (0..<700).map { Float($0) }
        let written1 = first.withUnsafeBufferPointer { rb.write($0.baseAddress!, count: $0.count) }
        #expect(written1 == 700)
        #expect(rb.availableToRead == 700)

        var out1 = [Float](repeating: -1, count: 500)
        let read1 = out1.withUnsafeMutableBufferPointer { rb.read(into: $0.baseAddress!, maxCount: 500) }
        #expect(read1 == 500)
        #expect(out1[0] == 0)
        #expect(out1[499] == 499)

        let second: [Float] = (1000..<1600).map { Float($0) }
        let written2 = second.withUnsafeBufferPointer { rb.write($0.baseAddress!, count: $0.count) }
        #expect(written2 == 600)
        #expect(rb.availableToRead == 800)

        var out2 = [Float](repeating: -1, count: 800)
        let read2 = out2.withUnsafeMutableBufferPointer { rb.read(into: $0.baseAddress!, maxCount: 800) }
        #expect(read2 == 800)
        #expect(out2[0] == 500)
        #expect(out2[199] == 699)
        #expect(out2[200] == 1000)
        #expect(out2[799] == 1599)
    }

    @Test("LockFreeAudioRingBuffer clamps capacity, drops overflow cleanly, and supports reset()")
    func ringBufferCapacityOverflowAndReset() {
        let tiny = LockFreeAudioRingBuffer(minimumCapacity: 0)
        #expect(tiny.capacity == LockFreeAudioRingBuffer.minCapacity)
        #expect(tiny.availableToRead == 0)
        #expect(tiny.availableToWrite == LockFreeAudioRingBuffer.minCapacity)

        let negative = LockFreeAudioRingBuffer(minimumCapacity: -256)
        #expect(negative.capacity == LockFreeAudioRingBuffer.minCapacity)

        let rounded = LockFreeAudioRingBuffer(minimumCapacity: 1025)
        #expect(rounded.capacity == 2048)

        // Overflow writes drop samples past capacity without corrupting buffered data
        let oversized: [Float] = (0..<(tiny.capacity + 250)).map { Float($0) }
        let written = oversized.withUnsafeBufferPointer { tiny.write($0.baseAddress!, count: $0.count) }
        #expect(written == tiny.capacity)
        #expect(tiny.availableToRead == tiny.capacity)
        #expect(tiny.availableToWrite == 0)

        let extra: [Float] = [99, 100]
        let extraWritten = extra.withUnsafeBufferPointer { tiny.write($0.baseAddress!, count: $0.count) }
        #expect(extraWritten == 0)

        // Read a partial slice, verify order, then reset()
        var slice = [Float](repeating: -1, count: 200)
        let readSlice = slice.withUnsafeMutableBufferPointer { tiny.read(into: $0.baseAddress!, maxCount: 200) }
        #expect(readSlice == 200)
        #expect(slice.first == 0)
        #expect(slice.last == 199)
        #expect(tiny.availableToRead == tiny.capacity - 200)
        #expect(tiny.availableToWrite == 200)

        tiny.reset()
        #expect(tiny.availableToRead == 0)
        #expect(tiny.availableToWrite == tiny.capacity)

        var emptyOut = [Float](repeating: -1, count: 16)
        let readAfterReset = emptyOut.withUnsafeMutableBufferPointer { tiny.read(into: $0.baseAddress!, maxCount: 16) }
        #expect(readAfterReset == 0)

        // Buffer remains fully usable after reset()
        let fresh: [Float] = (1...32).map { Float($0) * 2 }
        let writtenFresh = fresh.withUnsafeBufferPointer { tiny.write($0.baseAddress!, count: $0.count) }
        #expect(writtenFresh == 32)
        var freshOut = [Float](repeating: 0, count: 32)
        let readFresh = freshOut.withUnsafeMutableBufferPointer { tiny.read(into: $0.baseAddress!, maxCount: 32) }
        #expect(readFresh == 32)
        #expect(freshOut == fresh)
    }

    @Test("TranscriptCleaner suppresses punctuation noise, tail repeats, and cross-channel speaker echo")
    func transcriptCleanerBehavior() {
        let now = Date()

        let dot = TranscriptSegment(channel: .localMic, text: ".", timestamp: now)
        #expect(TranscriptCleaner.evaluate(incoming: dot, recentHistory: []) == .drop(reason: "empty_or_punctuation"))

        let orig = TranscriptSegment(channel: .localMic, text: "Yeah, but it was good.", timestamp: now)
        let tail = TranscriptSegment(channel: .localMic, text: "It was good.", timestamp: now.addingTimeInterval(0.4))
        #expect(TranscriptCleaner.evaluate(incoming: tail, recentHistory: [orig]) == .drop(reason: "same_channel_tail_repeat"))

        let remote1 = TranscriptSegment(channel: .remoteSystem, text: "Oh my god, that's so cool.", timestamp: now)
        let micEcho = TranscriptSegment(channel: .localMic, text: "Oh my god, that's so cool.", timestamp: now.addingTimeInterval(0.3))
        #expect(TranscriptCleaner.evaluate(incoming: micEcho, recentHistory: [remote1]) == .drop(reason: "mic_echo_of_remote"))

        let earlyMic = TranscriptSegment(channel: .localMic, text: "Okay, so well, well.", timestamp: now)
        let cleanRemote = TranscriptSegment(channel: .remoteSystem, text: "Okay, so it went well.", timestamp: now.addingTimeInterval(0.2))
        #expect(
            TranscriptCleaner.evaluate(incoming: cleanRemote, recentHistory: [earlyMic])
                == .acceptAndRemoveEcho(echoSegmentID: earlyMic.id)
        )
    }

    @Test("TranscriptCleaner normalizes Unicode combining marks, handles non-Latin text, and respects echo windows")
    func transcriptCleanerUnicodeAndEchoEdgeCases() {
        let now = Date()

        // Decomposed NFD ("e" + combining acute) normalizes identically to precomposed NFC ("é")
        let decomposed = "Let's review the re\u{0301}sume\u{0301} at the cafe\u{0301}!"
        let precomposed = "Let's review the résumé at the café."
        #expect(TranscriptCleaner.normalizedTokens(decomposed) == TranscriptCleaner.normalizedTokens(precomposed))
        #expect(TranscriptCleaner.normalizedTokens(decomposed).contains("café"))

        // Cross-channel echo detection matches across NFC/NFD Unicode representations
        let remoteNFC = TranscriptSegment(channel: .remoteSystem, text: precomposed, timestamp: now)
        let localNFD = TranscriptSegment(channel: .localMic, text: decomposed, timestamp: now.addingTimeInterval(0.5))
        #expect(
            TranscriptCleaner.evaluate(incoming: localNFD, recentHistory: [remoteNFC])
                == .drop(reason: "mic_echo_of_remote")
        )

        // Same text outside echoWindowSeconds is accepted as intentional repetition
        let laterLocal = TranscriptSegment(channel: .localMic, text: decomposed, timestamp: now.addingTimeInterval(10.0))
        #expect(TranscriptCleaner.evaluate(incoming: laterLocal, recentHistory: [remoteNFC]) == .accept)

        // Punctuation/symbol-only Unicode strings are dropped as noise
        let punctuationOnly = TranscriptSegment(channel: .localMic, text: "— … !? \"\"", timestamp: now)
        #expect(TranscriptCleaner.evaluate(incoming: punctuationOnly, recentHistory: []) == .drop(reason: "empty_or_punctuation"))

        // Non-Latin / CJK utterances tokenize cleanly and are accepted
        let cjk = TranscriptSegment(channel: .remoteSystem, text: "来週の会議を確認しましょう。", timestamp: now)
        #expect(!TranscriptCleaner.normalizedTokens(cjk.text).isEmpty)
        #expect(TranscriptCleaner.evaluate(incoming: cjk, recentHistory: []) == .accept)

        // Short 1-word non-matching utterances must not trigger false echo suppression
        #expect(TranscriptCleaner.isLikelyEcho(["yes"], ["no"]) == false)
        #expect(TranscriptCleaner.isLikelyEcho(["exactly"], ["exactly"]) == true)
    }

    @Test("TranscriptCleaner catches asymmetric partial-sentence echoes, cleans multiple fragments retroactively, and avoids false positives")
    func transcriptCleanerAsymmetricAndMultiFragmentEchoes() {
        let now = Date()

        // 34-word remoteSystem utterance (~30 unique tokens)
        let longRemoteText =
            "When we rolled out CloudDB across the European enterprise cluster last quarter, our engineering team saw ninety nine percent uptime during peak traffic while keeping median query latency under twelve milliseconds for every regional customer."

        // 1. Asymmetric partial-sentence echo: 7-word localMic fragment inside a 30+ word remoteSystem sentence arriving 3.8s later
        let earlyFragment = TranscriptSegment(
            channel: .localMic,
            text: "engineering team saw ninety nine percent uptime",
            timestamp: now
        )
        let remoteLater = TranscriptSegment(
            channel: .remoteSystem,
            text: longRemoteText,
            timestamp: now.addingTimeInterval(3.8)
        )
        #expect(
            TranscriptCleaner.evaluate(incoming: remoteLater, recentHistory: [earlyFragment])
                == .acceptAndRemoveEcho(echoSegmentID: earlyFragment.id)
        )

        // Reverse arrival order (localMic fragment arriving 3.8s after remoteSystem) is dropped as mic_echo_of_remote
        let lateFragment = TranscriptSegment(
            channel: .localMic,
            text: "keeping median query latency under twelve milliseconds",
            timestamp: now.addingTimeInterval(7.6)
        )
        #expect(
            TranscriptCleaner.evaluate(incoming: lateFragment, recentHistory: [remoteLater])
                == .drop(reason: "mic_echo_of_remote")
        )

        // 2. Multi-fragment retroactive echo cleanup: 2 prior localMic fragments within 4.5s covered by one incoming remoteSystem sentence
        let frag1 = TranscriptSegment(
            channel: .localMic,
            text: "rolled out CloudDB across the European enterprise cluster",
            timestamp: now
        )
        let unrelatedLocal = TranscriptSegment(
            channel: .localMic,
            text: "Let's also check Acme Corp contract renewal dates.",
            timestamp: now.addingTimeInterval(1.0)
        )
        let frag2 = TranscriptSegment(
            channel: .localMic,
            text: "keeping median query latency under twelve milliseconds",
            timestamp: now.addingTimeInterval(2.1)
        )
        let coveringRemote = TranscriptSegment(
            channel: .remoteSystem,
            text: longRemoteText,
            timestamp: now.addingTimeInterval(4.2)
        )
        #expect(
            TranscriptCleaner.evaluate(incoming: coveringRemote, recentHistory: [frag1, unrelatedLocal, frag2])
                == .acceptAndRemoveEchoes(echoSegmentIDs: [frag1.id, frag2.id])
        )

        // 3. No false positives for short 1-2 word replies (even when words appear inside the remote sentence)
        let remoteWithShortWords = TranscriptSegment(
            channel: .remoteSystem,
            text: "Yeah, it really makes sense that our enterprise team got it shipped right before the Acme Corp pricing review started last Tuesday afternoon in Berlin.",
            timestamp: now
        )
        let shortReplies = ["Yeah.", "Got it.", "Makes sense", "Right."]
        for reply in shortReplies {
            let localReply = TranscriptSegment(channel: .localMic, text: reply, timestamp: now.addingTimeInterval(0.6))
            #expect(
                TranscriptCleaner.evaluate(incoming: localReply, recentHistory: [remoteWithShortWords]) == .accept,
                "Short reply should not be treated as acoustic echo: \(reply)"
            )
            let remoteAfterShort = TranscriptSegment(
                channel: .remoteSystem,
                text: remoteWithShortWords.text,
                timestamp: now.addingTimeInterval(1.2)
            )
            #expect(
                TranscriptCleaner.evaluate(incoming: remoteAfterShort, recentHistory: [localReply]) == .accept,
                "Short local reply must not be retroactively removed as echo: \(reply)"
            )
        }

        // 4. No false positives for unrelated substantive sentences
        let unrelatedSubstantive = TranscriptSegment(
            channel: .localMic,
            text: "We should review the quarterly pricing forecast and onboarding milestones tomorrow.",
            timestamp: now.addingTimeInterval(1.5)
        )
        #expect(
            TranscriptCleaner.evaluate(incoming: unrelatedSubstantive, recentHistory: [remoteLater]) == .accept
        )
        #expect(
            TranscriptCleaner.evaluate(incoming: remoteLater, recentHistory: [unrelatedSubstantive]) == .accept
        )
    }

    @Test("CallDetector ignores Whisper dictation with idle Signal, ignores 1-way voice notes, and detects real calls")
    func perProcessCallDetection() {
        // 1. Dictating with Whisper while Signal sits idle in background -> MUST NOT trigger
        let whisperAndIdleSignal = [
            AudioProcessSnapshot(pid: 101, bundleID: "com.superwhisper.mac", isRunningInput: true, isRunningOutput: false),
            AudioProcessSnapshot(pid: 102, bundleID: "org.whispersystems.signal-desktop", isRunningInput: false, isRunningOutput: false)
        ]
        #expect(CallDetector.evaluateActiveCall(processes: whisperAndIdleSignal, cameraHot: false) == nil)

        // 2. One-way voice note in Signal (input only, no output, no camera) -> MUST NOT trigger
        let signalVoiceNote = [
            AudioProcessSnapshot(pid: 102, bundleID: "org.whispersystems.signal-desktop", isRunningInput: true, isRunningOutput: false)
        ]
        #expect(CallDetector.evaluateActiveCall(processes: signalVoiceNote, cameraHot: false) == nil)

        // 3. Real duplex Signal call (input + output) -> MUST detect Signal (not blocked by "whisper" filter!)
        let signalCall = [
            AudioProcessSnapshot(pid: 102, bundleID: "org.whispersystems.signal-desktop", isRunningInput: true, isRunningOutput: true)
        ]
        let detectedSignal = CallDetector.evaluateActiveCall(processes: signalCall, cameraHot: false)
        #expect(detectedSignal?.appName == "Signal")

        // 4. Browser web call split across sibling helpers (Chrome helper input + Chrome renderer output)
        let chromeWebCall = [
            AudioProcessSnapshot(pid: 201, bundleID: "com.google.Chrome.helper", isRunningInput: true, isRunningOutput: false),
            AudioProcessSnapshot(pid: 202, bundleID: "com.google.Chrome", isRunningInput: false, isRunningOutput: true)
        ]
        let detectedChrome = CallDetector.evaluateActiveCall(processes: chromeWebCall, cameraHot: false)
        #expect(detectedChrome?.appName == "Chrome (Web Call)")

        // 5. Dedicated Zoom call helper -> detects Zoom on input alone
        let zoomCall = [
            AudioProcessSnapshot(pid: 301, bundleID: "us.zoom.CptHost", isRunningInput: true, isRunningOutput: false)
        ]
        let detectedZoom = CallDetector.evaluateActiveCall(processes: zoomCall, cameraHot: false)
        #expect(detectedZoom?.appName == "Zoom")

        // 6. Cue itself must always be ignored
        let ownApp = [
            AudioProcessSnapshot(pid: 401, bundleID: "com.cueapp.Cue", isRunningInput: true, isRunningOutput: true)
        ]
        #expect(CallDetector.evaluateActiveCall(processes: ownApp, cameraHot: true) == nil)
    }

    @Test("CallDetector supports resetDebounceState(), camera-assisted duplex detection, and session suppression")
    @MainActor
    func callDetectorResetDebounceAndCameraAssistedDuplex() {
        let detector = CallDetector()
        #expect(detector.detectedCall == nil)
        #expect(detector.isMonitoring == false)

        // Calling resetDebounceState(), setCueSessionActive(_:), dismissCurrentDetection(), and stop() safely resets state
        detector.resetDebounceState()
        #expect(detector.detectedCall == nil)

        detector.setCueSessionActive(true)
        #expect(detector.detectedCall == nil)
        detector.setCueSessionActive(false)
        detector.dismissCurrentDetection()
        detector.stop()
        #expect(detector.isMonitoring == false)
        #expect(detector.detectedCall == nil)

        // Duplex messaging app with active input + active camera (even before remote audio arrives) triggers detection
        let slackVideoCall = [
            AudioProcessSnapshot(pid: 501, bundleID: "com.tinyspeck.slackmacgap", isRunningInput: true, isRunningOutput: false)
        ]
        #expect(CallDetector.evaluateActiveCall(processes: slackVideoCall, cameraHot: false) == nil)
        #expect(CallDetector.evaluateActiveCall(processes: slackVideoCall, cameraHot: true)?.appName == "Slack")

        // Recording utilities (OBS) are ignored even when camera is active
        let obsRecording = [
            AudioProcessSnapshot(pid: 502, bundleID: "com.obsproject.obs-studio", isRunningInput: true, isRunningOutput: true)
        ]
        #expect(CallDetector.evaluateActiveCall(processes: obsRecording, cameraHot: true) == nil)
    }

    private final class StubAudioProcessInspector: AudioProcessInspecting, @unchecked Sendable {
        private let lock = NSLock()
        private var currentSnapshot: AudioInspectionSnapshot

        init(snapshot: AudioInspectionSnapshot = AudioInspectionSnapshot(processes: [], cameraHot: false)) {
            self.currentSnapshot = snapshot
        }

        func setSnapshot(_ snapshot: AudioInspectionSnapshot) {
            lock.withLock {
                self.currentSnapshot = snapshot
            }
        }

        func captureSnapshot() async -> AudioInspectionSnapshot {
            lock.withLock { currentSnapshot }
        }
    }

    private final class MutableClock: @unchecked Sendable {
        private let lock = NSLock()
        private var current: Date

        init(_ start: Date) {
            self.current = start
        }

        func now() -> Date {
            lock.withLock { current }
        }

        func advance(by seconds: TimeInterval) {
            lock.withLock {
                current = current.addingTimeInterval(seconds)
            }
        }
    }

    @Test("CallDetector activeMonitoring emits snapshots, clears stale activeCallKey across mode transitions, and supports late-binding")
    @MainActor
    func callDetectorActiveMonitoringModesAndLateBinding() async {
        let clock = MutableClock(Date(timeIntervalSince1970: 1_700_000_000))
        let stub = StubAudioProcessInspector()
        let detector = CallDetector(inspector: stub, pollIntervalSeconds: 2.0, nowProvider: { clock.now() })

        var detectedCalls: [DetectedCall] = []
        var monitoringSnapshots: [ActiveCallMonitoringSnapshot] = []
        detector.onCallDetected = { detectedCalls.append($0) }
        detector.onMonitoringSnapshot = { monitoringSnapshots.append($0) }

        let zoomActive = [
            AudioProcessSnapshot(pid: 901, bundleID: "us.zoom.xos", isRunningInput: true, isRunningOutput: true),
            AudioProcessSnapshot(pid: 999, bundleID: "com.cueapp.Cue", isRunningInput: true, isRunningOutput: true)
        ]
        stub.setSnapshot(AudioInspectionSnapshot(processes: zoomActive, cameraHot: true))

        // Idle discovery requires 2 consecutive polls to trigger
        await detector.pollOnce()
        #expect(detectedCalls.isEmpty)
        await detector.pollOnce()
        #expect(detectedCalls.count == 1)
        #expect(detectedCalls.first?.bundleID == "us.zoom.xos")
        #expect(detector.detectedCall?.bundleID == "us.zoom.xos")

        // Entering activeMonitoring keeps polling alive, clears detectedCall & stale activeCallKey, and emits monitoring snapshots
        detector.setMode(.activeMonitoring(trackedFamilyKey: "us.zoom.xos"))
        #expect(detector.detectedCall == nil)
        #expect(detector.mode == .activeMonitoring(trackedFamilyKey: "us.zoom.xos"))

        await detector.pollOnce()
        #expect(detectedCalls.count == 1) // Must not fire call-start discovery while activeMonitoring
        #expect(monitoringSnapshots.count == 1)
        #expect(monitoringSnapshots[0].trackedFamilyKey == "us.zoom.xos")
        #expect(monitoringSnapshots[0].trackedFamilyName == "Zoom")
        #expect(monitoringSnapshots[0].trackedFamilyIsDedicated == true)
        #expect(monitoringSnapshots[0].trackedAnyInput == true)
        #expect(monitoringSnapshots[0].trackedAnyOutput == true)
        #expect(monitoringSnapshots[0].cameraHot == true)
        #expect(monitoringSnapshots[0].otherActiveCall == nil)
        #expect(monitoringSnapshots[0].isCoreAudioError == false)

        // Transient CoreAudio error + CMIO error surface cleanly in monitoring snapshot
        stub.setSnapshot(AudioInspectionSnapshot(processes: nil, cameraHot: nil))
        await detector.pollOnce()
        #expect(monitoringSnapshots.count == 2)
        #expect(monitoringSnapshots[1].isCoreAudioError == true)
        #expect(monitoringSnapshots[1].cameraHot == nil)

        // Manual session (trackedFamilyKey == nil) sees Chrome in otherActiveCall, then late-binds it
        detector.setMode(.activeMonitoring(trackedFamilyKey: nil))
        let chromeActive = [
            AudioProcessSnapshot(pid: 701, bundleID: "com.google.Chrome.helper", isRunningInput: true, isRunningOutput: false),
            AudioProcessSnapshot(pid: 702, bundleID: "com.google.Chrome", isRunningInput: false, isRunningOutput: true)
        ]
        stub.setSnapshot(AudioInspectionSnapshot(processes: chromeActive, cameraHot: false))
        await detector.pollOnce()
        #expect(monitoringSnapshots.last?.trackedFamilyKey == nil)
        #expect(monitoringSnapshots.last?.otherActiveCall?.bundleID == "com.google.Chrome")

        detector.bindTrackedFamily("com.google.Chrome.helper")
        #expect(detector.mode == .activeMonitoring(trackedFamilyKey: "com.google.Chrome"))
        await detector.pollOnce()
        #expect(monitoringSnapshots.last?.trackedFamilyKey == "com.google.Chrome")
        #expect(monitoringSnapshots.last?.trackedFamilyIsDedicated == false)
        #expect(monitoringSnapshots.last?.trackedAnyInput == true)
        #expect(monitoringSnapshots.last?.trackedAnyOutput == true)
        #expect(monitoringSnapshots.last?.otherActiveCall == nil)

        // Switching back to idleDiscovery clears stale activeCallKey so Zoom can be re-detected immediately
        detector.setMode(.idleDiscovery)
        stub.setSnapshot(AudioInspectionSnapshot(processes: zoomActive, cameraHot: true))
        await detector.pollOnce()
        await detector.pollOnce()
        #expect(detectedCalls.count == 2)
        #expect(detectedCalls.last?.bundleID == "us.zoom.xos")
    }

    @Test("CallDetector emits tracked app termination (ignoring helpers) and sleep/wake duration callbacks")
    @MainActor
    func callDetectorTerminationAndSleepWakeCallbacks() {
        let clock = MutableClock(Date(timeIntervalSince1970: 1_700_000_000))
        let detector = CallDetector(
            inspector: StubAudioProcessInspector(),
            pollIntervalSeconds: 2.0,
            nowProvider: { clock.now() }
        )

        var terminatedFamilies: [String] = []
        var sleepDates: [Date] = []
        var wakeEvents: [(Date, TimeInterval)] = []
        detector.onTrackedAppTerminated = { terminatedFamilies.append($0) }
        detector.onSystemWillSleep = { sleepDates.append($0) }
        detector.onSystemDidWake = { wakeEvents.append(($0, $1)) }

        detector.setMode(.activeMonitoring(trackedFamilyKey: "us.zoom.xos"))

        // Helper termination and unrelated app termination must be ignored
        detector.handleApplicationTerminated(bundleIdentifier: "us.zoom.CptHost")
        detector.handleApplicationTerminated(bundleIdentifier: "com.spotify.client")
        #expect(terminatedFamilies.isEmpty)

        // Main tracked app termination triggers callback with canonical family key
        detector.handleApplicationTerminated(bundleIdentifier: "us.zoom.xos")
        #expect(terminatedFamilies == ["us.zoom.xos"])

        // Teams v2 bundle ID matches canonical Teams family key
        detector.setMode(.activeMonitoring(trackedFamilyKey: "com.microsoft.teams"))
        detector.handleApplicationTerminated(bundleIdentifier: "com.microsoft.teams2.helper")
        #expect(terminatedFamilies == ["us.zoom.xos"])
        detector.handleApplicationTerminated(bundleIdentifier: "com.microsoft.teams2")
        #expect(terminatedFamilies == ["us.zoom.xos", "com.microsoft.teams"])

        // Chrome PWA wrapper (`com.google.Chrome.app.<id>`) must NOT fire main Chrome termination
        detector.setMode(.activeMonitoring(trackedFamilyKey: "com.google.Chrome"))
        detector.handleApplicationTerminated(bundleIdentifier: "com.google.Chrome.app.abcdef123456")
        #expect(terminatedFamilies == ["us.zoom.xos", "com.microsoft.teams"])
        detector.handleApplicationTerminated(bundleIdentifier: "com.google.Chrome")
        #expect(terminatedFamilies == ["us.zoom.xos", "com.microsoft.teams", "com.google.Chrome"])

        // Sleep and wake pass exact timestamps and elapsed sleep duration
        let sleepTime = clock.now()
        detector.handleSystemSleep()
        #expect(sleepDates == [sleepTime])

        clock.advance(by: 42.5)
        let wakeTime = clock.now()
        detector.handleSystemWake()
        #expect(wakeEvents.count == 1)
        #expect(wakeEvents[0].0 == wakeTime)
        #expect(abs(wakeEvents[0].1 - 42.5) < 0.001)
    }

    @Test("CallDetector.setMode(.idleDiscovery, preserveActiveCallKey:) suppresses re-banner while same call stays active, clears after exit, and still detects another app")
    @MainActor
    func callDetectorPreserveActiveCallKeySuppressesRepeatBanner() async {
        let stub = StubAudioProcessInspector()
        let detector = CallDetector(inspector: stub, pollIntervalSeconds: 60.0)

        var detected: [DetectedCall] = []
        detector.onCallDetected = { detected.append($0) }

        let activeZoom = AudioInspectionSnapshot(
            processes: [
                AudioProcessSnapshot(pid: 101, bundleID: "us.zoom.xos", isRunningInput: true, isRunningOutput: true)
            ],
            cameraHot: true
        )
        stub.setSnapshot(activeZoom)

        // User ends session manually while Zoom is still active -> preserve activeCallKey
        detector.setMode(.activeMonitoring(trackedFamilyKey: "us.zoom.xos"))
        detector.setMode(.idleDiscovery, preserveActiveCallKey: "us.zoom.xos")

        // Multiple polls while Zoom stays open MUST NOT re-fire onCallDetected!
        await detector.pollOnce()
        await detector.pollOnce()
        await detector.pollOnce()
        #expect(detected.isEmpty)

        // Switching to a different app (Chrome Meet) while Zoom stops detects immediately after 2 polls
        let activeChrome = AudioInspectionSnapshot(
            processes: [
                AudioProcessSnapshot(pid: 202, bundleID: "com.google.Chrome", isRunningInput: true, isRunningOutput: true)
            ],
            cameraHot: false
        )
        stub.setSnapshot(activeChrome)
        await detector.pollOnce()
        await detector.pollOnce()
        #expect(detected.count == 1)
        #expect(detected.first?.bundleID == "com.google.Chrome")

        // After Chrome ends (2 idle polls), a brand-new Chrome call IS detected cleanly
        detector.setMode(.idleDiscovery, preserveActiveCallKey: "com.google.Chrome")
        stub.setSnapshot(AudioInspectionSnapshot(processes: [], cameraHot: false))
        await detector.pollOnce()
        await detector.pollOnce()

        stub.setSnapshot(activeChrome)
        await detector.pollOnce()
        await detector.pollOnce()
        #expect(detected.count == 2)
    }

    @Test("CallDetector preserves prior camera state on transient CMIO nil error in idleDiscovery and toggles start/stop cleanly")
    @MainActor
    func callDetectorCameraNilPreservationAndStartStopToggle() async {
        let stub = StubAudioProcessInspector()
        let detector = CallDetector(inspector: stub, pollIntervalSeconds: 60.0)

        var detected: [DetectedCall] = []
        detector.onCallDetected = { detected.append($0) }

        // Poll 1: Slack input-only + cameraHot == true -> pending poll #1
        let slackVideo = [
            AudioProcessSnapshot(pid: 601, bundleID: "com.tinyspeck.slackmacgap", isRunningInput: true, isRunningOutput: false)
        ]
        stub.setSnapshot(AudioInspectionSnapshot(processes: slackVideo, cameraHot: true))
        await detector.pollOnce()
        #expect(detected.isEmpty)

        // Poll 2: Transient CMIO error (cameraHot == nil) preserves lastKnownCameraHot == true -> triggers detection
        stub.setSnapshot(AudioInspectionSnapshot(processes: slackVideo, cameraHot: nil))
        await detector.pollOnce()
        #expect(detected.count == 1)
        #expect(detected.first?.appName == "Slack")

        // Verify start/stop/start toggling and isRunning state
        #expect(detector.isRunning == false)
        detector.start()
        #expect(detector.isRunning == true)
        #expect(detector.isMonitoring == true)
        detector.stop()
        #expect(detector.isRunning == false)
        #expect(detector.isMonitoring == false)
        detector.start()
        #expect(detector.isRunning == true)
        detector.stop()
        #expect(detector.isRunning == false)
    }

    // MARK: - Cue v1.2.0 Output Route Monitor & Acoustic Echo Canceller

    @Test("AudioOutputRouteMonitor.isLikelyHeadphones classifies headphones, headsets, and loudspeakers accurately")
    func audioOutputRouteHeadphoneClassification() {
        // 1. Wired headphone jack ('hdpn') -> headphones (bypass AEC)
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeBuiltIn,
                dataSource: AudioOutputRouteMonitor.headphoneDataSource,
                deviceName: "External Headphones"
            ) == true
        )
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeBuiltIn,
                dataSource: AudioOutputRouteMonitor.headphoneDataSource,
                deviceName: "MacBook Pro Speakers"
            ) == true
        )

        // 2. Bluetooth AirPods and headsets -> headphones (bypass AEC)
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeBluetooth,
                dataSource: nil,
                deviceName: "Alice's AirPods Pro"
            ) == true
        )
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeBluetoothLE,
                dataSource: nil,
                deviceName: "Office Bluetooth Headset"
            ) == true
        )

        // 3. USB headphones / headsets -> headphones (bypass AEC)
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeUSB,
                dataSource: nil,
                deviceName: "USB-C Headphones"
            ) == true
        )
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeUSB,
                dataSource: nil,
                deviceName: "Jabra Evolve2 Headset"
            ) == true
        )
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeUSB,
                dataSource: nil,
                deviceName: "Studio In-Ear Monitor"
            ) == true
        )

        // 4. Built-in internal speakers ('ispk') -> loudspeakers (enable AEC)
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeBuiltIn,
                dataSource: AudioOutputRouteMonitor.internalSpeakerDataSource,
                deviceName: "MacBook Pro Speakers"
            ) == false
        )

        // 5. Studio Display, HDMI, HomePod, and Bluetooth speakers -> loudspeakers (enable AEC)
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeDisplayPort,
                dataSource: nil,
                deviceName: "Studio Display Speakers"
            ) == false
        )
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeHDMI,
                dataSource: nil,
                deviceName: "LG UltraFine HDMI"
            ) == false
        )
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeAirPlay,
                dataSource: nil,
                deviceName: "Conference Room HomePod"
            ) == false
        )
        #expect(
            AudioOutputRouteMonitor.isLikelyHeadphones(
                transportType: kAudioDeviceTransportTypeBluetooth,
                dataSource: nil,
                deviceName: "Bose Portable Speaker"
            ) == false
        )

        // 6. AudioOutputRouteInfo.shouldEnableAEC is the exact inverse of isHeadphones
        let headphonesRoute = AudioOutputRouteInfo(
            deviceID: 42,
            deviceName: "AirPods Pro",
            transportType: kAudioDeviceTransportTypeBluetooth,
            dataSource: nil,
            isHeadphones: true
        )
        let speakerRoute = AudioOutputRouteInfo(
            deviceID: 43,
            deviceName: "MacBook Pro Speakers",
            transportType: kAudioDeviceTransportTypeBuiltIn,
            dataSource: AudioOutputRouteMonitor.internalSpeakerDataSource,
            isHeadphones: false
        )
        #expect(headphonesRoute.shouldEnableAEC == false)
        #expect(speakerRoute.shouldEnableAEC == true)
    }

    /// Deterministic PRNG (SplitMix64) so synthetic acoustic echo tests are 100% reproducible across runs.
    private struct DeterministicNoiseGenerator {
        private var state: UInt64

        init(seed: UInt64) {
            self.state = seed
        }

        mutating func nextUniformSigned() -> Float {
            state &+= 0x9E3779B97F4A7C15
            var z = state
            z = (z ^ (z >> 30)) &* 0xBF58476D1CE4E5B9
            z = (z ^ (z >> 27)) &* 0x94D049BB133111EB
            z = z ^ (z >> 31)
            let unit = Double(z >> 11) / Double(1 << 53)
            return Float(unit * 2.0 - 1.0)
        }
    }

    /// Generates a deterministic 48 kHz speech-like broadband test signal (band-shaped noise + multi-formant carrier
    /// with gentle speech-like amplitude modulation).
    private static func makeSyntheticSpeechLikeSignal(
        sampleRate: Double,
        durationSeconds: Double,
        seed: UInt64
    ) -> [Float] {
        let count = Int(sampleRate * durationSeconds)
        var rng = DeterministicNoiseGenerator(seed: seed)
        var signal = [Float](repeating: 0, count: count)
        var lp1: Float = 0
        var lp2: Float = 0

        for n in 0..<count {
            let t = Double(n) / sampleRate
            // Mild low-pass shaping (keeps strong broadband content across 150 Hz...4 kHz)
            let white = rng.nextUniformSigned()
            lp1 = 0.72 * lp1 + 0.28 * white
            lp2 = 0.55 * lp2 + 0.45 * lp1
            let formant = Float(
                0.18 * sin(2.0 * Double.pi * 260.0 * t)
                    + 0.12 * sin(2.0 * Double.pi * 780.0 * t)
                    + 0.08 * sin(2.0 * Double.pi * 1_640.0 * t)
            )
            // Speech-like syllable envelope staying active enough for continuous adaptation
            let envelope = Float(0.65 + 0.35 * sin(2.0 * Double.pi * 3.2 * t))
            signal[n] = max(-0.9, min(0.9, (lp2 * 0.85 + formant) * envelope))
        }
        return signal
    }

    @Test("AcousticEchoCanceller converges on 48 kHz 60ms delayed echo with >12 dB ERLE and accurate delay estimate")
    func acousticEchoCancellerSyntheticEchoConvergence() {
        let sampleRate: Double = 48_000
        let durationSeconds: Double = 4.0
        let delayMs: Double = 60.0
        let delaySamples = Int(sampleRate * (delayMs / 1000.0)) // 2880 samples at 48 kHz
        let echoGain: Float = 0.5

        let farEnd = Self.makeSyntheticSpeechLikeSignal(
            sampleRate: sampleRate,
            durationSeconds: durationSeconds,
            seed: 0xC0FFEE_1201
        )
        var mic = [Float](repeating: 0, count: farEnd.count)
        for i in delaySamples..<farEnd.count {
            mic[i] = farEnd[i - delaySamples] * echoGain
        }

        let aec = AcousticEchoCanceller()
        let chunkSize = 960 // 20 ms chunks at 48 kHz -> 320 samples at 16 kHz
        var allOutputs: [Float] = []
        allOutputs.reserveCapacity(Int(AcousticEchoCanceller.processingSampleRate * durationSeconds))

        var offset = 0
        while offset < farEnd.count {
            let end = min(offset + chunkSize, farEnd.count)
            let refChunk = Array(farEnd[offset..<end])
            let micChunk = Array(mic[offset..<end])
            aec.feedReference(refChunk, sampleRate: sampleRate)
            let cleaned = aec.processMicrophone(micChunk, sampleRate: sampleRate)
            allOutputs.append(contentsOf: cleaned)
            offset = end
        }

        let stats = aec.snapshotStats()
        #expect(stats.framesProcessed > 0)
        #expect(stats.farEndActiveFrames > 0)
        #expect(stats.erleDB > 12.0, "Expected ERLE > 12 dB after convergence, got \(stats.erleDB) dB")
        #expect(
            abs(stats.estimatedDelayMs - delayMs) <= 8.0,
            "Expected estimated delay near \(delayMs) ms, got \(stats.estimatedDelayMs) ms"
        )

        // Verify post-convergence residual output energy dropped dramatically vs raw mic echo energy
        let tailSamples16k = Int(AcousticEchoCanceller.processingSampleRate * 1.0) // final 1.0 s
        let outTail = allOutputs.suffix(tailSamples16k)
        let micTailStart48k = farEnd.count - Int(sampleRate * 1.0)
        var rawMicEnergy: Double = 0
        for i in micTailStart48k..<farEnd.count {
            let v = Double(mic[i])
            rawMicEnergy += v * v
        }
        let rawMicMeanPower = rawMicEnergy / Double(farEnd.count - micTailStart48k)

        var outEnergy: Double = 0
        for s in outTail {
            let v = Double(s)
            outEnergy += v * v
        }
        let outMeanPower = outEnergy / Double(outTail.count)
        let empiricalERLE = 10.0 * log10((rawMicMeanPower + 1e-12) / (outMeanPower + 1e-12))
        #expect(
            empiricalERLE > 12.0,
            "Expected post-convergence empirical echo reduction > 12 dB, got \(empiricalERLE) dB"
        )
    }

    @Test("AcousticEchoCanceller preserves uncorrelated near-end voice during double-talk")
    func acousticEchoCancellerDoubleTalkPreservation() {
        let sampleRate: Double = 48_000
        let convergeSeconds: Double = 2.5
        let doubleTalkSeconds: Double = 1.5
        let totalSeconds = convergeSeconds + doubleTalkSeconds
        let delaySamples = Int(sampleRate * 0.060) // 60 ms
        let echoGain: Float = 0.5

        let farEnd = Self.makeSyntheticSpeechLikeSignal(
            sampleRate: sampleRate,
            durationSeconds: totalSeconds,
            seed: 0xABCD_1202
        )
        let nearEndFull = Self.makeSyntheticSpeechLikeSignal(
            sampleRate: sampleRate,
            durationSeconds: doubleTalkSeconds,
            seed: 0xDEAD_BEEF_1203
        )

        let convergeSamples48k = Int(sampleRate * convergeSeconds)
        let totalSamples48k = farEnd.count
        var mic = [Float](repeating: 0, count: totalSamples48k)
        var nearEndAligned = [Float](repeating: 0, count: totalSamples48k)

        for i in 0..<totalSamples48k {
            let echo: Float = i >= delaySamples ? farEnd[i - delaySamples] * echoGain : 0
            let near: Float
            if i >= convergeSamples48k {
                let nearIdx = i - convergeSamples48k
                near = nearIdx < nearEndFull.count ? nearEndFull[nearIdx] * 0.75 : 0
            } else {
                near = 0
            }
            nearEndAligned[i] = near
            mic[i] = max(-0.98, min(0.98, echo + near))
        }

        let aec = AcousticEchoCanceller()
        let chunkSize = 960 // 20 ms at 48 kHz
        var echoOnlyOutputs: [Float] = []
        var doubleTalkOutputs: [Float] = []

        var offset = 0
        while offset < totalSamples48k {
            let end = min(offset + chunkSize, totalSamples48k)
            let refChunk = Array(farEnd[offset..<end])
            let micChunk = Array(mic[offset..<end])
            aec.feedReference(refChunk, sampleRate: sampleRate)
            let cleaned = aec.processMicrophone(micChunk, sampleRate: sampleRate)
            if offset < convergeSamples48k {
                echoOnlyOutputs.append(contentsOf: cleaned)
            } else {
                doubleTalkOutputs.append(contentsOf: cleaned)
            }
            offset = end
        }

        // Compare RMS of double-talk output against expected near-end voice RMS and echo-only residual RMS
        func rms(_ values: ArraySlice<Float>) -> Double {
            guard !values.isEmpty else { return 0 }
            let sumSq = values.reduce(0.0) { $0 + Double($1) * Double($1) }
            return sqrt(sumSq / Double(values.count))
        }

        let nearEndRMS = rms(nearEndAligned[convergeSamples48k..<totalSamples48k])
        let echoOnlyResidualRMS = rms(echoOnlyOutputs.suffix(8_000)) // last 0.5 s of echo-only phase
        let doubleTalkOutRMS = rms(doubleTalkOutputs.suffix(16_000)) // last 1.0 s of double-talk phase

        #expect(nearEndRMS > 0.05)
        // Near-end voice energy must be clearly preserved (never collapsed to silence)
        #expect(
            doubleTalkOutRMS > nearEndRMS * 0.45,
            "Expected double-talk output RMS (\(doubleTalkOutRMS)) to preserve near-end RMS (\(nearEndRMS))"
        )
        // Double-talk output must remain substantially louder than echo-only residual
        #expect(
            doubleTalkOutRMS > echoOnlyResidualRMS * 3.0,
            "Expected double-talk output RMS (\(doubleTalkOutRMS)) >> echo-only residual RMS (\(echoOnlyResidualRMS))"
        )
    }

    @Test("AcousticEchoCanceller round-trips 48 kHz AVAudioPCMBuffer and zeroes snapshotStats() on reset()")
    func acousticEchoCancellerPCMBufferRoundTripAndReset() throws {
        let aec = AcousticEchoCanceller()
        #expect(aec.snapshotStats() == AECStats(framesProcessed: 0, estimatedDelayMs: 0, erleDB: 0, farEndActiveFrames: 0))

        let stereo48k = try #require(
            AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 48_000, channels: 2, interleaved: false)
        )
        let mono48k = try #require(
            AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 48_000, channels: 1, interleaved: false)
        )

        let frameCount: AVAudioFrameCount = 1_920 // 40 ms at 48 kHz -> 640 samples at 16 kHz (5 hops)
        let refBuffer = try #require(AVAudioPCMBuffer(pcmFormat: stereo48k, frameCapacity: frameCount))
        let micBuffer = try #require(AVAudioPCMBuffer(pcmFormat: mono48k, frameCapacity: frameCount))
        refBuffer.frameLength = frameCount
        micBuffer.frameLength = frameCount

        let refChannels = try #require(refBuffer.floatChannelData)
        let micChannels = try #require(micBuffer.floatChannelData)
        for i in 0..<Int(frameCount) {
            let phase = 2.0 * Float.pi * 440.0 * Float(i) / 48_000.0
            let sample = 0.35 * sinf(phase)
            refChannels[0][i] = sample
            refChannels[1][i] = sample * 0.8
            micChannels[0][i] = sample * 0.5
        }

        aec.feedReference(refBuffer)
        let outputBuffer = try #require(aec.processMicrophone(micBuffer))
        #expect(outputBuffer.format.sampleRate == AcousticEchoCanceller.processingSampleRate)
        #expect(outputBuffer.format.channelCount == 1)
        #expect(outputBuffer.frameLength > 0)
        #expect(Int(outputBuffer.frameLength) % AcousticEchoCanceller.hopSize == 0)

        let outSamples = try #require(outputBuffer.floatChannelData?[0])
        for i in 0..<Int(outputBuffer.frameLength) {
            let sample = outSamples[i]
            #expect(sample.isFinite)
            #expect(sample >= -1.0 && sample <= 1.0)
        }

        let statsBeforeReset = aec.snapshotStats()
        #expect(statsBeforeReset.framesProcessed > 0)

        aec.reset()
        let statsAfterReset = aec.snapshotStats()
        #expect(statsAfterReset == AECStats(framesProcessed: 0, estimatedDelayMs: 0, erleDB: 0, farEndActiveFrames: 0))
    }

    @Test("AcousticEchoCanceller cancels -15ms late-arriving reference echo with >20 dB ERLE via 32ms causal alignment")
    func acousticEchoCancellerNegativeArrivalLagConvergence() {
        let sampleRate: Double = 48_000
        let durationSeconds: Double = 4.0
        let lateRefMs: Double = 15.0
        let lateRefSamples = Int(sampleRate * (lateRefMs / 1000.0)) // 720 samples at 48 kHz (-15 ms reference arrival lag)
        let echoGain: Float = 0.5

        let farEnd = Self.makeSyntheticSpeechLikeSignal(
            sampleRate: sampleRate,
            durationSeconds: durationSeconds,
            seed: 0xC0FFEE_1310
        )

        // Simulate macOS ProcessTap timer jitter where microphone audio captures the echo
        // 15 ms before the corresponding far-end reference chunk arrives at feedReference().
        var delayedReference = [Float](repeating: 0, count: farEnd.count)
        var mic = [Float](repeating: 0, count: farEnd.count)
        for i in 0..<farEnd.count {
            mic[i] = farEnd[i] * echoGain
            if i >= lateRefSamples {
                delayedReference[i] = farEnd[i - lateRefSamples]
            }
        }

        let aec = AcousticEchoCanceller()
        #expect(aec.micAlignmentDelaySamples == AcousticEchoCanceller.defaultMicAlignmentDelaySamples)

        let chunkSize = 480 // 10 ms chunks at 48 kHz (matching 10 ms ProcessAudioTap drain cadence)
        var allOutputs: [Float] = []
        allOutputs.reserveCapacity(Int(AcousticEchoCanceller.processingSampleRate * durationSeconds))

        var offset = 0
        while offset < farEnd.count {
            let end = min(offset + chunkSize, farEnd.count)
            let refChunk = Array(delayedReference[offset..<end])
            let micChunk = Array(mic[offset..<end])
            aec.feedReference(refChunk, sampleRate: sampleRate)
            let cleaned = aec.processMicrophone(micChunk, sampleRate: sampleRate)
            allOutputs.append(contentsOf: cleaned)
            offset = end
        }

        let stats = aec.snapshotStats()
        #expect(stats.framesProcessed > 0)
        #expect(stats.farEndActiveFrames > 0)
        #expect(
            stats.erleDB > 20.0,
            "Expected ERLE > 20 dB for -15ms late reference arrival, got \(stats.erleDB) dB"
        )

        // Verify post-convergence empirical echo reduction in the final 1.0 second
        let tailSamples16k = Int(AcousticEchoCanceller.processingSampleRate * 1.0)
        let outTail = allOutputs.suffix(tailSamples16k)
        let micTailStart48k = farEnd.count - Int(sampleRate * 1.0)
        var rawMicEnergy: Double = 0
        for i in micTailStart48k..<farEnd.count {
            let v = Double(mic[i])
            rawMicEnergy += v * v
        }
        let rawMicMeanPower = rawMicEnergy / Double(farEnd.count - micTailStart48k)

        var outEnergy: Double = 0
        for s in outTail {
            let v = Double(s)
            outEnergy += v * v
        }
        let outMeanPower = outEnergy / Double(outTail.count)
        let empiricalERLE = 10.0 * log10((rawMicMeanPower + 1e-12) / (outMeanPower + 1e-12))
        #expect(
            empiricalERLE > 20.0,
            "Expected post-convergence empirical echo reduction > 20 dB for -15ms late reference arrival, got \(empiricalERLE) dB"
        )
    }

    @Test("AcousticEchoCanceller suppresses nonlinear speaker distortion and multi-tap room reverb by >25 dB while preserving double-talk")
    func acousticEchoCancellerNonlinearDistortionAndReverbWithDoubleTalk() {
        let sampleRate: Double = 48_000
        let echoOnlySeconds: Double = 4.0
        let doubleTalkSeconds: Double = 1.5
        let totalSeconds = echoOnlySeconds + doubleTalkSeconds
        let totalSamples48k = Int(sampleRate * totalSeconds)
        let echoOnlySamples48k = Int(sampleRate * echoOnlySeconds)

        let farEnd = Self.makeSyntheticSpeechLikeSignal(
            sampleRate: sampleRate,
            durationSeconds: totalSeconds,
            seed: 0xC0FFEE_1330
        )
        let nearEndFull = Self.makeSyntheticSpeechLikeSignal(
            sampleRate: sampleRate,
            durationSeconds: doubleTalkSeconds,
            seed: 0xBEEF_1331
        )

        // Simulate a nonlinear laptop speaker (soft clipping via tanh) feeding a multi-tap
        // room impulse response (direct path + early reflections + late diffuse reverb tail).
        let speakerDrive: Float = 2.0
        let distortedFarEnd: [Float] = farEnd.map { tanhf(speakerDrive * $0) / tanhf(speakerDrive) }

        let roomTaps: [(delayMs: Double, gain: Float)] = [
            (45.0, 0.42),
            (58.0, -0.18),
            (76.0, 0.13),
            (102.0, -0.09),
            (135.0, 0.06),
            (168.0, -0.04)
        ]
        let tapOffsets: [(samples: Int, gain: Float)] = roomTaps.map {
            (Int(sampleRate * ($0.delayMs / 1000.0)), $0.gain)
        }

        var mic = [Float](repeating: 0, count: totalSamples48k)
        var nearEndAligned = [Float](repeating: 0, count: totalSamples48k)
        for i in 0..<totalSamples48k {
            var echo: Float = 0
            for tap in tapOffsets where i >= tap.samples {
                echo += distortedFarEnd[i - tap.samples] * tap.gain
            }
            let near: Float
            if i >= echoOnlySamples48k {
                let nearIdx = i - echoOnlySamples48k
                near = nearIdx < nearEndFull.count ? nearEndFull[nearIdx] * 0.75 : 0
            } else {
                near = 0
            }
            nearEndAligned[i] = near
            mic[i] = max(-0.98, min(0.98, echo + near))
        }

        let aec = AcousticEchoCanceller()
        let chunkSize = 480 // 10 ms at 48 kHz
        var echoOnlyOutputs: [Float] = []
        var doubleTalkOutputs: [Float] = []
        var echoOnlyStats = aec.snapshotStats()

        var offset = 0
        while offset < totalSamples48k {
            let end = min(offset + chunkSize, totalSamples48k)
            let refChunk = Array(farEnd[offset..<end])
            let micChunk = Array(mic[offset..<end])
            aec.feedReference(refChunk, sampleRate: sampleRate)
            let cleaned = aec.processMicrophone(micChunk, sampleRate: sampleRate)
            if offset < echoOnlySamples48k {
                echoOnlyOutputs.append(contentsOf: cleaned)
                if end >= echoOnlySamples48k {
                    echoOnlyStats = aec.snapshotStats()
                }
            } else {
                doubleTalkOutputs.append(contentsOf: cleaned)
            }
            offset = end
        }

        #expect(echoOnlyStats.framesProcessed > 0)
        #expect(echoOnlyStats.farEndActiveFrames > 0)
        #expect(
            echoOnlyStats.erleDB > 25.0,
            "Expected ERLE > 25 dB for nonlinear tanh + multi-tap reverb echo, got \(echoOnlyStats.erleDB) dB"
        )

        // Empirical tail echo reduction over the final 1.0 s of the echo-only convergence phase
        let tailSamples16k = Int(AcousticEchoCanceller.processingSampleRate * 1.0)
        let outTail = echoOnlyOutputs.suffix(tailSamples16k)
        let micTailStart48k = echoOnlySamples48k - Int(sampleRate * 1.0)
        var rawMicEnergy: Double = 0
        for i in micTailStart48k..<echoOnlySamples48k {
            let v = Double(mic[i])
            rawMicEnergy += v * v
        }
        let rawMicMeanPower = rawMicEnergy / Double(echoOnlySamples48k - micTailStart48k)

        var outEnergy: Double = 0
        for s in outTail {
            let v = Double(s)
            outEnergy += v * v
        }
        let outMeanPower = outEnergy / Double(outTail.count)
        let empiricalERLE = 10.0 * log10((rawMicMeanPower + 1e-12) / (outMeanPower + 1e-12))
        #expect(
            empiricalERLE > 25.0,
            "Expected empirical tail echo reduction > 25 dB for nonlinear tanh + multi-tap reverb, got \(empiricalERLE) dB"
        )

        // Near-end voice must remain cleanly preserved during double-talk
        func rms(_ values: ArraySlice<Float>) -> Double {
            guard !values.isEmpty else { return 0 }
            let sumSq = values.reduce(0.0) { $0 + Double($1) * Double($1) }
            return sqrt(sumSq / Double(values.count))
        }

        let nearEndRMS = rms(nearEndAligned[echoOnlySamples48k..<totalSamples48k])
        let echoOnlyResidualRMS = rms(echoOnlyOutputs.suffix(8_000)) // last 0.5 s of echo-only phase
        let doubleTalkOutRMS = rms(doubleTalkOutputs.suffix(16_000)) // last 1.0 s of double-talk phase

        #expect(nearEndRMS > 0.05)
        #expect(
            doubleTalkOutRMS > nearEndRMS * 0.45,
            "Expected double-talk output RMS (\(doubleTalkOutRMS)) to preserve near-end RMS (\(nearEndRMS))"
        )
        #expect(
            doubleTalkOutRMS > echoOnlyResidualRMS * 5.0,
            "Expected double-talk output RMS (\(doubleTalkOutRMS)) >> echo-only residual RMS (\(echoOnlyResidualRMS))"
        )
    }
}
