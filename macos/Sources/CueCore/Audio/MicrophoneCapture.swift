@preconcurrency import AVFoundation
import Foundation

public enum MicrophoneCaptureError: LocalizedError, Sendable {
    case permissionDenied
    case invalidInputFormat

    public var errorDescription: String? {
        switch self {
        case .permissionDenied:
            return "Microphone permission was denied. Enable Cue in System Settings > Privacy & Security > Microphone."
        case .invalidInputFormat:
            return "Microphone returned an invalid audio format."
        }
    }
}

/// Captures local microphone audio via `AVAudioEngine`, producing mono Float32 buffers
/// and automatically recovering from device route changes (e.g. connecting/disconnecting AirPods mid-call).
public final class MicrophoneCapture: @unchecked Sendable {
    private static let restartRetryDelaysSeconds: [TimeInterval] = [0.25, 0.6, 1.2]

    private let lock = NSLock()
    private let restartQueue = DispatchQueue(label: "com.cueapp.Cue.micRestart", qos: .userInitiated)
    private var engine: AVAudioEngine?
    private var continuation: AsyncStream<AVAudioPCMBuffer>.Continuation?
    private var configObserver: NSObjectProtocol?
    private var levelHandler: (@Sendable (Float) -> Void)?
    private var configChangeHandler: (@Sendable () -> Void)?
    private var isRunning = false
    private var generation: UInt64 = 0

    public init() {}

    deinit {
        stop()
    }

    public static func requestPermission() async -> Bool {
        await AudioPermissions.requestMicrophoneAccess()
    }

    public func start(
        onLevel: (@Sendable (Float) -> Void)? = nil,
        onConfigurationChanged: (@Sendable () -> Void)? = nil
    ) throws -> AsyncStream<AVAudioPCMBuffer> {
        lock.lock()
        defer { lock.unlock() }

        if isRunning {
            stopLocked()
        }

        let (stream, cont) = AsyncStream.makeStream(of: AVAudioPCMBuffer.self)
        self.continuation = cont
        self.levelHandler = onLevel
        self.configChangeHandler = onConfigurationChanged
        self.isRunning = true
        self.generation &+= 1
        let activeGeneration = self.generation

        do {
            let sampleRate = try startEngineLocked(expectedGeneration: activeGeneration)
            CueLogger.shared.info("mic", "Started microphone capture (\(Int(sampleRate))Hz)")
            return stream
        } catch {
            CueLogger.shared.error("mic", "Failed to start microphone capture: \(error.localizedDescription)")
            stopLocked()
            throw error
        }
    }

    public func stop() {
        lock.lock()
        defer { lock.unlock() }
        stopLocked()
    }

    @discardableResult
    private func startEngineLocked(expectedGeneration: UInt64) throws -> Double {
        tearDownEngineLocked()

        let engine = AVAudioEngine()
        let inputNode = engine.inputNode
        let hwFormat = inputNode.outputFormat(forBus: 0)
        guard hwFormat.sampleRate.isFinite, hwFormat.sampleRate > 0, hwFormat.channelCount > 0 else {
            throw MicrophoneCaptureError.invalidInputFormat
        }

        let cont = self.continuation
        let levelCb = self.levelHandler

        inputNode.installTap(onBus: 0, bufferSize: 2048, format: hwFormat) { buffer, _ in
            guard let mono = Self.makeMonoCopy(buffer) else { return }
            if let data = mono.floatChannelData?[0], mono.frameLength > 0 {
                let count = Int(mono.frameLength)
                var sumSquares: Float = 0
                for i in 0..<count {
                    let s = data[i]
                    sumSquares += s * s
                }
                let rms = sqrt(sumSquares / Float(count))
                if rms.isFinite {
                    levelCb?(min(1.0, max(0.0, rms * 8.0)))
                }
            }
            cont?.yield(mono)
        }

        do {
            engine.prepare()
            try engine.start()
        } catch {
            inputNode.removeTap(onBus: 0)
            engine.stop()
            throw error
        }

        self.engine = engine

        configObserver = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange,
            object: engine,
            queue: nil
        ) { [weak self] _ in
            guard let self else { return }
            self.restartQueue.async { [weak self] in
                self?.handleConfigurationChange(expectedGeneration: expectedGeneration)
            }
        }

        return hwFormat.sampleRate
    }

    private func handleConfigurationChange(expectedGeneration: UInt64) {
        lock.lock()
        guard isRunning, generation == expectedGeneration else {
            lock.unlock()
            return
        }
        let configCb = configChangeHandler

        tearDownEngineLocked()
        CueLogger.shared.info("mic", "Audio engine configuration changed; restarting microphone capture")

        do {
            let rate = try startEngineLocked(expectedGeneration: expectedGeneration)
            lock.unlock()
            configCb?()
            CueLogger.shared.info("mic", "Microphone capture recovered after configuration change (\(Int(rate))Hz)")
        } catch {
            lock.unlock()
            configCb?()
            CueLogger.shared.warn("mic", "Immediate microphone restart failed (\(error.localizedDescription)); scheduling retry")
            scheduleRestartRetry(attempt: 0, expectedGeneration: expectedGeneration)
        }
    }

    private func scheduleRestartRetry(attempt: Int, expectedGeneration: UInt64) {
        guard attempt < Self.restartRetryDelaysSeconds.count else {
            CueLogger.shared.error("mic", "Microphone capture could not recover after configuration change; retries exhausted")
            return
        }

        let delay = Self.restartRetryDelaysSeconds[attempt]
        restartQueue.asyncAfter(deadline: .now() + delay) { [weak self] in
            guard let self else { return }
            self.lock.lock()
            guard self.isRunning, self.generation == expectedGeneration else {
                self.lock.unlock()
                return
            }
            if self.engine != nil {
                self.lock.unlock()
                return
            }

            do {
                let rate = try self.startEngineLocked(expectedGeneration: expectedGeneration)
                self.lock.unlock()
                CueLogger.shared.info("mic", "Microphone capture recovered on retry #\(attempt + 1) (\(Int(rate))Hz)")
            } catch {
                self.lock.unlock()
                CueLogger.shared.warn("mic", "Microphone restart retry #\(attempt + 1) failed: \(error.localizedDescription)")
                self.scheduleRestartRetry(attempt: attempt + 1, expectedGeneration: expectedGeneration)
            }
        }
    }

    private func tearDownEngineLocked() {
        if let observer = configObserver {
            NotificationCenter.default.removeObserver(observer)
            configObserver = nil
        }
        if let currentEngine = engine {
            currentEngine.inputNode.removeTap(onBus: 0)
            currentEngine.stop()
            engine = nil
        }
    }

    private func stopLocked() {
        generation &+= 1
        isRunning = false
        tearDownEngineLocked()
        continuation?.finish()
        continuation = nil
        levelHandler = nil
        configChangeHandler = nil
    }

    private static func makeMonoCopy(_ source: AVAudioPCMBuffer) -> AVAudioPCMBuffer? {
        let frames = source.frameLength
        guard frames > 0,
              source.format.sampleRate.isFinite,
              source.format.sampleRate > 0,
              source.format.channelCount > 0,
              let monoFormat = AVAudioFormat(
                commonFormat: .pcmFormatFloat32,
                sampleRate: source.format.sampleRate,
                channels: 1,
                interleaved: false
              ),
              let dst = AVAudioPCMBuffer(pcmFormat: monoFormat, frameCapacity: frames),
              let dstData = dst.floatChannelData?[0] else {
            return nil
        }
        dst.frameLength = frames

        guard let srcChannels = source.floatChannelData else { return nil }
        let chCount = Int(source.format.channelCount)
        if chCount == 1 {
            dstData.update(from: srcChannels[0], count: Int(frames))
        } else {
            let inv = 1.0 / Float(chCount)
            for f in 0..<Int(frames) {
                var sum: Float = 0
                for c in 0..<chCount {
                    sum += srcChannels[c][f]
                }
                dstData[f] = sum * inv
            }
        }
        return dst
    }
}
