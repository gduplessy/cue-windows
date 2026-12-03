@preconcurrency import AVFoundation
import Foundation

public struct DualAudioStreams: Sendable {
    public let micStream: AsyncStream<AVAudioPCMBuffer>?
    public let remoteStream: AsyncStream<AVAudioPCMBuffer>?

    public init(
        micStream: AsyncStream<AVAudioPCMBuffer>?,
        remoteStream: AsyncStream<AVAudioPCMBuffer>?
    ) {
        self.micStream = micStream
        self.remoteStream = remoteStream
    }
}

/// Coordinates independent local microphone capture ("You") and Core Audio Process Tap ("Remote")
/// so headphones, AirPods, and crosstalk remain cleanly separated.
///
/// When both microphone and system audio are captured simultaneously on loudspeakers, engages
/// real-time `AcousticEchoCanceller` automatically and bypasses it with zero overhead on headphones.
public final class DualAudioCaptureManager: @unchecked Sendable {
    private let micCapture = MicrophoneCapture()
    private let processTap = ProcessAudioTap()
    private let stateLock = NSLock()

    private var routeMonitor: AudioOutputRouteMonitor?
    private var echoCanceller: AcousticEchoCanceller?
    private var micForwardTask: Task<Void, Never>?
    private var remoteForwardTask: Task<Void, Never>?
    private var micContinuation: AsyncStream<AVAudioPCMBuffer>.Continuation?
    private var remoteContinuation: AsyncStream<AVAudioPCMBuffer>.Continuation?

    public init() {}

    deinit {
        stop()
    }

    public func start(
        captureMic: Bool = true,
        captureSystemAudio: Bool = true,
        onMicLevel: (@Sendable (Float) -> Void)? = nil,
        onRemoteLevel: (@Sendable (Float) -> Void)? = nil,
        onRemoteSilentWarning: (@Sendable (Bool) -> Void)? = nil,
        onAudioRouteOrConfigChanged: (@Sendable () -> Void)? = nil
    ) async throws -> DualAudioStreams {
        // Ensure any prior capture resources are stopped before starting anew
        stop()

        let enableAECPipeline = captureMic && captureSystemAudio

        var rawMicStream: AsyncStream<AVAudioPCMBuffer>?
        var rawRemoteStream: AsyncStream<AVAudioPCMBuffer>?

        if captureMic {
            let granted = await MicrophoneCapture.requestPermission()
            try Task.checkCancellation()
            guard granted else {
                throw MicrophoneCaptureError.permissionDenied
            }
            // When AEC pipeline is active, mic RMS level is computed post-AEC in the wrapper
            rawMicStream = try micCapture.start(
                onLevel: enableAECPipeline ? nil : onMicLevel,
                onConfigurationChanged: onAudioRouteOrConfigChanged
            )
        }

        if captureSystemAudio {
            do {
                try Task.checkCancellation()
                rawRemoteStream = try processTap.start(
                    onLevel: onRemoteLevel,
                    onSilentTapWarning: onRemoteSilentWarning,
                    onSampleRateChanged: onAudioRouteOrConfigChanged
                )
            } catch {
                micCapture.stop()
                processTap.stop()
                throw error
            }
        }

        guard enableAECPipeline,
              let sourceMicStream = rawMicStream,
              let sourceRemoteStream = rawRemoteStream else {
            if let onAudioRouteOrConfigChanged {
                let monitor = AudioOutputRouteMonitor()
                monitor.start { route in
                    CueLogger.shared.info("aec", "Output route changed to \(route.summary)")
                    onAudioRouteOrConfigChanged()
                }
                stateLock.withLock {
                    self.routeMonitor = monitor
                }
            }
            return DualAudioStreams(micStream: rawMicStream, remoteStream: rawRemoteStream)
        }

        let monitor = AudioOutputRouteMonitor()
        let aec = AcousticEchoCanceller()
        monitor.start { route in
            aec.reset()
            let mode = route.shouldEnableAEC ? "enabled" : "bypassed"
            CueLogger.shared.info("aec", "Output route changed to \(route.summary) (aec=\(mode))")
            onAudioRouteOrConfigChanged?()
        }

        let initialRoute = monitor.currentRoute
        let initialMode = initialRoute.shouldEnableAEC ? "enabled" : "bypassed"
        CueLogger.shared.info("aec", "Started with route=\(initialRoute.summary) (aec=\(initialMode))")

        let (wrappedRemoteStream, remoteCont) = AsyncStream.makeStream(of: AVAudioPCMBuffer.self)
        let (wrappedMicStream, micCont) = AsyncStream.makeStream(of: AVAudioPCMBuffer.self)

        let remoteTask = Task {
            for await buffer in sourceRemoteStream {
                if Task.isCancelled { break }
                aec.feedReference(buffer)
                remoteCont.yield(buffer)
            }
            remoteCont.finish()
        }

        let micTask = Task {
            for await buffer in sourceMicStream {
                if Task.isCancelled { break }
                if monitor.shouldEnableAEC {
                    guard let cleaned = aec.processMicrophone(buffer) else { continue }
                    if let onMicLevel, let level = Self.computeNormalizedLevel(for: cleaned) {
                        onMicLevel(level)
                    }
                    micCont.yield(cleaned)
                } else {
                    if let onMicLevel, let level = Self.computeNormalizedLevel(for: buffer) {
                        onMicLevel(level)
                    }
                    micCont.yield(buffer)
                }
            }
            micCont.finish()
        }

        stateLock.withLock {
            self.routeMonitor = monitor
            self.echoCanceller = aec
            self.remoteContinuation = remoteCont
            self.micContinuation = micCont
            self.remoteForwardTask = remoteTask
            self.micForwardTask = micTask
        }

        return DualAudioStreams(micStream: wrappedMicStream, remoteStream: wrappedRemoteStream)
    }

    public func stop() {
        micCapture.stop()
        processTap.stop()

        stateLock.lock()
        let monitor = routeMonitor
        let aec = echoCanceller
        let micTask = micForwardTask
        let remoteTask = remoteForwardTask
        let micCont = micContinuation
        let remoteCont = remoteContinuation

        routeMonitor = nil
        echoCanceller = nil
        micForwardTask = nil
        remoteForwardTask = nil
        micContinuation = nil
        remoteContinuation = nil
        stateLock.unlock()

        micTask?.cancel()
        remoteTask?.cancel()
        micCont?.finish()
        remoteCont?.finish()
        monitor?.stop()

        if let aec {
            let stats = aec.snapshotStats()
            CueLogger.shared.info(
                "aec",
                "Stopped (frames=\(stats.framesProcessed), farEndActive=\(stats.farEndActiveFrames), delay=\(String(format: "%.1f", stats.estimatedDelayMs))ms, erle=\(String(format: "%.1f", stats.erleDB))dB)"
            )
        }
    }

    private static func computeNormalizedLevel(for buffer: AVAudioPCMBuffer) -> Float? {
        guard let data = buffer.floatChannelData?[0], buffer.frameLength > 0 else { return nil }
        let count = Int(buffer.frameLength)
        var sumSquares: Float = 0
        for i in 0..<count {
            let s = data[i]
            sumSquares += s * s
        }
        let rms = sqrt(sumSquares / Float(count))
        guard rms.isFinite else { return nil }
        return min(1.0, max(0.0, rms * 8.0))
    }
}
