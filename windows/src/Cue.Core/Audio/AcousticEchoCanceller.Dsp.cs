// Ported from macos/Sources/CueCore/Audio/AcousticEchoCanceller.swift @ upstream 3c93cab
// RealFFT, HighPassFilter80Hz and StreamingLinearResampler (private in Swift; internal here for unit tests).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

[assembly: InternalsVisibleTo("Cue.Core.Tests")]

namespace Cue.Core.Audio;

/// <summary>
/// Real DFT of a power-of-2 length with split-complex <c>N/2 + 1</c> bins.
/// Windows: replaces <c>vDSP_DFT_zrop</c> with a radix-2 complex FFT of size N/2 plus post-processing. vDSP's
/// forward output is 2x the mathematical DFT and Swift halves it, so the net scaling reproduced here is the plain
/// DFT forward and the <c>1/N</c> inverse.
/// </summary>
internal sealed class RealFFT
{
    private readonly int _halfLength;

    // Complex work buffer of size N/2.
    private readonly float[] _re;
    private readonly float[] _im;

    // Butterfly twiddles exp(-j 2 pi k / size), stored contiguously per stage: stage `half` starts at index `half`.
    private readonly float[] _cos;
    private readonly float[] _sin;

    // exp(-j 2 pi k / N) for the real/complex split.
    private readonly float[] _splitCos;
    private readonly float[] _splitSin;

    private readonly int[] _bitReverse;

    public RealFFT(int length)
    {
        if (length < 16 || (length & (length - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "RealFFT length must be a power of 2 >= 16");
        }

        Length = length;
        _halfLength = length / 2;
        _re = new float[_halfLength];
        _im = new float[_halfLength];

        _cos = new float[_halfLength];
        _sin = new float[_halfLength];
        for (var half = 1; half < _halfLength; half <<= 1)
        {
            for (var j = 0; j < half; j++)
            {
                var angle = -Math.PI * j / half;
                _cos[half + j] = (float)Math.Cos(angle);
                _sin[half + j] = (float)Math.Sin(angle);
            }
        }

        _splitCos = new float[_halfLength + 1];
        _splitSin = new float[_halfLength + 1];
        for (var k = 0; k <= _halfLength; k++)
        {
            var angle = -2.0 * Math.PI * k / length;
            _splitCos[k] = (float)Math.Cos(angle);
            _splitSin[k] = (float)Math.Sin(angle);
        }

        var bits = int.Log2(_halfLength);
        _bitReverse = new int[_halfLength];
        for (var i = 0; i < _halfLength; i++)
        {
            var r = 0;
            for (var b = 0; b < bits; b++)
            {
                r |= ((i >> b) & 1) << (bits - 1 - b);
            }

            _bitReverse[i] = r;
        }
    }

    public int Length { get; }

    public int NumBins => _halfLength + 1;

    /// <summary><c>X[k] = sum x[n] exp(-j 2 pi k n / N)</c> for <c>k = 0...N/2</c>.</summary>
    public void Forward(ReadOnlySpan<float> time, Span<float> real, Span<float> imag)
    {
        var m = _halfLength;
        for (var i = 0; i < m; i++)
        {
            var j = _bitReverse[i];
            _re[j] = time[2 * i];
            _im[j] = time[(2 * i) + 1];
        }

        Transform(inverse: false);

        real[0] = _re[0] + _im[0];
        imag[0] = 0;
        real[m] = _re[0] - _im[0];
        imag[m] = 0;

        for (var k = 1; k < m; k++)
        {
            var ar = _re[k];
            var ai = _im[k];
            var br = _re[m - k];
            var bi = -_im[m - k];

            // E = (Z[k] + conj(Z[M-k])) / 2, O = (Z[k] - conj(Z[M-k])) / 2j
            var er = 0.5f * (ar + br);
            var ei = 0.5f * (ai + bi);
            var or = 0.5f * (ai - bi);
            var oi = -0.5f * (ar - br);

            var wr = _splitCos[k];
            var wi = _splitSin[k];
            real[k] = er + ((wr * or) - (wi * oi));
            imag[k] = ei + ((wr * oi) + (wi * or));
        }
    }

    /// <summary><c>x[n] = (1/N) sum X[k] exp(+j 2 pi k n / N)</c>; the imaginary parts of DC and Nyquist are ignored.</summary>
    public void Inverse(ReadOnlySpan<float> real, ReadOnlySpan<float> imag, Span<float> time)
    {
        var m = _halfLength;
        for (var k = 0; k < m; k++)
        {
            var ar = real[k];
            var ai = k == 0 ? 0f : imag[k];
            var br = real[m - k];
            var bi = k == 0 ? 0f : -imag[m - k];

            var er = 0.5f * (ar + br);
            var ei = 0.5f * (ai + bi);
            var dr = 0.5f * (ar - br);
            var di = 0.5f * (ai - bi);

            // O = D * conj(W_N^k); Z = E + jO
            var wr = _splitCos[k];
            var wi = -_splitSin[k];
            var or = (dr * wr) - (di * wi);
            var oi = (dr * wi) + (di * wr);

            var j = _bitReverse[k];
            _re[j] = er - oi;
            _im[j] = ei + or;
        }

        Transform(inverse: true);

        var scale = 1.0f / m;
        for (var i = 0; i < m; i++)
        {
            time[2 * i] = _re[i] * scale;
            time[(2 * i) + 1] = _im[i] * scale;
        }
    }

    // In-place iterative radix-2 DIT on bit-reversed input. The first two stages have trivial twiddles; the rest
    // run four butterflies per Vector128 (the canceller runs about 70 transforms per 8 ms hop).
    private void Transform(bool inverse)
    {
        var re = _re;
        var im = _im;
        var m = _halfLength;
        var sign = inverse ? -1f : 1f;

        for (var a = 0; a < m; a += 4)
        {
            var r0 = re[a] + re[a + 1];
            var i0 = im[a] + im[a + 1];
            var r1 = re[a] - re[a + 1];
            var i1 = im[a] - im[a + 1];
            var r2 = re[a + 2] + re[a + 3];
            var i2 = im[a + 2] + im[a + 3];
            var r3 = re[a + 2] - re[a + 3];
            var i3 = im[a + 2] - im[a + 3];

            // Stage 2 twiddle for the odd pair is -j (forward) or +j (inverse).
            var tr = sign * i3;
            var ti = -sign * r3;

            re[a] = r0 + r2;
            im[a] = i0 + i2;
            re[a + 2] = r0 - r2;
            im[a + 2] = i0 - i2;
            re[a + 1] = r1 + tr;
            im[a + 1] = i1 + ti;
            re[a + 3] = r1 - tr;
            im[a + 3] = i1 - ti;
        }

        ref var reRef = ref MemoryMarshal.GetArrayDataReference(re);
        ref var imRef = ref MemoryMarshal.GetArrayDataReference(im);
        ref var cosRef = ref MemoryMarshal.GetArrayDataReference(_cos);
        ref var sinRef = ref MemoryMarshal.GetArrayDataReference(_sin);
        var signs = Vector128.Create(sign);

        for (var half = 4; half < m; half <<= 1)
        {
            for (var start = 0; start < m; start += half << 1)
            {
                for (var j = 0; j < half; j += 4)
                {
                    var a = (nuint)(start + j);
                    var b = a + (nuint)half;
                    var wr = Vector128.LoadUnsafe(ref cosRef, (nuint)(half + j));
                    var wi = Vector128.LoadUnsafe(ref sinRef, (nuint)(half + j)) * signs;
                    var br = Vector128.LoadUnsafe(ref reRef, b);
                    var bi = Vector128.LoadUnsafe(ref imRef, b);
                    var ar = Vector128.LoadUnsafe(ref reRef, a);
                    var ai = Vector128.LoadUnsafe(ref imRef, a);
                    var tr = (br * wr) - (bi * wi);
                    var ti = (br * wi) + (bi * wr);
                    (ar - tr).StoreUnsafe(ref reRef, b);
                    (ai - ti).StoreUnsafe(ref imRef, b);
                    (ar + tr).StoreUnsafe(ref reRef, a);
                    (ai + ti).StoreUnsafe(ref imRef, a);
                }
            }
        }
    }
}

/// <summary>80 Hz high-pass DC / rumble filter (the cutoff default is 70 Hz, as in Swift).</summary>
internal struct HighPassFilter80Hz
{
    private readonly float _alpha;
    private readonly float _gain;
    private float _prevX;
    private float _prevY;

    public HighPassFilter80Hz(double sampleRate, double cutoffHz = 70.0)
    {
        var rc = 1.0 / (2.0 * Math.PI * cutoffHz);
        var dt = 1.0 / sampleRate;
        var a = (float)(rc / (rc + dt));
        _alpha = a;

        // Exact unity passband gain at high frequencies (bilinear normalization).
        _gain = 0.5f * (1.0f + a);
    }

    public float Process(float x)
    {
        var y = (_alpha * _prevY) + (_gain * (x - _prevX));
        _prevX = x;
        _prevY = y;
        return y;
    }

    public void Reset()
    {
        _prevX = 0;
        _prevY = 0;
    }
}

/// <summary>Stateful linear resampler with a lightweight anti-aliasing low-pass.</summary>
internal struct StreamingLinearResampler
{
    private readonly double _targetSampleRate;
    private double _lastSourceSampleRate;
    private double _phase;
    private bool _hasPreviousSample;
    private float _previousSample;

    // 2nd-order Butterworth anti-aliasing low-pass when downsampling (e.g. 48 kHz -> 16 kHz).
    private bool _useAntiAlias;
    private float _b0;
    private float _b1;
    private float _b2;
    private float _a1;
    private float _a2;
    private float _z1;
    private float _z2;

    public StreamingLinearResampler(double targetSampleRate)
    {
        _targetSampleRate = targetSampleRate;
        _b0 = 1;
    }

    public void Reset()
    {
        _lastSourceSampleRate = 0;
        _phase = 0;
        _hasPreviousSample = false;
        _previousSample = 0;
        _useAntiAlias = false;
        _z1 = 0;
        _z2 = 0;
    }

    /// <summary>Returns <paramref name="input"/> itself when the source already runs at the target rate.</summary>
    public ReadOnlySpan<float> Process(ReadOnlySpan<float> input, double sourceSampleRate)
    {
        if (input.IsEmpty || !double.IsFinite(sourceSampleRate) || sourceSampleRate <= 0)
        {
            return [];
        }

        if (Math.Abs(sourceSampleRate - _targetSampleRate) < 1.0)
        {
            if (Math.Abs(_lastSourceSampleRate - sourceSampleRate) >= 1.0)
            {
                Reset();
                _lastSourceSampleRate = sourceSampleRate;
            }

            return input;
        }

        if (Math.Abs(_lastSourceSampleRate - sourceSampleRate) >= 1.0)
        {
            Configure(sourceSampleRate);
        }

        // Apply optional anti-aliasing low-pass before decimation.
        var filtered = input;
        if (_useAntiAlias)
        {
            var temp = new float[input.Length];
            for (var i = 0; i < input.Length; i++)
            {
                var x = float.IsFinite(input[i]) ? input[i] : 0;
                var y = (_b0 * x) + _z1;
                _z1 = (_b1 * x) - (_a1 * y) + _z2;
                _z2 = (_b2 * x) - (_a2 * y);
                temp[i] = y;
            }

            filtered = temp;
        }

        var step = sourceSampleRate / _targetSampleRate;
        var estimatedCount = (int)Math.Ceiling(filtered.Length / step) + 2;
        var output = new float[Math.Max(0, estimatedCount)];
        var written = 0;

        var count = filtered.Length;
        var cursor = _phase;

        while (cursor < count)
        {
            var idx = (int)Math.Floor(cursor);
            var frac = (float)(cursor - idx);
            float s0;
            float s1;
            if (idx < 0)
            {
                s0 = _hasPreviousSample ? _previousSample : filtered[0];
                s1 = filtered[0];
            }
            else if (idx + 1 < count)
            {
                s0 = filtered[idx];
                s1 = filtered[idx + 1];
            }
            else
            {
                // Need the next chunk's first sample to interpolate beyond the last sample.
                break;
            }

            output[written++] = s0 + ((s1 - s0) * frac);
            cursor += step;
        }

        _previousSample = filtered[count - 1];
        _hasPreviousSample = true;
        _phase = cursor - count;
        return output.AsSpan(0, written);
    }

    private void Configure(double sourceSampleRate)
    {
        Reset();
        _lastSourceSampleRate = sourceSampleRate;

        if (sourceSampleRate > _targetSampleRate * 1.05)
        {
            // 2nd-order Butterworth low-pass at 0.44 * targetSampleRate (~7,040 Hz for 16 kHz output).
            var cutoff = Math.Min(_targetSampleRate * 0.44, sourceSampleRate * 0.45);
            var omega = 2.0 * Math.PI * cutoff / sourceSampleRate;
            var sinW = Math.Sin(omega);
            var cosW = Math.Cos(omega);
            var alpha = sinW / Math.Sqrt(2.0);
            var norm = 1.0 / (1.0 + alpha);

            _b0 = (float)((1.0 - cosW) * 0.5 * norm);
            _b1 = (float)((1.0 - cosW) * norm);
            _b2 = _b0;
            _a1 = (float)(-2.0 * cosW * norm);
            _a2 = (float)((1.0 - alpha) * norm);
            _useAntiAlias = true;
        }
    }
}
