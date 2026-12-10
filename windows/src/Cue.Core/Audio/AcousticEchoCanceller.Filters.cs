// Ported from macos/Sources/CueCore/Audio/AcousticEchoCanceller.swift @ upstream 3c93cab
// PBFDAF weight update, Wiener post-filter and automatic delay estimator.
// Windows: the per-partition bin loops run four bins per Vector128, in the scalar operation order.

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Cue.Core.Audio;

public sealed partial class AcousticEchoCanceller
{
    // Delay estimator scratch buffers.
    private readonly float[] _delayMicTime = new float[DelayFftSize];
    private readonly float[] _delayRefTime = new float[DelayFftSize];
    private readonly float[] _delayMicReal = new float[(DelayFftSize / 2) + 1];
    private readonly float[] _delayMicImag = new float[(DelayFftSize / 2) + 1];
    private readonly float[] _delayRefReal = new float[(DelayFftSize / 2) + 1];
    private readonly float[] _delayRefImag = new float[(DelayFftSize / 2) + 1];
    private readonly float[] _delayCorrReal = new float[(DelayFftSize / 2) + 1];
    private readonly float[] _delayCorrImag = new float[(DelayFftSize / 2) + 1];
    private readonly float[] _delayCorrTime = new float[DelayFftSize];
    private readonly float[] _delayRefPrefixEnergy = new float[DelayFftSize + 1];

    // Weight update scratch buffers.
    private readonly float[] _errPadTime = new float[FftSize];
    private readonly float[] _errSpecReal = new float[NumBins];
    private readonly float[] _errSpecImag = new float[NumBins];
    private readonly float[] _gradSpecReal = new float[NumBins];
    private readonly float[] _gradSpecImag = new float[NumBins];
    private readonly float[] _gradTime = new float[FftSize];
    private readonly float[] _gradConstrainedReal = new float[NumBins];
    private readonly float[] _gradConstrainedImag = new float[NumBins];

    // Spectral residual echo suppressor (Wiener post-filter, 50% Hann OLA).
    private readonly float[] _hannWindow = new float[FftSize];
    private readonly float[] _prevErrHop = new float[HopSize];
    private readonly float[] _prevEchoHop = new float[HopSize];
    private readonly float[] _olaTail = new float[HopSize];
    private readonly float[] _postErrBlock = new float[FftSize];
    private readonly float[] _postEchoBlock = new float[FftSize];
    private readonly float[] _postErrReal = new float[NumBins];
    private readonly float[] _postErrImag = new float[NumBins];
    private readonly float[] _postEchoReal = new float[NumBins];
    private readonly float[] _postEchoImag = new float[NumBins];
    private readonly float[] _postOutBlock = new float[FftSize];
    private readonly float[] _postSmoothErrPower = new float[NumBins];
    private readonly float[] _postSmoothEchoPower = new float[NumBins];
    private readonly float[] _postReverbEchoPower = new float[NumBins];
    private readonly float[] _postGainSmooth = new float[NumBins];

    private static Vector128<float> Load(float[] source, int index) =>
        Vector128.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(source), (nuint)index);

    private static void Store(Vector128<float> value, float[] destination, int index) =>
        value.StoreUnsafe(ref MemoryMarshal.GetArrayDataReference(destination), (nuint)index);

    // powerSmooth[k] = 0.5 * powerSmooth[k] + 0.5 * sum over partitions of |X_p[k]|^2.
    private void UpdatePowerSmoothLocked()
    {
        const int vectorized = NumBins - 1;
        for (var k = 0; k < vectorized; k += 4)
        {
            var binPower = Vector128<float>.Zero;
            for (var idx = k; idx < PartitionCount * NumBins; idx += NumBins)
            {
                var xr = Load(_xHistReal, idx);
                var xi = Load(_xHistImag, idx);
                binPower += (xr * xr) + (xi * xi);
            }

            Store((Load(_powerSmooth, k) * 0.5f) + (binPower * 0.5f), _powerSmooth, k);
        }

        float lastPower = 0;
        for (var idx = vectorized; idx < PartitionCount * NumBins; idx += NumBins)
        {
            lastPower += (_xHistReal[idx] * _xHistReal[idx]) + (_xHistImag[idx] * _xHistImag[idx]);
        }

        _powerSmooth[vectorized] = (0.5f * _powerSmooth[vectorized]) + (0.5f * lastPower);
    }

    // y += W * X for one partition.
    private void AccumulateProduct(int xOff, float[] wReal, float[] wImag, int wOff, float[] yReal, float[] yImag)
    {
        const int vectorized = NumBins - 1;
        for (var k = 0; k < vectorized; k += 4)
        {
            var xr = Load(_xHistReal, xOff + k);
            var xi = Load(_xHistImag, xOff + k);
            var wr = Load(wReal, wOff + k);
            var wi = Load(wImag, wOff + k);
            Store(Load(yReal, k) + ((wr * xr) - (wi * xi)), yReal, k);
            Store(Load(yImag, k) + ((wr * xi) + (wi * xr)), yImag, k);
        }

        var lr = _xHistReal[xOff + vectorized];
        var li = _xHistImag[xOff + vectorized];
        var mr = wReal[wOff + vectorized];
        var mi = wImag[wOff + vectorized];
        yReal[vectorized] += (mr * lr) - (mi * li);
        yImag[vectorized] += (mr * li) + (mi * lr);
    }

    // PBFDAF weight update (overlap-save constrained gradient).
    private void UpdateFilterLocked(float[] wReal, float[] wImag, float[] errorHop, float stepSize)
    {
        const int hop = HopSize;
        const int bins = NumBins;
        const int pCount = PartitionCount;

        // Zero-pad the error in the first half: [0 (128), e (128)] for an exact overlap-save gradient.
        Array.Clear(_errPadTime, 0, hop);
        Array.Copy(errorHop, 0, _errPadTime, hop, hop);
        _fft256.Forward(_errPadTime, _errSpecReal, _errSpecImag);

        // Average bin power for scale-adaptive Tikhonov regularization.
        float meanPower = 0;
        for (var k = 0; k < bins; k++)
        {
            meanPower += _powerSmooth[k];
        }

        meanPower /= bins;
        var reg = Math.Max(1e-5f, meanPower * 0.002f);

        for (var p = 0; p < pCount; p++)
        {
            var histSlot = (_histHead - p + pCount) % pCount;
            var xOff = histSlot * bins;
            var wOff = p * bins;

            // Normalized cross-correlation gradient: E[k] * conj(X_p[k]) / (S[k] + reg).
            for (var k = 0; k < bins - 1; k += 4)
            {
                var er = Load(_errSpecReal, k);
                var ei = Load(_errSpecImag, k);
                var xr = Load(_xHistReal, xOff + k);
                var xi = Load(_xHistImag, xOff + k);
                var invDenom = Vector128.Create(stepSize) / (Load(_powerSmooth, k) + Vector128.Create(reg));

                Store(((er * xr) + (ei * xi)) * invDenom, _gradSpecReal, k);
                Store(((ei * xr) - (er * xi)) * invDenom, _gradSpecImag, k);
            }

            // Nyquist bin: its imaginary part is zeroed below.
            _gradSpecReal[bins - 1] = ((_errSpecReal[bins - 1] * _xHistReal[xOff + bins - 1])
                + (_errSpecImag[bins - 1] * _xHistImag[xOff + bins - 1])) * (stepSize / (_powerSmooth[bins - 1] + reg));

            _gradSpecImag[0] = 0;
            _gradSpecImag[bins - 1] = 0;

            // Causal overlap-save constraint: keep time-domain taps [0..<128], zero [128..<256].
            _fft256.Inverse(_gradSpecReal, _gradSpecImag, _gradTime);
            Array.Clear(_gradTime, hop, FftSize - hop);
            _fft256.Forward(_gradTime, _gradConstrainedReal, _gradConstrainedImag);

            for (var k = 0; k < bins - 1; k += 4)
            {
                Store(Load(wReal, wOff + k) + Load(_gradConstrainedReal, k), wReal, wOff + k);
                Store(Load(wImag, wOff + k) + Load(_gradConstrainedImag, k), wImag, wOff + k);
            }

            wReal[wOff + bins - 1] += _gradConstrainedReal[bins - 1];

            wImag[wOff] = 0;
            wImag[wOff + bins - 1] = 0;
        }
    }

    private void CopyMainFromShadowLocked()
    {
        _wShadowReal.CopyTo(_wMainReal, 0);
        _wShadowImag.CopyTo(_wMainImag, 0);
    }

    private void CopyShadowFromMainLocked()
    {
        _wMainReal.CopyTo(_wShadowReal, 0);
        _wMainImag.CopyTo(_wShadowImag, 0);
    }

    private static void ScaleWeights(float[] real, float[] imag, float factor)
    {
        for (var i = 0; i < real.Length; i++)
        {
            real[i] *= factor;
            imag[i] *= factor;
        }
    }

    private void ApplyWienerPostFilterLocked(float[] currErrHop, float[] currEchoHop, bool suppressActive, Span<float> output)
    {
        const int hop = HopSize;
        const int bins = NumBins;

        // 256-sample Hann-windowed blocks from [prevHop, currHop].
        for (var i = 0; i < hop; i++)
        {
            _postErrBlock[i] = _prevErrHop[i] * _hannWindow[i];
            _postErrBlock[hop + i] = currErrHop[i] * _hannWindow[hop + i];
            _postEchoBlock[i] = _prevEchoHop[i] * _hannWindow[i];
            _postEchoBlock[hop + i] = currEchoHop[i] * _hannWindow[hop + i];
        }

        _fft256.Forward(_postErrBlock, _postErrReal, _postErrImag);
        _fft256.Forward(_postEchoBlock, _postEchoReal, _postEchoImag);

        // Scale PBFDAF rectangular reference power into Hann-windowed units (Hann mean-square = 0.375).
        const float invPartitions = 1.0f / PartitionCount;
        var hannRefScale = 0.375f * _echoPathPowerGain;

        float reverbSum = 0;
        for (var k = 0; k < bins; k++)
        {
            var er = _postErrReal[k];
            var ei = _postErrImag[k];
            var yr = _postEchoReal[k];
            var yi = _postEchoImag[k];

            var ePow = (er * er) + (ei * ei);
            var yPow = (yr * yr) + (yi * yi);
            _postSmoothErrPower[k] = (0.50f * _postSmoothErrPower[k]) + (0.50f * ePow);
            _postSmoothEchoPower[k] = (0.50f * _postSmoothEchoPower[k]) + (0.50f * yPow);

            // Fast-attack, slow-decay echo + far-end spectral envelope for nonlinear/reverb-tail suppression.
            var scaledRefPow = _powerSmooth[k] * invPartitions * hannRefScale;
            var instEchoRef = Math.Max(yPow, scaledRefPow);
            var prevReverb = _postReverbEchoPower[k];
            var nextReverb = instEchoRef > prevReverb
                ? (0.45f * prevReverb) + (0.55f * instEchoRef)
                : (0.88f * prevReverb) + (0.12f * instEchoRef);
            _postReverbEchoPower[k] = nextReverb;
            reverbSum += nextReverb;
        }

        var meanReverbEchoPow = reverbSum / bins;

        // Separate far-end-only (deep -46 dB floor) from double-talk / near-end speech (fast release).
        var dtBlend = Math.Min(1.0f, Math.Max(0.0f, (_doubleTalkProb - 0.12f) / 0.38f));
        var dtSuppressScale = Math.Max(0.0f, 1.0f - (0.95f * dtBlend));

        float effectiveFloor;
        if (_doubleTalkProb <= 0.12f)
        {
            effectiveFloor = FarEndOnlyGainFloor;
        }
        else if (_doubleTalkProb < 0.25f)
        {
            var t = (_doubleTalkProb - 0.12f) / 0.13f;
            effectiveFloor = FarEndOnlyGainFloor + (t * (0.20f - FarEndOnlyGainFloor));
        }
        else
        {
            var t = Math.Min(1.0f, (_doubleTalkProb - 0.25f) / 0.30f);
            effectiveFloor = 0.20f + (t * (0.98f - 0.20f));
        }

        // Asymmetric temporal gain smoothing: fast attack on near-end speech, smooth release into suppression.
        const float alphaDown = 0.52f;
        var alphaUp = _doubleTalkProb >= 0.25f ? 0.12f : 0.35f;

        for (var k = 0; k < bins; k++)
        {
            var rawGain = 1.0f;
            if (suppressActive)
            {
                var pe = _postSmoothErrPower[k];
                var py = _postSmoothEchoPower[k];
                var pr = _postReverbEchoPower[k];
                var localPrev = k > 0 ? _postReverbEchoPower[k - 1] : pr;
                var localNext = k + 1 < bins ? _postReverbEchoPower[k + 1] : pr;
                var localReverb = (0.20f * localPrev) + (0.60f * pr) + (0.20f * localNext);

                // Model nonlinear speaker harmonics (2nd/3rd order) and broadband intermodulation/reverb tail.
                var subHarm2 = k >= 2 ? _postReverbEchoPower[k >> 1] : 0;
                var subHarm3 = k >= 3 ? _postReverbEchoPower[k / 3] : 0;
                var nonlinearEcho = (0.85f * meanReverbEchoPow) + (0.30f * subHarm2) + (0.45f * subHarm3);

                var combinedEcho = Math.Max(py, localReverb) + nonlinearEcho;
                var residualEst = _residualLeakage * combinedEcho * FarEndOnlyOverSub * dtSuppressScale;
                var wiener = (pe - residualEst) / (pe + 1e-10f);
                rawGain = Math.Max(effectiveFloor, Math.Min(1.0f, wiener));
            }

            var prevGain = _postGainSmooth[k];
            var alpha = rawGain > prevGain ? alphaUp : alphaDown;
            var g = (alpha * prevGain) + ((1.0f - alpha) * rawGain);
            _postGainSmooth[k] = g;

            _postErrReal[k] *= g;
            _postErrImag[k] *= g;
        }

        _postErrImag[0] = 0;
        _postErrImag[bins - 1] = 0;

        _fft256.Inverse(_postErrReal, _postErrImag, _postOutBlock);

        // 50% overlap-add synthesis.
        for (var i = 0; i < hop; i++)
        {
            var sample = _olaTail[i] + _postOutBlock[i];
            output[i] = float.IsFinite(sample) ? Math.Max(-1.0f, Math.Min(1.0f, sample)) : 0;
            _olaTail[i] = _postOutBlock[hop + i];
            _prevErrHop[i] = currErrHop[i];
            _prevEchoHop[i] = currEchoHop[i];
        }
    }

    // Automatic acoustic delay estimator (0...280 ms+ internal lag).
    private void UpdateDelayEstimateLocked(long currentRefEndSample)
    {
        const int fftLen = DelayFftSize;
        const int winLen = DelayWindowLength;
        var maxLag = _maxDelayLag4k;
        var refEnd4k = currentRefEndSample / DelayDecimation;

        var availableMic4k = (int)Math.Min(_mic4kWriteCount, winLen);
        if (availableMic4k < 128 || refEnd4k < 128)
        {
            return;
        }

        // Latest mic samples right-aligned at [fftLen - available ..< fftLen].
        Array.Clear(_delayMicTime);
        float micEnergy = 0;
        var micFillStart = fftLen - availableMic4k;
        for (var i = 0; i < availableMic4k; i++)
        {
            var idx = _mic4kWriteCount - availableMic4k + i;
            var v = _mic4kRing[(int)(idx & DelayRingMask)];
            _delayMicTime[micFillStart + i] = v;
            micEnergy += v * v;
        }

        if (micEnergy <= 1e-6f)
        {
            return;
        }

        // fftLen reference samples ending at refEnd4k.
        var oldestRef4k = Math.Max(0, _ref4kWriteCount - DelayRingCapacity);
        _delayRefPrefixEnergy[0] = 0;
        for (var i = 0; i < fftLen; i++)
        {
            var idx = refEnd4k - fftLen + i;
            var v = idx >= oldestRef4k && idx < _ref4kWriteCount ? _ref4kRing[(int)(idx & DelayRingMask)] : 0;
            _delayRefTime[i] = v;
            _delayRefPrefixEnergy[i + 1] = _delayRefPrefixEnergy[i] + (v * v);
        }

        if (_delayRefPrefixEnergy[fftLen] <= 1e-6f)
        {
            return;
        }

        // Cross-correlation: C[d] = sum_n m[n] * r[micFillStart + n - d].
        _fftDelay.Forward(_delayMicTime, _delayMicReal, _delayMicImag);
        _fftDelay.Forward(_delayRefTime, _delayRefReal, _delayRefImag);

        const int bins = (fftLen / 2) + 1;
        for (var k = 0; k < bins; k++)
        {
            var mr = _delayMicReal[k];
            var mi = _delayMicImag[k];
            var rr = _delayRefReal[k];
            var ri = _delayRefImag[k];

            // M[k] * conj(R[k])
            _delayCorrReal[k] = (mr * rr) + (mi * ri);
            _delayCorrImag[k] = (mi * rr) - (mr * ri);
        }

        _delayCorrImag[0] = 0;
        _delayCorrImag[bins - 1] = 0;

        _fftDelay.Inverse(_delayCorrReal, _delayCorrImag, _delayCorrTime);

        var bestLag4k = 0;
        float bestNorm = 0;
        var searchableMaxLag = Math.Min(maxLag, micFillStart);

        for (var lag = 0; lag <= searchableMaxLag; lag++)
        {
            var refSliceStart = micFillStart - lag;
            var refSliceEnd = refSliceStart + availableMic4k;
            var refEnergy = _delayRefPrefixEnergy[refSliceEnd] - _delayRefPrefixEnergy[refSliceStart];
            if (refEnergy <= 1e-6f)
            {
                continue;
            }

            var norm = Math.Abs(_delayCorrTime[lag]) / MathF.Sqrt((micEnergy * refEnergy) + 1e-10f);
            if (norm > bestNorm)
            {
                bestNorm = norm;
                bestLag4k = lag;
            }
        }

        // Require meaningful correlation to trust the delay estimate.
        var threshold = _delayLocked ? 0.30f : 0.24f;
        if (bestNorm < threshold)
        {
            return;
        }

        var candidateDelay16k = bestLag4k * DelayDecimation;

        if (!_delayLocked)
        {
            _estimatedDelaySamples = candidateDelay16k;
            _delayLocked = true;
            _lastCandidateDelaySamples = candidateDelay16k;
            _consistentDelayHits = 1;
            ApplyBulkDelayIfNeededLocked(candidateDelay16k, currentRefEndSample);
            return;
        }

        // Track consistency before re-centering the bulk delay on an already-locked filter.
        if (Math.Abs(candidateDelay16k - _lastCandidateDelaySamples) <= HopSize * 2)
        {
            _consistentDelayHits++;
        }
        else
        {
            _lastCandidateDelaySamples = candidateDelay16k;
            _consistentDelayHits = 1;
        }

        if (_consistentDelayHits >= 2 || bestNorm >= 0.45f)
        {
            _estimatedDelaySamples = candidateDelay16k;
            ApplyBulkDelayIfNeededLocked(candidateDelay16k, currentRefEndSample);
        }
    }

    private void ApplyBulkDelayIfNeededLocked(int targetDelaySamples, long currentRefEndSample)
    {
        const int hop = HopSize;
        const int activeSpan = PartitionCount * hop; // 2048 samples = 128 ms

        // Keep the bulk delay if the target already sits comfortably inside the active filter span.
        var minComfortable = _bulkDelaySamples + (_bulkDelaySamples == 0 ? 0 : hop);
        var maxComfortable = _bulkDelaySamples + activeSpan - (4 * hop); // leave >= 32 ms tail headroom
        if (targetDelaySamples >= minComfortable && targetDelaySamples <= maxComfortable)
        {
            return;
        }

        // Place the bulk delay 2 hops (16 ms) before the peak so early reflections stay inside partition 0..2.
        var desiredRaw = Math.Max(0, targetDelaySamples - (2 * hop));
        var newBulkDelay = desiredRaw / hop * hop;
        if (newBulkDelay == _bulkDelaySamples)
        {
            return;
        }

        _bulkDelaySamples = newBulkDelay;
        ResetAdaptiveFiltersLocked();
        BackfillPartitionHistoryLocked(currentRefEndSample);
    }

    // Pre-populates the frequency-domain reference delay line right after a bulk-delay shift so the adaptive
    // filter converges on the very next hop without waiting 128 ms to refill.
    private void BackfillPartitionHistoryLocked(long currentRefEndSample)
    {
        for (var p = PartitionCount - 1; p >= 1; p--)
        {
            var endSample = currentRefEndSample - _bulkDelaySamples - (p * HopSize);
            ReadRefWindowLocked(endSample, _refBlockTime);
            _fft256.Forward(_refBlockTime, _xCurrReal, _xCurrImag);
            _histHead = (_histHead + 1) % PartitionCount;
            var off = _histHead * NumBins;
            _xCurrReal.CopyTo(_xHistReal, off);
            _xCurrImag.CopyTo(_xHistImag, off);
        }
    }

    private void ReadRefWindowLocked(long endExclusive, float[] destination)
    {
        var oldestAvailable = Math.Max(0, _refWriteCount - RefRingCapacity);
        var start = endExclusive - destination.Length;
        for (var i = 0; i < destination.Length; i++)
        {
            var idx = start + i;
            destination[i] = idx >= oldestAvailable && idx < _refWriteCount ? _refRing[(int)(idx & RefRingMask)] : 0;
        }
    }
}
