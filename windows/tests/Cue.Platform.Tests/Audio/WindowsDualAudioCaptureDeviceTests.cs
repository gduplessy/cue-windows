using System.Diagnostics;
using System.Threading.Channels;
using Cue.Core.Audio;
using Cue.Platform.Windows.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Windows.Win32.Media.Audio;
using Xunit.Abstractions;

namespace Cue.Platform.Tests.Audio;

/// <summary>Real-hardware tests (excluded from CI). Need a default capture and render endpoint.</summary>
[Trait("Category", "Device")]
public class WindowsDualAudioCaptureDeviceTests(ITestOutputHelper output)
{
    private const double ToneHz = 440;

    [Fact]
    public async Task CapturesBothChannelsForFiveSeconds()
    {
        int expectedMicRate;
        using (var enumerator = new MMDeviceEnumerator())
        using (var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
        {
            var client = device.CreateAudioClient();
            expectedMicRate = client.MixFormat.SampleRate;
            client.Dispose();
            output.WriteLine($"default capture: {device.FriendlyName} mix={expectedMicRate} Hz");
        }

        // On loudspeakers the mic passes through the echo canceller and arrives at 16 kHz.
        var route = WindowsAudioOutputRouteMonitor.QueryCurrentDefaultOutputRoute();
        var expectedOutputRate = route.ShouldEnableAEC ? (int)AcousticEchoCanceller.ProcessingSampleRate : expectedMicRate;
        output.WriteLine($"route: {route.Summary} aec={route.ShouldEnableAEC}");

        using var capture = new WindowsDualAudioCapture();
        var streams = await capture.StartAsync();
        var sw = Stopwatch.StartNew();
        var micTask = Drain(streams.Mic!);
        var remoteTask = Drain(streams.Remote!);
        await Task.Delay(TimeSpan.FromSeconds(5));
        var filled = capture.RemoteFilledFrames;
        capture.Stop();
        var elapsed = sw.Elapsed.TotalSeconds;
        var mic = await micTask;
        var remote = await remoteTask;

        output.WriteLine($"elapsed={elapsed:F2}s mic: {mic.Samples} samples, rates={string.Join(",", mic.Rates)}; remote: {remote.Samples} samples ({100.0 * remote.Samples / (elapsed * 48_000):F1}%), filled={filled}, rates={string.Join(",", remote.Rates)}");
        Assert.True(mic.Frames > 0, "no mic frames");
        Assert.True(remote.Frames > 0, "no remote frames");
        Assert.Equal([48_000], remote.Rates);
        Assert.Equal([expectedOutputRate], mic.Rates);
        Assert.True(mic.Samples >= 0.8 * 5 * expectedOutputRate, $"mic samples {mic.Samples} < 80% of 5 s");
        Assert.True(remote.Samples >= 0.95 * 5 * 48_000, $"remote samples {remote.Samples} < 95% of 5 s");
    }

    // Runs the engaged AEC path on real devices even when the default output is headphones. Plays nothing.
    [Fact]
    public async Task EchoCancelledMicKeepsPaceWithCapture()
    {
        using var capture = new WindowsDualAudioCapture { ForceEchoCancellation = true };
        var levels = 0;
        var streams = await capture.StartAsync(onMicLevel: _ => Interlocked.Increment(ref levels));
        var micTask = Drain(streams.Mic!);
        var remoteTask = Drain(streams.Remote!);
        await Task.Delay(TimeSpan.FromSeconds(5));
        capture.Stop();
        var mic = await micTask;
        await remoteTask;

        output.WriteLine($"aec mic: {mic.Frames} frames, {mic.Samples} samples, rates={string.Join(",", mic.Rates)}, levels={levels}");
        Assert.Equal([(int)AcousticEchoCanceller.ProcessingSampleRate], mic.Rates);
        Assert.True(mic.Samples >= 0.8 * 5 * 16_000, $"mic samples {mic.Samples} < 80% of 5 s");
        Assert.True(levels > 0, "no post-AEC mic levels");
    }

    [Fact]
    public async Task ExcludesOwnProcessAudio()
    {
        using var tone = PlayTone(ToneHz, 0.1f);

        var exclude = await CaptureRemote(PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE, TimeSpan.FromSeconds(5));
        var excludeRatio = ToneAnalysis.RatioDb(exclude, 48_000, ToneHz);
        output.WriteLine($"exclude: {exclude.Length} samples, self-tone ratio={excludeRatio:+0.0;-0.0} dB");

        var include = await CaptureRemote(PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE, TimeSpan.FromSeconds(5));
        var includeRatio = ToneAnalysis.RatioDb(include, 48_000, ToneHz);
        output.WriteLine($"include (control): {include.Length} samples, self-tone ratio={includeRatio:+0.0;-0.0} dB");

        Assert.True(excludeRatio < 10, $"self-tone present in exclude mode: {excludeRatio:F1} dB");
        Assert.True(includeRatio >= 20, $"self-tone missing in include-mode control: {includeRatio:F1} dB");
    }

    [Fact]
    public async Task StopReleasesDevice()
    {
        using var capture = new WindowsDualAudioCapture();
        using var proc = Process.GetCurrentProcess();
        int? baseline = null;
        for (var i = 0; i < 20; i++)
        {
            var streams = await capture.StartAsync();
            var micTask = Drain(streams.Mic!);
            var remoteTask = Drain(streams.Remote!);
            await Task.Delay(200);
            capture.Stop();
            await micTask;
            await remoteTask;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            proc.Refresh();
            if (i == 0)
            {
                baseline = proc.HandleCount;
            }

            output.WriteLine($"iteration {i + 1}: handles={proc.HandleCount}");
        }

        proc.Refresh();
        // Only growth is a leak: the runtime closes handles of its own while this loop runs.
        Assert.InRange(proc.HandleCount, 0, baseline!.Value + 10);
    }

    private static async Task<float[]> CaptureRemote(PROCESS_LOOPBACK_MODE mode, TimeSpan duration)
    {
        using var capture = new WindowsDualAudioCapture(null, mode);
        var streams = await capture.StartAsync(captureMic: false);
        var samples = new List<float>();
        var reader = streams.Remote!;
        var drain = Task.Run(async () =>
        {
            await foreach (var frame in reader.ReadAllAsync())
            {
                samples.AddRange(frame.Samples.ToArray());
            }
        });
        await Task.Delay(duration);
        capture.Stop();
        await drain;
        return [.. samples];
    }

    private static Task<DrainResult> Drain(ChannelReader<AudioFrame> reader) => Task.Run(async () =>
    {
        long frames = 0, samples = 0;
        var rates = new SortedSet<int>();
        await foreach (var frame in reader.ReadAllAsync())
        {
            frames++;
            samples += frame.Samples.Length;
            rates.Add(frame.SampleRate);
        }

        return new DrainResult(frames, samples, [.. rates]);
    });

    // WasapiOut is the spike's PlayTone path; NAudio 3.x marks it obsolete in favor of WasapiPlayerBuilder.
#pragma warning disable CS0618
    private static WasapiOut PlayTone(double freq, float gain)
    {
        var gen = new SignalGenerator(48_000, 2) { Frequency = freq, Gain = gain, Type = SignalGeneratorType.Sin };
        var output = new WasapiOut(AudioClientShareMode.Shared, 100);
        output.Init(gen.ToWaveProvider());
        output.Play();
        return output;
    }
#pragma warning restore CS0618

    private sealed record DrainResult(long Frames, long Samples, int[] Rates);
}
