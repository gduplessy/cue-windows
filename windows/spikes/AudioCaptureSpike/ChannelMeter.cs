namespace AudioCaptureSpike;

/// <summary>Accumulates sum-of-squares per interval so a 1 s timer can log RMS and sample counts.</summary>
internal sealed class ChannelMeter
{
    private readonly object _gate = new();
    private double _sumSquares;
    private long _count;
    private long _total;

    public long TotalSamples { get { lock (_gate) return _total; } }

    public void Add(ReadOnlySpan<float> samples)
    {
        double s = 0;
        foreach (var x in samples) s += (double)x * x;
        lock (_gate)
        {
            _sumSquares += s;
            _count += samples.Length;
            _total += samples.Length;
        }
    }

    /// <summary>Returns (rms dBFS, samples) for the interval since the last call and resets the interval.</summary>
    public (double Dbfs, long Samples) Swap()
    {
        lock (_gate)
        {
            var rms = _count > 0 ? Math.Sqrt(_sumSquares / _count) : 0;
            var result = (ToDb(rms), _count);
            _sumSquares = 0;
            _count = 0;
            return result;
        }
    }

    public static double ToDb(double linear) => linear > 1e-10 ? 20 * Math.Log10(linear) : -200;
}
