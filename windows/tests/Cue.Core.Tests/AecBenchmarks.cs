// Windows: performance guard for the managed echo canceller (plan 016 step 5). Release only: the budget is
// meaningless for unoptimized code. Opt-in (plan 016 skip, resolved by plan 025): wall-clock timing next to the
// other test processes is flaky, so it stays out of the default "Category!=Device" run.
//   $env:CUE_PERF = '1'; dotnet test windows/Cue.sln -c Release --filter "Category=Perf"

using System.Diagnostics;
using Cue.Core.Audio;
using Xunit.Abstractions;

namespace Cue.Core.Tests;

[CollectionDefinition(nameof(AecBenchmarks), DisableParallelization = true)]
[Collection(nameof(AecBenchmarks))] // timed alone: other test classes would share the cores
[Trait("Category", "Perf")]
public class AecBenchmarks(ITestOutputHelper output)
{
    [PerfFact]
    public void ProcessesSixtySecondsOf48kHzAudioUnderThreeSeconds()
    {
        var farEnd = AecTestSignals.MakeSyntheticSpeechLikeSignal(48_000, 60, 0xC0FFEE_1201);
        var mic = new float[farEnd.Length];
        for (var i = 2_880; i < mic.Length; i++)
        {
            mic[i] = farEnd[i - 2_880] * 0.5f;
        }

        var aec = new AcousticEchoCanceller();
        var sw = Stopwatch.StartNew();
        for (var offset = 0; offset < farEnd.Length; offset += 480)
        {
            aec.FeedReference(farEnd.AsSpan(offset, 480), 48_000);
            aec.ProcessMicrophone(mic.AsSpan(offset, 480), 48_000);
        }

        sw.Stop();
        output.WriteLine($"60 s of audio in {sw.Elapsed.TotalSeconds:F2} s");
        Assert.True(sw.Elapsed.TotalSeconds < 3.0, $"took {sw.Elapsed.TotalSeconds:F2} s");
    }

    private sealed class PerfFactAttribute : FactAttribute
    {
        public PerfFactAttribute()
        {
#if DEBUG
            Skip = "Perf budget applies to Release builds only";
#else
            if (Environment.GetEnvironmentVariable("CUE_PERF") != "1")
            {
                Skip = "Opt-in perf budget (plan 025): set CUE_PERF=1";
            }
#endif
        }
    }
}
