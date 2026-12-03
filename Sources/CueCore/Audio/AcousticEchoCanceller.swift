import Accelerate
@preconcurrency import AVFoundation
import Foundation

/// Runtime telemetry snapshot from `AcousticEchoCanceller`.
public struct AECStats: Sendable, Equatable {
    public let framesProcessed: Int
    public let estimatedDelayMs: Double
    public let erleDB: Double
    public let farEndActiveFrames: Int

    public init(
        framesProcessed: Int,
        estimatedDelayMs: Double,
        erleDB: Double,
        farEndActiveFrames: Int
    ) {
        self.framesProcessed = framesProcessed
        self.estimatedDelayMs = estimatedDelayMs
        self.erleDB = erleDB
        self.farEndActiveFrames = farEndActiveFrames
    }
}

/// Real-time, pure-Swift Acoustic Echo Canceller powered by `Accelerate` (`vDSP_DFT_zrop`):
///
/// - **Processing format**: 16 kHz mono Float32, 128-sample hop (8 ms), 256-sample FFT (50% overlap-save),
///   16 frequency-domain partitions (128 ms active adaptive filter span).
/// - **Two-path Partitioned-Block Frequency-Domain NLMS (PBFDAF)** (shadow + main adaptive filters)
///   for fast convergence, echo-path-change recovery, and bulletproof double-talk stability.
/// - **Automatic Acoustic Delay Estimator** over a rolling far-end reference buffer covering up to `280 ms`
///   internal lag (supporting `0...240 ms` true acoustic delay plus the `32 ms` causal microphone alignment FIFO).
/// - **Causal Microphone Alignment FIFO** (`512` samples = `32 ms` at 16 kHz by default) so far-end reference
///   frames arriving slightly after microphone buffers due to Core Audio timer/tap jitter remain causal.
/// - **80 Hz high-pass DC/rumble filter** on both reference and microphone paths.
/// - **Double-Talk Detector (DTD)** protecting near-end speech from filter corruption or cancellation.
/// - **Deep Spectral Residual Echo Suppressor (Wiener post-filter)** with 50% Hann overlap-add,
///   nonlinear/reverb-tail echo modeling, a `-46 dB` (`0.005`) far-end-only floor with 80 ms hangover,
///   and fast-attack gain release during double-talk / near-end barge-in.
public final class AcousticEchoCanceller: @unchecked Sendable {
    public static let processingSampleRate: Double = 16_000
    public static let hopSize: Int = 128
    public static let fftSize: Int = 256
    public static let numBins: Int = 129
    public static let partitionCount: Int = 16
    /// Fixed causal alignment delay applied to 16 kHz microphone samples before delay estimation and PBFDAF (`32 ms`).
    public static let defaultMicAlignmentDelaySamples: Int = 512

    // Maximum supported custom causal microphone alignment delay (256 ms at 16 kHz)
    private static let maxMicAlignmentDelaySamples: Int = 4_096

    // Rolling reference ring buffer (~4.1s capacity at 16 kHz, power-of-2 for fast masking)
    private static let refRingCapacity: Int = 65_536
    private static let refRingMask: Int = refRingCapacity - 1

    // Delay estimator operates on 4x-decimated (4 kHz) signals covering 0...280 ms internal lag (0...1120 lags)
    // so up to 240 ms of true acoustic delay plus 32 ms of causal mic alignment fits cleanly with headroom.
    private static let delayDecimation: Int = 4
    private static let delaySampleRate: Double = processingSampleRate / Double(delayDecimation) // 4,000 Hz
    private static let delayFFTSize: Int = 4096
    private static let delayWindowLength: Int = 1024 // 256 ms window at 4 kHz
    private static let baseAcousticMaxLag4k: Int = 960 // 240 ms true acoustic delay at 4 kHz
    private static let delayMaxLag4k: Int = 1120       // 280 ms internal lag at 4 kHz
    private static let delayRingCapacity: Int = 16_384
    private static let delayRingMask: Int = delayRingCapacity - 1

    // Live-stream synchronization headroom (~100 ms) before snapping stale cursor to live reference
    private static let maxLiveLeadSamples: Int = 1600

    // Deep residual echo suppressor tuning (far-end-only vs double-talk)
    private static let farEndHangoverDurationHops: Int = 10 // 80 ms reverb-tail hangover at 8 ms/hop
    private static let farEndOnlyGainFloor: Float = 0.005   // -46 dB deep suppression floor
    private static let farEndOnlyOverSub: Float = 2.8       // over-subtraction for nonlinear/reverb residuals

    /// Configured causal microphone alignment delay in 16 kHz samples.
    public let micAlignmentDelaySamples: Int
    private let maxDelayLag4k: Int

    private let lock = NSLock()

    // Accelerate DFT engines (zero heap allocation during audio processing)
    private let fft256: RealFFT
    private let fftDelay: RealFFT

    // Streaming resamplers & 80 Hz DC/rumble blockers
    private var refResampler = StreamingLinearResampler(targetSampleRate: AcousticEchoCanceller.processingSampleRate)
    private var micResampler = StreamingLinearResampler(targetSampleRate: AcousticEchoCanceller.processingSampleRate)
    private var refHPF = HighPassFilter80Hz(sampleRate: AcousticEchoCanceller.processingSampleRate)
    private var micHPF = HighPassFilter80Hz(sampleRate: AcousticEchoCanceller.processingSampleRate)

    // Fixed circular FIFO delaying 16 kHz mic samples for causal alignment against late reference arrivals
    private var micDelayFIFO: [Float]
    private var micDelayFIFOIndex: Int = 0

    // Rolling 16 kHz reference ring buffer & stream alignment cursor
    private var refRing: [Float]
    private var refWriteCount: Int = 0
    private var refCursor: Int = 0

    // Pending 16 kHz microphone samples awaiting full 128-sample hops
    private var micPending: [Float] = []
    private var micPendingReadIndex: Int = 0

    // 4 kHz decimated history for automatic acoustic delay estimation
    private var ref4kRing: [Float]
    private var ref4kWriteCount: Int = 0
    private var ref4kDecimSum: Float = 0
    private var ref4kDecimCount: Int = 0

    private var mic4kRing: [Float]
    private var mic4kWriteCount: Int = 0

    // Estimated acoustic delay & quantized bulk delay (in 16 kHz samples)
    private var bulkDelaySamples: Int = 0
    private var estimatedDelaySamples: Int = 0
    private var delayLocked: Bool = false
    private var lastCandidateDelaySamples: Int = -1
    private var consistentDelayHits: Int = 0
    private var hopsSinceDelayEstimate: Int = 0

    // Delay estimator scratch buffers
    private var delayMicTime: [Float]
    private var delayRefTime: [Float]
    private var delayMicReal: [Float]
    private var delayMicImag: [Float]
    private var delayRefReal: [Float]
    private var delayRefImag: [Float]
    private var delayCorrReal: [Float]
    private var delayCorrImag: [Float]
    private var delayCorrTime: [Float]
    private var delayRefPrefixEnergy: [Float]

    // PBFDAF state: flattened [partition * numBins + bin]
    private var xHistReal: [Float]
    private var xHistImag: [Float]
    private var histHead: Int = 0

    private var wMainReal: [Float]
    private var wMainImag: [Float]
    private var wShadowReal: [Float]
    private var wShadowImag: [Float]

    private var powerSmooth: [Float]
    private var refHopEnergies: [Float]
    private var refHopEnergyHead: Int = 0

    // PBFDAF per-hop scratch buffers
    private var refBlockTime: [Float]
    private var xCurrReal: [Float]
    private var xCurrImag: [Float]
    private var yMainReal: [Float]
    private var yMainImag: [Float]
    private var yShadowReal: [Float]
    private var yShadowImag: [Float]
    private var yMainTime: [Float]
    private var yShadowTime: [Float]
    private var eMainHop: [Float]
    private var eShadowHop: [Float]
    private var errPadTime: [Float]
    private var errSpecReal: [Float]
    private var errSpecImag: [Float]
    private var gradSpecReal: [Float]
    private var gradSpecImag: [Float]
    private var gradTime: [Float]
    private var gradConstrainedReal: [Float]
    private var gradConstrainedImag: [Float]

    // Double-talk & two-path control accumulators
    private var doubleTalkProb: Float = 0
    private var accMicEnergy: Float = 0
    private var accErrMainEnergy: Float = 0
    private var accErrShadowEnergy: Float = 0
    private var smoothMicEnergy: Float = 0
    private var smoothYMainEnergy: Float = 0
    private var smoothErrMainEnergy: Float = 0
    private var smoothRho2: Float = 0
    private var convergedFrames: Int = 0

    // Spectral Residual Echo Suppressor (Wiener post-filter, 50% Hann OLA)
    private let hannWindow: [Float]
    private var prevErrHop: [Float]
    private var prevEchoHop: [Float]
    private var olaTail: [Float]
    private var postErrBlock: [Float]
    private var postEchoBlock: [Float]
    private var postErrReal: [Float]
    private var postErrImag: [Float]
    private var postEchoReal: [Float]
    private var postEchoImag: [Float]
    private var postOutBlock: [Float]
    private var postSmoothErrPower: [Float]
    private var postSmoothEchoPower: [Float]
    private var postReverbEchoPower: [Float]
    private var postGainSmooth: [Float]
    private var residualLeakage: Float = 0.25
    private var echoPathPowerGain: Float = 0.25
    private var reverbTailEnvelope: Float = 0
    private var farEndHangoverHops: Int = 0

    // Telemetry state
    private var framesProcessed: Int = 0
    private var farEndActiveFrames: Int = 0
    private var prevHopMicEnergy: Float = 0
    private var prevHopSingleTalkActive: Bool = false
    private var erleMicAvg: Double = 0
    private var erleOutAvg: Double = 0
    private var erleSampleCount: Int = 0

    // Reusable 16 kHz mono output format
    private let outputFormat: AVAudioFormat

    public init(micAlignmentDelaySamples: Int = AcousticEchoCanceller.defaultMicAlignmentDelaySamples) {
        let clampedAlignment = max(0, min(Self.maxMicAlignmentDelaySamples, micAlignmentDelaySamples))
        self.micAlignmentDelaySamples = clampedAlignment
        self.micDelayFIFO = [Float](repeating: 0, count: clampedAlignment)
        let alignmentLag4k = (clampedAlignment + Self.delayDecimation - 1) / Self.delayDecimation
        self.maxDelayLag4k = min(
            Self.delayFFTSize - Self.delayWindowLength,
            max(Self.delayMaxLag4k, Self.baseAcousticMaxLag4k + alignmentLag4k)
        )

        let n = Self.fftSize
        let bins = Self.numBins
        let p = Self.partitionCount
        let totalWeights = p * bins
        let delayBins = Self.delayFFTSize / 2 + 1

        self.fft256 = RealFFT(length: n)
        self.fftDelay = RealFFT(length: Self.delayFFTSize)

        self.refRing = [Float](repeating: 0, count: Self.refRingCapacity)
        self.ref4kRing = [Float](repeating: 0, count: Self.delayRingCapacity)
        self.mic4kRing = [Float](repeating: 0, count: Self.delayRingCapacity)

        self.delayMicTime = [Float](repeating: 0, count: Self.delayFFTSize)
        self.delayRefTime = [Float](repeating: 0, count: Self.delayFFTSize)
        self.delayMicReal = [Float](repeating: 0, count: delayBins)
        self.delayMicImag = [Float](repeating: 0, count: delayBins)
        self.delayRefReal = [Float](repeating: 0, count: delayBins)
        self.delayRefImag = [Float](repeating: 0, count: delayBins)
        self.delayCorrReal = [Float](repeating: 0, count: delayBins)
        self.delayCorrImag = [Float](repeating: 0, count: delayBins)
        self.delayCorrTime = [Float](repeating: 0, count: Self.delayFFTSize)
        self.delayRefPrefixEnergy = [Float](repeating: 0, count: Self.delayFFTSize + 1)

        self.xHistReal = [Float](repeating: 0, count: totalWeights)
        self.xHistImag = [Float](repeating: 0, count: totalWeights)
        self.wMainReal = [Float](repeating: 0, count: totalWeights)
        self.wMainImag = [Float](repeating: 0, count: totalWeights)
        self.wShadowReal = [Float](repeating: 0, count: totalWeights)
        self.wShadowImag = [Float](repeating: 0, count: totalWeights)
        self.powerSmooth = [Float](repeating: 0, count: bins)
        self.refHopEnergies = [Float](repeating: 0, count: p)

        self.refBlockTime = [Float](repeating: 0, count: n)
        self.xCurrReal = [Float](repeating: 0, count: bins)
        self.xCurrImag = [Float](repeating: 0, count: bins)
        self.yMainReal = [Float](repeating: 0, count: bins)
        self.yMainImag = [Float](repeating: 0, count: bins)
        self.yShadowReal = [Float](repeating: 0, count: bins)
        self.yShadowImag = [Float](repeating: 0, count: bins)
        self.yMainTime = [Float](repeating: 0, count: n)
        self.yShadowTime = [Float](repeating: 0, count: n)
        self.eMainHop = [Float](repeating: 0, count: Self.hopSize)
        self.eShadowHop = [Float](repeating: 0, count: Self.hopSize)
        self.errPadTime = [Float](repeating: 0, count: n)
        self.errSpecReal = [Float](repeating: 0, count: bins)
        self.errSpecImag = [Float](repeating: 0, count: bins)
        self.gradSpecReal = [Float](repeating: 0, count: bins)
        self.gradSpecImag = [Float](repeating: 0, count: bins)
        self.gradTime = [Float](repeating: 0, count: n)
        self.gradConstrainedReal = [Float](repeating: 0, count: bins)
        self.gradConstrainedImag = [Float](repeating: 0, count: bins)

        // Periodic Hann window: w[i] + w[i + hopSize] == 1.0 exactly for 50% overlap-add
        var window = [Float](repeating: 0, count: n)
        for i in 0..<n {
            window[i] = 0.5 * (1.0 - cosf(2.0 * Float.pi * Float(i) / Float(n)))
        }
        self.hannWindow = window

        self.prevErrHop = [Float](repeating: 0, count: Self.hopSize)
        self.prevEchoHop = [Float](repeating: 0, count: Self.hopSize)
        self.olaTail = [Float](repeating: 0, count: Self.hopSize)
        self.postErrBlock = [Float](repeating: 0, count: n)
        self.postEchoBlock = [Float](repeating: 0, count: n)
        self.postErrReal = [Float](repeating: 0, count: bins)
        self.postErrImag = [Float](repeating: 0, count: bins)
        self.postEchoReal = [Float](repeating: 0, count: bins)
        self.postEchoImag = [Float](repeating: 0, count: bins)
        self.postOutBlock = [Float](repeating: 0, count: n)
        self.postSmoothErrPower = [Float](repeating: 0, count: bins)
        self.postSmoothEchoPower = [Float](repeating: 0, count: bins)
        self.postReverbEchoPower = [Float](repeating: 0, count: bins)
        self.postGainSmooth = [Float](repeating: 1.0, count: bins)

        self.outputFormat = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: Self.processingSampleRate,
            channels: 1,
            interleaved: false
        )!
    }

    // MARK: - Public API

    /// Feeds far-end reference audio samples (e.g. from `ProcessAudioTap`) at an arbitrary sample rate.
    public func feedReference(_ samples: [Float], sampleRate: Double) {
        guard !samples.isEmpty, sampleRate.isFinite, sampleRate > 0 else { return }
        lock.lock()
        defer { lock.unlock() }
        feedReferenceLocked(samples, sampleRate: sampleRate)
    }

    /// Feeds a far-end reference `AVAudioPCMBuffer` (downmixing multichannel buffers to mono if needed).
    public func feedReference(_ buffer: AVAudioPCMBuffer) {
        let rate = buffer.format.sampleRate
        guard rate.isFinite, rate > 0, let mono = Self.extractMonoSamples(from: buffer) else { return }
        lock.lock()
        defer { lock.unlock() }
        feedReferenceLocked(mono, sampleRate: rate)
    }

    /// Processes near-end microphone samples at an arbitrary sample rate, returning echo-cancelled 16 kHz mono samples.
    public func processMicrophone(_ samples: [Float], sampleRate: Double) -> [Float] {
        guard !samples.isEmpty, sampleRate.isFinite, sampleRate > 0 else { return [] }
        lock.lock()
        defer { lock.unlock() }
        return processMicrophoneLocked(samples, sampleRate: sampleRate)
    }

    /// Processes a near-end microphone `AVAudioPCMBuffer`, returning an echo-cancelled 16 kHz mono `AVAudioPCMBuffer`,
    /// or `nil` if fewer than one 8 ms processing hop (`128` samples at 16 kHz) has accumulated.
    public func processMicrophone(_ buffer: AVAudioPCMBuffer) -> AVAudioPCMBuffer? {
        let rate = buffer.format.sampleRate
        guard rate.isFinite, rate > 0, let mono = Self.extractMonoSamples(from: buffer) else { return nil }

        lock.lock()
        let cleaned = processMicrophoneLocked(mono, sampleRate: rate)
        lock.unlock()

        guard !cleaned.isEmpty else { return nil }
        return makeOutputBuffer(from: cleaned)
    }

    /// Returns a thread-safe telemetry snapshot of frames processed, estimated acoustic delay, and ERLE.
    public func snapshotStats() -> AECStats {
        lock.lock()
        defer { lock.unlock() }

        let erle: Double
        if erleSampleCount > 0 && erleMicAvg.isFinite && erleOutAvg.isFinite && erleMicAvg > 1e-12 {
            let ratio = (erleMicAvg + 1e-12) / (max(0.0, erleOutAvg) + 1e-12)
            let rawDB = 10.0 * log10(ratio)
            erle = rawDB.isFinite ? max(0.0, min(60.0, rawDB)) : 0.0
        } else {
            erle = 0.0
        }

        let netAcousticDelayMs = max(
            0.0,
            Double(estimatedDelaySamples - micAlignmentDelaySamples) * 1000.0 / Self.processingSampleRate
        )

        return AECStats(
            framesProcessed: framesProcessed,
            estimatedDelayMs: netAcousticDelayMs,
            erleDB: erle,
            farEndActiveFrames: farEndActiveFrames
        )
    }

    /// Resets all adaptive filter weights, delay estimates, ring buffers, and telemetry statistics.
    public func reset() {
        lock.lock()
        defer { lock.unlock() }

        refResampler.reset()
        micResampler.reset()
        refHPF.reset()
        micHPF.reset()

        micDelayFIFO.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        micDelayFIFOIndex = 0

        refRing.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        refWriteCount = 0
        refCursor = 0
        micPending.removeAll(keepingCapacity: true)
        micPendingReadIndex = 0

        ref4kRing.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        ref4kWriteCount = 0
        ref4kDecimSum = 0
        ref4kDecimCount = 0
        mic4kRing.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        mic4kWriteCount = 0

        bulkDelaySamples = 0
        estimatedDelaySamples = 0
        delayLocked = false
        lastCandidateDelaySamples = -1
        consistentDelayHits = 0
        hopsSinceDelayEstimate = 0

        resetAdaptiveFiltersLocked()

        prevErrHop.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        prevEchoHop.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        olaTail.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        postSmoothErrPower.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        postSmoothEchoPower.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        postReverbEchoPower.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        postGainSmooth.withUnsafeMutableBufferPointer { $0.update(repeating: 1.0) }
        residualLeakage = 0.25
        echoPathPowerGain = 0.25
        reverbTailEnvelope = 0
        farEndHangoverHops = 0

        framesProcessed = 0
        farEndActiveFrames = 0
        prevHopMicEnergy = 0
        prevHopSingleTalkActive = false
        erleMicAvg = 0
        erleOutAvg = 0
        erleSampleCount = 0
    }

    // MARK: - Internal Processing

    private func resetAdaptiveFiltersLocked() {
        xHistReal.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        xHistImag.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        histHead = 0
        wMainReal.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        wMainImag.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        wShadowReal.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        wShadowImag.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        powerSmooth.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        refHopEnergies.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        refHopEnergyHead = 0

        doubleTalkProb = 0
        accMicEnergy = 0
        accErrMainEnergy = 0
        accErrShadowEnergy = 0
        smoothMicEnergy = 0
        smoothYMainEnergy = 0
        smoothErrMainEnergy = 0
        smoothRho2 = 0
        convergedFrames = 0
    }

    private func feedReferenceLocked(_ samples: [Float], sampleRate: Double) {
        let resampled = refResampler.process(samples, sourceSampleRate: sampleRate)
        guard !resampled.isEmpty else { return }

        let invDecim = 1.0 / Float(Self.delayDecimation)
        for sample in resampled {
            let clean = refHPF.process(sample.isFinite ? sample : 0)
            refRing[refWriteCount & Self.refRingMask] = clean
            refWriteCount += 1

            ref4kDecimSum += clean
            ref4kDecimCount += 1
            if ref4kDecimCount == Self.delayDecimation {
                ref4kRing[ref4kWriteCount & Self.delayRingMask] = ref4kDecimSum * invDecim
                ref4kWriteCount += 1
                ref4kDecimSum = 0
                ref4kDecimCount = 0
            }
        }
    }

    private func processMicrophoneLocked(_ samples: [Float], sampleRate: Double) -> [Float] {
        let resampled = micResampler.process(samples, sourceSampleRate: sampleRate)
        guard !resampled.isEmpty else { return [] }

        for sample in resampled {
            let filtered = micHPF.process(sample.isFinite ? sample : 0)
            if micAlignmentDelaySamples > 0 {
                let delayed = micDelayFIFO[micDelayFIFOIndex]
                micDelayFIFO[micDelayFIFOIndex] = filtered
                micDelayFIFOIndex += 1
                if micDelayFIFOIndex == micAlignmentDelaySamples {
                    micDelayFIFOIndex = 0
                }
                micPending.append(delayed)
            } else {
                micPending.append(filtered)
            }
        }

        let available = micPending.count - micPendingReadIndex
        let numHops = available / Self.hopSize
        guard numHops > 0 else { return [] }

        // Keep reference read cursor synchronized with live reference stream while preserving
        // exact sample-for-sample alignment for interleaved chunks or offline batch calls.
        let batchSamples = numHops * Self.hopSize
        if refWriteCount > 0 {
            let projectedEnd = refCursor + batchSamples
            if refWriteCount - projectedEnd > Self.maxLiveLeadSamples {
                let oldestValid = max(0, refWriteCount - Self.refRingCapacity)
                refCursor = max(oldestValid, refWriteCount - batchSamples)
            }
        }

        var output = [Float]()
        output.reserveCapacity(batchSamples)

        for _ in 0..<numHops {
            let start = micPendingReadIndex
            micPendingReadIndex += Self.hopSize
            processSingleHopLocked(micStartIndex: start, output: &output)
        }

        // Compact pending buffer when consumed
        if micPendingReadIndex >= micPending.count {
            micPending.removeAll(keepingCapacity: true)
            micPendingReadIndex = 0
        } else if micPendingReadIndex >= 1024 {
            micPending.removeFirst(micPendingReadIndex)
            micPendingReadIndex = 0
        }

        return output
    }

    private func processSingleHopLocked(micStartIndex: Int, output: inout [Float]) {
        let hop = Self.hopSize
        let n = Self.fftSize
        let bins = Self.numBins
        let pCount = Self.partitionCount

        // 1. Append 4x-decimated mic hop to delay estimator ring
        let invDecim = 1.0 / Float(Self.delayDecimation)
        var micIdx = micStartIndex
        for _ in 0..<(hop / Self.delayDecimation) {
            let avg = (micPending[micIdx] + micPending[micIdx + 1] + micPending[micIdx + 2] + micPending[micIdx + 3]) * invDecim
            mic4kRing[mic4kWriteCount & Self.delayRingMask] = avg
            mic4kWriteCount += 1
            micIdx += Self.delayDecimation
        }

        // Advance reference cursor for this hop (clamped to written samples)
        let currentRefEnd = min(refCursor + hop, refWriteCount)
        refCursor = currentRefEnd

        // 2. Periodically run automatic acoustic delay estimator across internal lag window (0...280 ms+)
        // Freeze locked delay during active double-talk so near-end speech cannot hijack bulk delay and reset PBFDAF.
        hopsSinceDelayEstimate += 1
        let delayInterval = delayLocked ? 24 : 8
        if framesProcessed >= 8 && hopsSinceDelayEstimate >= delayInterval && refWriteCount >= hop {
            hopsSinceDelayEstimate = 0
            if !(delayLocked && doubleTalkProb > 0.25) {
                updateDelayEstimateLocked(currentRefEndSample: currentRefEnd)
            }
        }

        // 3. Gather 256-sample aligned reference block: [prevHop, currHop] at bulkDelaySamples
        let alignedEnd = currentRefEnd - bulkDelaySamples
        readRefWindowLocked(endingAt: alignedEnd, count: n, into: &refBlockTime)

        // Compute current reference hop energy & rolling active-window energy across all partitions
        var currRefHopEnergy: Float = 0
        for i in hop..<n {
            let v = refBlockTime[i]
            currRefHopEnergy += v * v
        }
        refHopEnergies[refHopEnergyHead] = currRefHopEnergy
        refHopEnergyHead = (refHopEnergyHead + 1) % pCount

        var totalRefWindowEnergy: Float = 0
        var maxRecentRefHopEnergy: Float = 0
        for i in 0..<pCount {
            let e = refHopEnergies[i]
            totalRefWindowEnergy += e
            if e > maxRecentRefHopEnergy { maxRecentRefHopEnergy = e }
        }
        let farEndActive = totalRefWindowEnergy > 1e-6
        let inFarEndHangover = !farEndActive && farEndHangoverHops > 0
        if farEndActive {
            farEndHangoverHops = Self.farEndHangoverDurationHops
        }

        // 4. Forward FFT of aligned reference block & push into partition history ring
        fft256.forward(time: refBlockTime, real: &xCurrReal, imag: &xCurrImag)
        histHead = (histHead + 1) % pCount
        let headOffset = histHead * bins
        for k in 0..<bins {
            xHistReal[headOffset + k] = xCurrReal[k]
            xHistImag[headOffset + k] = xCurrImag[k]
        }

        // Update smoothed total spectral reference power across all partitions
        for k in 0..<bins {
            var binPower: Float = 0
            for p in 0..<pCount {
                let idx = p * bins + k
                let xr = xHistReal[idx]
                let xi = xHistImag[idx]
                binPower += xr * xr + xi * xi
            }
            powerSmooth[k] = 0.5 * powerSmooth[k] + 0.5 * binPower
        }

        // 5. Frequency-domain overlap-save convolution for both Main and Shadow filters
        yMainReal.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        yMainImag.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        yShadowReal.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        yShadowImag.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }

        for p in 0..<pCount {
            let histSlot = (histHead - p + pCount) % pCount
            let xOff = histSlot * bins
            let wOff = p * bins
            for k in 0..<bins {
                let xr = xHistReal[xOff + k]
                let xi = xHistImag[xOff + k]

                let wmr = wMainReal[wOff + k]
                let wmi = wMainImag[wOff + k]
                yMainReal[k] += wmr * xr - wmi * xi
                yMainImag[k] += wmr * xi + wmi * xr

                let wsr = wShadowReal[wOff + k]
                let wsi = wShadowImag[wOff + k]
                yShadowReal[k] += wsr * xr - wsi * xi
                yShadowImag[k] += wsr * xi + wsi * xr
            }
        }

        fft256.inverse(real: yMainReal, imag: yMainImag, time: &yMainTime)
        fft256.inverse(real: yShadowReal, imag: yShadowImag, time: &yShadowTime)

        // 6. Compute time-domain errors (valid linear convolution lives in second half [128..<256])
        var micEnergy: Float = 0
        var yMainEnergy: Float = 0
        var eMainEnergy: Float = 0
        var eShadowEnergy: Float = 0
        var rDY: Float = 0

        for i in 0..<hop {
            let m = micPending[micStartIndex + i]
            let ym = yMainTime[hop + i]
            let ys = yShadowTime[hop + i]
            let em = m - ym
            let es = m - ys
            eMainHop[i] = em
            eShadowHop[i] = es
            micEnergy += m * m
            yMainEnergy += ym * ym
            eMainEnergy += em * em
            eShadowEnergy += es * es
            rDY += m * ym
        }

        // 7. Double-Talk Detection (DTD)
        smoothMicEnergy = 0.80 * smoothMicEnergy + 0.20 * micEnergy
        smoothYMainEnergy = 0.80 * smoothYMainEnergy + 0.20 * yMainEnergy
        smoothErrMainEnergy = 0.80 * smoothErrMainEnergy + 0.20 * eMainEnergy

        let instRho2: Float
        if rDY > 0 && micEnergy > 1e-9 && yMainEnergy > 1e-9 {
            instRho2 = min(1.0, (rDY * rDY) / (micEnergy * yMainEnergy + 1e-12))
        } else {
            instRho2 = 0
        }
        smoothRho2 = 0.75 * smoothRho2 + 0.25 * instRho2

        if farEndActive && yMainEnergy > 0.25 * micEnergy && eMainEnergy < 0.45 * micEnergy {
            convergedFrames = min(10_000, convergedFrames + 1)
        }

        var hangoverSuppressActive = inFarEndHangover
        let instDoubleTalk: Float
        if !farEndActive {
            reverbTailEnvelope *= 0.86
            if inFarEndHangover {
                // During post-utterance reverb hangover, break immediately if near-end speech exceeds decaying reverb tail
                let bargeInThreshold = max(Float(1e-6), 2.5 * reverbTailEnvelope)
                if micEnergy > bargeInThreshold {
                    instDoubleTalk = 1.0
                    farEndHangoverHops = 0
                    hangoverSuppressActive = false
                } else {
                    instDoubleTalk = 0.0
                    farEndHangoverHops -= 1
                }
            } else {
                instDoubleTalk = micEnergy > 1e-7 ? 1.0 : 0.0
            }
        } else if convergedFrames >= 8 && smoothYMainEnergy > 1e-8 {
            // Converged regime:
            // - During echo-only speech (including nonlinear speaker distortion & room reverb),
            //   yMain correlates strongly with mic (instRho2 >= ~0.90) and eMain stays within the echo/reverb envelope.
            // - During double-talk (mic = echo + nearEnd), uncorrelated near-end energy simultaneously
            //   pushes eMainEnergy above both yMain and the echo-derived reverb tail envelope while dropping instRho2.
            let expectedReverbGuard = 2.0 * reverbTailEnvelope
            let ratioEvidence = max(0.0, min(1.0, (eMainEnergy - 0.10 * yMainEnergy) / (eMainEnergy + 0.40 * yMainEnergy + 1e-8)))
            let corrEvidence = max(0.0, min(1.0, (0.88 - instRho2) / 0.35))
            let standardDoubleTalk = eMainEnergy > max(0.16 * yMainEnergy, expectedReverbGuard) && instRho2 < 0.85
            let strongBargeIn = eMainEnergy > max(0.45 * yMainEnergy, 2.2 * reverbTailEnvelope) && instRho2 < 0.78
            if standardDoubleTalk || strongBargeIn {
                instDoubleTalk = min(1.0, max(0.45, max(corrEvidence, 0.60 * ratioEvidence + 0.65 * corrEvidence)))
            } else {
                instDoubleTalk = 0.0
            }
        } else {
            // Pre-convergence Geigel guard: if mic is dramatically louder than far-end reference, near-end is speaking
            if maxRecentRefHopEnergy > 1e-9 && micEnergy > 6.0 * maxRecentRefHopEnergy {
                instDoubleTalk = 0.85
            } else {
                instDoubleTalk = 0.0
            }
        }

        // Fast attack on near-end speech / barge-in (~8 ms), smooth release (~110 ms) to bridge inter-syllable dips
        if instDoubleTalk > doubleTalkProb {
            doubleTalkProb = 0.15 * doubleTalkProb + 0.85 * instDoubleTalk
        } else {
            doubleTalkProb = 0.90 * doubleTalkProb + 0.10 * instDoubleTalk
        }

        // 8. Two-path adaptive weight updates (when far-end is active)
        var chosenErr = eMainHop
        var chosenEchoSliceStart = hop
        var useShadowForOutput = false

        if farEndActive {
            farEndActiveFrames += 1

            accMicEnergy = 0.85 * accMicEnergy + 0.15 * micEnergy
            accErrMainEnergy = 0.85 * accErrMainEnergy + 0.15 * eMainEnergy
            accErrShadowEnergy = 0.85 * accErrShadowEnergy + 0.15 * eShadowEnergy

            // Shadow filter adapts aggressively (unless diverging wildly)
            if eShadowEnergy > 2.5 * micEnergy + 1e-5 {
                copyShadowFromMainLocked()
                accErrShadowEnergy = accErrMainEnergy
            } else {
                let muShadow: Float = 1.0 * max(0.15, 1.0 - 0.75 * doubleTalkProb)
                updateFilterLocked(
                    wReal: &wShadowReal,
                    wImag: &wShadowImag,
                    errorHop: eShadowHop,
                    stepSize: muShadow
                )
            }

            // Main filter adapts conservatively, freezing completely during double-talk
            let dtAtten = max(0.0, 1.0 - doubleTalkProb)
            let muMain: Float = 0.60 * dtAtten * dtAtten
            if muMain > 0.01 && eMainEnergy <= 1.8 * micEnergy + 1e-5 {
                updateFilterLocked(
                    wReal: &wMainReal,
                    wImag: &wMainImag,
                    errorHop: eMainHop,
                    stepSize: muMain
                )
            }

            // Promote shadow weights -> main when shadow decisively outperforms main.
            // Shadow cannot cancel uncorrelated near-end speech, so beating main + mic is genuine echo cancellation.
            let strongEchoPathImprovement = accErrShadowEnergy < 0.75 * accErrMainEnergy
                && accErrShadowEnergy < 0.70 * accMicEnergy
            let normalShadowPromotion = doubleTalkProb < 0.40
                && accErrShadowEnergy < 0.90 * accErrMainEnergy
                && accErrShadowEnergy < 0.92 * accMicEnergy
            if normalShadowPromotion || strongEchoPathImprovement {
                copyMainFromShadowLocked()
                accErrMainEnergy = accErrShadowEnergy
                useShadowForOutput = true
            } else if accErrShadowEnergy > 1.25 * accErrMainEnergy && accErrMainEnergy < 0.85 * accMicEnergy {
                // Revert diverged shadow filter back to proven main filter
                copyShadowFromMainLocked()
                accErrShadowEnergy = accErrMainEnergy
            }

            // Hard divergence guard on main output: never emit amplified instability
            let activeErrEnergy = useShadowForOutput ? eShadowEnergy : eMainEnergy
            if activeErrEnergy > 1.8 * micEnergy + 1e-5 {
                for i in 0..<hop {
                    chosenErr[i] = micPending[micStartIndex + i]
                }
                scaleWeightsLocked(&wMainReal, &wMainImag, factor: 0.5)
                useShadowForOutput = false
                chosenEchoSliceStart = -1
            } else if useShadowForOutput {
                chosenErr = eShadowHop
            }
        }

        // 9. Spectral Residual Echo Suppressor (Wiener post-filter with 50% Hann OLA)
        var echoHopForPost = [Float](repeating: 0, count: hop)
        var activeEchoE: Float = 0
        if chosenEchoSliceStart >= 0 {
            if useShadowForOutput {
                for i in 0..<hop {
                    let v = yShadowTime[hop + i]
                    echoHopForPost[i] = v
                    activeEchoE += v * v
                }
            } else {
                for i in 0..<hop {
                    let v = yMainTime[hop + i]
                    echoHopForPost[i] = v
                    activeEchoE += v * v
                }
            }
        }

        // Track far-end-derived reverb tail envelope (immune to near-end speech poisoning)
        if farEndActive {
            let predictedResidualE = residualLeakage * activeEchoE
            reverbTailEnvelope = max(predictedResidualE, 0.88 * reverbTailEnvelope)
        }

        // Adapt empirical residual leakage and echo path gain only during high-confidence echo-only single-talk
        if farEndActive && instDoubleTalk < 0.10 && doubleTalkProb < 0.15 && instRho2 > 0.85 && activeEchoE > 1e-7 {
            let activeErrE = useShadowForOutput ? eShadowEnergy : eMainEnergy
            let measuredLeak = min(0.85, max(0.08, activeErrE / (activeEchoE + 1e-8)))
            residualLeakage = 0.90 * residualLeakage + 0.10 * measuredLeak
            if totalRefWindowEnergy > 1e-7 {
                let avgRefHopEnergy = totalRefWindowEnergy / Float(pCount)
                let measuredPathGain = min(4.0, max(0.02, activeEchoE / (avgRefHopEnergy + 1e-8)))
                echoPathPowerGain = 0.90 * echoPathPowerGain + 0.10 * measuredPathGain
            }
        }

        let startOutCount = output.count
        let suppressActive = farEndActive || hangoverSuppressActive
        applyWienerPostFilterLocked(
            currErrHop: chosenErr,
            currEchoHop: echoHopForPost,
            suppressActive: suppressActive,
            output: &output
        )

        // 10. Update ERLE telemetry (aligned to the 1-hop OLA output latency)
        var outHopEnergy: Float = 0
        for i in startOutCount..<output.count {
            let s = output[i]
            outHopEnergy += s * s
        }
        if prevHopSingleTalkActive && prevHopMicEnergy > 1e-7 {
            if erleSampleCount == 0 {
                erleMicAvg = Double(prevHopMicEnergy)
                erleOutAvg = Double(outHopEnergy)
            } else {
                erleMicAvg = 0.94 * erleMicAvg + 0.06 * Double(prevHopMicEnergy)
                erleOutAvg = 0.94 * erleOutAvg + 0.06 * Double(outHopEnergy)
            }
            erleSampleCount += 1
        }
        prevHopMicEnergy = micEnergy
        prevHopSingleTalkActive = farEndActive && doubleTalkProb < 0.30 && convergedFrames >= 4

        framesProcessed += 1
    }

    // MARK: - PBFDAF Weight Update (Overlap-Save Constrained Gradient)

    private func updateFilterLocked(
        wReal: inout [Float],
        wImag: inout [Float],
        errorHop: [Float],
        stepSize: Float
    ) {
        let hop = Self.hopSize
        let n = Self.fftSize
        let bins = Self.numBins
        let pCount = Self.partitionCount

        // Zero-pad error in first half: [0...0 (128), e (128)] for exact overlap-save gradient
        for i in 0..<hop {
            errPadTime[i] = 0
            errPadTime[hop + i] = errorHop[i]
        }
        fft256.forward(time: errPadTime, real: &errSpecReal, imag: &errSpecImag)

        // Average bin power for scale-adaptive Tikhonov regularization
        var meanPower: Float = 0
        for k in 0..<bins {
            meanPower += powerSmooth[k]
        }
        meanPower /= Float(bins)
        let reg = max(1e-5, meanPower * 0.002)

        for p in 0..<pCount {
            let histSlot = (histHead - p + pCount) % pCount
            let xOff = histSlot * bins
            let wOff = p * bins

            // Normalized frequency-domain cross-correlation gradient: E[k] * conj(X_p[k]) / (S[k] + reg)
            for k in 0..<bins {
                let er = errSpecReal[k]
                let ei = errSpecImag[k]
                let xr = xHistReal[xOff + k]
                let xi = xHistImag[xOff + k]
                let invDenom = stepSize / (powerSmooth[k] + reg)

                // (er + j ei) * (xr - j xi) = (er*xr + ei*xi) + j(ei*xr - er*xi)
                gradSpecReal[k] = (er * xr + ei * xi) * invDenom
                gradSpecImag[k] = (ei * xr - er * xi) * invDenom
            }
            gradSpecImag[0] = 0
            gradSpecImag[bins - 1] = 0

            // Enforce causal overlap-save constraint: keep time-domain taps [0..<128], zero [128..<256]
            fft256.inverse(real: gradSpecReal, imag: gradSpecImag, time: &gradTime)
            for i in hop..<n {
                gradTime[i] = 0
            }
            fft256.forward(time: gradTime, real: &gradConstrainedReal, imag: &gradConstrainedImag)

            for k in 0..<bins {
                wReal[wOff + k] += gradConstrainedReal[k]
                wImag[wOff + k] += gradConstrainedImag[k]
            }
            wImag[wOff] = 0
            wImag[wOff + bins - 1] = 0
        }
    }

    private func copyMainFromShadowLocked() {
        let count = wMainReal.count
        for i in 0..<count {
            wMainReal[i] = wShadowReal[i]
            wMainImag[i] = wShadowImag[i]
        }
    }

    private func copyShadowFromMainLocked() {
        let count = wShadowReal.count
        for i in 0..<count {
            wShadowReal[i] = wMainReal[i]
            wShadowImag[i] = wMainImag[i]
        }
    }

    private func scaleWeightsLocked(_ real: inout [Float], _ imag: inout [Float], factor: Float) {
        var f = factor
        vDSP_vsmul(real, 1, &f, &real, 1, vDSP_Length(real.count))
        vDSP_vsmul(imag, 1, &f, &imag, 1, vDSP_Length(imag.count))
    }

    // MARK: - Spectral Residual Echo Suppressor (Wiener Post-Filter)

    private func applyWienerPostFilterLocked(
        currErrHop: [Float],
        currEchoHop: [Float],
        suppressActive: Bool,
        output: inout [Float]
    ) {
        let hop = Self.hopSize
        let bins = Self.numBins

        // Form 256-sample Hann-windowed blocks from [prevHop, currHop]
        for i in 0..<hop {
            postErrBlock[i] = prevErrHop[i] * hannWindow[i]
            postErrBlock[hop + i] = currErrHop[i] * hannWindow[hop + i]
            postEchoBlock[i] = prevEchoHop[i] * hannWindow[i]
            postEchoBlock[hop + i] = currEchoHop[i] * hannWindow[hop + i]
        }

        fft256.forward(time: postErrBlock, real: &postErrReal, imag: &postErrImag)
        fft256.forward(time: postEchoBlock, real: &postEchoReal, imag: &postEchoImag)

        // Scale PBFDAF rectangular reference power into Hann-windowed echo-power units (Hann mean-square = 0.375)
        let invPartitions = 1.0 / Float(Self.partitionCount)
        let hannRefScale: Float = 0.375 * echoPathPowerGain

        var reverbSum: Float = 0
        for k in 0..<bins {
            let er = postErrReal[k]
            let ei = postErrImag[k]
            let yr = postEchoReal[k]
            let yi = postEchoImag[k]

            let ePow = er * er + ei * ei
            let yPow = yr * yr + yi * yi
            postSmoothErrPower[k] = 0.50 * postSmoothErrPower[k] + 0.50 * ePow
            postSmoothEchoPower[k] = 0.50 * postSmoothEchoPower[k] + 0.50 * yPow

            // Track fast-attack, slow-decay echo + far-end spectral envelope for nonlinear/reverb-tail suppression
            let scaledRefPow = powerSmooth[k] * invPartitions * hannRefScale
            let instEchoRef = max(yPow, scaledRefPow)
            let prevReverb = postReverbEchoPower[k]
            let nextReverb: Float
            if instEchoRef > prevReverb {
                nextReverb = 0.45 * prevReverb + 0.55 * instEchoRef
            } else {
                nextReverb = 0.88 * prevReverb + 0.12 * instEchoRef
            }
            postReverbEchoPower[k] = nextReverb
            reverbSum += nextReverb
        }
        let meanReverbEchoPow = reverbSum / Float(bins)

        // Separate far-end-only (deep -46 dB floor) from double-talk / near-end speech (fast transparent release)
        let dtBlend: Float = min(1.0, max(0.0, (doubleTalkProb - 0.12) / 0.38))
        let dtSuppressScale: Float = max(0.0, 1.0 - 0.95 * dtBlend)

        let effectiveFloor: Float
        if doubleTalkProb <= 0.12 {
            effectiveFloor = Self.farEndOnlyGainFloor // 0.005 (-46 dB)
        } else if doubleTalkProb < 0.25 {
            let t = (doubleTalkProb - 0.12) / 0.13
            effectiveFloor = Self.farEndOnlyGainFloor + t * (0.20 - Self.farEndOnlyGainFloor)
        } else {
            let t = min(1.0, (doubleTalkProb - 0.25) / 0.30)
            effectiveFloor = 0.20 + t * (0.98 - 0.20)
        }

        // Asymmetric temporal gain smoothing:
        // - Fast attack on double-talk / near-end speech so local barge-in is never clipped or muffled
        // - Smooth release into deep suppression to prevent clicks or musical noise
        let alphaDown: Float = 0.52
        let alphaUp: Float = doubleTalkProb >= 0.25 ? 0.12 : 0.35

        for k in 0..<bins {
            let rawGain: Float
            if !suppressActive {
                rawGain = 1.0
            } else {
                let pe = postSmoothErrPower[k]
                let py = postSmoothEchoPower[k]
                let pr = postReverbEchoPower[k]
                let localPrev = k > 0 ? postReverbEchoPower[k - 1] : pr
                let localNext = k + 1 < bins ? postReverbEchoPower[k + 1] : pr
                let localReverb = 0.20 * localPrev + 0.60 * pr + 0.20 * localNext

                // Model nonlinear speaker harmonics (2nd/3rd order) and broadband intermodulation/reverb tail
                let subHarm2 = k >= 2 ? postReverbEchoPower[k >> 1] : 0
                let subHarm3 = k >= 3 ? postReverbEchoPower[k / 3] : 0
                let nonlinearEcho = 0.85 * meanReverbEchoPow + 0.30 * subHarm2 + 0.45 * subHarm3

                let combinedEcho = max(py, localReverb) + nonlinearEcho
                let residualEst = residualLeakage * combinedEcho * Self.farEndOnlyOverSub * dtSuppressScale
                let wiener = (pe - residualEst) / (pe + 1e-10)
                rawGain = max(effectiveFloor, min(1.0, wiener))
            }

            let prevGain = postGainSmooth[k]
            let alpha = rawGain > prevGain ? alphaUp : alphaDown
            let g = alpha * prevGain + (1.0 - alpha) * rawGain
            postGainSmooth[k] = g

            postErrReal[k] *= g
            postErrImag[k] *= g
        }
        postErrImag[0] = 0
        postErrImag[bins - 1] = 0

        fft256.inverse(real: postErrReal, imag: postErrImag, time: &postOutBlock)

        // 50% overlap-add synthesis
        for i in 0..<hop {
            let sample = olaTail[i] + postOutBlock[i]
            let safeSample: Float
            if sample.isFinite {
                safeSample = max(-1.0, min(1.0, sample))
            } else {
                safeSample = 0
            }
            output.append(safeSample)
            olaTail[i] = postOutBlock[hop + i]
            prevErrHop[i] = currErrHop[i]
            prevEchoHop[i] = currEchoHop[i]
        }
    }

    // MARK: - Automatic Acoustic Delay Estimator (0...280 ms+ Internal Lag)

    private func updateDelayEstimateLocked(currentRefEndSample: Int) {
        let fftLen = Self.delayFFTSize
        let winLen = Self.delayWindowLength
        let maxLag = maxDelayLag4k
        let refEnd4k = currentRefEndSample / Self.delayDecimation

        let availableMic4k = min(mic4kWriteCount, winLen)
        guard availableMic4k >= 128, refEnd4k >= 128 else { return }

        // Place latest `availableMic4k` samples right-aligned at `[fftLen - availableMic4k ..< fftLen]`
        delayMicTime.withUnsafeMutableBufferPointer { $0.update(repeating: 0) }
        var micEnergy: Float = 0
        let micFillStart = fftLen - availableMic4k
        for i in 0..<availableMic4k {
            let idx = mic4kWriteCount - availableMic4k + i
            let v = mic4kRing[idx & Self.delayRingMask]
            delayMicTime[micFillStart + i] = v
            micEnergy += v * v
        }
        guard micEnergy > 1e-6 else { return }

        // Gather `fftLen` reference samples ending at `refEnd4k`
        let oldestRef4k = max(0, ref4kWriteCount - Self.delayRingCapacity)
        delayRefPrefixEnergy[0] = 0
        for i in 0..<fftLen {
            let idx = refEnd4k - fftLen + i
            let v: Float
            if idx >= oldestRef4k && idx < ref4kWriteCount {
                v = ref4kRing[idx & Self.delayRingMask]
            } else {
                v = 0
            }
            delayRefTime[i] = v
            delayRefPrefixEnergy[i + 1] = delayRefPrefixEnergy[i] + v * v
        }
        guard delayRefPrefixEnergy[fftLen] > 1e-6 else { return }

        // Cross-correlation via 2048-point real FFT:
        // C[d] = sum_{n=0}^{availableMic4k-1} m[n] * r[micFillStart + n - d]
        fftDelay.forward(time: delayMicTime, real: &delayMicReal, imag: &delayMicImag)
        fftDelay.forward(time: delayRefTime, real: &delayRefReal, imag: &delayRefImag)

        let bins = fftLen / 2 + 1
        for k in 0..<bins {
            let mr = delayMicReal[k]
            let mi = delayMicImag[k]
            let rr = delayRefReal[k]
            let ri = delayRefImag[k]
            // M[k] * conj(R[k])
            delayCorrReal[k] = mr * rr + mi * ri
            delayCorrImag[k] = mi * rr - mr * ri
        }
        delayCorrImag[0] = 0
        delayCorrImag[bins - 1] = 0

        fftDelay.inverse(real: delayCorrReal, imag: delayCorrImag, time: &delayCorrTime)

        var bestLag4k = 0
        var bestNorm: Float = 0
        let searchableMaxLag = min(maxLag, micFillStart)

        for lag in 0...searchableMaxLag {
            let refSliceStart = micFillStart - lag
            let refSliceEnd = refSliceStart + availableMic4k
            let refEnergy = delayRefPrefixEnergy[refSliceEnd] - delayRefPrefixEnergy[refSliceStart]
            guard refEnergy > 1e-6 else { continue }
            let norm = abs(delayCorrTime[lag]) / sqrtf(micEnergy * refEnergy + 1e-10)
            if norm > bestNorm {
                bestNorm = norm
                bestLag4k = lag
            }
        }

        // Require meaningful correlation to trust delay estimate
        let threshold: Float = delayLocked ? 0.30 : 0.24
        guard bestNorm >= threshold else { return }

        let candidateDelay16k = bestLag4k * Self.delayDecimation

        if !delayLocked {
            estimatedDelaySamples = candidateDelay16k
            delayLocked = true
            lastCandidateDelaySamples = candidateDelay16k
            consistentDelayHits = 1
            applyBulkDelayIfNeededLocked(targetDelaySamples: candidateDelay16k, currentRefEndSample: currentRefEndSample)
            return
        }

        // Track consistency before re-centering bulk delay on an already-locked filter
        if abs(candidateDelay16k - lastCandidateDelaySamples) <= Self.hopSize * 2 {
            consistentDelayHits += 1
        } else {
            lastCandidateDelaySamples = candidateDelay16k
            consistentDelayHits = 1
        }

        if consistentDelayHits >= 2 || bestNorm >= 0.45 {
            estimatedDelaySamples = candidateDelay16k
            applyBulkDelayIfNeededLocked(targetDelaySamples: candidateDelay16k, currentRefEndSample: currentRefEndSample)
        }
    }

    private func applyBulkDelayIfNeededLocked(targetDelaySamples: Int, currentRefEndSample: Int) {
        let hop = Self.hopSize
        let activeSpan = Self.partitionCount * hop // 2048 samples = 128 ms

        // Keep bulkDelay unchanged if target delay already sits comfortably inside the active filter span
        let minComfortable = bulkDelaySamples + (bulkDelaySamples == 0 ? 0 : hop)
        let maxComfortable = bulkDelaySamples + activeSpan - 4 * hop // leave >= 32 ms tail headroom
        if targetDelaySamples >= minComfortable && targetDelaySamples <= maxComfortable {
            return
        }

        // Place bulk delay 2 hops (16 ms) before the estimated peak so early reflections stay inside partition 0..2
        let desiredRaw = max(0, targetDelaySamples - 2 * hop)
        let newBulkDelay = (desiredRaw / hop) * hop
        guard newBulkDelay != bulkDelaySamples else { return }

        bulkDelaySamples = newBulkDelay
        resetAdaptiveFiltersLocked()
        backfillPartitionHistoryLocked(currentRefEndSample: currentRefEndSample)
    }

    /// Pre-populates the PBFDAF frequency-domain reference delay line immediately after a bulk-delay shift
    /// so the adaptive filter begins converging on the very next hop without waiting 128 ms to refill.
    private func backfillPartitionHistoryLocked(currentRefEndSample: Int) {
        let hop = Self.hopSize
        let n = Self.fftSize
        let bins = Self.numBins
        let pCount = Self.partitionCount

        for p in stride(from: pCount - 1, through: 1, by: -1) {
            let endSample = currentRefEndSample - bulkDelaySamples - p * hop
            readRefWindowLocked(endingAt: endSample, count: n, into: &refBlockTime)
            fft256.forward(time: refBlockTime, real: &xCurrReal, imag: &xCurrImag)
            histHead = (histHead + 1) % pCount
            let off = histHead * bins
            for k in 0..<bins {
                xHistReal[off + k] = xCurrReal[k]
                xHistImag[off + k] = xCurrImag[k]
            }
        }
    }

    private func readRefWindowLocked(endingAt endExclusive: Int, count: Int, into destination: inout [Float]) {
        let oldestAvailable = max(0, refWriteCount - Self.refRingCapacity)
        let start = endExclusive - count
        for i in 0..<count {
            let idx = start + i
            if idx >= oldestAvailable && idx < refWriteCount {
                destination[i] = refRing[idx & Self.refRingMask]
            } else {
                destination[i] = 0
            }
        }
    }

    // MARK: - AVAudioPCMBuffer Helpers

    private func makeOutputBuffer(from samples: [Float]) -> AVAudioPCMBuffer? {
        let frameCount = AVAudioFrameCount(samples.count)
        guard frameCount > 0,
              let buffer = AVAudioPCMBuffer(pcmFormat: outputFormat, frameCapacity: frameCount),
              let channelData = buffer.floatChannelData?[0] else {
            return nil
        }
        buffer.frameLength = frameCount
        samples.withUnsafeBufferPointer { src in
            if let base = src.baseAddress {
                channelData.update(from: base, count: samples.count)
            }
        }
        return buffer
    }

    private static func extractMonoSamples(from buffer: AVAudioPCMBuffer) -> [Float]? {
        let frames = Int(buffer.frameLength)
        guard frames > 0, let channelData = buffer.floatChannelData else { return nil }
        let channels = Int(buffer.format.channelCount)
        guard channels > 0 else { return nil }

        if channels == 1 {
            return Array(UnsafeBufferPointer(start: channelData[0], count: frames))
        }

        var mono = [Float](repeating: 0, count: frames)
        let inv = 1.0 / Float(channels)
        for f in 0..<frames {
            var sum: Float = 0
            for c in 0..<channels {
                sum += channelData[c][f]
            }
            mono[f] = sum * inv
        }
        return mono
    }
}

// MARK: - Accelerate Split-Complex Real DFT Wrapper (Zero Deprecation Warnings)

private final class RealFFT {
    let length: Int
    let halfLength: Int
    let numBins: Int

    private let forwardSetup: vDSP_DFT_Setup
    private let inverseSetup: vDSP_DFT_Setup

    private var inReal: [Float]
    private var inImag: [Float]
    private var outReal: [Float]
    private var outImag: [Float]

    init(length: Int) {
        precondition(length >= 16 && (length & (length - 1)) == 0, "RealFFT length must be a power of 2 >= 16")
        self.length = length
        self.halfLength = length / 2
        self.numBins = length / 2 + 1

        self.forwardSetup = vDSP_DFT_zrop_CreateSetup(nil, vDSP_Length(length), .FORWARD)!
        self.inverseSetup = vDSP_DFT_zrop_CreateSetup(nil, vDSP_Length(length), .INVERSE)!

        self.inReal = [Float](repeating: 0, count: halfLength)
        self.inImag = [Float](repeating: 0, count: halfLength)
        self.outReal = [Float](repeating: 0, count: halfLength)
        self.outImag = [Float](repeating: 0, count: halfLength)
    }

    deinit {
        vDSP_DFT_DestroySetup(forwardSetup)
        vDSP_DFT_DestroySetup(inverseSetup)
    }

    /// Standard real-to-complex DFT: `X[k] = sum_{n=0}^{N-1} x[n] * exp(-j 2*pi k n / N)` for `k = 0...N/2`.
    func forward(time: [Float], real: inout [Float], imag: inout [Float]) {
        for i in 0..<halfLength {
            inReal[i] = time[2 * i]
            inImag[i] = time[2 * i + 1]
        }

        vDSP_DFT_Execute(forwardSetup, inReal, inImag, &outReal, &outImag)

        // vDSP_DFT_zrop forward outputs 2 * DFT(x) with DC in outReal[0] and Nyquist in outImag[0]
        real[0] = outReal[0] * 0.5
        imag[0] = 0
        real[halfLength] = outImag[0] * 0.5
        imag[halfLength] = 0

        for k in 1..<halfLength {
            real[k] = outReal[k] * 0.5
            imag[k] = outImag[k] * 0.5
        }
    }

    /// Standard complex-to-real inverse DFT: `x[n] = (1/N) sum_{k=0}^{N-1} X[k] * exp(+j 2*pi k n / N)`.
    func inverse(real: [Float], imag: [Float], time: inout [Float]) {
        inReal[0] = real[0]
        inImag[0] = real[halfLength]
        for k in 1..<halfLength {
            inReal[k] = real[k]
            inImag[k] = imag[k]
        }

        vDSP_DFT_Execute(inverseSetup, inReal, inImag, &outReal, &outImag)

        let invScale = 1.0 / Float(length)
        for i in 0..<halfLength {
            time[2 * i] = outReal[i] * invScale
            time[2 * i + 1] = outImag[i] * invScale
        }
    }
}

// MARK: - 80 Hz High-Pass DC / Rumble Filter

private struct HighPassFilter80Hz {
    private let alpha: Float
    private let gain: Float
    private var prevX: Float = 0
    private var prevY: Float = 0

    init(sampleRate: Double, cutoffHz: Double = 70.0) {
        let rc = 1.0 / (2.0 * Double.pi * cutoffHz)
        let dt = 1.0 / sampleRate
        let a = Float(rc / (rc + dt))
        self.alpha = a
        // Exact unity passband gain at high frequencies (bilinear normalization)
        self.gain = 0.5 * (1.0 + a)
    }

    mutating func process(_ x: Float) -> Float {
        let y = alpha * prevY + gain * (x - prevX)
        prevX = x
        prevY = y
        return y
    }

    mutating func reset() {
        prevX = 0
        prevY = 0
    }
}

// MARK: - Stateful Linear Resampler with Lightweight Anti-Aliasing Low-Pass

private struct StreamingLinearResampler {
    private let targetSampleRate: Double
    private var lastSourceSampleRate: Double = 0
    private var phase: Double = 0
    private var hasPreviousSample: Bool = false
    private var previousSample: Float = 0

    // 2nd-order Butterworth anti-aliasing low-pass when downsampling (e.g. 48 kHz -> 16 kHz)
    private var useAntiAlias: Bool = false
    private var b0: Float = 1
    private var b1: Float = 0
    private var b2: Float = 0
    private var a1: Float = 0
    private var a2: Float = 0
    private var z1: Float = 0
    private var z2: Float = 0

    init(targetSampleRate: Double) {
        self.targetSampleRate = targetSampleRate
    }

    mutating func reset() {
        lastSourceSampleRate = 0
        phase = 0
        hasPreviousSample = false
        previousSample = 0
        useAntiAlias = false
        z1 = 0
        z2 = 0
    }

    mutating func process(_ input: [Float], sourceSampleRate: Double) -> [Float] {
        guard !input.isEmpty, sourceSampleRate.isFinite, sourceSampleRate > 0 else { return [] }

        if abs(sourceSampleRate - targetSampleRate) < 1.0 {
            if abs(lastSourceSampleRate - sourceSampleRate) >= 1.0 {
                reset()
                lastSourceSampleRate = sourceSampleRate
            }
            return input
        }

        if abs(lastSourceSampleRate - sourceSampleRate) >= 1.0 {
            configure(for: sourceSampleRate)
        }

        // Apply optional anti-aliasing low-pass before decimation
        let filtered: [Float]
        if useAntiAlias {
            var temp = [Float](repeating: 0, count: input.count)
            for i in 0..<input.count {
                let x = input[i].isFinite ? input[i] : 0
                let y = b0 * x + z1
                z1 = b1 * x - a1 * y + z2
                z2 = b2 * x - a2 * y
                temp[i] = y
            }
            filtered = temp
        } else {
            filtered = input
        }

        let step = sourceSampleRate / targetSampleRate
        let estimatedCount = Int(ceil(Double(filtered.count) / step)) + 2
        var output = [Float]()
        output.reserveCapacity(max(0, estimatedCount))

        let count = filtered.count
        var cursor = phase

        while cursor < Double(count) {
            let idx = Int(floor(cursor))
            let frac = Float(cursor - Double(idx))
            let s0: Float
            let s1: Float
            if idx < 0 {
                s0 = hasPreviousSample ? previousSample : filtered[0]
                s1 = filtered[0]
            } else if idx + 1 < count {
                s0 = filtered[idx]
                s1 = filtered[idx + 1]
            } else {
                // Need the next chunk's first sample to interpolate beyond the last sample
                break
            }
            output.append(s0 + (s1 - s0) * frac)
            cursor += step
        }

        previousSample = filtered[count - 1]
        hasPreviousSample = true
        phase = cursor - Double(count)
        return output
    }

    private mutating func configure(for sourceSampleRate: Double) {
        reset()
        lastSourceSampleRate = sourceSampleRate

        if sourceSampleRate > targetSampleRate * 1.05 {
            // 2nd-order Butterworth low-pass at 0.44 * targetSampleRate (~7,040 Hz for 16 kHz output)
            let cutoff = min(targetSampleRate * 0.44, sourceSampleRate * 0.45)
            let omega = 2.0 * Double.pi * cutoff / sourceSampleRate
            let sinW = sin(omega)
            let cosW = cos(omega)
            let alpha = sinW / sqrt(2.0)
            let norm = 1.0 / (1.0 + alpha)

            b0 = Float(((1.0 - cosW) * 0.5) * norm)
            b1 = Float((1.0 - cosW) * norm)
            b2 = b0
            a1 = Float((-2.0 * cosW) * norm)
            a2 = Float((1.0 - alpha) * norm)
            useAntiAlias = true
        }
    }
}
