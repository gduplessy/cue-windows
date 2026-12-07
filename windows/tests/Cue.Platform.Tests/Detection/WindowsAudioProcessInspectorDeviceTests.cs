using System.Diagnostics;
using Cue.Core.Audio;
using Cue.Platform.Windows.Detection;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Xunit.Abstractions;

// NAudio 3.x marks WasapiCapture and WasapiOut [Obsolete]; they are the spike-proven way to open real
// capture/render sessions (spike 006 --capture / --play-tone).
#pragma warning disable CS0618

namespace Cue.Platform.Tests.Detection;

/// <summary>Real-hardware tests (excluded from CI). Need active render and capture endpoints.</summary>
[Trait("Category", "Device")]
public class WindowsAudioProcessInspectorDeviceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task DetectsActiveRenderSessionForCurrentProcess()
    {
        using var inspector = new WindowsAudioProcessInspector(excludedPid: null);
        var tone = new SignalGenerator(48_000, 2) { Frequency = 440, Gain = 0.02, Type = SignalGeneratorType.Sin };
        using var player = new WasapiOut(AudioClientShareMode.Shared, 100);
        player.Init(tone.Take(TimeSpan.FromSeconds(10)));
        player.Play();

        var own = await WaitFor(inspector, s => s is { IsRunningOutput: true }, TimeSpan.FromSeconds(3));
        player.Stop();

        Assert.True(own is { IsRunningOutput: true }, "no active render session for the test process");
        Assert.Equal(OwnExeName(), own.AppId);
    }

    [Fact]
    public async Task DetectsActiveCaptureSessionForCurrentProcess()
    {
        using (var enumerator = new MMDeviceEnumerator())
        {
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
            {
                output.WriteLine("SKIPPED: no active capture endpoint on this machine.");
                return;
            }

            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            output.WriteLine($"default capture: {device.FriendlyName}");
        }

        using var inspector = new WindowsAudioProcessInspector(excludedPid: null);
        using (var capture = new WasapiCapture())
        {
            capture.DataAvailable += (_, _) => { }; // samples are discarded
            var opened = Stopwatch.StartNew();
            capture.StartRecording();

            var active = await WaitFor(inspector, s => s is { IsRunningInput: true }, TimeSpan.FromSeconds(3));
            output.WriteLine($"capture seen after {opened.ElapsedMilliseconds} ms");
            Assert.True(active is { IsRunningInput: true }, "no active capture session for the test process");
            Assert.Equal(OwnExeName(), active.AppId);

            var remaining = TimeSpan.FromSeconds(3) - opened.Elapsed;
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining);
            }

            capture.StopRecording();
        }

        var closed = Stopwatch.StartNew();
        var after = await WaitFor(inspector, s => s is not { IsRunningInput: true }, TimeSpan.FromSeconds(2));
        output.WriteLine($"capture released after {closed.ElapsedMilliseconds} ms");
        Assert.False(after is { IsRunningInput: true }, "capture session still active 2 s after closing");
    }

    [Fact]
    public async Task EnumerationCostIsBounded()
    {
        using var inspector = new WindowsAudioProcessInspector(excludedPid: null);
        var costs = new List<double>();
        for (var i = 0; i < 20; i++)
        {
            var watch = Stopwatch.StartNew();
            var snapshot = await inspector.CaptureSnapshotAsync();
            costs.Add(watch.Elapsed.TotalMilliseconds);
            Assert.NotNull(snapshot.Processes);
            if (i == 19)
            {
                // Exe names and flags only: no titles, no paths.
                output.WriteLine(string.Join(", ", snapshot.Processes.Select(p => $"{p.AppId}(in={p.IsRunningInput},out={p.IsRunningOutput})")));
            }
        }

        var sorted = costs.Order().ToList();
        var median = (sorted[9] + sorted[10]) / 2;
        var p95 = sorted[18];
        output.WriteLine($"enumeration cost over 20 calls: first={costs[0]:F1} ms median={median:F1} ms p95={p95:F1} ms max={sorted[^1]:F1} ms");
        Assert.True(median < 250, $"median {median:F1} ms >= 250 ms");
    }

    private static string OwnExeName()
    {
        using var self = Process.GetCurrentProcess();
        return Path.GetFileName(self.MainModule!.FileName).ToLowerInvariant();
    }

    private static async Task<AudioProcessSnapshot?> WaitFor(
        WindowsAudioProcessInspector inspector,
        Func<AudioProcessSnapshot?, bool> condition,
        TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var snapshot = await inspector.CaptureSnapshotAsync();
            Assert.NotNull(snapshot.Processes);
            var own = snapshot.Processes.FirstOrDefault(p => p.Pid == Environment.ProcessId);
            if (condition(own) || watch.Elapsed > timeout)
            {
                return own;
            }

            await Task.Delay(100);
        }
    }
}
