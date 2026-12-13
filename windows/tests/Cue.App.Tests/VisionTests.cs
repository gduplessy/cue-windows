using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Cue.App.Vision;
using Cue.Core.Agents.Orchestrator;
using Cue.Speech;

namespace Cue.App.Tests;

public sealed class VisionTests
{
    [Fact]
    public void OpensWithoutStartingMediaOrCapture() => Sta.Run(() =>
    {
        using var sandbox = new HudSandbox();
        var window = new ReviewWindow(sandbox.Orchestrator(), () => Assert.Fail("Unexpected capture"), (_, _) => { });
        try
        {
            Assert.Null(window.Player.Source);
            Assert.False(window.Stop.IsEnabled);
            Assert.False(window.Save.IsEnabled);
            Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "vision", "worker.py")));
        }
        finally { window.Close(); }
    });

    [Fact, Trait("Category", "Device")]
    public async Task RecordingAndWindowSmoke()
    {
        string path = Environment.GetEnvironmentVariable("CUE_VISION_CLIP") ?? throw new InvalidOperationException("Set CUE_VISION_CLIP to a short local MP4 with speech and a face.");
        if (!VisionWorker.Installed) await VisionWorker.InstallAsync(CancellationToken.None);
        using var sandbox = new HudSandbox();
        ReviewWindow window = null!;
        Task load = null!;
        Sta.Run(() =>
        {
            window = new ReviewWindow(sandbox.Orchestrator(), () => { }, (_, _) => { }) { ShowActivated = false };
            window.Player.IsMuted = true;
            window.Show();
            load = window.LoadRecordingAsync(path);
        });
        try
        {
            await load.WaitAsync(TimeSpan.FromMinutes(2));
            Sta.Run(() =>
            {
                Assert.Contains("Review ready", window.Status.Text, StringComparison.Ordinal);
                Assert.True(window.Play.IsEnabled);
                var review = window.Plot.Review!;
                Assert.Contains(review.Frames, x => x.Kind == "face");
                Assert.NotEmpty(review.Audio);
                var line = review.Entries.First(x => x.Kind == "speech");
                window.Entries.SelectedItem = line;
                Assert.Equal(line.Ms, window.Plot.Position);
                Assert.Equal(line.Text, window.Caption.Text);
                Assert.InRange(window.Player.Position.TotalMilliseconds, line.Ms - 200, line.Ms + 200);
                window.Play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            await Task.Delay(800);
            Sta.Run(() => Assert.True(window.Plot.Position > window.Plot.Review!.Entries.First(x => x.Kind == "speech").Ms));
        }
        finally { Sta.Run(window.Close); }
    }

    [Fact, Trait("Category", "Device")]
    public async Task EndsCaptureAndRequiresAnotherExplicitStart()
    {
        using var sandbox = new HudSandbox();
        var pitch = new RemotePitch();
        ReviewWindow window = null!;
        Window target = null!;
        CallOrchestrator call = null!;
        Task capture = null!;
        string? strip = null;
        Sta.Run(() =>
        {
            call = sandbox.Orchestrator();
            window = new ReviewWindow(call, () => { }, (text, _) => strip = text, pitch);
            window.Show();
            target = new Window { Width = 300, Height = 170, Content = "Cue controlled test" };
            target.Show();
            call.State = CallSessionState.Active;
            capture = window.CaptureAsync(new WindowInteropHelper(target).Handle, Environment.ProcessId, 0);
        });
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            while (!pitch.Enabled && !capture.IsCompleted) await Task.Delay(100, timeout.Token);
            Assert.True(pitch.Enabled);
            Sta.Run(() =>
            {
                Assert.NotNull(strip);
                call.State = CallSessionState.Finishing;
            });
            await capture.WaitAsync(timeout.Token);
            Sta.Run(() =>
            {
                call.State = CallSessionState.Active;
                Assert.False(window.Stop.IsEnabled);
                Assert.False(pitch.Enabled);
                Assert.Null(strip);
            });
        }
        finally { Sta.Run(() => { window.Close(); target.Close(); }); }
    }

    [Fact, Trait("Category", "Device")]
    public async Task CapturesOnlyTheTestWindowAndStopsOnClosure()
    {
        Window target = null!;
        nint handle = 0;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Sta.Run(() =>
        {
            var text = new TextBlock { Text = "Cue capture test" };
            target = new Window { Width = 320, Height = 200, Content = text, ShowActivated = false };
            target.Show();
            handle = new WindowInteropHelper(target).Handle;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            timer.Tick += (_, _) => text.Text = Environment.TickCount.ToString(CultureInfo.InvariantCulture);
            target.Closed += (_, _) => timer.Stop();
            timer.Start();
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var task = VisionWorker.AnalyzeAsync(["--window", handle.ToString(CultureInfo.InvariantCulture),
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture), "1"], item =>
            {
                if (item.Kind == "gap") received.TrySetResult();
            }, timeout.Token);
        try
        {
            await Task.WhenAny(received.Task, task).WaitAsync(timeout.Token);
            Assert.True(received.Task.IsCompletedSuccessfully);
        }
        finally { Sta.Run(target.Close); }
        await task.WaitAsync(timeout.Token);
    }
}
