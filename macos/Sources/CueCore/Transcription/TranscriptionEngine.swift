@preconcurrency import AVFoundation
import Foundation

public struct TranscriptionUpdate: Sendable {
    public let channel: AudioChannel
    public let text: String
    public let isFinal: Bool
    public let timestamp: Date

    public init(channel: AudioChannel, text: String, isFinal: Bool, timestamp: Date = Date()) {
        self.channel = channel
        self.text = text
        self.isFinal = isFinal
        self.timestamp = timestamp
    }
}

/// Pluggable local speech-to-text engine protocol.
/// Ships with Apple's native macOS `SpeechAnalyzer` (`AppleSpeechEngine`), and allows
/// dropping in alternative engines (e.g. FluidAudio / Parakeet / WhisperKit) without changing orchestration.
public protocol TranscriptionEngine: Sendable {
    var name: String { get }

    func startChannel(
        _ channel: AudioChannel,
        audioStream: sending AsyncStream<AVAudioPCMBuffer>,
        onUpdate: @escaping @Sendable (TranscriptionUpdate) -> Void
    ) async throws

    func updateVocabulary(_ terms: [String]) async

    func stopAll() async
}

public extension TranscriptionEngine {
    func updateVocabulary(_ terms: [String]) async {}
}
