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
public final class DualAudioCaptureManager: @unchecked Sendable {
    private let micCapture = MicrophoneCapture()
    private let processTap = ProcessAudioTap()

    public init() {}

    deinit {
        stop()
    }

    public func start(
        captureMic: Bool = true,
        captureSystemAudio: Bool = true,
        onMicLevel: (@Sendable (Float) -> Void)? = nil,
        onRemoteLevel: (@Sendable (Float) -> Void)? = nil,
        onRemoteSilentWarning: (@Sendable (Bool) -> Void)? = nil
    ) async throws -> DualAudioStreams {
        // Ensure any prior capture resources are stopped before starting anew
        stop()

        var micStream: AsyncStream<AVAudioPCMBuffer>?
        var remoteStream: AsyncStream<AVAudioPCMBuffer>?

        if captureMic {
            let granted = await MicrophoneCapture.requestPermission()
            try Task.checkCancellation()
            guard granted else {
                throw MicrophoneCaptureError.permissionDenied
            }
            micStream = try micCapture.start(onLevel: onMicLevel)
        }

        if captureSystemAudio {
            do {
                try Task.checkCancellation()
                remoteStream = try processTap.start(
                    onLevel: onRemoteLevel,
                    onSilentTapWarning: onRemoteSilentWarning
                )
            } catch {
                micCapture.stop()
                processTap.stop()
                throw error
            }
        }

        return DualAudioStreams(micStream: micStream, remoteStream: remoteStream)
    }

    public func stop() {
        micCapture.stop()
        processTap.stop()
    }
}
