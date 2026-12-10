// Ported from macos/Sources/CueCore/Audio/AcousticEchoCanceller.swift @ upstream 3c93cab
// State, public API and the per-hop pipeline. Filter update, post-filter and delay estimator are in
// AcousticEchoCanceller.Filters.cs; FFT, high-pass and resampler in AcousticEchoCanceller.Dsp.cs.
// Windows: AVAudioPCMBuffer overloads take AudioFrame (already mono); Accelerate calls are plain loops; per-hop
// Swift array copies are preallocated scratch buffers; stream sample counters are long.

namespace Cue.Core.Audio;

/// <summary>Runtime telemetry snapshot from <see cref="AcousticEchoCanceller"/>.</summary>
public sealed record AECStats(int FramesProcessed, double EstimatedDelayMs, double ErleDB, int FarEndActiveFrames);

/// <summary>
/// Real-time acoustic echo canceller:
/// <list type="bullet">
/// <item>16 kHz mono float32, 128-sample hop (8 ms), 256-sample FFT (50% overlap-save), 16 partitions (128 ms).</item>
/// <item>Two-path partitioned-block frequency-domain NLMS (shadow + main adaptive filters).</item>
/// <item>Automatic acoustic delay estimator covering up to 280 ms internal lag.</item>
/// <item>Causal microphone alignment FIFO (512 samples = 32 ms) for late-arriving reference frames.</item>
/// <item>High-pass DC/rumble filter on both paths, double-talk detector, Wiener residual echo suppressor.</item>
/// </list>
/// Thread-safe.
/// </summary>
public sealed partial class AcousticEchoCanceller
{
    public const double ProcessingSampleRate = 16_000;
    public const int HopSize = 128;
    public const int FftSize = 256;
    public const int NumBins = 129;
    public const int PartitionCount = 16;

    /// <summary>Fixed causal alignment delay applied to 16 kHz microphone samples (32 ms).</summary>
    public const int DefaultMicAlignmentDelaySamples = 512;

    // Maximum supported custom causal microphone alignment delay (256 ms at 16 kHz).
    private const int MaxMicAlignmentDelaySamples = 4_096;

    // Rolling reference ring buffer (~4.1 s at 16 kHz, power of 2 for masking).
    private const int RefRingCapacity = 65_536;
    private const int RefRingMask = RefRingCapacity - 1;

    // Delay estimator operates on 4x-decimated (4 kHz) signals covering 0...280 ms internal lag.
    private const int DelayDecimation = 4;
    private const int DelayFftSize = 4096;
    private const int DelayWindowLength = 1024; // 256 ms window at 4 kHz
    private const int BaseAcousticMaxLag4k = 960; // 240 ms true acoustic delay at 4 kHz
    private const int DelayMaxLag4k = 1120; // 280 ms internal lag at 4 kHz
    private const int DelayRingCapacity = 16_384;
    private const int DelayRingMask = DelayRingCapacity - 1;

    // Live-stream synchronization headroom (~100 ms) before snapping a stale cursor to the live reference.
    private const int MaxLiveLeadSamples = 1600;

    // Deep residual echo suppressor tuning (far-end-only vs double-talk).
    private const int FarEndHangoverDurationHops = 10; // 80 ms reverb-tail hangover at 8 ms/hop
    private const float FarEndOnlyGainFloor = 0.005f; // -46 dB deep suppression floor
    private const float FarEndOnlyOverSub = 2.8f; // over-subtraction for nonlinear/reverb residuals

    private readonly int _maxDelayLag4k;
    private readonly Lock _lock = new();

    private readonly RealFFT _fft256 = new(FftSize);
    private readonly RealFFT _fftDelay = new(DelayFftSize);

    // Streaming resamplers & DC/rumble blockers (mutable structs: must not be readonly).
    private StreamingLinearResampler _refResampler = new(ProcessingSampleRate);
    private StreamingLinearResampler _micResampler = new(ProcessingSampleRate);
    private HighPassFilter80Hz _refHpf = new(ProcessingSampleRate);
    private HighPassFilter80Hz _micHpf = new(ProcessingSampleRate);

    // Fixed circular FIFO delaying 16 kHz mic samples for causal alignment against late reference arrivals.
    private readonly float[] _micDelayFifo;
    private int _micDelayFifoIndex;

    // Rolling 16 kHz reference ring buffer & stream alignment cursor.
    private readonly float[] _refRing = new float[RefRingCapacity];
    private long _refWriteCount;
    private long _refCursor;

    // Pending 16 kHz microphone samples awaiting full 128-sample hops.
    private readonly List<float> _micPending = [];
    private int _micPendingReadIndex;

    // 4 kHz decimated history for automatic acoustic delay estimation.
    private readonly float[] _ref4kRing = new float[DelayRingCapacity];
    private long _ref4kWriteCount;
    private float _ref4kDecimSum;
    private int _ref4kDecimCount;

    private readonly float[] _mic4kRing = new float[DelayRingCapacity];
    private long _mic4kWriteCount;

    // Estimated acoustic delay & quantized bulk delay (in 16 kHz samples).
    private int _bulkDelaySamples;
    private int _estimatedDelaySamples;
    private bool _delayLocked;
    private int _lastCandidateDelaySamples = -1;
    private int _consistentDelayHits;
    private int _hopsSinceDelayEstimate;

    // PBFDAF state: flattened [partition * numBins + bin].
    private readonly float[] _xHistReal = new float[PartitionCount * NumBins];
    private readonly float[] _xHistImag = new float[PartitionCount * NumBins];
    private int _histHead;

    private readonly float[] _wMainReal = new float[PartitionCount * NumBins];
    private readonly float[] _wMainImag = new float[PartitionCount * NumBins];
    private readonly float[] _wShadowReal = new float[PartitionCount * NumBins];
    private readonly float[] _wShadowImag = new float[PartitionCount * NumBins];

    private readonly float[] _powerSmooth = new float[NumBins];
    private readonly float[] _refHopEnergies = new float[PartitionCount];
    private int _refHopEnergyHead;

    // PBFDAF per-hop scratch buffers.
    private readonly float[] _refBlockTime = new float[FftSize];
    private readonly float[] _xCurrReal = new float[NumBins];
    private readonly float[] _xCurrImag = new float[NumBins];
    private readonly float[] _yMainReal = new float[NumBins];
    private readonly float[] _yMainImag = new float[NumBins];
    private readonly float[] _yShadowReal = new float[NumBins];
    private readonly float[] _yShadowImag = new float[NumBins];
    private readonly float[] _yMainTime = new float[FftSize];
    private readonly float[] _yShadowTime = new float[FftSize];
    private readonly float[] _eMainHop = new float[HopSize];
    private readonly float[] _eShadowHop = new float[HopSize];
    private readonly float[] _chosenErr = new float[HopSize];
    private readonly float[] _echoHopForPost = new float[HopSize];

    // Double-talk & two-path control accumulators.
    private float _doubleTalkProb;
    private float _accMicEnergy;
    private float _accErrMainEnergy;
    private float _accErrShadowEnergy;
    private float _smoothMicEnergy;
    private float _smoothYMainEnergy;
    private float _smoothErrMainEnergy;
    private float _smoothRho2;
    private int _convergedFrames;

    private float _residualLeakage = 0.25f;
    private float _echoPathPowerGain = 0.25f;
    private float _reverbTailEnvelope;
    private int _farEndHangoverHops;

    // Telemetry state.
    private int _framesProcessed;
    private int _farEndActiveFrames;
    private float _prevHopMicEnergy;
    private bool _prevHopSingleTalkActive;
    private double _erleMicAvg;
    private double _erleOutAvg;
    private int _erleSampleCount;

    public AcousticEchoCanceller(int micAlignmentDelaySamples = DefaultMicAlignmentDelaySamples)
    {
        var clampedAlignment = Math.Max(0, Math.Min(MaxMicAlignmentDelaySamples, micAlignmentDelaySamples));
        MicAlignmentDelaySamples = clampedAlignment;
        _micDelayFifo = new float[clampedAlignment];
        var alignmentLag4k = (clampedAlignment + DelayDecimation - 1) / DelayDecimation;
        _maxDelayLag4k = Math.Min(
            DelayFftSize - DelayWindowLength,
            Math.Max(DelayMaxLag4k, BaseAcousticMaxLag4k + alignmentLag4k));

        // Periodic Hann window: w[i] + w[i + hopSize] == 1.0 exactly for 50% overlap-add.
        for (var i = 0; i < FftSize; i++)
        {
            _hannWindow[i] = 0.5f * (1.0f - MathF.Cos(2.0f * MathF.PI * i / FftSize));
        }

        Array.Fill(_postGainSmooth, 1.0f);
    }

    /// <summary>Configured causal microphone alignment delay in 16 kHz samples.</summary>
    public int MicAlignmentDelaySamples { get; }

    /// <summary>Feeds far-end reference samples at an arbitrary sample rate.</summary>
    public void FeedReference(ReadOnlySpan<float> samples, double sampleRate)
    {
        if (samples.IsEmpty || !double.IsFinite(sampleRate) || sampleRate <= 0)
        {
            return;
        }

        lock (_lock)
        {
            FeedReferenceLocked(samples, sampleRate);
        }
    }

    /// <summary>Feeds a far-end reference frame.</summary>
    public void FeedReference(AudioFrame frame) => FeedReference(frame.Samples.Span, frame.SampleRate);

    /// <summary>Processes near-end samples at any rate, returning echo-cancelled 16 kHz mono samples.</summary>
    public float[] ProcessMicrophone(ReadOnlySpan<float> samples, double sampleRate)
    {
        if (samples.IsEmpty || !double.IsFinite(sampleRate) || sampleRate <= 0)
        {
            return [];
        }

        lock (_lock)
        {
            return ProcessMicrophoneLocked(samples, sampleRate);
        }
    }

    /// <summary>
    /// Processes a near-end frame, returning an echo-cancelled 16 kHz frame, or null if less than one 8 ms hop
    /// has accumulated.
    /// </summary>
    public AudioFrame? ProcessMicrophone(AudioFrame frame)
    {
        if (frame.Samples.IsEmpty || frame.SampleRate <= 0)
        {
            return null;
        }

        float[] cleaned;
        int carried;
        lock (_lock)
        {
            carried = _micPending.Count - _micPendingReadIndex;
            cleaned = ProcessMicrophoneLocked(frame.Samples.Span, frame.SampleRate);
        }

        if (cleaned.Length == 0)
        {
            return null;
        }

        // Windows: AudioFrame carries a capture time (AVAudioPCMBuffer does not). The first output sample predates
        // this frame by the samples carried over, the alignment FIFO and the one-hop overlap-add latency.
        var lag = (carried + MicAlignmentDelaySamples + HopSize) / ProcessingSampleRate;
        return new AudioFrame(cleaned, (int)ProcessingSampleRate, frame.CapturedAt.AddSeconds(-lag));
    }

    /// <summary>Thread-safe snapshot of frames processed, estimated acoustic delay and ERLE.</summary>
    public AECStats SnapshotStats()
    {
        lock (_lock)
        {
            var erle = 0.0;
            if (_erleSampleCount > 0 && double.IsFinite(_erleMicAvg) && double.IsFinite(_erleOutAvg) && _erleMicAvg > 1e-12)
            {
                var ratio = (_erleMicAvg + 1e-12) / (Math.Max(0.0, _erleOutAvg) + 1e-12);
                var rawDb = 10.0 * Math.Log10(ratio);
                erle = double.IsFinite(rawDb) ? Math.Max(0.0, Math.Min(60.0, rawDb)) : 0.0;
            }

            var netAcousticDelayMs = Math.Max(
                0.0,
                (_estimatedDelaySamples - MicAlignmentDelaySamples) * 1000.0 / ProcessingSampleRate);

            return new AECStats(_framesProcessed, netAcousticDelayMs, erle, _farEndActiveFrames);
        }
    }

    /// <summary>Resets adaptive filter weights, delay estimates, ring buffers and telemetry.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _refResampler.Reset();
            _micResampler.Reset();
            _refHpf.Reset();
            _micHpf.Reset();

            Array.Clear(_micDelayFifo);
            _micDelayFifoIndex = 0;

            Array.Clear(_refRing);
            _refWriteCount = 0;
            _refCursor = 0;
            _micPending.Clear();
            _micPendingReadIndex = 0;

            Array.Clear(_ref4kRing);
            _ref4kWriteCount = 0;
            _ref4kDecimSum = 0;
            _ref4kDecimCount = 0;
            Array.Clear(_mic4kRing);
            _mic4kWriteCount = 0;

            _bulkDelaySamples = 0;
            _estimatedDelaySamples = 0;
            _delayLocked = false;
            _lastCandidateDelaySamples = -1;
            _consistentDelayHits = 0;
            _hopsSinceDelayEstimate = 0;

            ResetAdaptiveFiltersLocked();

            Array.Clear(_prevErrHop);
            Array.Clear(_prevEchoHop);
            Array.Clear(_olaTail);
            Array.Clear(_postSmoothErrPower);
            Array.Clear(_postSmoothEchoPower);
            Array.Clear(_postReverbEchoPower);
            Array.Fill(_postGainSmooth, 1.0f);
            _residualLeakage = 0.25f;
            _echoPathPowerGain = 0.25f;
            _reverbTailEnvelope = 0;
            _farEndHangoverHops = 0;

            _framesProcessed = 0;
            _farEndActiveFrames = 0;
            _prevHopMicEnergy = 0;
            _prevHopSingleTalkActive = false;
            _erleMicAvg = 0;
            _erleOutAvg = 0;
            _erleSampleCount = 0;
        }
    }

    private void ResetAdaptiveFiltersLocked()
    {
        Array.Clear(_xHistReal);
        Array.Clear(_xHistImag);
        _histHead = 0;
        Array.Clear(_wMainReal);
        Array.Clear(_wMainImag);
        Array.Clear(_wShadowReal);
        Array.Clear(_wShadowImag);
        Array.Clear(_powerSmooth);
        Array.Clear(_refHopEnergies);
        _refHopEnergyHead = 0;

        _doubleTalkProb = 0;
        _accMicEnergy = 0;
        _accErrMainEnergy = 0;
        _accErrShadowEnergy = 0;
        _smoothMicEnergy = 0;
        _smoothYMainEnergy = 0;
        _smoothErrMainEnergy = 0;
        _smoothRho2 = 0;
        _convergedFrames = 0;
    }

    private void FeedReferenceLocked(ReadOnlySpan<float> samples, double sampleRate)
    {
        var resampled = _refResampler.Process(samples, sampleRate);
        const float invDecim = 1.0f / DelayDecimation;
        foreach (var sample in resampled)
        {
            var clean = _refHpf.Process(float.IsFinite(sample) ? sample : 0);
            _refRing[(int)(_refWriteCount & RefRingMask)] = clean;
            _refWriteCount++;

            _ref4kDecimSum += clean;
            _ref4kDecimCount++;
            if (_ref4kDecimCount == DelayDecimation)
            {
                _ref4kRing[(int)(_ref4kWriteCount & DelayRingMask)] = _ref4kDecimSum * invDecim;
                _ref4kWriteCount++;
                _ref4kDecimSum = 0;
                _ref4kDecimCount = 0;
            }
        }
    }

    private float[] ProcessMicrophoneLocked(ReadOnlySpan<float> samples, double sampleRate)
    {
        var resampled = _micResampler.Process(samples, sampleRate);
        if (resampled.IsEmpty)
        {
            return [];
        }

        foreach (var sample in resampled)
        {
            var filtered = _micHpf.Process(float.IsFinite(sample) ? sample : 0);
            if (MicAlignmentDelaySamples > 0)
            {
                var delayed = _micDelayFifo[_micDelayFifoIndex];
                _micDelayFifo[_micDelayFifoIndex] = filtered;
                _micDelayFifoIndex++;
                if (_micDelayFifoIndex == MicAlignmentDelaySamples)
                {
                    _micDelayFifoIndex = 0;
                }

                _micPending.Add(delayed);
            }
            else
            {
                _micPending.Add(filtered);
            }
        }

        var available = _micPending.Count - _micPendingReadIndex;
        var numHops = available / HopSize;
        if (numHops <= 0)
        {
            return [];
        }

        // Keep the reference read cursor synchronized with the live reference stream while preserving exact
        // sample-for-sample alignment for interleaved chunks or offline batch calls.
        var batchSamples = numHops * HopSize;
        if (_refWriteCount > 0)
        {
            var projectedEnd = _refCursor + batchSamples;
            if (_refWriteCount - projectedEnd > MaxLiveLeadSamples)
            {
                var oldestValid = Math.Max(0, _refWriteCount - RefRingCapacity);
                _refCursor = Math.Max(oldestValid, _refWriteCount - batchSamples);
            }
        }

        var output = new float[batchSamples];
        for (var h = 0; h < numHops; h++)
        {
            var start = _micPendingReadIndex;
            _micPendingReadIndex += HopSize;
            ProcessSingleHopLocked(start, output.AsSpan(h * HopSize, HopSize));
        }

        // Compact the pending buffer when consumed.
        if (_micPendingReadIndex >= _micPending.Count)
        {
            _micPending.Clear();
            _micPendingReadIndex = 0;
        }
        else if (_micPendingReadIndex >= 1024)
        {
            _micPending.RemoveRange(0, _micPendingReadIndex);
            _micPendingReadIndex = 0;
        }

        return output;
    }

    private void ProcessSingleHopLocked(int micStartIndex, Span<float> output)
    {
        const int hop = HopSize;
        const int n = FftSize;
        const int bins = NumBins;
        const int pCount = PartitionCount;
        var mic = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_micPending).Slice(micStartIndex, hop);

        // 1. Append the 4x-decimated mic hop to the delay estimator ring.
        const float invDecim = 1.0f / DelayDecimation;
        for (var micIdx = 0; micIdx < hop; micIdx += DelayDecimation)
        {
            var avg = (mic[micIdx] + mic[micIdx + 1] + mic[micIdx + 2] + mic[micIdx + 3]) * invDecim;
            _mic4kRing[(int)(_mic4kWriteCount & DelayRingMask)] = avg;
            _mic4kWriteCount++;
        }

        // Advance the reference cursor for this hop (clamped to written samples).
        var currentRefEnd = Math.Min(_refCursor + hop, _refWriteCount);
        _refCursor = currentRefEnd;

        // 2. Periodically run the delay estimator. Freeze a locked delay during active double-talk so near-end
        // speech cannot hijack the bulk delay and reset the PBFDAF.
        _hopsSinceDelayEstimate++;
        var delayInterval = _delayLocked ? 24 : 8;
        if (_framesProcessed >= 8 && _hopsSinceDelayEstimate >= delayInterval && _refWriteCount >= hop)
        {
            _hopsSinceDelayEstimate = 0;
            if (!(_delayLocked && _doubleTalkProb > 0.25f))
            {
                UpdateDelayEstimateLocked(currentRefEnd);
            }
        }

        // 3. Gather the 256-sample aligned reference block [prevHop, currHop] at the bulk delay.
        ReadRefWindowLocked(currentRefEnd - _bulkDelaySamples, _refBlockTime);

        // Current reference hop energy & rolling active-window energy across all partitions.
        float currRefHopEnergy = 0;
        for (var i = hop; i < n; i++)
        {
            var v = _refBlockTime[i];
            currRefHopEnergy += v * v;
        }

        _refHopEnergies[_refHopEnergyHead] = currRefHopEnergy;
        _refHopEnergyHead = (_refHopEnergyHead + 1) % pCount;

        float totalRefWindowEnergy = 0;
        float maxRecentRefHopEnergy = 0;
        foreach (var e in _refHopEnergies)
        {
            totalRefWindowEnergy += e;
            if (e > maxRecentRefHopEnergy)
            {
                maxRecentRefHopEnergy = e;
            }
        }

        var farEndActive = totalRefWindowEnergy > 1e-6f;
        var inFarEndHangover = !farEndActive && _farEndHangoverHops > 0;
        if (farEndActive)
        {
            _farEndHangoverHops = FarEndHangoverDurationHops;
        }

        // 4. Forward FFT of the aligned reference block & push into the partition history ring.
        _fft256.Forward(_refBlockTime, _xCurrReal, _xCurrImag);
        _histHead = (_histHead + 1) % pCount;
        var headOffset = _histHead * bins;
        _xCurrReal.CopyTo(_xHistReal, headOffset);
        _xCurrImag.CopyTo(_xHistImag, headOffset);

        // Smoothed total spectral reference power across all partitions.
        UpdatePowerSmoothLocked();

        // 5. Frequency-domain overlap-save convolution for both main and shadow filters.
        Array.Clear(_yMainReal);
        Array.Clear(_yMainImag);
        Array.Clear(_yShadowReal);
        Array.Clear(_yShadowImag);

        for (var p = 0; p < pCount; p++)
        {
            var xOff = (_histHead - p + pCount) % pCount * bins;
            var wOff = p * bins;
            AccumulateProduct(xOff, _wMainReal, _wMainImag, wOff, _yMainReal, _yMainImag);
            AccumulateProduct(xOff, _wShadowReal, _wShadowImag, wOff, _yShadowReal, _yShadowImag);
        }

        _fft256.Inverse(_yMainReal, _yMainImag, _yMainTime);
        _fft256.Inverse(_yShadowReal, _yShadowImag, _yShadowTime);

        // 6. Time-domain errors (valid linear convolution lives in the second half [128..<256]).
        float micEnergy = 0;
        float yMainEnergy = 0;
        float eMainEnergy = 0;
        float eShadowEnergy = 0;
        float rDy = 0;

        for (var i = 0; i < hop; i++)
        {
            var m = mic[i];
            var ym = _yMainTime[hop + i];
            var ys = _yShadowTime[hop + i];
            var em = m - ym;
            var es = m - ys;
            _eMainHop[i] = em;
            _eShadowHop[i] = es;
            micEnergy += m * m;
            yMainEnergy += ym * ym;
            eMainEnergy += em * em;
            eShadowEnergy += es * es;
            rDy += m * ym;
        }

        // 7. Double-talk detection.
        _smoothMicEnergy = (0.80f * _smoothMicEnergy) + (0.20f * micEnergy);
        _smoothYMainEnergy = (0.80f * _smoothYMainEnergy) + (0.20f * yMainEnergy);
        _smoothErrMainEnergy = (0.80f * _smoothErrMainEnergy) + (0.20f * eMainEnergy);

        float instRho2 = 0;
        if (rDy > 0 && micEnergy > 1e-9f && yMainEnergy > 1e-9f)
        {
            instRho2 = Math.Min(1.0f, rDy * rDy / ((micEnergy * yMainEnergy) + 1e-12f));
        }

        _smoothRho2 = (0.75f * _smoothRho2) + (0.25f * instRho2);

        if (farEndActive && yMainEnergy > 0.25f * micEnergy && eMainEnergy < 0.45f * micEnergy)
        {
            _convergedFrames = Math.Min(10_000, _convergedFrames + 1);
        }

        var hangoverSuppressActive = inFarEndHangover;
        float instDoubleTalk;
        if (!farEndActive)
        {
            _reverbTailEnvelope *= 0.86f;
            if (inFarEndHangover)
            {
                // Post-utterance reverb hangover: break immediately if near-end speech exceeds the decaying tail.
                var bargeInThreshold = Math.Max(1e-6f, 2.5f * _reverbTailEnvelope);
                if (micEnergy > bargeInThreshold)
                {
                    instDoubleTalk = 1.0f;
                    _farEndHangoverHops = 0;
                    hangoverSuppressActive = false;
                }
                else
                {
                    instDoubleTalk = 0.0f;
                    _farEndHangoverHops--;
                }
            }
            else
            {
                instDoubleTalk = micEnergy > 1e-7f ? 1.0f : 0.0f;
            }
        }
        else if (_convergedFrames >= 8 && _smoothYMainEnergy > 1e-8f)
        {
            // Converged regime: echo-only keeps yMain strongly correlated with the mic and eMain inside the
            // echo/reverb envelope; double-talk pushes eMain above both while dropping the correlation.
            var expectedReverbGuard = 2.0f * _reverbTailEnvelope;
            var ratioEvidence = Math.Max(0.0f, Math.Min(1.0f, (eMainEnergy - (0.10f * yMainEnergy)) / (eMainEnergy + (0.40f * yMainEnergy) + 1e-8f)));
            var corrEvidence = Math.Max(0.0f, Math.Min(1.0f, (0.88f - instRho2) / 0.35f));
            var standardDoubleTalk = eMainEnergy > Math.Max(0.16f * yMainEnergy, expectedReverbGuard) && instRho2 < 0.85f;
            var strongBargeIn = eMainEnergy > Math.Max(0.45f * yMainEnergy, 2.2f * _reverbTailEnvelope) && instRho2 < 0.78f;
            instDoubleTalk = standardDoubleTalk || strongBargeIn
                ? Math.Min(1.0f, Math.Max(0.45f, Math.Max(corrEvidence, (0.60f * ratioEvidence) + (0.65f * corrEvidence))))
                : 0.0f;
        }
        else
        {
            // Pre-convergence Geigel guard: mic dramatically louder than the reference means near-end speech.
            instDoubleTalk = maxRecentRefHopEnergy > 1e-9f && micEnergy > 6.0f * maxRecentRefHopEnergy ? 0.85f : 0.0f;
        }

        // Fast attack on near-end speech (~8 ms), smooth release (~110 ms) to bridge inter-syllable dips.
        _doubleTalkProb = instDoubleTalk > _doubleTalkProb
            ? (0.15f * _doubleTalkProb) + (0.85f * instDoubleTalk)
            : (0.90f * _doubleTalkProb) + (0.10f * instDoubleTalk);

        // 8. Two-path adaptive weight updates (when far-end is active).
        _eMainHop.CopyTo(_chosenErr, 0);
        var hasEchoSlice = true;
        var useShadowForOutput = false;

        if (farEndActive)
        {
            _farEndActiveFrames++;

            _accMicEnergy = (0.85f * _accMicEnergy) + (0.15f * micEnergy);
            _accErrMainEnergy = (0.85f * _accErrMainEnergy) + (0.15f * eMainEnergy);
            _accErrShadowEnergy = (0.85f * _accErrShadowEnergy) + (0.15f * eShadowEnergy);

            // Shadow filter adapts aggressively (unless diverging wildly).
            if (eShadowEnergy > (2.5f * micEnergy) + 1e-5f)
            {
                CopyShadowFromMainLocked();
                _accErrShadowEnergy = _accErrMainEnergy;
            }
            else
            {
                var muShadow = 1.0f * Math.Max(0.15f, 1.0f - (0.75f * _doubleTalkProb));
                UpdateFilterLocked(_wShadowReal, _wShadowImag, _eShadowHop, muShadow);
            }

            // Main filter adapts conservatively, freezing completely during double-talk.
            var dtAtten = Math.Max(0.0f, 1.0f - _doubleTalkProb);
            var muMain = 0.60f * dtAtten * dtAtten;
            if (muMain > 0.01f && eMainEnergy <= (1.8f * micEnergy) + 1e-5f)
            {
                UpdateFilterLocked(_wMainReal, _wMainImag, _eMainHop, muMain);
            }

            // Promote shadow -> main when shadow decisively outperforms main. Shadow cannot cancel uncorrelated
            // near-end speech, so beating main + mic is genuine echo cancellation.
            var strongEchoPathImprovement = _accErrShadowEnergy < 0.75f * _accErrMainEnergy
                && _accErrShadowEnergy < 0.70f * _accMicEnergy;
            var normalShadowPromotion = _doubleTalkProb < 0.40f
                && _accErrShadowEnergy < 0.90f * _accErrMainEnergy
                && _accErrShadowEnergy < 0.92f * _accMicEnergy;
            if (normalShadowPromotion || strongEchoPathImprovement)
            {
                CopyMainFromShadowLocked();
                _accErrMainEnergy = _accErrShadowEnergy;
                useShadowForOutput = true;
            }
            else if (_accErrShadowEnergy > 1.25f * _accErrMainEnergy && _accErrMainEnergy < 0.85f * _accMicEnergy)
            {
                // Revert a diverged shadow filter back to the proven main filter.
                CopyShadowFromMainLocked();
                _accErrShadowEnergy = _accErrMainEnergy;
            }

            // Hard divergence guard on main output: never emit amplified instability.
            var activeErrEnergy = useShadowForOutput ? eShadowEnergy : eMainEnergy;
            if (activeErrEnergy > (1.8f * micEnergy) + 1e-5f)
            {
                mic.CopyTo(_chosenErr);
                ScaleWeights(_wMainReal, _wMainImag, 0.5f);
                useShadowForOutput = false;
                hasEchoSlice = false;
            }
            else if (useShadowForOutput)
            {
                _eShadowHop.CopyTo(_chosenErr, 0);
            }
        }

        // 9. Spectral residual echo suppressor (Wiener post-filter with 50% Hann OLA).
        Array.Clear(_echoHopForPost);
        float activeEchoE = 0;
        if (hasEchoSlice)
        {
            var echoTime = useShadowForOutput ? _yShadowTime : _yMainTime;
            for (var i = 0; i < hop; i++)
            {
                var v = echoTime[hop + i];
                _echoHopForPost[i] = v;
                activeEchoE += v * v;
            }
        }

        // Far-end-derived reverb tail envelope (immune to near-end speech poisoning).
        if (farEndActive)
        {
            var predictedResidualE = _residualLeakage * activeEchoE;
            _reverbTailEnvelope = Math.Max(predictedResidualE, 0.88f * _reverbTailEnvelope);
        }

        // Adapt residual leakage and echo path gain only during high-confidence echo-only single-talk.
        if (farEndActive && instDoubleTalk < 0.10f && _doubleTalkProb < 0.15f && instRho2 > 0.85f && activeEchoE > 1e-7f)
        {
            var activeErrE = useShadowForOutput ? eShadowEnergy : eMainEnergy;
            var measuredLeak = Math.Min(0.85f, Math.Max(0.08f, activeErrE / (activeEchoE + 1e-8f)));
            _residualLeakage = (0.90f * _residualLeakage) + (0.10f * measuredLeak);
            if (totalRefWindowEnergy > 1e-7f)
            {
                var avgRefHopEnergy = totalRefWindowEnergy / pCount;
                var measuredPathGain = Math.Min(4.0f, Math.Max(0.02f, activeEchoE / (avgRefHopEnergy + 1e-8f)));
                _echoPathPowerGain = (0.90f * _echoPathPowerGain) + (0.10f * measuredPathGain);
            }
        }

        var suppressActive = farEndActive || hangoverSuppressActive;
        ApplyWienerPostFilterLocked(_chosenErr, _echoHopForPost, suppressActive, output);

        // 10. ERLE telemetry (aligned to the 1-hop OLA output latency).
        float outHopEnergy = 0;
        foreach (var s in output)
        {
            outHopEnergy += s * s;
        }

        if (_prevHopSingleTalkActive && _prevHopMicEnergy > 1e-7f)
        {
            if (_erleSampleCount == 0)
            {
                _erleMicAvg = _prevHopMicEnergy;
                _erleOutAvg = outHopEnergy;
            }
            else
            {
                _erleMicAvg = (0.94 * _erleMicAvg) + (0.06 * _prevHopMicEnergy);
                _erleOutAvg = (0.94 * _erleOutAvg) + (0.06 * outHopEnergy);
            }

            _erleSampleCount++;
        }

        _prevHopMicEnergy = micEnergy;
        _prevHopSingleTalkActive = farEndActive && _doubleTalkProb < 0.30f && _convergedFrames >= 4;

        _framesProcessed++;
    }
}
