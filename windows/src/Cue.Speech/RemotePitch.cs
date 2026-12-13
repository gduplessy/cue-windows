namespace Cue.Speech;

// Windows: sample only during an opted-in visual session. Never retain audio buffers.
public sealed class RemotePitch
{
    private volatile bool _enabled;
    private int _hz;
    private long _at;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            Interlocked.Exchange(ref _at, 0);
        }
    }

    public int Hertz => _enabled && Environment.TickCount64 - Interlocked.Read(ref _at) < 300 ? Volatile.Read(ref _hz) : 0;

    internal void Sample(float[] samples)
    {
        if (!_enabled) return;
        Volatile.Write(ref _hz, Estimate(samples));
        Interlocked.Exchange(ref _at, Environment.TickCount64);
    }

    internal static int Estimate(ReadOnlySpan<float> samples)
    {
        if (samples.Length < 800) return 0;
        Span<float> centered = stackalloc float[800];
        float mean = 0;
        for (int i = 0; i < centered.Length; i++) mean += samples[i];
        mean /= centered.Length;
        float energy = 0;
        for (int i = 0; i < centered.Length; i++)
        {
            centered[i] = samples[i] - mean;
            energy += centered[i] * centered[i];
        }
        if (energy < .012f * .012f * centered.Length) return 0;
        int best = 0;
        float peak = energy * .45f;
        for (int lag = 40; lag < 230; lag++)
        {
            float corr = 0;
            for (int i = lag; i < centered.Length; i++) corr += centered[i] * centered[i - lag];
            if (corr > peak) { peak = corr; best = lag; }
        }
        return best == 0 ? 0 : (int)Math.Round(16000d / best);
    }
}
