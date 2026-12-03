@preconcurrency import AVFoundation
import CoreAudio
import Foundation
import Synchronization

public enum ProcessAudioTapError: LocalizedError, Sendable {
    case tapCreationFailed(OSStatus)
    case aggregateDeviceCreationFailed(OSStatus)
    case ioProcCreationFailed(OSStatus)
    case deviceStartFailed(OSStatus)
    case invalidFormat

    public var errorDescription: String? {
        switch self {
        case .tapCreationFailed(let status):
            return "Failed to create Core Audio process tap (OSStatus \(status)). Check System Audio Recording permission in System Settings > Privacy & Security."
        case .aggregateDeviceCreationFailed(let status):
            return "Failed to create private aggregate audio device (OSStatus \(status))."
        case .ioProcCreationFailed(let status):
            return "Failed to register Core Audio IOProc (OSStatus \(status))."
        case .deviceStartFailed(let status):
            return "Failed to start Core Audio tap device (OSStatus \(status))."
        case .invalidFormat:
            return "Could not determine audio format for system tap."
        }
    }
}

/// Captures system/call output audio via macOS Core Audio Process Taps (`AudioHardwareCreateProcessTap`).
/// Works seamlessly with AirPods, Bluetooth headsets, USB headphones, and built-in speakers without virtual drivers.
public final class ProcessAudioTap: @unchecked Sendable {
    private let ringBuffer: LockFreeAudioRingBuffer
    private var tapID: AudioObjectID = kAudioObjectUnknown
    private var aggregateDeviceID: AudioObjectID = kAudioObjectUnknown
    private var ioProcID: AudioDeviceIOProcID?
    private var isDeviceStarted = false
    private var sampleRateListenerBlock: AudioObjectPropertyListenerBlock?
    private var sampleRateListenerDeviceID: AudioObjectID = kAudioObjectUnknown
    private var drainTimer: DispatchSourceTimer?
    private let drainQueue = DispatchQueue(label: "com.cueapp.Cue.processTapDrain", qos: .userInitiated)
    private let stateLock = NSLock()

    private var sampleRate: Double = 48_000
    private var channelCount: Int = 1
    private var isRunning = false
    private let callbackCount = Atomic<Int>(0)
    private let nonZeroFrameSeen = Atomic<Bool>(false)
    private let silentWarningActive = Atomic<Bool>(false)

    private var continuation: AsyncStream<AVAudioPCMBuffer>.Continuation?
    private var levelHandler: (@Sendable (Float) -> Void)?
    private var permissionWarningHandler: (@Sendable (Bool) -> Void)?
    private var sampleRateChangeHandler: (@Sendable () -> Void)?

    public init() {
        // ~4 seconds of 48kHz mono Float32 headroom
        self.ringBuffer = LockFreeAudioRingBuffer(minimumCapacity: 262_144)
    }

    deinit {
        stop()
    }

    public func start(
        excludedBundleIDs: [String] = [Bundle.main.bundleIdentifier ?? "com.cueapp.Cue"],
        onLevel: (@Sendable (Float) -> Void)? = nil,
        onSilentTapWarning: (@Sendable (Bool) -> Void)? = nil,
        onSampleRateChanged: (@Sendable () -> Void)? = nil
    ) throws -> AsyncStream<AVAudioPCMBuffer> {
        stateLock.lock()
        defer { stateLock.unlock() }

        if isRunning || tapID != kAudioObjectUnknown || aggregateDeviceID != kAudioObjectUnknown || ioProcID != nil {
            stopLocked()
        }

        self.levelHandler = onLevel
        self.permissionWarningHandler = onSilentTapWarning
        self.sampleRateChangeHandler = onSampleRateChanged
        self.callbackCount.store(0, ordering: .relaxed)
        self.nonZeroFrameSeen.store(false, ordering: .relaxed)
        self.silentWarningActive.store(false, ordering: .relaxed)
        self.ringBuffer.reset()

        do {
            // 1. Build a mono global mixdown process tap that stays unmuted so audio plays normally to headphones
            let tapDescription = CATapDescription()
            tapDescription.name = "Cue System Audio Tap"
            tapDescription.uuid = UUID()
            tapDescription.isMono = true
            tapDescription.isMixdown = true
            tapDescription.isExclusive = true
            tapDescription.isPrivate = true
            tapDescription.muteBehavior = .unmuted
            tapDescription.bundleIDs = excludedBundleIDs

            var newTapID: AudioObjectID = kAudioObjectUnknown
            let tapStatus = AudioHardwareCreateProcessTap(tapDescription, &newTapID)
            guard tapStatus == noErr, newTapID != kAudioObjectUnknown else {
                throw ProcessAudioTapError.tapCreationFailed(tapStatus)
            }
            self.tapID = newTapID

            // Query tap stream format for sample rate & channel count
            if let streamFormat = queryTapFormat(tapID: newTapID),
               streamFormat.mSampleRate.isFinite,
               streamFormat.mSampleRate > 0 {
                self.sampleRate = streamFormat.mSampleRate
                self.channelCount = max(1, Int(streamFormat.mChannelsPerFrame))
            } else if let defaultRate = queryDefaultOutputSampleRate(),
                      defaultRate.isFinite,
                      defaultRate > 0 {
                self.sampleRate = defaultRate
                self.channelCount = 1
            } else {
                self.sampleRate = 48_000
                self.channelCount = 1
            }

            // 2. Wrap the tap in a private HAL Aggregate Device so we can attach an IOProc
            let aggregateUID = "com.cueapp.Cue.tap-aggregate.\(UUID().uuidString)"
            let tapEntry: [String: Any] = [
                kAudioSubTapUIDKey as String: tapDescription.uuid.uuidString,
                kAudioSubTapDriftCompensationKey as String: true
            ]
            let aggregateDesc: [String: Any] = [
                kAudioAggregateDeviceNameKey as String: "Cue System Tap Device",
                kAudioAggregateDeviceUIDKey as String: aggregateUID,
                kAudioAggregateDeviceIsPrivateKey as String: true,
                kAudioAggregateDeviceIsStackedKey as String: false,
                kAudioAggregateDeviceTapAutoStartKey as String: true,
                kAudioAggregateDeviceTapListKey as String: [tapEntry]
            ]

            var newAggregateID: AudioObjectID = kAudioObjectUnknown
            let aggStatus = AudioHardwareCreateAggregateDevice(aggregateDesc as CFDictionary, &newAggregateID)
            guard aggStatus == noErr, newAggregateID != kAudioObjectUnknown else {
                throw ProcessAudioTapError.aggregateDeviceCreationFailed(aggStatus)
            }
            self.aggregateDeviceID = newAggregateID

            // Refresh actual nominal sample rate on the aggregate device
            if let aggRate = queryDeviceSampleRate(deviceID: newAggregateID),
               aggRate.isFinite,
               aggRate > 0 {
                self.sampleRate = aggRate
            }

            guard self.sampleRate.isFinite, self.sampleRate > 0 else {
                throw ProcessAudioTapError.invalidFormat
            }

            // Listen for sample-rate transitions (e.g., AirPods switching 48kHz <-> 16kHz HFP)
            installSampleRateListenerLocked(deviceID: newAggregateID)

            // 3. Create real-time IOProc callback (zero locks, zero allocations)
            let contextPointer = Unmanaged.passUnretained(self).toOpaque()
            var newIOProcID: AudioDeviceIOProcID?
            let ioStatus = AudioDeviceCreateIOProcID(
                newAggregateID,
                processTapIOProc,
                contextPointer,
                &newIOProcID
            )
            guard ioStatus == noErr, let validIOProcID = newIOProcID else {
                throw ProcessAudioTapError.ioProcCreationFailed(ioStatus)
            }
            self.ioProcID = validIOProcID

            let startStatus = AudioDeviceStart(newAggregateID, validIOProcID)
            guard startStatus == noErr else {
                throw ProcessAudioTapError.deviceStartFailed(startStatus)
            }
            self.isDeviceStarted = true

            let (stream, cont) = AsyncStream.makeStream(of: AVAudioPCMBuffer.self)
            self.continuation = cont
            self.isRunning = true

            startDrainLoopLocked()
            CueLogger.shared.info("audio-tap", "Started Core Audio process tap (\(Int(self.sampleRate))Hz)")
            return stream
        } catch {
            CueLogger.shared.error("audio-tap", "Core Audio process tap startup failed: \(error.localizedDescription)")
            stopLocked()
            throw error
        }
    }

    public func stop() {
        stateLock.lock()
        defer { stateLock.unlock() }
        stopLocked()
    }

    private func stopLocked() {
        isRunning = false
        drainTimer?.cancel()
        drainTimer = nil
        continuation?.finish()
        continuation = nil
        levelHandler = nil
        permissionWarningHandler = nil
        sampleRateChangeHandler = nil
        cleanupCoreAudioLocked()
    }

    /// Tears down every Core Audio resource in strict reverse creation order so no
    /// IOProc, property listener, private aggregate device, or process tap can ever leak.
    private func cleanupCoreAudioLocked() {
        let deviceID = aggregateDeviceID
        if deviceID != kAudioObjectUnknown {
            if let proc = ioProcID {
                if isDeviceStarted {
                    let stopStatus = AudioDeviceStop(deviceID, proc)
                    if stopStatus != noErr {
                        CueLogger.shared.warn("audio-tap", "AudioDeviceStop returned OSStatus \(stopStatus)")
                    }
                    isDeviceStarted = false
                }
                let destroyProcStatus = AudioDeviceDestroyIOProcID(deviceID, proc)
                if destroyProcStatus != noErr {
                    CueLogger.shared.warn("audio-tap", "AudioDeviceDestroyIOProcID returned OSStatus \(destroyProcStatus)")
                }
                ioProcID = nil
            } else {
                isDeviceStarted = false
            }

            removeSampleRateListenerLocked()

            let destroyAggStatus = AudioHardwareDestroyAggregateDevice(deviceID)
            if destroyAggStatus != noErr {
                CueLogger.shared.warn("audio-tap", "AudioHardwareDestroyAggregateDevice returned OSStatus \(destroyAggStatus)")
            }
            aggregateDeviceID = kAudioObjectUnknown
        } else {
            removeSampleRateListenerLocked()
            ioProcID = nil
            isDeviceStarted = false
        }

        if tapID != kAudioObjectUnknown {
            let destroyTapStatus = AudioHardwareDestroyProcessTap(tapID)
            if destroyTapStatus != noErr {
                CueLogger.shared.warn("audio-tap", "AudioHardwareDestroyProcessTap returned OSStatus \(destroyTapStatus)")
            }
            tapID = kAudioObjectUnknown
        }
    }

    /// Invoked on the high-priority Core Audio real-time thread.
    /// Must NOT allocate, lock, or call Swift concurrency.
    fileprivate func handleRealtimeInput(_ inputData: UnsafePointer<AudioBufferList>?) {
        guard let inputData else { return }
        callbackCount.wrappingAdd(1, ordering: .relaxed)

        let bufferList = UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: inputData))
        let bufferCount = bufferList.count
        guard bufferCount > 0 else { return }

        if bufferCount == 1 {
            let firstBuffer = bufferList[0]
            guard let rawData = firstBuffer.mData,
                  firstBuffer.mDataByteSize > 0 else {
                return
            }

            let channels = max(1, Int(firstBuffer.mNumberChannels))
            let totalFloats = Int(firstBuffer.mDataByteSize) / MemoryLayout<Float>.size
            guard totalFloats > 0 else { return }
            let floatPtr = rawData.assumingMemoryBound(to: Float.self)

            if channels == 1 {
                ringBuffer.write(floatPtr, count: totalFloats)
            } else {
                // Downmix interleaved stereo/multichannel inline into 16-frame stack blocks (100% allocation-free)
                let frames = totalFloats / channels
                guard frames > 0 else { return }
                var idx = 0
                let inv = 1.0 / Float(channels)
                while idx < frames {
                    var block: (
                        Float, Float, Float, Float, Float, Float, Float, Float,
                        Float, Float, Float, Float, Float, Float, Float, Float
                    ) = (0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
                    let chunk = min(16, frames - idx)
                    withUnsafeMutablePointer(to: &block) { tuplePtr in
                        tuplePtr.withMemoryRebound(to: Float.self, capacity: 16) { dst in
                            for f in 0..<chunk {
                                var sum: Float = 0
                                let base = (idx + f) * channels
                                for c in 0..<channels {
                                    sum += floatPtr[base + c]
                                }
                                dst[f] = sum * inv
                            }
                            ringBuffer.write(dst, count: chunk)
                        }
                    }
                    idx += chunk
                }
            }
            return
        }

        // Non-interleaved multichannel buffers: downmix across buffers in 16-frame stack blocks (allocation-free)
        var minFrames = Int.max
        for b in 0..<bufferCount {
            let buf = bufferList[b]
            guard buf.mData != nil, buf.mDataByteSize > 0 else { return }
            let bufChannels = max(1, Int(buf.mNumberChannels))
            let bufFrames = (Int(buf.mDataByteSize) / MemoryLayout<Float>.size) / bufChannels
            minFrames = min(minFrames, bufFrames)
        }
        guard minFrames > 0, minFrames != Int.max else { return }

        let invBuffers = 1.0 / Float(bufferCount)
        var idx = 0
        while idx < minFrames {
            var block: (
                Float, Float, Float, Float, Float, Float, Float, Float,
                Float, Float, Float, Float, Float, Float, Float, Float
            ) = (0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
            let chunk = min(16, minFrames - idx)
            withUnsafeMutablePointer(to: &block) { tuplePtr in
                tuplePtr.withMemoryRebound(to: Float.self, capacity: 16) { dst in
                    for f in 0..<chunk {
                        var sum: Float = 0
                        for b in 0..<bufferCount {
                            if let raw = bufferList[b].mData {
                                let ptr = raw.assumingMemoryBound(to: Float.self)
                                sum += ptr[idx + f]
                            }
                        }
                        dst[f] = sum * invBuffers
                    }
                    ringBuffer.write(dst, count: chunk)
                }
            }
            idx += chunk
        }
    }

    private func startDrainLoopLocked() {
        let timer = DispatchSource.makeTimerSource(queue: drainQueue)
        // Drain every 10ms (~480 frames at 48kHz) for low-latency AEC reference alignment and streaming transcription
        timer.schedule(deadline: .now() + .milliseconds(10), repeating: .milliseconds(10))
        timer.setEventHandler { [weak self] in
            self?.drainAvailableSamples()
        }
        timer.resume()
        self.drainTimer = timer
    }

    private func drainAvailableSamples() {
        var chunksDrained = 0
        while chunksDrained < 4 {
            let available = ringBuffer.availableToRead
            guard available > 0 else { break }

            stateLock.lock()
            let currentRate = sampleRate
            let cont = continuation
            let levelCb = levelHandler
            let silentCb = permissionWarningHandler
            stateLock.unlock()

            guard let cont, currentRate.isFinite, currentRate > 0 else { break }

            let framesToRead = min(available, 8192)
            guard let format = AVAudioFormat(
                commonFormat: .pcmFormatFloat32,
                sampleRate: currentRate,
                channels: 1,
                interleaved: false
            ),
            let pcmBuffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(framesToRead)),
            let channelData = pcmBuffer.floatChannelData?[0] else {
                break
            }

            let actualRead = ringBuffer.read(into: channelData, maxCount: framesToRead)
            guard actualRead > 0 else { break }
            pcmBuffer.frameLength = AVAudioFrameCount(actualRead)

            // Compute RMS meter level
            var sumSquares: Float = 0
            for i in 0..<actualRead {
                let s = channelData[i]
                sumSquares += s * s
            }
            let rms = sqrt(sumSquares / Float(actualRead))
            if rms.isFinite {
                if rms > 0.0001 {
                    nonZeroFrameSeen.store(true, ordering: .relaxed)
                    if silentWarningActive.exchange(false, ordering: .relaxed) {
                        silentCb?(false)
                    }
                } else if callbackCount.load(ordering: .relaxed) > 250 && !nonZeroFrameSeen.load(ordering: .relaxed) {
                    // Emit warning once on transition if permission was silently denied or no audio is playing
                    if !silentWarningActive.exchange(true, ordering: .relaxed) {
                        silentCb?(true)
                    }
                }
                levelCb?(min(1.0, max(0.0, rms * 8.0)))
            }

            cont.yield(pcmBuffer)
            chunksDrained += 1
        }
    }

    private func installSampleRateListenerLocked(deviceID: AudioObjectID) {
        removeSampleRateListenerLocked()
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyNominalSampleRate,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        let block: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            guard let self else { return }
            if let updated = self.queryDeviceSampleRate(deviceID: deviceID),
               updated.isFinite,
               updated > 0 {
                self.stateLock.lock()
                let changed = self.sampleRate != updated
                self.sampleRate = updated
                let rateCb = self.isRunning ? self.sampleRateChangeHandler : nil
                self.stateLock.unlock()
                if changed {
                    CueLogger.shared.info("audio-tap", "Tap sample rate changed to \(Int(updated))Hz")
                    rateCb?()
                }
            }
        }
        let status = AudioObjectAddPropertyListenerBlock(deviceID, &address, drainQueue, block)
        if status == noErr {
            self.sampleRateListenerBlock = block
            self.sampleRateListenerDeviceID = deviceID
        } else {
            CueLogger.shared.warn("audio-tap", "Failed to add sample-rate listener (OSStatus \(status))")
        }
    }

    private func removeSampleRateListenerLocked() {
        guard let block = sampleRateListenerBlock,
              sampleRateListenerDeviceID != kAudioObjectUnknown else {
            sampleRateListenerBlock = nil
            sampleRateListenerDeviceID = kAudioObjectUnknown
            return
        }
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyNominalSampleRate,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        let status = AudioObjectRemovePropertyListenerBlock(sampleRateListenerDeviceID, &address, drainQueue, block)
        if status != noErr {
            CueLogger.shared.warn("audio-tap", "AudioObjectRemovePropertyListenerBlock returned OSStatus \(status)")
        }
        sampleRateListenerBlock = nil
        sampleRateListenerDeviceID = kAudioObjectUnknown
    }

    private func queryTapFormat(tapID: AudioObjectID) -> AudioStreamBasicDescription? {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioTapPropertyFormat,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var asbd = AudioStreamBasicDescription()
        var size = UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        let status = AudioObjectGetPropertyData(tapID, &address, 0, nil, &size, &asbd)
        return status == noErr ? asbd : nil
    }

    private func queryDeviceSampleRate(deviceID: AudioObjectID) -> Double? {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyNominalSampleRate,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var rate: Float64 = 0
        var size = UInt32(MemoryLayout<Float64>.size)
        let status = AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, &rate)
        return status == noErr ? rate : nil
    }

    private func queryDefaultOutputSampleRate() -> Double? {
        var defaultOut = AudioObjectID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioObjectID>.size)
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        let status = AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, &defaultOut)
        guard status == noErr, defaultOut != kAudioObjectUnknown else { return nil }
        return queryDeviceSampleRate(deviceID: defaultOut)
    }
}

private let processTapIOProc: AudioDeviceIOProc = { _, _, inInputData, _, _, _, inClientData in
    guard let inClientData else { return noErr }
    let tap = Unmanaged<ProcessAudioTap>.fromOpaque(inClientData).takeUnretainedValue()
    tap.handleRealtimeInput(inInputData)
    return noErr
}
