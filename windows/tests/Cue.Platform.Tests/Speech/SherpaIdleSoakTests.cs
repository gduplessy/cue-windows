// Plan 025 (carry-over from plan 020): the remote channel is digital zeros for as long as nothing plays, which can be
// most of a long call. Opt-in: set CUE_SOAK=1; CUE_SOAK_MINUTES sets the length (default 30).

using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Cue.Core.Audio;
using Cue.Core.Models;
using Cue.Speech;
using Xunit.Abstractions;

namespace Cue.Platform.Tests.Speech;

[Trait("Category", "Device")]
public class SherpaIdleSoakTests(ITestOutputHelper output)
{
    [IdleSoakFact]
    public async Task LongDigitalSilenceProducesNoText()
    {
        var minutes = int.TryParse(Environment.GetEnvironmentVariable("CUE_SOAK_MINUTES"), CultureInfo.InvariantCulture, out var m) ? m : 30;
        await using var engine = new SherpaTranscriptionEngine(TestModels.Options(TranscriptionMode.Default));
        await engine.LoadAsync();
        var audio = Channel.CreateBounded<AudioFrame>(4);
        var transcript = new Transcript();
        await engine.StartChannelAsync(AudioChannel.RemoteSystem, audio.Reader, transcript.Add);

        var silence = new float[48_000];
        var clock = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();
        for (var second = 0; second < minutes * 60; second++)
        {
            await audio.Writer.WriteAsync(new AudioFrame(silence, 48_000, DateTimeOffset.UtcNow));
            // Four times real time. Faster than the decoder, the pipeline's queue grows and looks like a leak.
            var ahead = TimeSpan.FromSeconds(second / 4.0) - clock.Elapsed;
            if (ahead > TimeSpan.Zero)
            {
                await Task.Delay(ahead);
            }
            if (second % 300 == 0)
            {
                process.Refresh();
                output.WriteLine($"audio minute {second / 60}: working set {process.WorkingSet64 / 1_048_576} MB, {transcript.Updates.Count} updates");
            }
        }
        await engine.StopAllAsync();

        output.WriteLine($"{minutes} min of zeros decoded in {clock.Elapsed.TotalSeconds:F0} s");
        Assert.Empty(transcript.Updates);
    }

    private sealed class IdleSoakFactAttribute : FactAttribute
    {
        public IdleSoakFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("CUE_SOAK") != "1")
            {
                Skip = "Opt-in soak (plan 025): set CUE_SOAK=1";
            }
            else if (TestModels.Zipformer is null)
            {
                Skip = "Speech model zipformer-en-2023-06-21 is not downloaded on this machine.";
            }
        }
    }
}
