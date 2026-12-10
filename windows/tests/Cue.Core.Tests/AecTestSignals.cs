namespace Cue.Core.Tests;

/// <summary>Deterministic generators ported from macos/Tests/CueCoreTests/AudioAndDetectorTests.swift.</summary>
internal static class AecTestSignals
{
    /// <summary>
    /// Deterministic 48 kHz speech-like broadband signal (band-shaped noise + multi-formant carrier with
    /// speech-like amplitude modulation). The noise source is SplitMix64, as in Swift.
    /// </summary>
    public static float[] MakeSyntheticSpeechLikeSignal(double sampleRate, double durationSeconds, ulong seed)
    {
        var count = (int)(sampleRate * durationSeconds);
        var state = seed;
        var signal = new float[count];
        float lp1 = 0;
        float lp2 = 0;

        for (var n = 0; n < count; n++)
        {
            var t = n / sampleRate;

            // Mild low-pass shaping (keeps strong broadband content across 150 Hz...4 kHz).
            var white = NextUniformSigned(ref state);
            lp1 = (0.72f * lp1) + (0.28f * white);
            lp2 = (0.55f * lp2) + (0.45f * lp1);
            var formant = (float)(
                (0.18 * Math.Sin(2.0 * Math.PI * 260.0 * t))
                + (0.12 * Math.Sin(2.0 * Math.PI * 780.0 * t))
                + (0.08 * Math.Sin(2.0 * Math.PI * 1_640.0 * t)));

            // Speech-like syllable envelope staying active enough for continuous adaptation.
            var envelope = (float)(0.65 + (0.35 * Math.Sin(2.0 * Math.PI * 3.2 * t)));
            signal[n] = Math.Max(-0.9f, Math.Min(0.9f, ((lp2 * 0.85f) + formant) * envelope));
        }

        return signal;
    }

    public static double Rms(ReadOnlySpan<float> values)
    {
        if (values.IsEmpty)
        {
            return 0;
        }

        double sumSq = 0;
        foreach (var v in values)
        {
            sumSq += (double)v * v;
        }

        return Math.Sqrt(sumSq / values.Length);
    }

    /// <summary>Echo reduction in dB of <paramref name="output"/> against <paramref name="raw"/> mean power.</summary>
    public static double ReductionDb(ReadOnlySpan<float> raw, ReadOnlySpan<float> output)
    {
        var rawRms = Rms(raw);
        var outRms = Rms(output);
        return 10.0 * Math.Log10(((rawRms * rawRms) + 1e-12) / ((outRms * outRms) + 1e-12));
    }

    private static float NextUniformSigned(ref ulong state)
    {
        unchecked
        {
            state += 0x9E3779B97F4A7C15;
            var z = state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
            z ^= z >> 31;
            var unit = (z >> 11) / (double)(1UL << 53);
            return (float)((unit * 2.0) - 1.0);
        }
    }
}
