// Windows: tests for the timestamp-ordering stage that wires the canceller into capture (plan 016 carry-over).

using Cue.Core.Audio;
using Xunit.Abstractions;
using static Cue.Core.Tests.AecTestSignals;

namespace Cue.Core.Tests;

public class EchoCancellationStageTests(ITestOutputHelper output)
{
    private const int Rate = 48_000;
    private const int Chunk = 480; // 10 ms

    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void HoldsMicrophoneUntilReferenceCoversIt()
    {
        var outputs = new List<AudioFrame>();
        var stage = new EchoCancellationStage(new AcousticEchoCanceller(), () => true, outputs.Add);

        stage.PushMicrophone(Frame(new float[Chunk], 0));
        Assert.Empty(outputs);

        stage.PushReference(Frame(new float[Chunk], 0));
        var frame = Assert.Single(outputs);
        Assert.Equal(16_000, frame.SampleRate);
        Assert.Equal(Start.AddMilliseconds(-40), frame.CapturedAt); // 32 ms alignment FIFO + 8 ms overlap-add
        Assert.Equal(Chunk, stage.ReferenceSamplesFed);
    }

    [Fact]
    public void ReleasesMicrophoneAfterMaxHoldWithoutReference()
    {
        var outputs = new List<AudioFrame>();
        var stage = new EchoCancellationStage(new AcousticEchoCanceller(), () => true, outputs.Add);

        for (var i = 0; i < 25; i++)
        {
            stage.PushMicrophone(Frame(new float[Chunk], i * Chunk));
        }

        Assert.Empty(outputs);
        stage.PushMicrophone(Frame(new float[Chunk], 25 * Chunk));
        Assert.Single(outputs);

        stage.Flush();
        Assert.Equal(26 * 160 / 128 * 128, outputs.Sum(f => f.Samples.Length));
        Assert.Equal(0, stage.ReferenceSamplesFed);
    }

    [Fact]
    public void BypassPassesMicrophoneThroughUntouched()
    {
        var outputs = new List<AudioFrame>();
        var stage = new EchoCancellationStage(new AcousticEchoCanceller(), () => false, outputs.Add);
        var mic = Frame([0.1f, 0.2f, 0.3f], 0);

        stage.PushReference(Frame(new float[Chunk], 0));
        stage.PushMicrophone(mic);

        Assert.Equal(mic, Assert.Single(outputs));
        Assert.Equal(0, stage.ReferenceSamplesFed);
    }

    [Fact]
    public void ResetReleasesHeldMicrophoneRawAndRestartsTheCanceller()
    {
        var outputs = new List<AudioFrame>();
        var canceller = new AcousticEchoCanceller();
        var stage = new EchoCancellationStage(canceller, () => true, outputs.Add);
        stage.PushReference(Frame(new float[Chunk], 0));
        stage.PushMicrophone(Frame(new float[Chunk], 0));
        var held = Frame(new float[Chunk], Chunk);
        stage.PushMicrophone(held);

        stage.Reset();

        Assert.Equal(held, outputs[^1]);
        Assert.Equal(new AECStats(0, 0, 0, 0), canceller.SnapshotStats());
    }

    [Fact]
    public void ReferenceOverlappingAnEarlierZeroFillIsTrimmed()
    {
        var stage = new EchoCancellationStage(new AcousticEchoCanceller(), () => true, _ => { });

        // 100 ms zero fill, then a packet stamped 20 ms before the end of the fill: 20 ms of it overlap.
        stage.PushReference(Frame(new float[4_800], 0));
        stage.PushReference(Frame(new float[1_440], 3_840));
        for (var i = 0; i < 11; i++)
        {
            stage.PushMicrophone(Frame(new float[Chunk], i * Chunk));
        }

        Assert.Equal(4_800 + 480, stage.ReferenceSamplesFed);
    }

    [Fact]
    public void CancelsShortEchoWhenReferenceArrivesInLateHundredMillisecondBursts()
    {
        const double seconds = 5;
        var delay = Rate * 20 / 1000;
        var farEnd = MakeSyntheticSpeechLikeSignal(Rate, seconds, 0xC0FFEE_1201);

        // One second of leading silence, as when nothing renders before the remote party speaks.
        Array.Clear(farEnd, 0, Rate);
        var mic = new float[farEnd.Length];
        for (var i = delay; i < mic.Length; i++)
        {
            mic[i] = farEnd[i - delay] * 0.5f;
        }

        var cleaned = new List<float>();
        var stage = new EchoCancellationStage(new AcousticEchoCanceller(), () => true, f => cleaned.AddRange(f.Samples.ToArray()));
        const int burst = Chunk * 10;
        for (var offset = 0; offset < mic.Length; offset += Chunk)
        {
            stage.PushMicrophone(Frame(mic[offset..(offset + Chunk)], offset));
            var end = offset + Chunk;
            if (end % burst == 0)
            {
                stage.PushReference(Frame(farEnd[(end - burst)..end], end - burst));
            }
        }

        stage.Flush();

        var reduction = ReductionDb(mic.AsSpan(mic.Length - Rate), cleaned.ToArray().AsSpan(cleaned.Count - 16_000));
        output.WriteLine($"bursty reference reduction={reduction:F2} dB");
        Assert.True(reduction > 20.0, $"echo reduction {reduction:F2} dB");
    }

    [Theory]
    [InlineData(500)]
    [InlineData(-500)]
    public void ReferenceStaysCountLockedToADriftingMicrophone(int microphonePpm)
    {
        var stage = new EchoCancellationStage(new AcousticEchoCanceller(), () => true, _ => { });
        var jitter = new Random(28);
        var microphoneRate = Rate * (1 + (microphonePpm / 1e6)); // true samples per second
        var microphoneFrames = 0;
        for (var i = 0; i < 30_000; i++) // five minutes of silence
        {
            stage.PushReference(Frame(new float[Chunk], i * Chunk));
            while ((microphoneFrames + 1) * Chunk / microphoneRate <= (i + 1) * Chunk / (double)Rate)
            {
                var captured = (microphoneFrames * Chunk / microphoneRate) + (jitter.NextDouble() * 0.008);
                stage.PushMicrophone(new AudioFrame(new float[Chunk], Rate, Start.AddSeconds(captured)));
                microphoneFrames++;
            }
        }

        stage.Flush();

        // One reference sample per microphone sample, whatever the clocks do; the rate absorbs the difference.
        Assert.Equal((long)microphoneFrames * Chunk, stage.ReferenceSamplesFed);
        Assert.InRange(stage.ClockCorrectionPpm, -microphonePpm - 60, -microphonePpm + 60);
        Assert.Equal(0, stage.Resyncs);
    }

    [Fact]
    public void ResyncsAfterDroppedMicrophoneAudioAndKeepsCancelling()
    {
        var farEnd = MakeSyntheticSpeechLikeSignal(Rate, 8, 0xC0FFEE_2801);
        var delay = Rate * 60 / 1000;
        var mic = new float[farEnd.Length];
        for (var i = delay; i < mic.Length; i++)
        {
            mic[i] = farEnd[i - delay] * 0.5f;
        }

        var cleaned = new List<float>();
        var stage = new EchoCancellationStage(new AcousticEchoCanceller(), () => true, f => cleaned.AddRange(f.Samples.ToArray()));
        for (var offset = 0; offset < mic.Length; offset += Chunk)
        {
            stage.PushReference(Frame(farEnd[offset..(offset + Chunk)], offset));
            if (offset is >= 2 * Rate and < (2 * Rate) + (Rate / 4))
            {
                continue; // 250 ms of microphone audio never arrives
            }

            stage.PushMicrophone(Frame(mic[offset..(offset + Chunk)], offset));
        }

        stage.Flush();

        Assert.Equal(1, stage.Resyncs);
        var reduction = ReductionDb(mic.AsSpan(mic.Length - Rate), cleaned.ToArray().AsSpan(cleaned.Count - 16_000));
        output.WriteLine($"reduction after a microphone gap={reduction:F2} dB");
        Assert.True(reduction > 20.0, $"echo reduction {reduction:F2} dB");
    }

    [Fact]
    public void OneLateMicrophoneTimestampMovesNothing()
    {
        var stage = new EchoCancellationStage(new AcousticEchoCanceller(), () => true, _ => { });
        for (var i = 0; i < 200; i++)
        {
            stage.PushReference(Frame(new float[Chunk], i * Chunk));
            var late = i == 100 ? Rate / 10 : 0;
            stage.PushMicrophone(Frame(new float[Chunk], (i * Chunk) + late));
        }

        stage.Flush();

        Assert.Equal(0, stage.Resyncs);
        Assert.Equal(0, stage.ClockCorrectionPpm, 1.0);
        Assert.Equal(200 * Chunk, stage.ReferenceSamplesFed);
    }

    private static AudioFrame Frame(float[] samples, int sampleOffset) =>
        new(samples, Rate, Start.AddTicks(sampleOffset * TimeSpan.TicksPerSecond / Rate));
}
