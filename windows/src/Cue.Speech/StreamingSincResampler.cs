// Windows: replaces AVAudioConverter in AppleSpeechEngine.swift. Streaming form of the spike's windowed-sinc
// resampler (Blackman, 32 taps each side): filter history is carried across chunks and the filter is rebuilt
// when the source rate changes (device re-open, Bluetooth profile switch).

namespace Cue.Speech;

internal sealed class StreamingSincResampler
{
    private const int Half = 32;
    private const int Taps = 2 * Half;

    private readonly int _targetRate;
    private readonly List<float> _history = [];
    private int _sourceRate;
    private float[][] _phases = [];

    // Position of the next output sample in the history, as a multiple of 1/_targetRate: exact, no drift.
    private long _position;

    public StreamingSincResampler(int targetRate)
    {
        _targetRate = targetRate;
    }

    /// <summary>Appends the resampled form of <paramref name="input"/> to <paramref name="output"/>.</summary>
    public void Process(ReadOnlySpan<float> input, int sourceRate, List<float> output)
    {
        if (input.IsEmpty || sourceRate <= 0)
        {
            return;
        }

        if (sourceRate != _sourceRate)
        {
            Flush(output);
            Configure(sourceRate);
        }

        if (_sourceRate == _targetRate)
        {
            foreach (var sample in input)
            {
                output.Add(float.IsFinite(sample) ? sample : 0);
            }

            return;
        }

        foreach (var sample in input)
        {
            _history.Add(float.IsFinite(sample) ? sample : 0);
        }

        Produce(output);
    }

    /// <summary>Emits the samples still held back by the filter delay and forgets the stream.</summary>
    public void Flush(List<float> output)
    {
        if (_sourceRate != 0 && _sourceRate != _targetRate)
        {
            // Zero-pad the right context so the last real input sample gets its output.
            for (var i = 0; i < Half; i++)
            {
                _history.Add(0);
            }

            Produce(output);
        }

        _history.Clear();
        _sourceRate = 0;
    }

    private void Configure(int sourceRate)
    {
        _sourceRate = sourceRate;
        _history.Clear();
        if (sourceRate == _targetRate)
        {
            return;
        }

        // Zeros as left context; the first output then lines up with the first input sample.
        for (var i = 0; i < Half - 1; i++)
        {
            _history.Add(0);
        }

        _position = (long)(Half - 1) * _targetRate;
        _phases = BuildPhases(sourceRate, _targetRate);
    }

    private static float[][] BuildPhases(int sourceRate, int targetRate)
    {
        // The fractional position only takes targetRate / gcd values, so the kernel can be tabulated.
        var count = targetRate / Gcd(sourceRate, targetRate);
        var cutoff = Math.Min(1.0, (double)targetRate / sourceRate) * 0.95;
        var phases = new float[count][];
        for (var p = 0; p < count; p++)
        {
            var fraction = (double)p / count;
            var taps = new double[Taps];
            var sum = 0.0;
            for (var k = 0; k < Taps; k++)
            {
                var d = fraction + Half - 1 - k;
                var sinc = Math.Abs(d) < 1e-9 ? 1 : Math.Sin(Math.PI * cutoff * d) / (Math.PI * cutoff * d);
                var window = 0.42 + (0.5 * Math.Cos(Math.PI * d / Half)) + (0.08 * Math.Cos(2 * Math.PI * d / Half));
                taps[k] = cutoff * sinc * window;
                sum += taps[k];
            }

            phases[p] = Array.ConvertAll(taps, t => (float)(t / sum));
        }

        return phases;
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }

    private void Produce(List<float> output)
    {
        var step = _targetRate / _phases.Length;
        while (true)
        {
            var center = (int)(_position / _targetRate);
            if (center + Half >= _history.Count)
            {
                break;
            }

            var taps = _phases[(int)(_position % _targetRate) / step];
            var first = center - Half + 1;
            var sum = 0f;
            for (var k = 0; k < Taps; k++)
            {
                sum += _history[first + k] * taps[k];
            }

            output.Add(sum);
            _position += _sourceRate;
        }

        var consumed = Math.Min((int)(_position / _targetRate) - Half + 1, _history.Count);
        if (consumed > 0)
        {
            _history.RemoveRange(0, consumed);
            _position -= (long)consumed * _targetRate;
        }
    }
}
