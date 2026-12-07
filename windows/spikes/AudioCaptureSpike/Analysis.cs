using NAudio.Wave;

namespace AudioCaptureSpike;

/// <summary>
/// Offline tone detection on a mono WAV. For each 1 s block it computes single-bin DFT power
/// (Goertzel, Hann-windowed, 1 Hz resolution) at the target frequency and at neighbor bins
/// (target +/- 20, 40, 60, 80 Hz), then reports the median over blocks:
///   ratio dB = target power - mean neighbor power. A clean sine yields tens of dB; absence yields ~0.
/// </summary>
internal static class Analysis
{
    private static readonly int[] NeighborOffsets = [-80, -60, -40, -20, 20, 40, 60, 80];

    public sealed record ToneReport(string File, double Frequency, double TargetDb, double NeighborDb, double RatioDb, double OverallRmsDb, int Blocks)
    {
        public bool Present => RatioDb >= 20;
        public override string ToString() =>
            $"{Path.GetFileName(File)} {Frequency:F0} Hz: bin={TargetDb:F1} dB, neighbors={NeighborDb:F1} dB, ratio={RatioDb:+0.0;-0.0} dB => {(Present ? "PRESENT" : "absent")} (overall RMS {OverallRmsDb:F1} dBFS, {Blocks} x 1 s blocks)";
    }

    public static float[] ReadMono(string path, out int sampleRate)
    {
        using var reader = new WaveFileReader(path);
        sampleRate = reader.WaveFormat.SampleRate;
        var sp = reader.ToSampleProvider();
        var all = new List<float>((int)Math.Min(reader.SampleCount, int.MaxValue));
        var buf = new float[sampleRate];
        int n;
        while ((n = sp.Read(buf.AsSpan())) > 0)
        {
            for (var i = 0; i < n; i += sp.WaveFormat.Channels) all.Add(buf[i]);
        }
        return all.ToArray();
    }

    public static ToneReport DetectTone(string path, double freq)
    {
        var x = ReadMono(path, out var sr);
        var block = sr; // 1 s => 1 Hz bins
        var targets = new List<double>();
        var neighbors = new List<double>();
        var window = new double[block];
        for (var i = 0; i < block; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (block - 1));

        double sumSq = 0;
        foreach (var s in x) sumSq += (double)s * s;
        var overall = ChannelMeter.ToDb(x.Length > 0 ? Math.Sqrt(sumSq / x.Length) : 0);

        for (var start = 0; start + block <= x.Length; start += block)
        {
            var seg = new ReadOnlySpan<float>(x, start, block);
            targets.Add(Db(Goertzel(seg, window, freq, sr)));
            double acc = 0;
            foreach (var o in NeighborOffsets) acc += Db(Goertzel(seg, window, freq + o, sr));
            neighbors.Add(acc / NeighborOffsets.Length);
        }

        if (targets.Count == 0) return new ToneReport(path, freq, double.NaN, double.NaN, double.NaN, overall, 0);
        var t = Median(targets);
        var nb = Median(neighbors);
        return new ToneReport(path, freq, t, nb, t - nb, overall, targets.Count);
    }

    private static double Goertzel(ReadOnlySpan<float> x, double[] w, double freq, int sr)
    {
        var k = Math.Round(freq * x.Length / sr);
        var omega = 2 * Math.PI * k / x.Length;
        var coeff = 2 * Math.Cos(omega);
        double s1 = 0, s2 = 0;
        for (var i = 0; i < x.Length; i++)
        {
            var s0 = x[i] * w[i] + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        var power = s1 * s1 + s2 * s2 - coeff * s1 * s2;
        return power / ((double)x.Length * x.Length);
    }

    private static double Db(double power) => power > 1e-20 ? 10 * Math.Log10(power) : -200;

    private static double Median(List<double> v)
    {
        var a = v.OrderBy(d => d).ToArray();
        return a.Length % 2 == 1 ? a[a.Length / 2] : 0.5 * (a[a.Length / 2 - 1] + a[a.Length / 2]);
    }
}
