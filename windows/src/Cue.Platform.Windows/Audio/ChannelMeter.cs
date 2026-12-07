namespace Cue.Platform.Windows.Audio;

/// <summary>
/// Level meter for the HUD (adapted from the plan-002 spike's ChannelMeter): accumulates sum-of-squares and
/// reports a normalized level once per <see cref="IntervalSeconds"/> of audio, using Swift's mapping
/// <c>min(1, max(0, rms * 8))</c>.
/// </summary>
internal sealed class ChannelMeter
{
    public const double IntervalSeconds = 0.1;

    private double _sumSquares;
    private long _count;

    /// <summary>Adds samples; returns a level when an interval completed, otherwise null.</summary>
    public float? Add(ReadOnlySpan<float> samples, int sampleRate)
    {
        foreach (var x in samples)
        {
            _sumSquares += (double)x * x;
        }

        _count += samples.Length;
        if (sampleRate <= 0 || _count < sampleRate * IntervalSeconds)
        {
            return null;
        }

        var rms = Math.Sqrt(_sumSquares / _count);
        _sumSquares = 0;
        _count = 0;
        if (!double.IsFinite(rms))
        {
            return null;
        }

        return (float)Math.Min(1.0, Math.Max(0.0, rms * 8.0));
    }

    public static double ToDb(double linear) => linear > 1e-10 ? 20 * Math.Log10(linear) : -200;
}
