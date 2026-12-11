using System.Threading.Channels;
using Cue.Core.Audio;
using Cue.Speech;

namespace Cue.Platform.Tests.Speech;

public class StreamingSincResamplerTests
{
    private static float[] Sine(int rate, double frequency, double seconds) =>
        [.. Enumerable.Range(0, (int)(rate * seconds)).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * frequency * i / rate)))];

    private static List<float> Resample(float[] input, int rate, int chunk)
    {
        var resampler = new StreamingSincResampler(16_000);
        var output = new List<float>();
        for (var i = 0; i < input.Length; i += chunk)
        {
            resampler.Process(input.AsSpan(i, Math.Min(chunk, input.Length - i)), rate, output);
        }

        resampler.Flush(output);
        return output;
    }

    [Theory]
    [InlineData(48_000)]
    [InlineData(44_100)]
    [InlineData(8_000)]
    public void KeepsDurationAndToneAcrossChunkBoundaries(int rate)
    {
        var input = Sine(rate, 440, 1);

        var whole = Resample(input, rate, input.Length);
        var chunked = Resample(input, rate, 441);

        Assert.InRange(whole.Count, 15_999, 16_001);
        Assert.Equal(whole, chunked);
        var expected = Sine(16_000, 440, 1);
        for (var i = 100; i < 15_900; i++)
        {
            Assert.True(Math.Abs(whole[i] - expected[i]) < 0.01, $"sample {i}: {whole[i]} vs {expected[i]}");
        }
    }

    [Fact]
    public void RemovesContentAboveTheNewNyquist()
    {
        var output = Resample(Sine(48_000, 12_000, 1), 48_000, 480);

        Assert.True(output.Skip(100).Take(15_000).Max(Math.Abs) < 0.01f);
    }

    [Fact]
    public void PassesTargetRateThroughAndZeroesNonFiniteSamples()
    {
        var output = Resample([0.25f, float.NaN, -0.25f], 16_000, 3);

        Assert.Equal([0.25f, 0f, -0.25f], output);
    }

    [Fact]
    public void HandlesARateChangeBetweenChunks()
    {
        var resampler = new StreamingSincResampler(16_000);
        var output = new List<float>();

        resampler.Process(Sine(48_000, 440, 0.5), 48_000, output);
        resampler.Process(Sine(44_100, 440, 0.5), 44_100, output);
        resampler.Process(Sine(16_000, 440, 0.5), 16_000, output);
        resampler.Flush(output);

        Assert.InRange(output.Count, 23_998, 24_002);
    }
}

public class ChannelPipelineTests
{
    private sealed class RecordingProcessor : IChannelProcessor
    {
        public List<int> Chunks { get; } = [];

        public int Finished { get; private set; }

        public ManualResetEventSlim Disposed { get; } = new();

        public void Accept(float[] chunk16k)
        {
            lock (Chunks)
            {
                Chunks.Add(chunk16k.Length);
            }
        }

        public void Finish() => Finished++;

        public void Dispose() => Disposed.Set();
    }

    private sealed class BlockingProcessor(ManualResetEventSlim firstChunkStarted, ManualResetEventSlim release) : IChannelProcessor
    {
        private int _accepted;

        public int Accepted => Volatile.Read(ref _accepted);

        public ManualResetEventSlim Disposed { get; } = new();

        public void Accept(float[] chunk16k)
        {
            if (Interlocked.Increment(ref _accepted) == 1)
            {
                firstChunkStarted.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        }

        public void Finish()
        {
        }

        public void Dispose() => Disposed.Set();
    }

    private static AudioFrame Frame(int rate, int samples) => new(new float[samples], rate, DateTimeOffset.UnixEpoch);

    private static ChannelPipeline Pipeline(Channel<AudioFrame> audio, IChannelProcessor processor) =>
        new(audio.Reader, processor, error => Assert.Fail(error.ToString()));

    [Fact]
    public async Task FeedsHundredMillisecondChunksAndFinishesQueuedAudioOnStop()
    {
        var audio = Channel.CreateUnbounded<AudioFrame>();
        var processor = new RecordingProcessor();
        // Three seconds of (silent) audio at 48 kHz, more frames than the capture channel holds, then a rate change.
        for (var i = 0; i < 300; i++)
        {
            audio.Writer.TryWrite(Frame(48_000, 480));
        }

        audio.Writer.TryWrite(Frame(16_000, 800));
        var pipeline = Pipeline(audio, processor);

        await pipeline.FinishAsync();

        Assert.All(processor.Chunks.SkipLast(1), length => Assert.Equal(1_600, length));
        Assert.InRange(processor.Chunks.Sum(), 48_799, 48_801);
        Assert.Equal(1, processor.Finished);
        Assert.True(processor.Disposed.IsSet);
    }

    [Fact]
    public void FinishesWhenTheCaptureCompletesTheStream()
    {
        var audio = Channel.CreateUnbounded<AudioFrame>();
        var processor = new RecordingProcessor();
        _ = Pipeline(audio, processor);

        audio.Writer.TryWrite(Frame(16_000, 2_000));
        audio.Writer.Complete();

        Assert.True(processor.Disposed.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal([1_600, 400], processor.Chunks);
        Assert.Equal(1, processor.Finished);
    }

    [Fact]
    public async Task CancelEmitsNothingFurther()
    {
        var audio = Channel.CreateUnbounded<AudioFrame>();
        var processor = new RecordingProcessor();
        var pipeline = Pipeline(audio, processor);

        await pipeline.CancelAsync();

        Assert.Equal(0, processor.Finished);
        Assert.True(processor.Disposed.IsSet);
    }

    [Fact]
    public async Task DropsOldestChunksWhenDecoderFallsBehind()
    {
        using var firstStarted = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var audio = Channel.CreateUnbounded<AudioFrame>();
        var processor = new BlockingProcessor(firstStarted, release);
        var droppedCallbacks = 0;
        var pipeline = new ChannelPipeline(
            audio.Reader,
            processor,
            error => Assert.Fail(error.ToString()),
            dropped => Interlocked.Exchange(ref droppedCallbacks, dropped));

        audio.Writer.TryWrite(Frame(ChannelPipeline.SampleRate, ChannelPipeline.ChunkSamples));
        Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(5)));

        const int extraChunks = 50;
        for (var i = 0; i < ChannelPipeline.QueueCapacity + extraChunks; i++)
        {
            audio.Writer.TryWrite(Frame(ChannelPipeline.SampleRate, ChannelPipeline.ChunkSamples));
        }

        audio.Writer.Complete();
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (pipeline.DroppedChunks < extraChunks && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(extraChunks, pipeline.DroppedChunks);
        Assert.Equal(extraChunks, Volatile.Read(ref droppedCallbacks));

        release.Set();
        await pipeline.FinishAsync();

        Assert.Equal(1 + ChannelPipeline.QueueCapacity, processor.Accepted);
        Assert.True(processor.Disposed.IsSet);
    }

    [Fact]
    public async Task ConcurrentEngineDisposeAsyncDoesNotThrow()
    {
        var engine = new SherpaTranscriptionEngine(
            new SpeechOptions { ModelsRoot = Path.Combine(Path.GetTempPath(), "cue-dispose-" + Guid.NewGuid().ToString("N")) });
        using var gate = new ManualResetEventSlim();

        var tasks = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(async () =>
            {
                gate.Wait();
                await engine.DisposeAsync();
            }))
            .ToArray();

        gate.Set();
        await Task.WhenAll(tasks);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.LoadAsync());
    }
}

public class HotwordEncoderTests
{
    private static HotwordEncoder Encoder() => new(
    [
        "<blk> 0", "<unk> 1", "▁THE 2", "▁PRI 3", "YA 4", "▁RA 5", "MAN 6", "▁ 7", "Z 8", "O 9", "E 10", "' 11", "S 12",
    ]);

    [Fact]
    public void EncodesUppercasePiecesWithLongestMatch()
    {
        var encoded = Encoder().Encode(["Priya Raman", "Zoë's", "priya  raman"], 2.0f);

        Assert.Equal(["▁PRI YA ▁RA MAN :2.0", "▁ Z O E ' S :2.0"], encoded.Lines);
        Assert.Equal(0, encoded.SkippedCount);
    }

    [Fact]
    public void SkipsTermsItCannotTokenizeInFull()
    {
        var encoded = Encoder().Encode(["Raman Q4", "Борис", "!!!", "Raman"], 2.0f);

        Assert.Equal(["▁RA MAN :2.0"], encoded.Lines);
        Assert.Equal(3, encoded.SkippedCount);
    }

    [Theory]
    [InlineData(0.2f, ":1.5")]
    [InlineData(1.75f, ":1.75")]
    [InlineData(9f, ":2.0")]
    public void ClampsTheScore(float score, string suffix)
    {
        Assert.EndsWith(suffix, Encoder().Encode(["Raman"], score).Lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public void CapsTheListAtTwoHundredTerms()
    {
        var terms = Enumerable.Range(0, 300).Select(i => string.Concat(Enumerable.Repeat("Z", i + 1)));

        Assert.Equal(200, Encoder().Encode(terms, 2.0f).Lines.Count);
    }
}
