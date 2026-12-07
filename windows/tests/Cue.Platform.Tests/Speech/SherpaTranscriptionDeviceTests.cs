using System.Diagnostics;
using System.Threading.Channels;
using Cue.Core.Audio;
using Cue.Core.Models;
using Cue.Speech;
using Cue.Speech.Models;
using Xunit.Abstractions;

namespace Cue.Platform.Tests.Speech;

/// <summary>Model tests: need the downloaded models, excluded from CI.</summary>
[Trait("Category", "Device")]
public class SherpaTranscriptionDeviceTests(ITestOutputHelper output)
{
    private const string Script =
        "Thanks for joining the call today. We want to review the budget for next quarter and decide who will send "
        + "the follow up email to the customer on Friday.";

    private static async Task<SherpaTranscriptionEngine> LoadAsync(TranscriptionMode mode)
    {
        var engine = new SherpaTranscriptionEngine(TestModels.Options(mode));
        await engine.LoadAsync();
        Assert.Equal(mode, engine.ActiveMode);
        return engine;
    }

    private static async Task<Transcript> TranscribeAsync(SherpaTranscriptionEngine engine, float[] samples)
    {
        var audio = Channel.CreateUnbounded<AudioFrame>();
        var transcript = new Transcript();
        await engine.StartChannelAsync(AudioChannel.LocalMic, audio.Reader, transcript.Add);
        TestAudio.Write(audio.Writer, samples);
        await engine.StopAllAsync();
        return transcript;
    }

    [ModelFact]
    public async Task ModelFilesMatchTheManifestHashes()
    {
        using var models = new ModelManager();
        Assert.True(await models.VerifyAsync(ModelManifest.ZipformerId, TestModels.Zipformer));
        if (TestModels.Parakeet is not null)
        {
            Assert.True(await models.VerifyAsync(ModelManifest.ParakeetId, TestModels.Parakeet));
        }

        if (TestModels.VadDirectory is not null)
        {
            Assert.True(await models.VerifyAsync(ModelManifest.SileroVadId, TestModels.VadDirectory));
        }
    }

    [ModelFact]
    public async Task TranscribesSampleWav()
    {
        await using var engine = await LoadAsync(TranscriptionMode.Default);

        var transcript = await TranscribeAsync(engine, TestAudio.Load("sample.wav"));

        var wer = Metrics.Wer(Script, transcript.Finals);
        output.WriteLine($"WER {wer:P1}: {transcript.Finals}");
        Assert.True(wer < 0.15, $"WER {wer:P1}: {transcript.Finals}");
    }

    [HighAccuracyModelFact]
    public async Task HighAccuracyTranscribesSampleWav()
    {
        var samples = TestAudio.Load("sample.wav");
        await using var basic = await LoadAsync(TranscriptionMode.Default);
        var baseline = Metrics.Wer(Script, (await TranscribeAsync(basic, samples)).Finals);
        await using var engine = await LoadAsync(TranscriptionMode.HighAccuracy);

        var transcript = await TranscribeAsync(engine, samples);

        var wer = Metrics.Wer(Script, transcript.Finals);
        output.WriteLine($"WER {wer:P1} (default {baseline:P1}): {transcript.Finals}");
        Assert.True(wer <= baseline, $"WER {wer:P1} > default {baseline:P1}: {transcript.Finals}");
    }

    [ModelFact]
    public Task TwoChannelsRunConcurrently() => RunTwoChannelsAsync(TranscriptionMode.Default);

    [HighAccuracyModelFact]
    public Task TwoChannelsRunConcurrentlyInHighAccuracy() => RunTwoChannelsAsync(TranscriptionMode.HighAccuracy);

    private async Task RunTwoChannelsAsync(TranscriptionMode mode)
    {
        await using var engine = await LoadAsync(mode);
        var speech = TestAudio.Load("sample.wav");
        float[] samples = [.. speech, .. TestAudio.Silence(2), .. speech, .. TestAudio.Silence(2), .. speech];
        var mic = Channel.CreateUnbounded<AudioFrame>();
        var remote = Channel.CreateUnbounded<AudioFrame>();
        var you = new Transcript();
        var them = new Transcript();
        TestAudio.Write(mic.Writer, samples);
        TestAudio.Write(remote.Writer, TestAudio.Upsample(samples, 48_000), 48_000);
        mic.Writer.Complete();
        remote.Writer.Complete();

        var clock = Stopwatch.StartNew();
        await engine.StartChannelAsync(AudioChannel.LocalMic, mic.Reader, you.Add);
        await engine.StartChannelAsync(AudioChannel.RemoteSystem, remote.Reader, them.Add);
        // Every reader is drained and finalized before StopAll returns.
        await Task.WhenAll(mic.Reader.Completion, remote.Reader.Completion);
        await engine.StopAllAsync();
        var rtf = clock.Elapsed.TotalSeconds / (samples.Length / 16_000.0);

        output.WriteLine($"{mode}: two-channel RTF {rtf:F3}");
        var script = $"{Script} {Script} {Script}";
        Assert.True(Metrics.Wer(script, you.Finals) < 0.2, you.Finals);
        Assert.True(Metrics.Wer(script, them.Finals) < 0.2, them.Finals);
        Assert.All(you.Updates, u => Assert.Equal(AudioChannel.LocalMic, u.Channel));
        Assert.All(them.Updates, u => Assert.Equal(AudioChannel.RemoteSystem, u.Channel));
        Assert.True(rtf < 0.5, $"RTF {rtf:F3}");
    }

    [ModelFact]
    public Task PartialsPrecedeFinals() => AssertPartialsPrecedeFinalsAsync(TranscriptionMode.Default);

    [HighAccuracyModelFact]
    public Task PartialsPrecedeFinalsInHighAccuracy() => AssertPartialsPrecedeFinalsAsync(TranscriptionMode.HighAccuracy);

    private static async Task AssertPartialsPrecedeFinalsAsync(TranscriptionMode mode)
    {
        await using var engine = await LoadAsync(mode);

        var transcript = await TranscribeAsync(engine, [.. TestAudio.Load("sample.wav"), .. TestAudio.Silence(2)]);

        var updates = transcript.Updates.ToList();
        var firstFinal = updates.FindIndex(u => u.IsFinal);
        Assert.True(firstFinal > 0, "Expected a partial before the first final.");
        Assert.False(updates[firstFinal - 1].IsFinal);
    }

    [ModelFact]
    public Task SilenceProducesNoText() => AssertSilenceProducesNoTextAsync(TranscriptionMode.Default);

    [HighAccuracyModelFact]
    public Task SilenceProducesNoTextInHighAccuracy() => AssertSilenceProducesNoTextAsync(TranscriptionMode.HighAccuracy);

    // The remote channel is zero-filled whenever nothing renders.
    private static async Task AssertSilenceProducesNoTextAsync(TranscriptionMode mode)
    {
        await using var engine = await LoadAsync(mode);

        var transcript = await TranscribeAsync(engine, TestAudio.Silence(60));

        Assert.Empty(transcript.Updates);
    }

    [ModelFact]
    public async Task HotwordImprovesNameRecall()
    {
        const string name = "Zendesk";
        float[] utterance = [.. TestAudio.Load("name.wav"), .. TestAudio.Silence(3.5)];
        await using var engine = await LoadAsync(TranscriptionMode.Default);
        var audio = Channel.CreateUnbounded<AudioFrame>();
        var transcript = new Transcript();
        await engine.StartChannelAsync(AudioChannel.RemoteSystem, audio.Reader, transcript.Add);

        TestAudio.Write(audio.Writer, utterance);
        await transcript.WaitForAsync(t => t.Updates.Any(u => u.IsFinal));
        var before = transcript.Finals;

        // The channel keeps running; the new list is picked up at the next endpoint (here, during silence).
        await engine.UpdateVocabularyAsync([name]);
        TestAudio.Write(audio.Writer, [.. TestAudio.Silence(3), .. utterance]);
        await engine.StopAllAsync();

        var after = transcript.Finals[before.Length..].Trim();
        output.WriteLine($"before: {before}");
        output.WriteLine($"after:  {after}");
        Assert.False(Metrics.ContainsName(before, name), before);
        Assert.True(Metrics.ContainsName(after, name), after);
        Assert.StartsWith("PLEASE", after, StringComparison.Ordinal);
    }
}
