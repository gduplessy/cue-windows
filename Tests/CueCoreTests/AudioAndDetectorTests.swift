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
}
