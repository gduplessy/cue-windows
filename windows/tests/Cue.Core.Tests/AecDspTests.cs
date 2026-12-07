// Windows: unit tests for the DSP primitives behind the echo canceller (plan 016 steps 1-2).

using Cue.Core.Audio;

namespace Cue.Core.Tests;

public class AecDspTests
{
    [Theory]
    [InlineData(16)]
    [InlineData(256)]
    [InlineData(4096)]
    public void RealFftMatchesDirectDftAndRoundTrips(int length)
    {
        var rng = new Random(length);
        var time = Enumerable.Range(0, length).Select(_ => (float)((rng.NextDouble() * 2) - 1)).ToArray();
        var fft = new RealFFT(length);
        var real = new float[fft.NumBins];
        var imag = new float[fft.NumBins];

        fft.Forward(time, real, imag);

        // Unscaled DFT convention (vDSP's 2x already compensated); direct evaluation as the oracle.
        for (var k = 0; k < fft.NumBins; k += Math.Max(1, length / 64))
        {
            double re = 0, im = 0;
            for (var n = 0; n < length; n++)
            {
                var angle = -2.0 * Math.PI * k * n / length;
                re += time[n] * Math.Cos(angle);
                im += time[n] * Math.Sin(angle);
            }

            var tolerance = 1e-6 * length;
            Assert.InRange(real[k], re - tolerance, re + tolerance);
            Assert.InRange(imag[k], im - tolerance, im + tolerance);
        }

        var back = new float[length];
        fft.Inverse(real, imag, back);
        for (var n = 0; n < length; n++)
        {
            Assert.True(Math.Abs(back[n] - time[n]) < 1e-5, $"round-trip error at {n}: {back[n] - time[n]}");
        }
    }

    [Fact]
    public void RealFftImpulseDcAndSingleTone()
    {
        const int n = 256;
        var fft = new RealFFT(n);
        var time = new float[n];
        var real = new float[fft.NumBins];
        var imag = new float[fft.NumBins];

        time[0] = 1;
        fft.Forward(time, real, imag);
        Assert.All(real, v => Assert.Equal(1f, v, 5));
        Assert.All(imag, v => Assert.Equal(0f, v, 5));

        Array.Fill(time, 1f);
        fft.Forward(time, real, imag);
        Assert.Equal(n, real[0], 3);
        Assert.All(real.Skip(1), v => Assert.Equal(0f, v, 4));

        for (var i = 0; i < n; i++)
        {
            time[i] = (float)Math.Cos(2.0 * Math.PI * 8 * i / n);
        }

        fft.Forward(time, real, imag);
        Assert.Equal(n / 2f, real[8], 3);
        for (var k = 0; k < fft.NumBins; k++)
        {
            if (k != 8)
            {
                Assert.True(Math.Abs(real[k]) < 1e-3 && Math.Abs(imag[k]) < 1e-3, $"leak in bin {k}");
            }
        }
    }

    [Fact]
    public void HighPassFollowsSwiftRecurrenceAndBlocksDc()
    {
        var rc = 1.0 / (2.0 * Math.PI * 70.0);
        var alpha = (float)(rc / (rc + (1.0 / 16_000)));
        var gain = 0.5f * (1.0f + alpha);

        var filter = new HighPassFilter80Hz(16_000);
        var first = filter.Process(1);
        var second = filter.Process(1);
        Assert.Equal(gain, first, 6);
        Assert.Equal(alpha * gain, second, 6);

        var last = 0f;
        for (var i = 0; i < 16_000; i++)
        {
            last = filter.Process(1);
        }

        Assert.True(Math.Abs(last) < 1e-6);

        filter.Reset();
        Assert.Equal(gain, filter.Process(1), 6);
    }

    [Fact]
    public void ResamplerPassesThroughAtTargetRate()
    {
        var resampler = new StreamingLinearResampler(16_000);
        float[] input = [0.1f, -0.2f, 0.3f];
        Assert.Equal(input, resampler.Process(input, 16_000).ToArray());
        Assert.True(resampler.Process(input, 0).IsEmpty);
        Assert.True(resampler.Process([], 16_000).IsEmpty);
    }

    [Fact]
    public void ResamplerUpsamplesByLinearInterpolationAcrossChunks()
    {
        // 8 kHz -> 16 kHz: no anti-alias filter; each input interval yields two samples.
        var resampler = new StreamingLinearResampler(16_000);
        Assert.Equal([0f, 0.5f, 1f, 1.5f], resampler.Process([0f, 1f, 2f], 8_000).ToArray());

        // The carried phase (-1) interpolates from the previous chunk's last sample.
        Assert.Equal([2f, 2.5f, 3f, 3.5f], resampler.Process([3f, 4f], 8_000).ToArray());
    }

    [Theory]
    [InlineData(48_000)]
    [InlineData(44_100)]
    public void ResamplerDownsamplesChunkedStreamToExpectedLength(int rate)
    {
        var resampler = new StreamingLinearResampler(16_000);
        var chunk = new float[rate / 100];
        Array.Fill(chunk, 0.5f);

        var total = 0;
        var last = 0f;
        for (var i = 0; i < 100; i++)
        {
            var result = resampler.Process(chunk, rate);
            total += result.Length;
            if (result.Length > 0)
            {
                last = result[^1];
            }
        }

        Assert.InRange(total, 15_998, 16_001);
        Assert.Equal(0.5f, last, 3); // unity DC gain of the Butterworth low-pass
    }
}
