// Ported from macos/Tests/CueCoreTests/AudioAndDetectorTests.swift @ upstream 3c93cab
// The five AcousticEchoCanceller tests (plan 016). Thresholds are the Swift ones; do not lower them.

using Cue.Core.Audio;
using Xunit.Abstractions;
using static Cue.Core.Tests.AecTestSignals;

namespace Cue.Core.Tests;

public partial class AudioAndDetectorTests(ITestOutputHelper? output = null)
{
    private static readonly AECStats ZeroStats = new(0, 0, 0, 0);

    [Fact(DisplayName = "AcousticEchoCanceller converges on 48 kHz 60ms delayed echo with >12 dB ERLE and accurate delay estimate")]
    public void AcousticEchoCancellerSyntheticEchoConvergence()
    {
        const double sampleRate = 48_000;
        const double durationSeconds = 4.0;
        const double delayMs = 60.0;
        var delaySamples = (int)(sampleRate * (delayMs / 1000.0)); // 2880 samples at 48 kHz
        const float echoGain = 0.5f;

        var farEnd = MakeSyntheticSpeechLikeSignal(sampleRate, durationSeconds, 0xC0FFEE_1201);
        var mic = new float[farEnd.Length];
        for (var i = delaySamples; i < farEnd.Length; i++)
        {
            mic[i] = farEnd[i - delaySamples] * echoGain;
        }

        var aec = new AcousticEchoCanceller();
        const int chunkSize = 960; // 20 ms chunks at 48 kHz -> 320 samples at 16 kHz
        var allOutputs = Run(aec, farEnd, mic, chunkSize);

        var stats = aec.SnapshotStats();
        Assert.True(stats.FramesProcessed > 0);
        Assert.True(stats.FarEndActiveFrames > 0);
        Assert.True(stats.ErleDB > 12.0, $"Expected ERLE > 12 dB after convergence, got {stats.ErleDB} dB");
        Assert.True(
            Math.Abs(stats.EstimatedDelayMs - delayMs) <= 8.0,
            $"Expected estimated delay near {delayMs} ms, got {stats.EstimatedDelayMs} ms");

        // Post-convergence residual output energy dropped dramatically vs raw mic echo energy (final 1.0 s).
        var empiricalErle = ReductionDb(mic.AsSpan(mic.Length - 48_000), Suffix(allOutputs, 16_000));
        output?.WriteLine($"erle={stats.ErleDB:F2} dB empirical={empiricalErle:F2} dB delay={stats.EstimatedDelayMs:F1} ms");
        Assert.True(empiricalErle > 12.0, $"Expected post-convergence empirical echo reduction > 12 dB, got {empiricalErle} dB");
    }

    [Fact(DisplayName = "AcousticEchoCanceller preserves uncorrelated near-end voice during double-talk")]
    public void AcousticEchoCancellerDoubleTalkPreservation()
    {
        const double sampleRate = 48_000;
        const double convergeSeconds = 2.5;
        const double doubleTalkSeconds = 1.5;
        const double totalSeconds = convergeSeconds + doubleTalkSeconds;
        var delaySamples = (int)(sampleRate * 0.060); // 60 ms
        const float echoGain = 0.5f;

        var farEnd = MakeSyntheticSpeechLikeSignal(sampleRate, totalSeconds, 0xABCD_1202);
        var nearEndFull = MakeSyntheticSpeechLikeSignal(sampleRate, doubleTalkSeconds, 0xDEAD_BEEF_1203);

        var convergeSamples48k = (int)(sampleRate * convergeSeconds);
        var totalSamples48k = farEnd.Length;
        var mic = new float[totalSamples48k];
        var nearEndAligned = new float[totalSamples48k];

        for (var i = 0; i < totalSamples48k; i++)
        {
            var echo = i >= delaySamples ? farEnd[i - delaySamples] * echoGain : 0;
            float near = 0;
            if (i >= convergeSamples48k)
            {
                var nearIdx = i - convergeSamples48k;
                near = nearIdx < nearEndFull.Length ? nearEndFull[nearIdx] * 0.75f : 0;
            }

            nearEndAligned[i] = near;
            mic[i] = Math.Max(-0.98f, Math.Min(0.98f, echo + near));
        }

        var aec = new AcousticEchoCanceller();
        const int chunkSize = 960; // 20 ms at 48 kHz
        var echoOnlyOutputs = new List<float>();
        var doubleTalkOutputs = new List<float>();

        for (var offset = 0; offset < totalSamples48k; offset += chunkSize)
        {
            var length = Math.Min(chunkSize, totalSamples48k - offset);
            aec.FeedReference(farEnd.AsSpan(offset, length), sampleRate);
            var cleaned = aec.ProcessMicrophone(mic.AsSpan(offset, length), sampleRate);
            (offset < convergeSamples48k ? echoOnlyOutputs : doubleTalkOutputs).AddRange(cleaned);
        }

        var nearEndRms = Rms(nearEndAligned.AsSpan(convergeSamples48k));
        var echoOnlyResidualRms = Rms(Suffix(echoOnlyOutputs, 8_000)); // last 0.5 s of echo-only phase
        var doubleTalkOutRms = Rms(Suffix(doubleTalkOutputs, 16_000)); // last 1.0 s of double-talk phase
        output?.WriteLine($"near={nearEndRms:F4} residual={echoOnlyResidualRms:F5} doubleTalk={doubleTalkOutRms:F4}");

        Assert.True(nearEndRms > 0.05);

        // Near-end voice energy must be clearly preserved (never collapsed to silence).
        Assert.True(
            doubleTalkOutRms > nearEndRms * 0.45,
            $"Expected double-talk output RMS ({doubleTalkOutRms}) to preserve near-end RMS ({nearEndRms})");

        // Double-talk output must remain substantially louder than the echo-only residual.
        Assert.True(
            doubleTalkOutRms > echoOnlyResidualRms * 3.0,
            $"Expected double-talk output RMS ({doubleTalkOutRms}) >> echo-only residual RMS ({echoOnlyResidualRms})");
    }

    // Windows: AVAudioPCMBuffer -> AudioFrame. AudioFrame is mono, so the stereo reference is downmixed here the
    // way Swift's extractMonoSamples does it (capture layers deliver mono already).
    [Fact(DisplayName = "AcousticEchoCanceller round-trips 48 kHz AVAudioPCMBuffer and zeroes snapshotStats() on reset()")]
    public void AcousticEchoCancellerPCMBufferRoundTripAndReset()
    {
        var aec = new AcousticEchoCanceller();
        Assert.Equal(ZeroStats, aec.SnapshotStats());

        const int frameCount = 1_920; // 40 ms at 48 kHz -> 640 samples at 16 kHz (5 hops)
        var reference = new float[frameCount];
        var mic = new float[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            var phase = 2.0f * MathF.PI * 440.0f * i / 48_000.0f;
            var sample = 0.35f * MathF.Sin(phase);
            reference[i] = (sample + (sample * 0.8f)) * 0.5f;
            mic[i] = sample * 0.5f;
        }

        var now = DateTimeOffset.UtcNow;
        aec.FeedReference(new AudioFrame(reference, 48_000, now));
        var outputFrame = aec.ProcessMicrophone(new AudioFrame(mic, 48_000, now));
        Assert.NotNull(outputFrame);
        var cleaned = outputFrame.Value;
        Assert.Equal((int)AcousticEchoCanceller.ProcessingSampleRate, cleaned.SampleRate);
        Assert.True(cleaned.Samples.Length > 0);
        Assert.Equal(0, cleaned.Samples.Length % AcousticEchoCanceller.HopSize);

        foreach (var sample in cleaned.Samples.ToArray())
        {
            Assert.True(float.IsFinite(sample));
            Assert.InRange(sample, -1.0f, 1.0f);
        }

        Assert.True(aec.SnapshotStats().FramesProcessed > 0);

        aec.Reset();
        Assert.Equal(ZeroStats, aec.SnapshotStats());
    }

    [Fact(DisplayName = "AcousticEchoCanceller cancels -15ms late-arriving reference echo with >20 dB ERLE via 32ms causal alignment")]
    public void AcousticEchoCancellerNegativeArrivalLagConvergence()
    {
        const double sampleRate = 48_000;
        const double durationSeconds = 4.0;
        const double lateRefMs = 15.0;
        var lateRefSamples = (int)(sampleRate * (lateRefMs / 1000.0)); // 720 samples at 48 kHz
        const float echoGain = 0.5f;

        var farEnd = MakeSyntheticSpeechLikeSignal(sampleRate, durationSeconds, 0xC0FFEE_1310);

        // Timer jitter: the mic captures the echo 15 ms before the matching reference chunk is fed.
        var delayedReference = new float[farEnd.Length];
        var mic = new float[farEnd.Length];
        for (var i = 0; i < farEnd.Length; i++)
        {
            mic[i] = farEnd[i] * echoGain;
            if (i >= lateRefSamples)
            {
                delayedReference[i] = farEnd[i - lateRefSamples];
            }
        }

        var aec = new AcousticEchoCanceller();
        Assert.Equal(AcousticEchoCanceller.DefaultMicAlignmentDelaySamples, aec.MicAlignmentDelaySamples);

        const int chunkSize = 480; // 10 ms chunks at 48 kHz
        var allOutputs = Run(aec, delayedReference, mic, chunkSize);

        var stats = aec.SnapshotStats();
        Assert.True(stats.FramesProcessed > 0);
        Assert.True(stats.FarEndActiveFrames > 0);
        Assert.True(stats.ErleDB > 20.0, $"Expected ERLE > 20 dB for -15ms late reference arrival, got {stats.ErleDB} dB");

        var empiricalErle = ReductionDb(mic.AsSpan(mic.Length - 48_000), Suffix(allOutputs, 16_000));
        output?.WriteLine($"erle={stats.ErleDB:F2} dB empirical={empiricalErle:F2} dB");
        Assert.True(
            empiricalErle > 20.0,
            $"Expected post-convergence empirical echo reduction > 20 dB for -15ms late reference arrival, got {empiricalErle} dB");
    }

    [Fact(DisplayName = "AcousticEchoCanceller suppresses nonlinear speaker distortion and multi-tap room reverb by >25 dB while preserving double-talk")]
    public void AcousticEchoCancellerNonlinearDistortionAndReverbWithDoubleTalk()
    {
        const double sampleRate = 48_000;
        const double echoOnlySeconds = 4.0;
        const double doubleTalkSeconds = 1.5;
        const double totalSeconds = echoOnlySeconds + doubleTalkSeconds;
        var totalSamples48k = (int)(sampleRate * totalSeconds);
        var echoOnlySamples48k = (int)(sampleRate * echoOnlySeconds);

        var farEnd = MakeSyntheticSpeechLikeSignal(sampleRate, totalSeconds, 0xC0FFEE_1330);
        var nearEndFull = MakeSyntheticSpeechLikeSignal(sampleRate, doubleTalkSeconds, 0xBEEF_1331);

        // Nonlinear laptop speaker (tanh soft clipping) feeding a multi-tap room impulse response.
        const float speakerDrive = 2.0f;
        var distortedFarEnd = farEnd.Select(x => MathF.Tanh(speakerDrive * x) / MathF.Tanh(speakerDrive)).ToArray();

        (double DelayMs, float Gain)[] roomTaps =
        [
            (45.0, 0.42f),
            (58.0, -0.18f),
            (76.0, 0.13f),
            (102.0, -0.09f),
            (135.0, 0.06f),
            (168.0, -0.04f),
        ];
        var tapOffsets = roomTaps.Select(t => (Samples: (int)(sampleRate * (t.DelayMs / 1000.0)), t.Gain)).ToArray();

        var mic = new float[totalSamples48k];
        var nearEndAligned = new float[totalSamples48k];
        for (var i = 0; i < totalSamples48k; i++)
        {
            float echo = 0;
            foreach (var tap in tapOffsets)
            {
                if (i >= tap.Samples)
                {
                    echo += distortedFarEnd[i - tap.Samples] * tap.Gain;
                }
            }

            float near = 0;
            if (i >= echoOnlySamples48k)
            {
                var nearIdx = i - echoOnlySamples48k;
                near = nearIdx < nearEndFull.Length ? nearEndFull[nearIdx] * 0.75f : 0;
            }

            nearEndAligned[i] = near;
            mic[i] = Math.Max(-0.98f, Math.Min(0.98f, echo + near));
        }

        var aec = new AcousticEchoCanceller();
        const int chunkSize = 480; // 10 ms at 48 kHz
        var echoOnlyOutputs = new List<float>();
        var doubleTalkOutputs = new List<float>();
        var echoOnlyStats = aec.SnapshotStats();

        for (var offset = 0; offset < totalSamples48k; offset += chunkSize)
        {
            var length = Math.Min(chunkSize, totalSamples48k - offset);
            aec.FeedReference(farEnd.AsSpan(offset, length), sampleRate);
            var cleaned = aec.ProcessMicrophone(mic.AsSpan(offset, length), sampleRate);
            if (offset < echoOnlySamples48k)
            {
                echoOnlyOutputs.AddRange(cleaned);
                if (offset + length >= echoOnlySamples48k)
                {
                    echoOnlyStats = aec.SnapshotStats();
                }
            }
            else
            {
                doubleTalkOutputs.AddRange(cleaned);
            }
        }

        Assert.True(echoOnlyStats.FramesProcessed > 0);
        Assert.True(echoOnlyStats.FarEndActiveFrames > 0);
        Assert.True(
            echoOnlyStats.ErleDB > 25.0,
            $"Expected ERLE > 25 dB for nonlinear tanh + multi-tap reverb echo, got {echoOnlyStats.ErleDB} dB");

        // Empirical tail echo reduction over the final 1.0 s of the echo-only convergence phase.
        var empiricalErle = ReductionDb(mic.AsSpan(echoOnlySamples48k - 48_000, 48_000), Suffix(echoOnlyOutputs, 16_000));
        var nearEndRms = Rms(nearEndAligned.AsSpan(echoOnlySamples48k));
        var echoOnlyResidualRms = Rms(Suffix(echoOnlyOutputs, 8_000));
        var doubleTalkOutRms = Rms(Suffix(doubleTalkOutputs, 16_000));
        output?.WriteLine(
            $"erle={echoOnlyStats.ErleDB:F2} dB empirical={empiricalErle:F2} dB near={nearEndRms:F4} residual={echoOnlyResidualRms:F5} doubleTalk={doubleTalkOutRms:F4}");

        Assert.True(
            empiricalErle > 25.0,
            $"Expected empirical tail echo reduction > 25 dB for nonlinear tanh + multi-tap reverb, got {empiricalErle} dB");

        // Near-end voice must remain cleanly preserved during double-talk.
        Assert.True(nearEndRms > 0.05);
        Assert.True(
            doubleTalkOutRms > nearEndRms * 0.45,
            $"Expected double-talk output RMS ({doubleTalkOutRms}) to preserve near-end RMS ({nearEndRms})");
        Assert.True(
            doubleTalkOutRms > echoOnlyResidualRms * 5.0,
            $"Expected double-talk output RMS ({doubleTalkOutRms}) >> echo-only residual RMS ({echoOnlyResidualRms})");
    }

    private static List<float> Run(AcousticEchoCanceller aec, float[] reference, float[] mic, int chunkSize)
    {
        var outputs = new List<float>();
        for (var offset = 0; offset < reference.Length; offset += chunkSize)
        {
            var length = Math.Min(chunkSize, reference.Length - offset);
            aec.FeedReference(reference.AsSpan(offset, length), 48_000);
            outputs.AddRange(aec.ProcessMicrophone(mic.AsSpan(offset, length), 48_000));
        }

        return outputs;
    }

    private static ReadOnlySpan<float> Suffix(List<float> values, int count)
    {
        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(values);
        return span[Math.Max(0, span.Length - count)..];
    }
}
