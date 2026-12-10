// Plan 025 (carry-over from plan 016): hours of echo cancellation with the microphone clock running fast or slow
// against the render clock, through the same stage the capture layer uses. Synthetic audio; opt-in because three
// simulated hours take minutes of CPU.
//   $env:CUE_SOAK = '1'; dotnet test tests/Cue.Core.Tests -c Release --filter "Category=Soak" --logger "console;verbosity=detailed"

using System.Globalization;
using Cue.Core.Audio;
using Xunit.Abstractions;

namespace Cue.Core.Tests;

[Trait("Category", "Soak")]
public class AecDriftSoakTests(ITestOutputHelper output)
{
    private const int Rate = 48_000;
    private const int Frame = 480; // 10 ms
    private const int EchoDelaySamples = 2_880; // 60 ms

    [SoakTheory]
    [InlineData(0, 0)]
    [InlineData(50, 0)]
    [InlineData(-50, 0)]
    [InlineData(50, 8)] // capture times as late as the microphone callback: up to 8 ms
    [InlineData(-50, 8)]
    public void EchoReductionHoldsWhileTheClocksDrift(int microphonePpm, int jitterMs)
    {
        var jitter = new Random(2528);
        var minutes = int.TryParse(Environment.GetEnvironmentVariable("CUE_SOAK_MINUTES"), CultureInfo.InvariantCulture, out var m) ? m : 180;
        var farEnd = AecTestSignals.MakeSyntheticSpeechLikeSignal(Rate, 60, 0xC0FFEE_2501); // repeats every minute
        var raw = 0.0;
        var cleaned = 0.0;
        var canceller = new AcousticEchoCanceller();
        var stage = new EchoCancellationStage(canceller, () => true, frame =>
        {
            foreach (var sample in frame.Samples.Span)
            {
                cleaned += (double)sample * sample;
            }
        });

        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var micRate = Rate * (1 + (microphonePpm / 1e6)); // true samples per second; frames still say 48 kHz
        var micFrames = 0L;
        var reduction = new List<double>();
        for (var referenceFrame = 0L; referenceFrame < minutes * 6_000L; referenceFrame++)
        {
            var reference = new float[Frame];
            for (var i = 0; i < Frame; i++)
            {
                reference[i] = farEnd[(int)(((referenceFrame * Frame) + i) % farEnd.Length)];
            }
            var now = (referenceFrame + 1) * Frame / (double)Rate;
            stage.PushReference(new AudioFrame(reference, Rate, start.AddSeconds(referenceFrame * Frame / (double)Rate)));

            while ((micFrames + 1) * Frame / micRate <= now)
            {
                var microphone = new float[Frame];
                var captured = micFrames * Frame / micRate;
                for (var i = 0; i < Frame; i++)
                {
                    var position = ((captured + (i / micRate)) * Rate) - EchoDelaySamples;
                    if (position >= 0)
                    {
                        var index = (long)position;
                        var fraction = (float)(position - index);
                        var a = farEnd[(int)(index % farEnd.Length)];
                        var b = farEnd[(int)((index + 1) % farEnd.Length)];
                        microphone[i] = 0.5f * (a + ((b - a) * fraction));
                    }
                    raw += (double)microphone[i] * microphone[i];
                }
                var stamped = captured + (jitter.NextDouble() * jitterMs / 1000);
                stage.PushMicrophone(new AudioFrame(microphone, Rate, start.AddSeconds(stamped)));
                micFrames++;
            }

            if ((referenceFrame + 1) % 6_000 == 0)
            {
                // Mean square per sample: the cancelled stream is at 16 kHz, the microphone at 48 kHz.
                reduction.Add(10 * Math.Log10((raw + 1e-12) / ((cleaned * 3) + 1e-12)));
                raw = cleaned = 0;
            }
        }

        for (var i = 0; i < reduction.Count; i += 10)
        {
            var block = reduction.Skip(i).Take(10).ToList();
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{microphonePpm,4} ppm, jitter {jitterMs} ms, minutes {i + 1,3}-{i + block.Count,3}: mean {block.Average():0.0} dB, worst minute {block.Min():0.0} dB"));
        }
        var stats = canceller.SnapshotStats();
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"canceller: delay={stats.EstimatedDelayMs:0}ms erle={stats.ErleDB:0.0}dB clock={stage.ClockCorrectionPpm:0.0}ppm resyncs={stage.Resyncs}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"worst minute: {reduction.Min():0.0} dB of {reduction.Count} minutes"));
        Assert.All(reduction, r => Assert.True(r >= 10, $"a minute with only {r:0.0} dB of echo reduction"));
        Assert.Equal(0, stage.Resyncs);

        // Above 40 dB the output is as good as silent, and synthetic audio without a noise floor goes far beyond it.
        var audible = reduction.Select(r => Math.Min(r, 40)).ToList();
        var early = audible.Skip(1).Take(5).Average(); // the first minute includes convergence
        var late = audible.TakeLast(5).Average();
        Assert.True(late >= early - 6, $"echo reduction fell from {early:0.0} dB to {late:0.0} dB");
        Assert.True(audible.Skip(1).Average() >= 10, $"mean echo reduction {audible.Skip(1).Average():0.0} dB");
    }

    private sealed class SoakTheoryAttribute : TheoryAttribute
    {
        public SoakTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable("CUE_SOAK") != "1")
            {
                Skip = "Opt-in soak (plan 025): set CUE_SOAK=1";
            }
        }
    }
}
