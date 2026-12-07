using Cue.Platform.Windows.Audio;

namespace Cue.Platform.Tests.Audio;

public class RemoteSilenceMonitorTests
{
    private const int Rate = 48_000;
    private static readonly float[] Zeros = new float[Rate / 10]; // 100 ms
    private static readonly float[] Tone = Enumerable.Range(0, Rate / 10).Select(i => 0.1f * MathF.Sin(2 * MathF.PI * 440 * i / Rate)).ToArray();

    [Fact]
    public void RemoteSilenceWarningTogglesAfterFiveSecondsOfZeros()
    {
        var monitor = new RemoteSilenceMonitor();
        var transitions = new List<bool>();

        void Feed(float[] frame, int count)
        {
            for (var i = 0; i < count; i++)
            {
                if (monitor.Add(frame, Rate) is { } t)
                {
                    transitions.Add(t);
                }
            }
        }

        Feed(Zeros, 49); // 4.9 s of zeros: not yet
        Assert.Empty(transitions);
        Assert.False(monitor.WarningActive);

        Feed(Zeros, 1); // 5.0 s: warn once
        Assert.Equal([true], transitions);

        Feed(Zeros, 100); // stays warned, no repeat
        Assert.Equal([true], transitions);

        Feed(Tone, 1); // audible: recover once
        Assert.Equal([true, false], transitions);
        Assert.False(monitor.WarningActive);

        Feed(Zeros, 30); // 3 s silence then audio resets the counter
        Feed(Tone, 1);
        Feed(Zeros, 30);
        Assert.Equal([true, false], transitions);

        Feed(Zeros, 20); // 5 s since the last audible frame: warn again
        Assert.Equal([true, false, true], transitions);
    }

    [Fact]
    public void ChannelMeterReportsNormalizedLevelPerHundredMilliseconds()
    {
        var meter = new ChannelMeter();
        Assert.Null(meter.Add(Tone.AsSpan(0, 2400), Rate));
        var level = meter.Add(Tone.AsSpan(2400, 2400), Rate);
        Assert.NotNull(level);

        // RMS of a 0.1 sine is ~0.0707; Swift maps rms * 8 clamped to [0, 1].
        Assert.InRange(level!.Value, 0.55f, 0.59f);
        Assert.Equal(0f, meter.Add(Zeros, Rate));
    }
}
