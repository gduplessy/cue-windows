namespace Cue.Platform.Tests.Audio;

/// <summary>
/// Tone detector ported from the plan-002 spike (windows/spikes/AudioCaptureSpike/Analysis.cs): per 1 s block,
/// Hann-windowed Goertzel power at the target frequency minus the mean power at +/-20/40/60/80 Hz; median over
/// blocks. A clean sine yields tens of dB; absence yields ~0 dB.
/// </summary>
internal static class ToneAnalysis
{
    private static readonly int[] NeighborOffsets = [-80, -60, -40, -20, 20, 40, 60, 80];

    public static double RatioDb(float[] x, int sampleRate, double freq)
    {
        var block = sampleRate;
        var window = new double[block];
        for (var i = 0; i < block; i++)
        {
            window[i] = 0.5 - (0.5 * Math.Cos(2 * Math.PI * i / (block - 1)));
        }

        var targets = new List<double>();
        var neighbors = new List<double>();
        for (var start = 0; start + block <= x.Length; start += block)
        {
            var seg = new ReadOnlySpan<float>(x, start, block);
            targets.Add(Db(Goertzel(seg, window, freq, sampleRate)));
            double acc = 0;
            foreach (var o in NeighborOffsets)
            {
                acc += Db(Goertzel(seg, window, freq + o, sampleRate));
            }

            neighbors.Add(acc / NeighborOffsets.Length);
        }

        return targets.Count == 0 ? double.NaN : Median(targets) - Median(neighbors);
    }

    private static double Goertzel(ReadOnlySpan<float> x, double[] w, double freq, int sr)
    {
        var k = Math.Round(freq * x.Length / sr);
        var omega = 2 * Math.PI * k / x.Length;
        var coeff = 2 * Math.Cos(omega);
        double s1 = 0, s2 = 0;
        for (var i = 0; i < x.Length; i++)
        {
            var s0 = (x[i] * w[i]) + (coeff * s1) - s2;
            s2 = s1;
            s1 = s0;
        }

        var power = (s1 * s1) + (s2 * s2) - (coeff * s1 * s2);
        return power / ((double)x.Length * x.Length);
    }

    private static double Db(double power) => power > 1e-20 ? 10 * Math.Log10(power) : -200;

    private static double Median(List<double> v)
    {
        var a = v.Order().ToArray();
        return a.Length % 2 == 1 ? a[a.Length / 2] : 0.5 * (a[(a.Length / 2) - 1] + a[a.Length / 2]);
    }
}
